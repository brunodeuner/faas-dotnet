using Prometheus;

namespace CodeNode;

// Counters/histograms compartilhados entre foreground (/execute) e background
// (ctx.after → BackgroundExecutionWorker). Label `kind` distingue.
//
// `tenant` foi REMOVIDO de todas as labels — alta cardinalidade explode séries
// em Prometheus quando o número de tenants cresce (1k+ tenants × N scripts ×
// buckets de histogram = milhões de séries, ~6 GB de RAM no Prom).
// Per-tenant drill-down (billing, investigação) deve usar:
//   - Audit log em Redis stream / Loki / data warehouse
//   - Logs estruturados JSON (já temos `Tenant` no log scope)
//   - Traces no Tempo (tag `faas.tenant` ainda existe nos spans — baixa
//     cardinalidade aqui porque é só nos sampled traces)
public static class FaasMetrics
{
    public const string KindForeground = "fg";
    public const string KindBackground = "bg";

    public static readonly Counter RequestsTotal = Metrics.CreateCounter(
        "faas_requests_total",
        "Total executions by outcome.",
        labelNames: ["success", "script", "kind"]);

    public static readonly Histogram ScriptDuration = Metrics.CreateHistogram(
        "faas_script_duration_seconds",
        "Script (CPU JS) execution time in seconds — excludes I/O.",
        new HistogramConfiguration
        {
            LabelNames = ["script", "kind"],
            Buckets    = Histogram.ExponentialBuckets(start: 0.00001, factor: 2, count: 14),
        });

    public static readonly Counter ComputeUnitsTotal = Metrics.CreateCounter(
        "faas_compute_units_total",
        "Cumulative billing units consumed (1 unit = 1 ms × 64 KB).",
        labelNames: ["script", "kind"]);

    // Backgrounds rejeitados quando a channel está cheia (FullMode=DropWrite).
    // Sem label — só interessa o total global pra alerta de saturação.
    public static readonly Counter BgDroppedTotal = Metrics.CreateCounter(
        "faas_bg_dropped_total",
        "Background tasks rejected due to queue saturation.");

    public static void Record(
        bool     success,
        TimeSpan scriptTime,
        long     memoryLimit,
        string   script,
        string   kind)
    {
        var units = ComputeUnits(scriptTime, memoryLimit);
        RequestsTotal.WithLabels(success ? "true" : "false", script, kind).Inc();
        ScriptDuration.WithLabels(script, kind).Observe(scriptTime.TotalSeconds);
        ComputeUnitsTotal.WithLabels(script, kind).Inc(units);
    }

    public static int ComputeUnits(TimeSpan scriptTime, long memoryLimitBytes)
    {
        var timeSlots = (int)Math.Ceiling(scriptTime.TotalMilliseconds);
        var memSlots  = (int)Math.Ceiling(memoryLimitBytes / (64.0 * 1024));
        return Math.Max(1, timeSlots) * Math.Max(1, memSlots);
    }
}
