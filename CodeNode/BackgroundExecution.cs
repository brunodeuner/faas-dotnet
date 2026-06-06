using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using StackExchange.Redis;

namespace CodeNode;

// Task de execução background — equivalente a um ExecuteRequest mas com
// tenantId herdado (não pode ser spoofed) e limits já validados/parseados.
//   - ParentTraceId: X-Request-Id do nginx (formato {tenant}-{nginx_id}),
//     pra correlação em logs.
//   - TraceParent: W3C trace context (formato `00-{traceid}-{spanid}-{flags}`)
//     do Activity ativo no foreground quando ctx.after foi registrado.
//     BG worker usa pra fazer o span do sub-script ser CHILD do span do
//     foreground — mesma trace no Tempo/Jaeger.
//
// readonly record struct: passa por valor (Channel<T> com struct = zero alloc
// por enqueue). Trade-off: cada slot do channel reserva ~96 bytes (10k slots
// = ~960 KiB baseline). Sob ctx.after frequente, economiza ~5 MB/s gen 0.
public readonly record struct BackgroundExecutionTask(
    string                           TenantId,
    string                           StateId,
    string                           Code,
    Dictionary<string, JsonElement>? Params,
    string?                          ScriptName,
    long                             MemoryLimit,
    TimeSpan                         ScriptTimeout,
    TimeSpan                         TotalTimeout,
    TimeSpan                         StateTtl,
    string                           ParentTraceId,
    string?                          TraceParent);

// Channel bounded — quando lota, drop. FaasMetrics.BgDroppedTotal incrementa.
// Sem bloquear o foreground.
public sealed class BackgroundExecutionQueue
{
    public const int Capacity = 10_000;

    private readonly Channel<BackgroundExecutionTask> _channel =
        Channel.CreateBounded<BackgroundExecutionTask>(new BoundedChannelOptions(Capacity)
        {
            FullMode     = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        });

    public bool TryEnqueue(BackgroundExecutionTask task)
        => _channel.Writer.TryWrite(task);

    public IAsyncEnumerable<BackgroundExecutionTask> ReadAllAsync(CancellationToken ct)
        => _channel.Reader.ReadAllAsync(ct);
}

// BG service que drena a queue. Cada task vai por um SCOPE de DI próprio —
// mesma arquitetura de um request HTTP (scoped services funcionam, mesmo que
// hoje todos os deps usados sejam singletons; futuro-proof).
// Concorrência cap em 10% do total de engines (200 × 4 × 0.10 = 80).
public sealed class BackgroundExecutionWorker(
    BackgroundExecutionQueue            queue,
    IServiceScopeFactory                scopes,
    ILogger<BackgroundExecutionWorker>  log) : BackgroundService
{
    private const int BackgroundConcurrencyPercent = 10;
    private static readonly int ConcurrentBackgroundsCap = Math.Max(1,
        JsExecutor.EnginePoolSizeLimit * JsExecutor.MaxEnginesPerPool
            * BackgroundConcurrencyPercent / 100);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Parallel.ForEachAsync(
            queue.ReadAllAsync(stoppingToken),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = ConcurrentBackgroundsCap,
                CancellationToken      = stoppingToken,
            },
            ProcessAsync);

    private async ValueTask ProcessAsync(BackgroundExecutionTask task, CancellationToken ct)
    {
        // Scope próprio — equivalente ao escopo do request HTTP. Permite
        // scoped services no futuro (tracing context, EF, etc.) sem refactor.
        await using var scope = scopes.CreateAsyncScope();
        var sp          = scope.ServiceProvider;
        var executor    = sp.GetRequiredService<JsExecutor>();
        var redis       = sp.GetRequiredService<IConnectionMultiplexer>();
        var httpFactory = sp.GetRequiredService<IHttpClientFactory>();

        var script  = task.ScriptName ?? "unnamed";
        var bgId    = Guid.NewGuid().ToString("N")[..12];

        // OTel span — child do Activity do foreground (mesma trace). Com isso,
        // Tempo mostra o parent + after como UM trace só, hierárquico.
        // Se TraceParent for null/inválido, vira um root span (trace nova).
        using var span = TraceSources.Background.StartActivity(
            "bg.execute", ActivityKind.Internal, parentId: task.TraceParent ?? "");
        span?.SetTag("faas.tenant",         task.TenantId);
        span?.SetTag("faas.script",         script);
        span?.SetTag("faas.bg.id",          bgId);
        span?.SetTag("faas.parent.traceId", task.ParentTraceId);

        // Logging scope — adiciona ParentTraceId + BgId em todos os logs
        // dessa execução. Investigação cross-step (parent → after) cola pelo
        // ParentTraceId; runs individuais do mesmo parent (caso futuro) pelo BgId.
        using var logScope = log.BeginScope(new Dictionary<string, object>
        {
            ["ParentTraceId"] = task.ParentTraceId,
            ["BgId"]          = bgId,
            ["Tenant"]        = task.TenantId,
            ["Script"]        = script,
        });

        try
        {
            var result = await executor.ExecuteAsync(
                task.TenantId, task.Code, task.StateId, task.Params,
                redis.GetDatabase(), httpFactory.CreateClient("sandbox"),
                task.ScriptTimeout, task.TotalTimeout, task.StateTtl,
                task.ParentTraceId, isBackground: true);

            FaasMetrics.Record(result.Success, result.ScriptTime, task.MemoryLimit,
                script, FaasMetrics.KindBackground);

            if (result.Success)
            {
                span?.SetStatus(ActivityStatusCode.Ok);
            }
            else
            {
                log.LogWarning("background script returned error: {Error}", result.Error);
                span?.SetStatus(ActivityStatusCode.Error, result.Error);
            }
        }
        catch (Exception ex)
        {
            // Catch-all — fire-and-forget não pode propagar pro caller (que já se foi).
            log.LogError(ex, "background task crashed");
            span?.SetStatus(ActivityStatusCode.Error, ex.Message);
            span?.AddTag("exception.type",    ex.GetType().FullName);
            span?.AddTag("exception.message", ex.Message);
        }
    }
}
