# CLAUDE.md

Guidance for Claude Code when working in this repository.

## What this is

FaaS HTTP API: sandboxed JavaScript execution using **Jint** (.NET interpreter), with state in Redis, behind nginx LB, 3 API replicas, observability via Prometheus + Grafana + Tempo.

The user-facing README is in [README.md](README.md) — read it first for the contract, decisions, and benchmark numbers.

## Commands

```bash
# Subir stack inteiro
docker compose up -d --build

# Rebuild só API
docker compose build api && docker compose up -d api

# E2E tests (xUnit + Testcontainers Redis) — 54 tests
dotnet test CodeNode.Tests/CodeNode.Tests.csproj -c Release

# Bench (200 VUs por 75s) — gera JWTs HS256 e dispara k6
./infra/k6/run-bench.sh

# Bench sob rate-limit cap (não satura)
BENCH_SCRIPT=bench_under_limit.js ./infra/k6/run-bench.sh

# Stats em peak load
docker stats $(docker compose ps -q)

# Microbench BenchmarkDotNet (host, fora do Docker)
dotnet run -c Release --project CodeNode -- --bench --filter "*"
dotnet run -c Release --project CodeNode -- --bench --filter "*JwtVerify*"

# AOT build (opt-in — não é o default)
docker build -f Dockerfile.aot -t faas-api:aot .

# Gerar JWT pra testes manuais (HS256)
TOKEN=$(./infra/jwt/mkjwt.sh tenant-a)
curl -H "Authorization: Bearer $TOKEN" http://localhost:8080/execute -d '{...}'
```

## Arquitetura — pontos críticos

### Multitenancy + JWT (HS256)

Identidade do tenant vem do claim `tenantId` no JWT, validado **no nginx LB**. Body do request NÃO tem `tenantId` — anti-spoofing.

**6 pontos de isolamento que NÃO podem regredir:**

1. **Redis keys**: `t:{tenantId}:state:{stateId}` em `StateProxy._key`. Sem o prefixo de tenant, dois tenants com mesmo `stateId` compartilhariam state.
2. **Engine pool**: keyed por `(tenantId, code)`. Sem isso, pollution de globalThis de um tenant vaza pro outro.
3. **Rate limit por tenant**: no nginx LB ([api-lb.conf](infra/nginx/api-lb.conf) + [jwt.js](infra/nginx/jwt.js)). HS256 sync via `crypto.createHmac`. Tokens inválidos → key `"invalid"` no rate limit zone + 401.
4. **App confia no header `X-Tenant-Id`** setado pelo LB. Segurança depende de **NetworkPolicy (k8s)** ou network isolation (compose) garantindo que só o LB alcança o pod do app.
5. **`ctx.after` anti-spoof**: opts.tenantId é IGNORADO, sempre herdado do parent.
6. **Sub-script sem `ctx`**: previne recursão (`isBackground=true` skipa InjectContext).

PreparedScript cache é SAFE compartilhar entre tenants — AST imutável.

### Engine pool — `MemoryCache` com eviction

Engine do Jint **não é thread-safe**. Pool por `(tenantId, code)` em `MemoryCache`:
- `EnginePoolSizeLimit = 200` (chaves)
- `MaxEnginesPerPool = 4`
- `SlidingExpiration = 15 min`
- Eviction → `Dispose()` das engines retidas (via `DisposableObjectPool<PooledEngine>`)

Pior caso: ~32 MiB managed. Calibrado pro pod de 128 MiB.

### `CpuTimeConstraint` substitui `TimeoutInterval`

O default do Jint mede wall-clock — péssimo pra FaaS. Custom: `cpu_time = wall_clock - host_time_acumulado`.

API: `BeginHostCall()` retorna token, `EndHostCall(token)` soma o intervalo. Wrappers de `state.read`, `state.set`, `fetch`, `session.CommitAsync` chamam isso.

`Limit` é mutável (set por request) porque o constraint vive na engine pooled.

### State: 1 stateId = 1 valor (string opaca)

Cada `stateId` mapeia pra UMA chave Redis (`t:{tenantId}:state:{stateId}`) com UM valor — sem sub-keys.

API JS:
- `state.read()` — async, retorna string (ou `null`)
- `state.set(value)` — sync, anota em memória; aceita qualquer tipo JS

**Serialização AOT-safe**: `state.set(object)` usa `Jint.Native.Json.JsonSerializer` (puro managed). NÃO usa `System.Text.Json.JsonSerializer.Serialize(v.ToObject())` — que quebra em AOT (reflection-based). Helper em [`JsExecutor.SerializeJsValue`](CodeNode/JsExecutor.cs).

`StateSession` mantém o pending value em memória; `CommitAsync` no final faz **um único SET** no Redis. Sem transação, sem batching — atomicidade trivial.

Lazy: scripts que não tocam state não alocam `StateSession`. TTL configurável (default 600s, range 60-86400s).

### `ctx.after` — fire-and-forget arquiteturado

Padrão **fire-and-forget com escopo próprio**:
- Foreground enqueue task em `Channel<BackgroundExecutionTask>` (cap 10k, `DropWrite`)
- `BackgroundExecutionWorker` (`Parallel.ForEachAsync`, max 80 parallel) drena
- Cada task: novo `IServiceScope` → reusa `JsExecutor.ExecuteAsync` (mesma pipeline + validação)

**Anti-recursão**: sub-script roda com `isBackground=true` → InjectContext skipado → `ctx` é undefined no sub-script.

**Span OTel é child do parent** (mesma trace no Tempo): `TraceParent` (W3C) capturado no momento do `ctx.after`, passado pro worker.

**Flush condicional**: `pendingBg` só é enfileirado APÓS commit ok do parent. Se parent falhar, side effects não disparam.

### Métricas — sem label `tenant` (cardinality)

`tenant` foi REMOVIDO de todas as labels Prometheus (1k+ tenants × N scripts × buckets de histogram = milhões de séries). Drill-down per-tenant vai em:
- Tempo (tag `faas.tenant` nos sampled traces, baixa cardinality)
- Logs estruturados (log scope tem `Tenant`)
- Audit log dedicado (não implementado ainda)

### OpenTelemetry traces

Stack: ASP.NET + HttpClient + StackExchange.Redis auto-instrumentation + manual spans (`js.execute`, `bg.execute`).

Cross-LB: `nginx-otel` module (built no [Dockerfile](infra/nginx/Dockerfile) via ILC compile from source). `otel_trace_context propagate` injeta traceparent → app vira child do span do LB.

Em test env (xUnit), OTel é **desabilitado** ([Program.cs](CodeNode/Program.cs) gate `EnvironmentName != "Testing"`) — exporter sem collector causava timeouts cumulativos que quebravam tests de ctx.after.

### nginx config — `worker_processes 1` fixo

**Importante:** `auto` cria N workers por CPU visível. Em compose com cgroup v1 vê os 24 cores do host → 16+ workers, cada um carregando ~50 MiB de libgrpc/abseil (ngx_otel_module) → estoura cap do pod → OOM-kill em loop. Sintoma: `worker process exited on signal 9` nos logs.

Forçamos `worker_processes 1` ([api-lb.conf:13](infra/nginx/api-lb.conf#L13)) pra que 1 worker = 1 CPU alocada. Em k8s com cgroup v2, `auto` daria 1 também — equivalente.

`upstream { keepalive 256 }` + `listen reuseport` essenciais — sem isso, throughput trava em ~1.5k req/s.

### Defaults de timeout/memory são apertados

| | Default | Min | Max |
|---|---|---|---|
| `scriptTimeoutSeconds` | 0,001 (1 ms) | 0,001 | 0,010 |
| `totalTimeoutSeconds` | 30 | 0,001 | 120 |
| `memoryLimitBytes` | 32 KB | 32 KB | 64 KB |
| `stateTtlSeconds` | 600 (10 min) | 60 | 86.400 (24 h) |

Cliente DEVE passar `scriptTimeoutSeconds` explícito pra qualquer script não-trivial. Defaults forçam o cliente a pensar no budget.

## Decisões que NÃO valem revisitar (já testadas)

- **V8/ClearScript em vez de Jint**: 7× mais lento pra scripts curtos (P/Invoke overhead).
- **Workstation GC**: −42% throughput sob carga (single-thread GC vira gargalo). Server GC é mandatório.
- **RS256 em vez de HS256**: njs OSS não tem RSA verify sync. Mover pra `auth_request` async tornaria rate limit per-tenant operar em tenantId não-verificado. Trade-off ruim. Se compliance exigir, sidecar Go (~70 linhas).
- **`worker_processes auto` no nginx**: estoura cap do pod por workers × libgrpc. Fixar em 1.
- **DNS dinâmico no upstream nginx** (variável em proxy_pass): perde keepalive → TIME_WAIT explosion → throughput cai 95%. Em compose, restart manual do LB após `--force-recreate` dos pods da api é o workaround. Em k8s, Service abstrai (sem problema).
- **`DOTNET_GCConserveMemory=9`**: −27% throughput sob carga (pausas longas). Default 0 ou 3 são melhores; variância do bench inviabiliza escolha definitiva.
- **`LimitMemory` do Jint**: usa `GC.GetAllocatedBytesForCurrentThread()` que é inválido sob async (thread-hop). Removido.
- **`engine.Execute("var params = ...")` parseado a cada request**: substituído por injeção direta via `JsObject` + `FastSetDataProperty`.
- **Tenant label em métricas Prometheus**: cardinality explode com 1k+ tenants. Removido. Drill-down via Tempo/logs.
- **OTel exporter com `MaxQueueSize=2048`**: enche e bloqueia sob 6k RPS. Subido pra 4096-16384.

## Engine reuse: numbers

- Engine nova: ~10 µs CPU, ~37-60 KB alloc
- Engine reusada (pool quente): ~1-3 µs CPU, ~0 alloc
- Script time avg sob 200 VUs (pool quente + Prepared cache hit): **~70 µs**

## Bench numbers (3 × 1 CPU × 128 MiB)

```
Throughput:         5.000–6.000 req/s    (cap do rate limit per-tenant)
http_req_failed:    0%                    (sob cap)
HTTP p50:           9 ms
HTTP p95:           28-80 ms              (varia com cold-start)
HTTP avg:           12-30 ms
Script time avg:    ~70 µs
Pods da API mem:    87-94% de 128 MiB    (sob saturação)
LB mem:             ~34% de 96 MiB
```

Variância entre runs é ~±15-30% (cold start, scrape timing). Deltas < 30% são ruído.

## Files

| File | Purpose |
|---|---|
| `CodeNode/Program.cs` | Endpoints, DI, OTel config, middleware (body cap, trace-id) |
| `CodeNode/JsExecutor.cs` | Engine pool, prepared cache, injects (state/fetch/ctx), ExecuteAsync, SerializeJsValue (AOT-safe) |
| `CodeNode/CpuTimeConstraint.cs` | Constraint Jint custom (CPU minus host I/O) |
| `CodeNode/StateProxy.cs` | StateProxy (1 Redis key/stateId, TTL) + StateSession (lazy, pending write) |
| `CodeNode/ScriptValidator.cs` | AST walk via Acornima — bloqueia `import` |
| `CodeNode/BackgroundExecution.cs` | Channel + worker (Parallel.ForEachAsync) pro ctx.after; BackgroundExecutionTask (readonly record struct) |
| `CodeNode/RequestLimits.cs` | Validação + bounds dos limits (mem, timeouts, state TTL) |
| `CodeNode/FaasMetrics.cs` | Prometheus counters/histograms (sem label tenant) |
| `CodeNode/TraceSources.cs` | ActivitySource constants pra spans manuais |
| `CodeNode/AppJsonContext.cs` | System.Text.Json source-generated (AOT-safe) |
| `CodeNode/JsExecutorBenchmarks.cs` | BenchmarkDotNet do hot path (Prepared script) |
| `CodeNode/JwtVerifyBenchmarks.cs` | Microbench HS256 vs RS256 |
| `CodeNode.Tests/` | E2E xUnit (54 tests) — WebApplicationFactory + Testcontainers Redis |
| `infra/nginx/Dockerfile` | nginx + njs + ngx_otel_module (compilado from source via ILC) |
| `infra/nginx/api-lb.conf` | LB config — KEEPALIVE + worker=1 + rate limit + OTel + stub_status |
| `infra/nginx/jwt.js` | njs script — HS256 sync verify (crypto.createHmac) |
| `infra/jwt/` | Dev secret + mkjwt.sh (HS256) + README |
| `infra/k6/bench.js` | Load test (200 VUs, 75s) — espera `JWT_TOKENS` env |
| `infra/k6/run-bench.sh` | Wrapper que gera tokens HS256 e dispara o bench |
| `infra/k6/bench_under_limit.js` | Versão under-limit (20 VUs) — pra perf de steady-state |
| `infra/tempo/tempo.yaml` | Tempo standalone OTLP gRPC |
| `infra/k8s/*.yaml` | Manifests PRD (Deployment, HPA, PDB, Redis Sentinel, NetworkPolicy, etc.) |
| `Dockerfile` | JIT build (default) |
| `Dockerfile.aot` | AOT build opt-in (Debian-based; cmake + clang necessários) |
| `docker-compose.yml` | 3 réplicas + LB + Redis + Prom + Grafana + Tempo + cAdvisor |

## Notas pra mudanças futuras

- **Sempre rodar bench após mudanças no caminho hot**. Variance é ±15-30% — deltas pequenos são ruído.
- **Não mexer em GC sem benchmark** — mudanças "óbvias" tipo `DOTNET_GCConserveMemory=9` podem custar 27% de throughput.
- **`nginx é o gargalo invisível` continua válido** — sempre verificar `docker stats` no LB. Lembrar de `worker_processes 1`.
- **Prefixos de erro são contrato** — não mudar sem avisar consumers (`[Timeout/Script]`, `[Timeout/Total]`, `[Timeout/Io]`, `[Runtime]`, `[Validation]`, `[Error]`).
- **Multitenant safety**: qualquer cache/pool novo precisa ser indexado por `(tenantId, ...)` se contiver state mutável. AST/code-only é seguro compartilhar.
- **AOT-safe serialization**: qualquer `JsonSerializer.Serialize(jsValue.ToObject())` quebra em AOT. Usar `SerializeJsValue` (helper do JsExecutor) que delega pro serializer interno do Jint.
- **Sub-script (ctx.after) NÃO tem ctx** — confiar nessa guard em qualquer feature nova relacionada a recursão.
- **Em compose, restart manual do LB** após `--force-recreate` dos pods da api (nginx OSS não re-resolve DNS de upstream estático). Em k8s, Service abstrai — sem problema.
- **Test env desabilita OTel** — manter o gate em [Program.cs](CodeNode/Program.cs).
