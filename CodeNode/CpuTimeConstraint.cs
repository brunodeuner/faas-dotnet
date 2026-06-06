using System.Diagnostics;
using Jint;

namespace CodeNode;

// Constraint do Jint que limita tempo de CPU do script, descontando o tempo
// gasto em chamadas de host (Redis state.get/set, fetch).
//
// Funcionamento:
//   - Reset() marca o início (chamado pelo Jint antes do script rodar).
//   - Check() é chamado entre statements; calcula tempo de CPU acumulado
//     (wall-clock - tempo gasto em host calls) e estoura se exceder o limite.
//   - Cada host call mede seu próprio intervalo com BeginHostCall() retornando
//     um token. Quando termina, EndHostCall(token) adiciona o intervalo ao
//     total descontado. Para Promise.all (calls concorrentes), os intervalos
//     são somados separadamente — é uma sobre-contagem (i.e. desconta mais
//     tempo que o real), o que é o lado conservador: mais permissivo.
public sealed class CpuTimeConstraint : Constraint
{
    // Limit é mutável pra permitir reuso do constraint em engines pooled —
    // cada request seta o seu antes do evaluate. Como cada engine pooled é
    // usada por um request por vez, não há race condition na escrita.
    public TimeSpan Limit { get; set; }

    private long _startTicks;
    private long _accumulatedHostTicks;

    public CpuTimeConstraint(TimeSpan limit) => Limit = limit;

    public override void Reset()
    {
        _startTicks           = Stopwatch.GetTimestamp();
        _accumulatedHostTicks = 0;
    }

    public override void Check()
    {
        var accumulated = Interlocked.Read(ref _accumulatedHostTicks);
        var cpuTicks    = Stopwatch.GetTimestamp() - _startTicks - accumulated;
        var cpuElapsed  = TimeSpan.FromSeconds(cpuTicks / (double)Stopwatch.Frequency);
        if (cpuElapsed > Limit)
            throw new TimeoutException(
                $"[Timeout/Script] Script time exceeded ({cpuElapsed.TotalMilliseconds:F0}ms > {Limit.TotalMilliseconds:F0}ms)");
    }

    // Retorna o timestamp de início da host call — passar de volta para EndHostCall.
    public long BeginHostCall() => Stopwatch.GetTimestamp();

    public void EndHostCall(long token)
    {
        var delta = Stopwatch.GetTimestamp() - token;
        Interlocked.Add(ref _accumulatedHostTicks, delta);
    }

    // Tempo acumulado em host calls (para subtrair do wall-clock e obter script time).
    public TimeSpan AccumulatedHostTime =>
        TimeSpan.FromSeconds(Interlocked.Read(ref _accumulatedHostTicks) / (double)Stopwatch.Frequency);
}
