#if !AOT_BUILD
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Order;
using Jint;

namespace CodeNode;

// Scripts em IIFE pra const/let não vazarem caso o engine seja reutilizado.
file static class Scripts
{
    public const string Arithmetic = """
        const a = 42;
        const b = 1337;
        (a * b) / (a + b) + Math.sqrt(b);
        """;

    public const string JsonTransform = """
        const raw = JSON.parse('{"users":[{"name":"Alice","score":88},{"name":"Bob","score":72},{"name":"Carol","score":95}]}');
        JSON.stringify(raw.users
            .filter(u => u.score >= 80)
            .sort((a, b) => b.score - a.score)
            .map(u => u.name + ':' + u.score));
        """;
}

// Benchmark do caminho quente da execução: engine pré-construído + script já
// preparado via Engine.PrepareScript. Espelha o que o pool por-script faz em
// produção — cada hit no pool reusa o engine + AST cacheado.
[BenchmarkCategory("PreparedScript")]
[MemoryDiagnoser]
[Orderer(SummaryOrderPolicy.FastestToSlowest)]
[RankColumn]
[GroupBenchmarksBy(BenchmarkDotNet.Configs.BenchmarkLogicalGroupRule.ByCategory)]
public class PreparedScriptBenchmarks
{
    private Engine _engine = null!;
    private Prepared<Acornima.Ast.Script> _arithmetic;
    private Prepared<Acornima.Ast.Script> _jsonTransform;

    [GlobalSetup]
    public void Setup()
    {
        _engine = new Engine(options =>
        {
            options.LimitRecursion(50);
            options.MaxStatements(10_000);
            options.Strict();
        });

        _arithmetic    = Engine.PrepareScript(Scripts.Arithmetic);
        _jsonTransform = Engine.PrepareScript(Scripts.JsonTransform);
    }

    [Benchmark(Baseline = true)]
    public object? Arithmetic() => _engine.Evaluate(_arithmetic).ToObject();

    [Benchmark]
    public object? JsonTransform() => _engine.Evaluate(_jsonTransform).ToObject();
}
#endif
