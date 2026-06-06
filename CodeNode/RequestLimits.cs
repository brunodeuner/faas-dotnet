namespace CodeNode;

// Bounds e validação dos limits do request — extraído pra ser usado tanto pelo
// endpoint /execute quanto pelo ctx.background() do sandbox JS.
//
// Retorna `null` em sucesso (com out-vars preenchidos). Em falha retorna a
// mensagem de erro como string — o caller decide se vira BadRequest (HTTP) ou
// JavaScriptException (JS sandbox).
public static class RequestLimits
{
    public const long   MemMin       = 32 * 1024;
    public const long   MemMax       = 64 * 1024;
    public const double ScriptMinSec = 0.001;
    public const double ScriptMaxSec = 0.010;
    public const double TotalMinSec  = 0.001;
    public const double TotalMaxSec  = 120.0;
    public const double TotalDefSec  = 30.0;

    // State TTL: segundos inteiros. 10min default, 1min min, 24h max.
    public const int StateTtlMinSec = 60;
    public const int StateTtlMaxSec = 24 * 60 * 60;
    public const int StateTtlDefSec = 10 * 60;

    public static string? Validate(
        ExecuteRequest req,
        out long       memoryLimit,
        out TimeSpan   scriptTimeout,
        out TimeSpan   totalTimeout,
        out TimeSpan   stateTtl)
    {
        memoryLimit   = 0;
        scriptTimeout = TimeSpan.Zero;
        totalTimeout  = TimeSpan.Zero;
        stateTtl      = TimeSpan.Zero;

        if (string.IsNullOrWhiteSpace(req.StateId))
            return "stateId is required.";
        if (!Ids.IsValid(req.StateId))
            return $"stateId must be non-empty, <= {Ids.MaxLength} chars, and not contain ':'.";
        if (string.IsNullOrWhiteSpace(req.Code))
            return "code is required.";

        var mem = req.MemoryLimitBytes ?? MemMin;
        if (mem < MemMin || mem > MemMax)
            return $"memoryLimitBytes must be between {MemMin} and {MemMax}.";

        var script = req.ScriptTimeoutSeconds ?? ScriptMinSec;
        if (script < ScriptMinSec || script > ScriptMaxSec)
            return $"scriptTimeoutSeconds must be between {ScriptMinSec} and {ScriptMaxSec}.";

        var total = req.TotalTimeoutSeconds ?? TotalDefSec;
        if (total < TotalMinSec || total > TotalMaxSec)
            return $"totalTimeoutSeconds must be between {TotalMinSec} and {TotalMaxSec}.";
        if (total < script)
            return "totalTimeoutSeconds must be >= scriptTimeoutSeconds.";

        var ttl = req.StateTtlSeconds ?? StateTtlDefSec;
        if (ttl < StateTtlMinSec || ttl > StateTtlMaxSec)
            return $"stateTtlSeconds must be between {StateTtlMinSec} and {StateTtlMaxSec}.";

        memoryLimit   = mem;
        scriptTimeout = TimeSpan.FromSeconds(script);
        totalTimeout  = TimeSpan.FromSeconds(total);
        stateTtl      = TimeSpan.FromSeconds(ttl);
        return null;
    }
}
