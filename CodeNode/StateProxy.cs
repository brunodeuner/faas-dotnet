using StackExchange.Redis;

namespace CodeNode;

// stateId é a unidade lógica de state — uma string opaca por scope. Keyspace:
//   t:{tenantId}:state:{stateId}
// Tenant prefix garante isolamento multitenant. TTL é por-request (vem do
// body, validado em RequestLimits) — sem default global pra forçar o caller a
// pensar no ciclo de vida.
//
// Antes era key/value dentro do stateId; agora cada stateId guarda 1 valor
// (string). Se o script quiser estrutura, faz JSON.stringify do lado dele.
public sealed class StateProxy(IDatabase redis, string tenantId, string stateId, TimeSpan ttl)
{
    private readonly string _key = $"t:{tenantId}:state:{stateId}";

    public async Task<string?> ReadAsync(CancellationToken ct = default)
        => (string?)await redis.StringGetAsync(_key).WaitAsync(ct);

    public async Task SetAsync(string value, CancellationToken ct = default)
        => await redis.StringSetAsync(_key, value, ttl).WaitAsync(ct);
}

// Sessão de state por request:
//   - read() vai live no Redis, MAS retorna pending write se existir (mesma
//     execução vê seu próprio write antes do commit).
//   - set(value) só anota em memória — não toca Redis.
//   - CommitAsync no final do script aplica o pending num único SET.
//
// Sem batch/transação: stateId é 1 chave; commit é 1 SET. Atomicidade trivial.
public sealed class StateSession(StateProxy proxy)
{
    private string? _pending;
    private bool    _hasPending;

    public async Task<string?> ReadAsync(CancellationToken ct = default)
        => _hasPending ? _pending : await proxy.ReadAsync(ct);

    public void Set(string value)
    {
        _pending    = value;
        _hasPending = true;
    }

    public async Task CommitAsync(CancellationToken ct = default)
    {
        if (!_hasPending) return;
        await proxy.SetAsync(_pending!, ct);
        _pending    = null;
        _hasPending = false;
    }
}
