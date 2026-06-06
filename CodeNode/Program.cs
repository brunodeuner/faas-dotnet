using System.Text.Json;
using CodeNode;
using Microsoft.AspNetCore.Http.Timeouts;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Prometheus;
using StackExchange.Redis;

#if !AOT_BUILD
if (args.Length > 0 && args[0] == "--bench")
{
    BenchmarkDotNet.Running.BenchmarkSwitcher
        .FromTypes([typeof(PreparedScriptBenchmarks), typeof(JwtVerifyBenchmarks)])
        .Run(args.Skip(1).ToArray());
    return;
}
#endif

// Sob constraint de 1 CPU por container, o ThreadPool default só enxerga 1
// processador lógico e arranca com pouquíssimas threads, escalando lentamente.
// Sob carga concorrente isso vira queue de request. Forçamos um piso decente.
ThreadPool.SetMinThreads(workerThreads: 64, completionPortThreads: 64);

var builder = WebApplication.CreateBuilder(args);

// Cap pequeno e explícito pro body. Script + params + limits batem fácil em ~10 KB
// em cenários reais; 256 KB já dá folga grande pra params com payload moderado.
// Sem cap, um atacante pode mandar `params` gigante e gastar CPU/mem antes do
// `RequestLimits.Validate` rodar.
const long MaxBodyBytes = 256 * 1024;
builder.WebHost.ConfigureKestrel(opt =>
{
    opt.Limits.MaxRequestBodySize = MaxBodyBytes;
});

// JSON structured logs. Agregadores (Loki, ELK, Datadog) parseiam direto sem
// regex. Em dev, exporta ASPNETCORE_ENVIRONMENT=Development pra voltar pro
// SimpleConsole (mais legível humano).
if (!builder.Environment.IsDevelopment())
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole(opts =>
    {
        opts.IncludeScopes = true;
        opts.JsonWriterOptions = new JsonWriterOptions { Indented = false };
    });
}

// JWT auth fica no nginx LB (infra/nginx/jwt.js). LB valida assinatura, claims,
// expiração — e passa `X-Tenant-Id` validado pro app. App confia nesse header
// (segurança depende da network policy: garantir que tráfego só chega via LB).

// ── Services ──────────────────────────────────────────────────────────────────

// Redis: abortConnect=false → Connect() não bloqueia se Redis estiver fora no
// startup; cliente reconecta em background. Sem isso, app crasha em boot quando
// Redis sobe alguns segundos depois (CrashLoopBackoff em k8s).
// connectRetry/timeout dão tolerância pra blips de network durante boot.
//
// Sentinel: se a connection string tiver `serviceName=...`, conectamos via
// `SentinelConnect` (que escuta failover events e troca o primary
// transparentemente). Caso contrário, é direct connection (dev, docker compose).
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
{
    var raw     = builder.Configuration["Redis:ConnectionString"] ?? "localhost:6379";
    var options = ConfigurationOptions.Parse(raw);
    options.AbortOnConnectFail = false;
    options.ConnectRetry       = 3;
    options.ConnectTimeout     = 5000;

    if (!string.IsNullOrEmpty(options.ServiceName))
    {
        // Sentinel mode: descobre o primary dinamicamente.
        options.CommandMap = CommandMap.Sentinel;
        options.TieBreaker = "";
        var sentinel = ConnectionMultiplexer.SentinelConnect(options);
        return sentinel.GetSentinelMasterConnection(new ConfigurationOptions
        {
            ServiceName        = options.ServiceName,
            AbortOnConnectFail = false,
            ConnectRetry       = 3,
            ConnectTimeout     = 5000,
        });
    }

    return ConnectionMultiplexer.Connect(options);
});

builder.Services.AddHttpClient("sandbox", client =>
{
    client.Timeout = TimeSpan.FromMinutes(2);
});

builder.Services.AddMemoryCache(options =>
{
    // SizeLimit em "size units" — cada Prepared<Script> conta como 1.
    // 200 scripts × ~5-25KB = ~1-5 MB de heap. Suficiente pra working set
    // realista (poucos scripts ativos por tenant); scripts raros pagam o
    // re-prepare (~5-15ms uma vez por aparição).
    options.SizeLimit = 200;
});

// Engine pool sizing está hardcoded em JsExecutor (defaults pra pod 128 MiB).
builder.Services.AddSingleton<JsExecutor>();

// OpenTelemetry — traces via OTLP. Exporta pro collector apontado por
// OTEL_EXPORTER_OTLP_ENDPOINT (default: http://tempo:4317 no compose).
// Sampling parent-based: respeita decisão do upstream (nginx via traceparent),
// senão aceita uma fração configurável (default 0.10 em PRD, 1.0 em dev).
// Ajustar via env `OTEL_TRACES_SAMPLER_ARG=0.10` (fração 0..1).
var samplerArg = double.TryParse(
    Environment.GetEnvironmentVariable("OTEL_TRACES_SAMPLER_ARG"),
    System.Globalization.NumberStyles.Float,
    System.Globalization.CultureInfo.InvariantCulture,
    out var s) ? s : (builder.Environment.IsDevelopment() ? 1.0 : 0.10);

// Em ambiente Testing, skip OTel — sem collector ativo, o exporter fica
// fazendo retries de conexão (localhost:4317) que congestionam o BG worker
// e fazem tests baseados em ctx.after estourarem o polling.
if (builder.Environment.EnvironmentName != "Testing")
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService(
        serviceName:    "faas-api",
        serviceVersion: typeof(Program).Assembly.GetName().Version?.ToString() ?? "0.0.0"))
    .WithTracing(b => b
        .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(samplerArg)))
        .AddSource(TraceSources.JsExecutor)
        .AddSource(TraceSources.BackgroundWorker)
        .AddAspNetCoreInstrumentation(o =>
        {
            // Filtra health/metrics — não queremos poluir o trace store.
            o.Filter = ctx =>
                !ctx.Request.Path.StartsWithSegments("/health") &&
                !ctx.Request.Path.StartsWithSegments("/metrics");
        })
        .AddHttpClientInstrumentation()
        .AddRedisInstrumentation()
        .AddOtlpExporter(opts =>
        {
            // Batch: sob saturação (6k RPS) com sampling 10%, ~600 spans/s.
            // Queue 4k cobre 6s de spans (4x folga vs interval 1s). Antes era
            // 16k (~3 MiB) — overkill. Cada Activity ~300-500 bytes em memória.
            opts.ExportProcessorType = ExportProcessorType.Batch;
            opts.BatchExportProcessorOptions = new()
            {
                MaxQueueSize               = 4096,
                MaxExportBatchSize         = 1024,
                ScheduledDelayMilliseconds = 1000,
                ExporterTimeoutMilliseconds = 30_000,
            };
        }));

// Background execution: queue + worker (BG service com Parallel.ForEachAsync,
// MaxDegreeOfParallelism = 10% do total de engines).
builder.Services.AddSingleton<BackgroundExecutionQueue>();
builder.Services.AddHostedService<BackgroundExecutionWorker>();

builder.Services.AddRequestTimeouts(options =>
    options.DefaultPolicy = new RequestTimeoutPolicy { Timeout = TimeSpan.FromMinutes(2) });

builder.Services.ConfigureHttpJsonOptions(opt =>
    opt.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default));

// Rate limit por tenant fica no nginx LB (ver infra/nginx/api-lb.conf).
// O LB valida JWT com mesmo secret e aplica token bucket por tenantId ANTES
// do request chegar aqui. App confia no header X-Tenant-Id e na network
// policy (só LB consegue alcançar o app).

var app = builder.Build();

app.UseRequestTimeouts();
app.UseHttpMetrics();

// Body cap server-agnostic. Kestrel já reject via opt.Limits acima, mas o
// TestServer (in-process, usado pelos tests E2E) ignora aquela config.
// Esse middleware checa Content-Length pra fechar o gap.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.ContentLength is long len && len > MaxBodyBytes)
    {
        ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        return;
    }
    await next();
});

// Honra X-Request-Id setado pelo LB (formato: {tenantId}-{nginx_request_id}).
// Sem isso, TraceIdentifier é interno do pod e não cola com logs do LB.
// Roda ANTES dos endpoints; depois, qualquer log com {TraceId} usa esse valor.
app.Use(async (ctx, next) =>
{
    var requestId = ctx.Request.Headers["X-Request-Id"].ToString();
    if (!string.IsNullOrEmpty(requestId) && requestId.Length <= 128)
        ctx.TraceIdentifier = requestId;
    await next();
});

// Métricas Prometheus moram em FaasMetrics (compartilhadas com BG worker
// via label `kind`: fg/bg). Cuidado: `tenant` é label de alta cardinalidade.

// ── /execute  (Jint backend, autenticado) ─────────────────────────────────────

app.MapPost("/execute", async (
    ExecuteRequest req,
    HttpContext httpContext,
    IConnectionMultiplexer redis,
    IHttpClientFactory httpFactory,
    JsExecutor executor) =>
{
    // Tenant vem do header X-Tenant-Id setado pelo LB após validar JWT.
    // Cliente NÃO consegue spoofar — nginx sobrescreve o header.
    // Se request veio sem passar pelo LB (network misconfig), retornamos 401.
    var tenantId = httpContext.Request.Headers["X-Tenant-Id"].ToString();
    if (!Ids.IsValid(tenantId))
        return Results.Unauthorized();

    if (RequestLimits.Validate(req, out var memoryLimit, out var scriptTimeout, out var totalTimeout, out var stateTtl) is { } err)
        return Results.BadRequest(err);

    var result = await executor.ExecuteAsync(
        tenantId, req.Code, req.StateId, req.Params,
        redis.GetDatabase(), httpFactory.CreateClient("sandbox"),
        scriptTimeout, totalTimeout, stateTtl,
        httpContext.TraceIdentifier);

    FaasMetrics.Record(result.Success, result.ScriptTime, memoryLimit,
        req.ScriptName ?? "unnamed", FaasMetrics.KindForeground);
    return BuildResponse(result, memoryLimit);
});

// /metrics fica público dentro da rede do compose — em PRD, filtrar via firewall
// ou expor em porta separada com auth própria.
app.MapMetrics();

// ── /debug/memory — diagnóstico de heap (interno, não exposto pelo LB) ────────
// Composição do heap gerenciado + caches que controlamos. Pra entender o que
// domina o working set. NÃO deixar exposto em PRD (gate via network policy).
app.MapGet("/debug/memory", (JsExecutor executor) =>
{
    var info = GC.GetGCMemoryInfo();
    var gens = info.GenerationInfo;

    // Copia os tamanhos pra fora do span ANTES de entrar no objeto anônimo
    // (ReadOnlySpan é ref struct, não pode ser capturado por closure).
    static double MiB(long b) => Math.Round(b / 1024.0 / 1024.0, 2);
    double gen0 = gens.Length > 0 ? MiB(gens[0].SizeAfterBytes) : 0;
    double gen1 = gens.Length > 1 ? MiB(gens[1].SizeAfterBytes) : 0;
    double gen2 = gens.Length > 2 ? MiB(gens[2].SizeAfterBytes) : 0;
    double loh  = gens.Length > 3 ? MiB(gens[3].SizeAfterBytes) : 0;
    double poh  = gens.Length > 4 ? MiB(gens[4].SizeAfterBytes) : 0;

    return Results.Ok(new
    {
        process = new { workingSetMiB = MiB(Environment.WorkingSet) },
        gc = new
        {
            // HeapSizeBytes = total committed do heap gerenciado (≈ o que conta
            // no working set vindo do GC). TotalAllocated = cumulativo desde boot.
            heapSizeMiB       = MiB(info.HeapSizeBytes),
            committedMiB      = MiB(info.TotalCommittedBytes),
            fragmentedMiB     = MiB(info.FragmentedBytes),
            totalAllocatedMiB = MiB(GC.GetTotalAllocatedBytes()),
            gen0Count         = GC.CollectionCount(0),
            gen1Count         = GC.CollectionCount(1),
            gen2Count         = GC.CollectionCount(2),
            pauseTimePercent  = info.PauseTimePercentage,
            generations       = new { gen0MiB = gen0, gen1MiB = gen1, gen2MiB = gen2, lohMiB = loh, pohMiB = poh },
        },
        caches = new
        {
            enginePools  = executor.PoolCount,
            engineEstMiB = Math.Round(executor.PoolCount * 4 * 40.0 / 1024.0, 2),
        },
    });
});

// ── Health endpoints (sem auth — k8s probes não autenticam) ───────────────────
// `live`: o processo está rodando? Trivialmente sim se ele responde.
// `ready`: depende do Redis estar reachable. Sem Redis não dá pra atender
// requests com state (mas dá pra requests stateless — ainda assim, falhamos
// o ready pra k8s não rotear tráfego enquanto o sidecar não está OK).
app.MapGet("/health/live", () => Results.Ok());

app.MapGet("/health/ready", async (IConnectionMultiplexer redis) =>
{
    try
    {
        var pong = await redis.GetDatabase().PingAsync();
        return Results.Ok(new { redis = pong.TotalMilliseconds });
    }
    catch (Exception ex)
    {
        return Results.Problem(detail: $"redis not ready: {ex.Message}", statusCode: 503);
    }
});

app.Run();

// ── Helpers ───────────────────────────────────────────────────────────────────

static IResult BuildResponse(ExecutionResult result, long memoryLimit) =>
    Results.Ok(new ExecuteResponse(
        result.Success, result.Value, result.Error,
        new CostInfo(
            MemoryUsedBytes:    memoryLimit,
            ScriptTimeSeconds:  result.ScriptTime.TotalSeconds,
            TotalTimeSeconds:   result.TotalTime.TotalSeconds,
            Units:              FaasMetrics.ComputeUnits(result.ScriptTime, memoryLimit))));

// ── Contracts ─────────────────────────────────────────────────────────────────
// stateId é mantido no request (escopo lógico dentro do tenant, escolhido pelo
// caller); tenant NÃO está aqui — vem do JWT exclusivamente.

public record ExecuteRequest(
    string StateId,
    string Code,
    Dictionary<string, JsonElement>? Params,
    string? ScriptName,
    long?   MemoryLimitBytes     = null,
    double? ScriptTimeoutSeconds = null,
    double? TotalTimeoutSeconds  = null,
    // TTL aplicado a TODOS os writes desta execução (state.set). Sempre em
    // segundos. Default 10 min, mínimo 1 min, máximo 24h. Cap pra evitar
    // "vazamento" no Redis de state esquecido por scripts experimentais.
    int?    StateTtlSeconds      = null);

// CostInfo: struct — só 24 bytes (long + 2 doubles + int). Embedded em
// ExecuteResponse, sem heap alloc.
public readonly record struct CostInfo(long MemoryUsedBytes, double ScriptTimeSeconds, double TotalTimeSeconds, int Units);

// ExecuteResponse mantém class — é serializado pra JSON, ASP.NET trabalha
// melhor com class records (e o ciclo de vida é curto: criado e serializado).
public record ExecuteResponse(bool Success, object? Result, string? Error, CostInfo Cost);

// stateId e tenantId compõem chaves Redis no formato `t:{tenant}:state:{stateId}`
// e a chave do pool de engines `{tenant}:{code}`. `:` é separador reservado;
// permitir em tenantId/stateId deixaria o parse ambíguo → vazamento entre tenants.
// Length cap pra evitar chaves enormes.
internal static class Ids
{
    public const int MaxLength = 64;

    public static bool IsValid(string? s) =>
        !string.IsNullOrEmpty(s) && s.Length <= MaxLength && !s.Contains(':');
}
