using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Jint;
using Jint.Native;
using Jint.Runtime;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.ObjectPool;
using StackExchange.Redis;

namespace CodeNode;

// readonly record struct — passa por valor (sem boxing/alloc). Usado só como
// retorno local de ExecuteAsync → endpoint constrói ExecuteResponse a partir
// dele. Salva ~80 bytes por request.
public readonly record struct ExecutionResult(
    bool     Success,
    object?  Value,
    string?  Error,
    TimeSpan TotalTime,
    TimeSpan ScriptTime
);

public class JsExecutor(
    IMemoryCache preparedCache,
    BackgroundExecutionQueue bgQueue,
    IConfiguration configuration) : IDisposable
{
    // Hostname do Redis extraído do connection string. Usado pra blacklist no
    // fetch — bloqueia script de hitar Redis via HTTP (mesmo que falhasse com
    // timeout, gasta budget + slots). NetworkPolicy do k8s bloqueia o resto
    // do tráfego interno; aqui é só pro Redis (que está allow-listed no k8s).
    private readonly string _redisHost = ParseRedisHost(
        configuration["Redis:ConnectionString"] ?? "localhost:6379");

    private static string ParseRedisHost(string connStr)
    {
        // StackExchange.Redis aceita "host:port" ou opções complexas; pra
        // blacklist a gente só precisa do primeiro host antes do ':'.
        var first = connStr.Split(',')[0];
        var idx   = first.IndexOf(':');
        return (idx > 0 ? first[..idx] : first).Trim().ToLowerInvariant();
    }

    // Dimensionado pra pod de 128 MiB: 200 × 4 = 800 engines × ~40 KB = ~32 MiB.
    // Testei 100 mas degradou throughput (mais cold starts sob carga). 200 é
    // o sweet spot pra 5 tenants × ~20 scripts cabendo no pool sem evicção.
    // internal pra que BackgroundExecutionWorker possa calcular o cap de
    // concorrência como % do total de engines.
    private  const int MaxStatements       = 10_000;
    internal const int EnginePoolSizeLimit = 200;
    internal const int MaxEnginesPerPool   = 4;

    // Opções aplicadas em cada entry: size=1 (count-based eviction) + sliding
    // expiration de 1h pra scripts inativos.
    private static readonly MemoryCacheEntryOptions _preparedEntryOptions = new()
    {
        Size              = 1,
        SlidingExpiration = TimeSpan.FromHours(1),
    };

    // Pool de engines por (tenant, code). Cada engine do pool só executa esse
    // script específico → pollution de globalThis ou mutação de builtins fica
    // contida e não afeta outros scripts/tenants.
    private sealed class PooledEngine : IDisposable
    {
        public required Engine Engine;
        public required CpuTimeConstraint Constraint;
        public void Dispose() => Engine.Dispose();
    }

    private sealed class EnginePoolPolicy(Func<CpuTimeConstraint, Engine> buildEngine)
        : PooledObjectPolicy<PooledEngine>
    {
        public override PooledEngine Create()
        {
            var c = new CpuTimeConstraint(TimeSpan.FromSeconds(30));
            return new PooledEngine { Engine = buildEngine(c), Constraint = c };
        }
        public override bool Return(PooledEngine obj) => true;
    }

    // Cache com eviction (TTL/LRU). Como ObjectPool<PooledEngine> é
    // DisposableObjectPool (PooledEngine é IDisposable), disposá-lo dispõe
    // automaticamente as engines retidas.
    private readonly IMemoryCache _enginePoolCache =
        new MemoryCache(new MemoryCacheOptions { SizeLimit = EnginePoolSizeLimit });

    private readonly ObjectPoolProvider _poolProvider =
        new DefaultObjectPoolProvider { MaximumRetained = MaxEnginesPerPool };

    private EnginePoolPolicy? _enginePolicy;
    private EnginePoolPolicy EnginePolicy => _enginePolicy ??= new EnginePoolPolicy(BuildEngine);

    // Diagnóstico: quantos pools (= chaves (tenant,code) únicas) estão vivos.
    // Multiplicado por MaxEnginesPerPool dá o teto de engines retidas.
    public int PoolCount => (_enginePoolCache as MemoryCache)?.Count ?? 0;

    // Engines NÃO são compartilhadas entre tenants — pollution de globalThis ou
    // mutação de builtins fica contida no próprio tenant.
    // Chave = "{tenantId}:{code}". `:` é separador reservado (validado fora de
    // tenantId), então o primeiro `:` sempre delimita inequivocamente.
    private ObjectPool<PooledEngine> GetOrCreatePool(string key)
    {
        return _enginePoolCache.GetOrCreate(key, entry =>
        {
            entry.Size              = 1;
            entry.SlidingExpiration = TimeSpan.FromMinutes(15);
            // Quando o pool é evicted (TTL ou LRU), DisposableObjectPool.Dispose
            // dispõe automaticamente todas as engines retidas. Engines em uso
            // (fora do pool) escapam — ReturnEngine detecta e dispõe.
            entry.RegisterPostEvictionCallback(static (_, value, _, _) =>
            {
                if (value is IDisposable disposable) disposable.Dispose();
            });
            return _poolProvider.Create(EnginePolicy);
        })!;
    }

    private PooledEngine RentEngine(string tenantId, string code) =>
        GetOrCreatePool($"{tenantId}:{code}").Get();

    private void ReturnEngine(string tenantId, string code, PooledEngine pooled)
    {
        var key = $"{tenantId}:{code}";
        if (_enginePoolCache.TryGetValue<ObjectPool<PooledEngine>>(key, out var pool) && pool is not null)
        {
            // ObjectPool descarta automaticamente se ultrapassou MaximumRetained
            // (e nesse caso Dispose é chamado em PooledEngine — IDisposable).
            pool.Return(pooled);
        }
        else
        {
            // Pool foi evicted enquanto a engine estava em uso — descarta.
            pooled.Dispose();
        }
    }

    public void Dispose()
    {
        _enginePoolCache.Dispose();
        GC.SuppressFinalize(this);
    }

    public async Task<ExecutionResult> ExecuteAsync(
        string tenantId,
        string code,
        string stateId,
        Dictionary<string, JsonElement>? @params,
        IDatabase redis,
        HttpClient httpClient,
        TimeSpan scriptTimeout,
        TimeSpan totalTimeout,
        TimeSpan stateTtl,
        string traceId,
        bool   isBackground = false)
    {
        // Span manual cobre toda a execução. Tags são dimensões de drill-down
        // em Tempo/Jaeger — facilita "todos os requests do tenant-X" ou "todos
        // os scripts X que falharam". `kind` distingue foreground/background.
        using var span = TraceSources.Executor.StartActivity("js.execute");
        span?.SetTag("faas.tenant",  tenantId);
        span?.SetTag("faas.stateId", stateId);
        span?.SetTag("faas.kind",    isBackground ? "bg" : "fg");

        var sw = Stopwatch.StartNew();
        StateSession? session = null;
        StateSession Session() => session ??= new StateSession(new StateProxy(redis, tenantId, stateId, stateTtl));
        using var cts = new CancellationTokenSource(totalTimeout);

        // Validation + prepare ANTES do try; mas exceções aqui precisam virar
        // ExecutionResult de erro, não escapar. Caso contrário, falhas de
        // [Validation] retornam 500 ao cliente.
        Prepared<Acornima.Ast.Script> prepared;
        try
        {
            ValidateCode(code);
            // PreparedScript cache é compartilhado entre tenants — AST é imutável,
            // não há vazamento possível por reuso (diferente do engine, que tem state).
            prepared = preparedCache.GetOrCreate(code, entry =>
            {
                entry.SetOptions(_preparedEntryOptions);
                var wrapped = $"(async function(){{{code}}})()";
                ScriptValidator.ValidateAst(wrapped);
                return Engine.PrepareScript(wrapped);
            })!;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ExecutionResult(false, null, ErrorMessage(ex, sw.Elapsed, totalTimeout), sw.Elapsed, sw.Elapsed);
        }

        var pooled     = RentEngine(tenantId, code);
        var engine     = pooled.Engine;
        var constraint = pooled.Constraint;
        constraint.Limit = scriptTimeout;

        // Slot único pra ctx.after(...). Zero alocação se o script não registrar.
        // Flush SÓ depois do commit do parent — sub-script enxerga state que
        // o parent escreveu. Em caso de erro do parent, afterTask é descartado
        // (parent falhou → side effects não devem disparar).
        // ctx é injetado SÓ no foreground — sub-scripts (isBackground) não
        // podem encadear ctx.after, prevenindo recursão/loop infinito.
        BackgroundExecutionTask? afterTask = null;
        void SetAfter(BackgroundExecutionTask t)
        {
            if (afterTask is not null)
                throw new JavaScriptException("ctx.after already registered for this execution");
            afterTask = t;
        }

        try
        {
            InjectParams(engine, @params);
            InjectState(engine, Session, constraint, totalTimeout, cts.Token);
            InjectFetch(engine, httpClient, constraint, totalTimeout, cts.Token);
            if (!isBackground)
                InjectContext(engine, tenantId, stateId, traceId, constraint, SetAfter);

            var jsResult = await engine.EvaluateAsync(prepared, cancellationToken: cts.Token);

            if (session is not null)
            {
                var token = constraint.BeginHostCall();
                try     { await session.CommitAsync(cts.Token); }
                finally { constraint.EndHostCall(token); }
            }

            // Após o commit ok do parent: enfileira o after task (se houver).
            // .Value desempacota o Nullable<struct> — sem boxing porque o canal
            // aceita o struct cru.
            if (afterTask is { } task && !bgQueue.TryEnqueue(task))
                FaasMetrics.BgDroppedTotal.Inc();

            sw.Stop();
            var scriptTime = sw.Elapsed - constraint.AccumulatedHostTime;
            if (scriptTime < TimeSpan.Zero) scriptTime = TimeSpan.Zero;
            span?.SetStatus(ActivityStatusCode.Ok);
            return new ExecutionResult(true, ToValue(jsResult), null, sw.Elapsed, scriptTime);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var scriptTime = sw.Elapsed - constraint.AccumulatedHostTime;
            if (scriptTime < TimeSpan.Zero) scriptTime = TimeSpan.Zero;
            var errMsg = ErrorMessage(ex, sw.Elapsed, totalTimeout);
            span?.SetStatus(ActivityStatusCode.Error, errMsg);
            span?.AddTag("exception.type",    ex.GetType().FullName);
            span?.AddTag("exception.message", ex.Message);
            return new ExecutionResult(false, null, errMsg, sw.Elapsed, scriptTime);
        }
        finally
        {
            ReturnEngine(tenantId, code, pooled);
        }
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    private static void ValidateCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new ScriptValidationException("Code cannot be empty");
        if (code.Length > 5000)
            throw new ScriptValidationException("Code exceeds 5000 character limit");
    }

    private static void InjectParams(Engine engine, Dictionary<string, JsonElement>? @params)
    {
        // Em vez de serializar pra JSON e fazer engine.Execute("var params = ..."),
        // monta o JsObject diretamente via SetValue. Pula JsonSerializer, alocação
        // de string, e a parse pipeline interna do Jint.
        var obj = new JsObject(engine);
        if (@params is not null)
            foreach (var (k, v) in @params)
                obj.FastSetDataProperty(k, JsonElementToJsValue(engine, v));
        engine.SetValue("params", obj);
    }

    private static JsValue JsonElementToJsValue(Engine engine, JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String  => el.GetString()!,
        JsonValueKind.Number  => el.GetDouble(),
        JsonValueKind.True    => JsBoolean.True,
        JsonValueKind.False   => JsBoolean.False,
        JsonValueKind.Null    => JsValue.Null,
        JsonValueKind.Object  => JsonObjectToJsObject(engine, el),
        JsonValueKind.Array   => JsonArrayToJsArray(engine, el),
        _                     => JsValue.Undefined,
    };

    private static JsObject JsonObjectToJsObject(Engine engine, JsonElement el)
    {
        var obj = new JsObject(engine);
        foreach (var prop in el.EnumerateObject())
            obj.FastSetDataProperty(prop.Name, JsonElementToJsValue(engine, prop.Value));
        return obj;
    }

    private static JsArray JsonArrayToJsArray(Engine engine, JsonElement el)
    {
        var len = el.GetArrayLength();
        var values = new JsValue[len];
        int i = 0;
        foreach (var item in el.EnumerateArray())
            values[i++] = JsonElementToJsValue(engine, item);
        return new JsArray(engine, values);
    }

    private static void InjectState(
        Engine engine, Func<StateSession> session, CpuTimeConstraint constraint,
        TimeSpan ioTimeout, CancellationToken externalCt)
    {
        // state.read(): async, retorna pending write em memória ou lê do Redis.
        // Conta como host call (sai do scriptTime). A factory `session` instancia
        // o StateSession só na primeira chamada — scripts que não tocam state
        // não pagam alocação.
        // Linked CT: respeita ioTimeout local E o totalTimeout externo. Token
        // do constraint só é criado APÓS qualquer await que possa lançar, pra
        // não vazar EndHostCall em caso de exceção.
        var readDel = new Func<Task<string?>>(async () =>
        {
            using var ioCts = new CancellationTokenSource(ioTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(externalCt, ioCts.Token);
            var token = constraint.BeginHostCall();
            try     { return await session().ReadAsync(linked.Token); }
            finally { constraint.EndHostCall(token); }
        });

        // state.set(value): sync, só anota em memória. Aceita qualquer tipo JS;
        // string vai direto, outros tipos viram JSON via serializer do Jint
        // (NÃO System.Text.Json reflection — quebra em AOT). CommitAsync no
        // final do script faz o SET real no Redis.
        var setDel = new Action<JsValue>(v => session().Set(SerializeJsValue(engine, v)));

        var stateObj = new JsObject(engine);
        stateObj.FastSetDataProperty("read", JsValue.FromObject(engine, readDel));
        stateObj.FastSetDataProperty("set",  JsValue.FromObject(engine, setDel));
        engine.SetValue("state", stateObj);
    }

    // Serializa um JsValue pra string AOT-safe:
    //   - string → vai direto (sem aspas extras de JSON)
    //   - null/undefined → ""
    //   - resto (objeto/array/número/bool) → JSON via serializer interno do
    //     Jint (puro managed; NÃO usa System.Text.Json reflection que quebra
    //     em Native AOT).
    private static string SerializeJsValue(Engine engine, JsValue v)
    {
        if (v.IsString())                  return v.AsString();
        if (v.IsNull() || v.IsUndefined()) return "";
        var json = new Jint.Native.Json.JsonSerializer(engine)
            .Serialize(v, JsValue.Undefined, JsValue.Undefined);
        return json.IsUndefined() ? "" : json.AsString();
    }

    private const int MaxConcurrentFetches = 5;

    // SemaphoreSlim global — antes era criado por request (~250 bytes/req).
    // Cross-request: limita TOTAL de fetches concorrentes no pod inteiro a 5
    // (em vez de 5 por execução). Em prática quase nunca contende — proteção
    // contra fan-out abusivo (Promise.all com 100 fetches).
    private static readonly SemaphoreSlim _fetchSemaphore = new(MaxConcurrentFetches);

    // Injeta `fetch(url, body?)` global. Body opcional: GET sem body, POST com.
    //
    // Linked CT: respeita ioTimeout local E o totalTimeout externo (sem isso,
    // fetch pode rodar além do budget total e gerar ghost requests). Semaphore
    // acquire respeita ct → não trava se a janela fechou. Token do constraint
    // só é criado APÓS WaitAsync ok → exceção no acquire não vaza token.
    private void InjectFetch(
        Engine engine, HttpClient httpClient, CpuTimeConstraint constraint,
        TimeSpan ioTimeout, CancellationToken externalCt)
    {
        var redisHost = _redisHost;

        engine.SetValue("fetch", new Func<string, string?, Task<string>>(async (url, body) =>
        {
            ValidateFetchUrl(url, redisHost);

            using var ioCts  = new CancellationTokenSource(ioTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(externalCt, ioCts.Token);
            var ct = linked.Token;

            await _fetchSemaphore.WaitAsync(ct);
            var token = constraint.BeginHostCall();
            try
            {
                using var req = BuildHttpRequest(url, body);
                using var res = await httpClient.SendAsync(req, ct);
                return await res.Content.ReadAsStringAsync(ct);
            }
            finally
            {
                _fetchSemaphore.Release();
                constraint.EndHostCall(token);
            }
        }));
    }

    // Validação mínima: scheme http/https + blacklist do Redis host.
    // NetworkPolicy do k8s bloqueia o resto do tráfego interno (RFC1918,
    // metadata endpoints). Aqui é defesa em profundidade pro Redis (que é
    // o único alvo interno alcançável pela network policy).
    private static void ValidateFetchUrl(string url, string redisHost)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new JavaScriptException($"fetch: invalid URL '{url}'");
        if (uri.Scheme is not ("http" or "https"))
            throw new JavaScriptException($"fetch: scheme '{uri.Scheme}' not allowed (use http or https)");
        if (string.Equals(uri.Host, redisHost, StringComparison.OrdinalIgnoreCase))
            throw new JavaScriptException($"fetch: host '{uri.Host}' is not allowed");
    }

    private static HttpRequestMessage BuildHttpRequest(string url, string? body)
    {
        var req = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body is not null)
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return req;
    }

    // ctx.after({code, params?, stateId?, scriptName?, scriptTimeoutSeconds?,
    //            totalTimeoutSeconds?, memoryLimitBytes?})
    //
    // Registra UM sub-script pra rodar fire-and-forget DEPOIS do commit do
    // parent. Chamar mais de uma vez por execução lança erro — força o cliente
    // a colocar tudo em UM sub-script (e ele decide internamente o fluxo).
    // Quem chama: setAfter validates and stores; flush é feito pelo executor
    // após o commit do parent (no caso de sucesso). Em falha do parent, o
    // after é descartado (side effects não disparam).
    // tenantId é HERDADO (anti-spoofing); stateId default = parent.
    //
    // Lê props do JsObject direto (sem JSON ser/de) — evita o warmup do
    // reflection serializer (~5-10ms na 1ª chamada) que estourava scripts
    // com timeout apertado.
    private static void InjectContext(
        Engine engine, string tenantId, string parentStateId, string parentTraceId,
        CpuTimeConstraint constraint, Action<BackgroundExecutionTask> setAfter)
    {
        var ctx = new JsObject(engine);

        ctx.FastSetDataProperty("after", JsValue.FromObject(engine,
            new Action<JsValue>(opts =>
            {
                if (opts is null || !opts.IsObject())
                    throw new JavaScriptException("ctx.after expects an object");
                var optsObj = opts.AsObject();

                var hostToken = constraint.BeginHostCall();
                try
                {
                    var req = new ExecuteRequest(
                        StateId:              GetStr(optsObj, "stateId") ?? parentStateId,
                        Code:                 GetStr(optsObj, "code") ?? "",
                        Params:               GetParams(engine, optsObj),
                        ScriptName:           GetStr(optsObj, "scriptName"),
                        MemoryLimitBytes:     GetLong(optsObj, "memoryLimitBytes"),
                        ScriptTimeoutSeconds: GetDouble(optsObj, "scriptTimeoutSeconds"),
                        TotalTimeoutSeconds:  GetDouble(optsObj, "totalTimeoutSeconds"),
                        StateTtlSeconds:      (int?)GetLong(optsObj, "stateTtlSeconds"));

                    if (RequestLimits.Validate(req, out var memBytes, out var st, out var tt, out var ttl) is { } err)
                        throw new JavaScriptException(err);

                    setAfter(new BackgroundExecutionTask
                    {
                        TenantId      = tenantId,
                        StateId       = req.StateId,
                        Code          = req.Code,
                        Params        = req.Params,
                        ScriptName    = req.ScriptName,
                        MemoryLimit   = memBytes,
                        ScriptTimeout = st,
                        TotalTimeout  = tt,
                        StateTtl      = ttl,
                        ParentTraceId = parentTraceId,
                        // W3C trace context do span ativo NESTE momento. BG
                        // worker usa pra criar span filho — parent + after
                        // ficam na MESMA trace no Tempo/Jaeger.
                        TraceParent   = Activity.Current?.Id,
                    });
                }
                finally
                {
                    constraint.EndHostCall(hostToken);
                }
            })));

        engine.SetValue("ctx", ctx);
    }

    // ── Helpers pra ler props de JsObject sem JSON round-trip ──────────────────

    private static string? GetStr(Jint.Native.Object.ObjectInstance o, string key)
    {
        var v = o.Get(key);
        return v.IsString() ? v.AsString() : null;
    }

    private static double? GetDouble(Jint.Native.Object.ObjectInstance o, string key)
    {
        var v = o.Get(key);
        return v.IsNumber() ? v.AsNumber() : null;
    }

    private static long? GetLong(Jint.Native.Object.ObjectInstance o, string key)
    {
        var v = o.Get(key);
        return v.IsNumber() ? (long)v.AsNumber() : null;
    }

    private static Dictionary<string, JsonElement>? GetParams(Engine engine, Jint.Native.Object.ObjectInstance o)
    {
        var v = o.Get("params");
        if (!v.IsObject()) return null;
        // JsObject → JSON (serializer do Jint, AOT-safe) → Dict via source-gen
        // context (AppJsonContext, AOT-safe). Nenhum reflection. Aceitável:
        // params em ctx.after é opcional e tipicamente pequeno; o path quente
        // sem `params` skipa totalmente.
        var json = SerializeJsValue(engine, v);
        if (string.IsNullOrEmpty(json)) return null;
        return JsonSerializer.Deserialize(json, AppJsonContext.Default.DictionaryStringJsonElement);
    }

    private static object? ToValue(JsValue jsResult) =>
        jsResult.IsNull() || jsResult.IsUndefined() ? null : jsResult.ToObject();

    // O elapsed e o totalTimeout entram pra distinguir [Timeout/Total] (wall-clock
    // estourou) de [Timeout/Io] (uma chamada individual hangou antes do total).
    private static string ErrorMessage(Exception ex, TimeSpan elapsed, TimeSpan totalTimeout) => ex switch
    {
        ScriptValidationException e => $"[Validation] {e.Message}",
        JavaScriptException e       => $"[Runtime] {e.Message}",
        // Script roda dentro de IIFE async — exceções viram Promise rejections.
        // Jint joga PromiseRejectedException (não JavaScriptException). Tratamos
        // como [Runtime] também: a causa é o código do usuário, não a infra.
        // Comparação por nome pra não amarrar a tipos internos do Jint.
        _ when ex.GetType().Name == "PromiseRejectedException" => $"[Runtime] {ex.Message}",
        // Jint's StatementsCountOverflow é um caso especial de "script gastou demais".
        _ when ex.GetType().Name.Contains("StatementsCountOverflow", StringComparison.Ordinal)
            => $"[Timeout/Script] {ex.Message}",
        TimeoutException te         => te.Message.StartsWith('[') ? te.Message : $"[Timeout/Io] {te.Message}",
        OperationCanceledException  => elapsed >= totalTimeout - TimeSpan.FromMilliseconds(50)
                                        ? $"[Timeout/Total] Wall-clock time exceeded ({elapsed.TotalMilliseconds:F0}ms > {totalTimeout.TotalMilliseconds:F0}ms)"
                                        : "[Timeout/Io] Host call exceeded",
        _ when IsTimeout(ex)        => $"[Timeout/Script] {ex.Message}",
        _                           => $"[Error] {ex.Message}",
    };

    private static bool IsTimeout(Exception ex)
    {
        var name = ex.GetType().Name;
        return name.Contains("Timeout", StringComparison.Ordinal)
            || name.Contains("Interrupt", StringComparison.Ordinal);
    }

    private Engine BuildEngine(CpuTimeConstraint cpuConstraint)
    {
        var engine = new Engine(options =>
        {
            options.LimitRecursion(50);
            options.MaxStatements(MaxStatements);
            // CpuTimeConstraint substitui o TimeoutInterval (wall-clock). Conta só
            // o tempo gasto executando statements JS — chamadas de host (Redis,
            // fetch) ficam fora do budget via Begin/EndHostCall.
            options.Constraint(cpuConstraint);
            options.Strict();
            options.AddObjectConverter(new NoopConverter());
        });

        string[] blocked = ["eval", "Function", "require", "XMLHttpRequest", "setTimeout", "setInterval"];
        foreach (var name in blocked)
        {
            var captured = name;
            engine.SetValue(name, new Action<JsValue>(
                _ => throw new JavaScriptException($"'{captured}' is not allowed")));
        }

        return engine;
    }
}

// Bloqueia a auto-conversão reflection-based de host objects para JsValue.
// Garante que só o que injetamos explicitamente vira global no engine.
internal sealed class NoopConverter : Jint.Runtime.Interop.IObjectConverter
{
    public bool TryConvert(Engine engine, object value, out JsValue result)
    {
        result = JsValue.Undefined;
        return false;
    }
}
