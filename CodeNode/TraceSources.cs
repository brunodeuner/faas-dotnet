using System.Diagnostics;

namespace CodeNode;

// Nomes de ActivitySource centralizados — referenciados tanto na config
// do OpenTelemetry (Program.cs) quanto no código que cria spans manuais.
// Convenção: <prefix>.<componente>. Filtragem/sampling pode olhar pra esses.
public static class TraceSources
{
    public const string JsExecutor       = "FaaS.JsExecutor";
    public const string BackgroundWorker = "FaaS.BackgroundWorker";

    public static readonly ActivitySource Executor   = new(JsExecutor);
    public static readonly ActivitySource Background = new(BackgroundWorker);
}
