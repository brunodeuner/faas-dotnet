# FaaS — Sandboxed JavaScript Execution

API HTTP que executa código JavaScript do usuário com sandbox, limites de CPU/memória/tempo, state em Redis, e observabilidade completa (Prometheus + Grafana + Tempo).

Construído sobre **[Jint](https://github.com/sebastienros/jint)** (interpretador JS puro .NET) — JIT-friendly, sem dependências nativas, deploys leves.

## Stack

```
┌────────┐    ┌────────┐    ┌──────────────┐    ┌──────────┐
│  k6    │───▶│ nginx  │───▶│ API (× 3)    │───▶│  Redis   │
│ (load) │    │  LB    │    │ .NET + Jint  │    │  (state) │
└────────┘    └────────┘    └──────┬───────┘    └──────────┘
                                   │
                  metrics ─────────┼─────────── traces
                       ▼           ▼            ▼
                ┌────────────┐  ┌──────────┐  ┌───────┐
                │ Prometheus │  │ Grafana  │  │ Tempo │
                │ + cAdvisor │  └──────────┘  └───────┘
                └────────────┘
```

- **API** (`.NET 10` + `Jint 4.9` + `Acornima`) — endpoint `POST /execute`
- **nginx LB** — JWT verify (HS256 via njs) + rate limit per-IP/per-tenant + nginx-otel
- **Redis** — state KV, 1 stateId = 1 valor (string opaca)
- **Prometheus + Grafana** — métricas (RPS, latência, billing units)
- **Tempo** — distributed traces (OTLP gRPC)
- **cAdvisor** — métricas reais de cgroup (memória/CPU por container)

## Quick start

```bash
# Sobe stack completo (3 réplicas + LB + Redis + Prom + Grafana + Tempo + cAdvisor)
docker compose up -d --build

# Gera um JWT pra tenant-a
TOKEN=$(./infra/jwt/mkjwt.sh tenant-a)

# Execução de exemplo
curl -X POST http://localhost:8080/execute \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{
    "stateId": "user-123",
    "code":    "return params.a * params.b;",
    "params":  { "a": 7, "b": 6 },
    "scriptTimeoutSeconds": 0.005
  }'

# Resposta:
# {"success":true,"result":42,"error":null,"cost":{"memoryUsedBytes":32768,
#  "scriptTimeSeconds":0.0001,"totalTimeSeconds":0.0006,"units":1}}
```

UIs:
- **Grafana** (admin/admin): http://localhost:3000 → dashboard `FaaS Overview`
- **Prometheus**: http://localhost:9090
- **Tempo** (via Grafana → Explore): traces cross-pod (LB → API → Redis → BG worker)
- **cAdvisor**: http://localhost:8082

## Multitenancy + Auth

API multitenant — `tenantId` é a unidade de isolamento. Toda request precisa de **JWT Bearer com claim `tenantId`** validado pelo LB.

### Algoritmo: HS256 (HMAC-SHA256)

O LB verifica JWTs com **HS256** (secret simétrico compartilhado entre emissor e LB). Sync, ~498 ns por verify. Cabe no `js_set` do nginx (PREACCESS, antes do rate limit) — tokens forjados batem na key `"invalid"` do rate limit zone.

> **Por que não RS256?** Testamos. njs OSS não tem RSA verify sync (só `crypto.subtle.verify` async). Mover pra `auth_request` async tornaria o rate limit per-tenant operar em tenantId não-verificado. Trade-off ruim. Se um dia compliance exigir, dá pra delegar pra um sidecar Go (~70 linhas) que faz RSA sync — ver [decisão arquitetural](#por-que-hs256-e-não-rs256).

### Geração de JWT

```bash
TOKEN=$(./infra/jwt/mkjwt.sh tenant-a 3600)
# Usa o JWT_SECRET do env (ou o fallback dev se não setado).
```

Detalhes em [`infra/jwt/README.md`](infra/jwt/README.md).

### Claims obrigatórias

| Claim | Valor | Notas |
|---|---|---|
| `iss` | `faas` (configurável via `JWT_ISSUER`) | validado |
| `aud` | `faas-api` (configurável via `JWT_AUDIENCE`) | validado |
| `tenantId` | string não-vazia, ≤ 64 chars, sem `:` | a identidade |
| `exp` | timestamp futuro | validado |
| `nbf` | timestamp passado (opcional) | validado se presente |

### Rate limiting — no nginx LB

Toda a lógica vive no [`infra/nginx/api-lb.conf`](infra/nginx/api-lb.conf), não no app.

| Camada | Chave | Rate | Burst | Comportamento |
|---|---|---|---|---|
| 1. Per-IP | `$binary_remote_addr` | 10.000 r/s | 20.000 | Absorve flood single-source |
| 2. Per-tenant | `$tenant_id` (do JWT validado) | 1.200 r/s | 2.400 | Fairness entre tenants |
| `invalid` bucket | tokens forjados/expirados | 1.200 r/s | 2.400 | Atacante com tokens random fica capped aqui |

Tokens **inválidos** são rejeitados no LB com 401, nunca chegam ao app. O app **não re-valida** o JWT — confia no header `X-Tenant-Id` setado pelo LB.

A garantia é o **isolamento de rede**:
- **k8s**: [`network-policy.yaml`](infra/k8s/network-policy.yaml) restringe ingress no pod do app a apenas o LB
- **docker-compose**: serviço `api` tem `expose: 8080` sem `ports:` — só alcançável dentro da network

**Se você rodar em outra topologia, a regra é: ninguém pode bater no pod do app exceto o LB.**

### Isolamento multitenant — onde a defesa vive

| Recurso | Como vazaria | Como bloqueamos |
|---|---|---|
| **Redis state** | 2 tenants com mesmo `stateId` | Chave: `t:{tenantId}:state:{stateId}` |
| **Engine pool** | Mesmo código → mesma engine → globalThis poluído | Pool keyed por `(tenantId, code)` |
| **`tenantId` spoofing** | Cliente forja no body/header | Body NÃO tem; header sobrescrito pelo nginx |
| **Colisão de keyspace** | `:` em tenantId/stateId | Ambos proibidos de conter `:` |
| **`ctx.after` spoofing** | Sub-script tenta `opts.tenantId="evil"` | Sempre herdado do parent |
| **Sub-script recursivo** | After encadeia outro after | Sub-script NÃO tem `ctx` injetado |
| **Métricas alta cardinalidade** | Label `tenant` cresce sem limite | `tenant` **REMOVIDO** das métricas (drill-down via Tempo/logs) |

## Contrato da API

### `POST /execute`

**Request:**

```json
{
  "stateId":              "user-123",       // (required) escopo do state
  "code":                 "return 42;",      // (required) JS do usuário (≤ 5000 chars)
  "params":               { "x": 1 },        // (optional) injetado como global
  "scriptName":           "my-script",       // (optional) label pra métricas
  "memoryLimitBytes":     32768,             // (optional) input pra billing
  "scriptTimeoutSeconds": 0.005,             // (optional) limite de CPU JS
  "totalTimeoutSeconds":  30,                // (optional) wall-clock cap
  "stateTtlSeconds":      600                // (optional) TTL aplicado em state.set
}
```

| Campo | Default | Min | Max |
|---|---|---|---|
| `memoryLimitBytes` | 32 KB | 32 KB | 64 KB |
| `scriptTimeoutSeconds` | 0,001 | 0,001 | 0,010 |
| `totalTimeoutSeconds` | 30 | 0,001 | 120 |
| `stateTtlSeconds` | 600 | 60 | 86.400 |

Body cap: **256 KB** (Kestrel + middleware cross-server pra TestServer).

**Response 200:**

```json
{
  "success": true,
  "result":  42,
  "error":   null,
  "cost": {
    "memoryUsedBytes":   32768,
    "scriptTimeSeconds": 0.000123,   // CPU JS efetivo (exclui I/O)
    "totalTimeSeconds":  0.001234,   // wall-clock server-side
    "units":             1            // = ceil(scriptMs) × ceil(memBytes / 64KB)
  }
}
```

**Erros — prefixos em `error`:**

| Prefixo | Quando |
|---|---|
| `[Timeout/Script]` | CPU JS estourou `scriptTimeoutSeconds` |
| `[Timeout/Total]` | wall-clock estourou `totalTimeoutSeconds` |
| `[Timeout/Io]` | host call (Redis, fetch) hangou |
| `[Runtime]` | exceção JS (throw, ReferenceError, etc.) |
| `[Validation]` | falhou no parse/AST (ex: `import` bloqueado) |
| `[Error]` | erro inesperado da infra |

**Response 400** — config inválida (limites fora de range, stateId/code malformed, etc.).

### API JS do script

```js
// ── Params da request ───────────────────────────────────────
const x = params.someField;

// ── State: 1 stateId = 1 valor (string opaca) ───────────────
const raw = await state.read();       // async, vê pending write próprio
state.set("hello world");              // sync, string vai direto
state.set({ a: 1, b: [2,3] });         // sync, objeto vira JSON.stringify auto
state.set(42);                          // qualquer tipo JS funciona
// commit automático no fim do script faz 1 SET no Redis

// Pattern: update parcial de objeto
const s = JSON.parse(await state.read() ?? "{}");
s.status = "shipped";
state.set(s);

// ── HTTP fetch (max 5 simultâneos no pod) ───────────────────
const text = await fetch("https://api.example.com/x");
// POST com body:
const r = await fetch("https://api.example.com/x", JSON.stringify(payload));

// ── ctx.after: fire-and-forget sub-script ──────────────────
// Roda DEPOIS do commit do parent (após response enviada ao cliente).
// Sub-script é uma "sub-request" com novo escopo de DI, próprio commit.
// Limites validados igual a /execute.
ctx.after({
  code:    "await fetch('https://webhook.cliente.com', JSON.stringify(params.payload));",
  params:  { payload: result },
  stateId: "audit-log",                // opcional; default = parent
  scriptName: "webhook-notification",  // opcional, vira label de métrica
});
return { ok: true };                   // cliente recebe resposta imediato

// ── Bloqueados (jogam erro) ─────────────────────────────────
// eval, Function, require, XMLHttpRequest, setTimeout, setInterval,
// import/import(), process, window, Buffer
```

**State semantics:**
- `read()` vê pending `set` próprio (lê do buffer em memória se já escreveu nesta execução)
- `set(value)` só anota em memória; commit único no Redis ao final
- Sem `delete` — TTL (default 10 min, max 24 h) faz cleanup automático
- Aceita qualquer tipo JS: string vai direto, outros viram JSON via serializer do Jint (AOT-safe)

**ctx.after semantics:**
- **Único** por execução (segundo `ctx.after` lança erro)
- Disparado **só depois** do commit do parent (sub-script enxerga state do parent)
- **Descartado** se parent falhar (side effects não disparam em erro)
- `tenantId` é herdado do parent (anti-spoof)
- Sub-script (`kind=bg`) **não tem `ctx`** — previne loop recursivo
- BG worker faz N tasks em paralelo (cap = 10% do pool total = 80)
- Channel bounded (10k); excesso vai pra `faas_bg_dropped_total`

## Observabilidade

### Métricas (Prometheus)

| Métrica | Labels | O que mede |
|---|---|---|
| `faas_requests_total` | `success`, `script`, `kind` | RPS por outcome |
| `faas_script_duration_seconds` | `script`, `kind` | Histogram do tempo de script (CPU JS, exclui I/O) |
| `faas_compute_units_total` | `script`, `kind` | Billing units cumulativos |
| `faas_bg_dropped_total` | — | BG tasks rejeitadas (queue cheia) |
| `http_request_duration_seconds` | `endpoint` | HTTP server-side (.NET) |
| `container_memory_working_set_bytes` | `name` | Memória cgroup real (cAdvisor) |
| `container_cpu_usage_seconds_total` | `name` | CPU cgroup (cAdvisor) |

`kind` distingue `fg` (foreground, request HTTP normal) e `bg` (ctx.after sub-script).

> **Por que `tenant` não está nas métricas?** Cardinalidade. Com 1k+ tenants × N scripts × buckets = milhões de séries → Prometheus estoura. Drill-down per-tenant fica no **Tempo** (tag `faas.tenant` nos spans sampled) ou logs estruturados.

### Traces (Tempo via OpenTelemetry)

Cada request gera um trace que cruza:
```
nginx LB "lb POST /execute"
  └─ ASP.NET "POST /execute"
      └─ JsExecutor "js.execute" (kind=fg)
          ├─ Redis SETEX (state commit)
          └─ ctx.after enqueue → BG worker
              └─ JsExecutor "js.execute" (kind=bg)
                  └─ HttpClient → external API
```

Sampling: parent-based + 10% root sampling (PRD). Override via env `OTEL_TRACES_SAMPLER_ARG=1.0` pra dev.

Acessa em Grafana → Explore → Tempo → Search por `service.name=faas-api` ou `service.name=faas-api-lb`.

### Logs (JSON structured)

Em `Production`, logs saem como JSON one-line (Loki/ELK/Datadog parseiam direto). Em `Development`, formato humano. BG worker logs incluem scope com `ParentTraceId`, `BgId`, `Tenant`, `Script` — correlação cross-step.

### Endpoint de debug

`GET /debug/memory` — composição do heap gerenciado + caches. Útil pra diagnosticar quando working set cresce. Não exposto pelo LB (interno).

## Decisões arquiteturais

### Por que Jint (não V8 / quickjs / ClearScript)

Testado side-by-side. Resultado k6 (200 VUs, 3 réplicas × 1 CPU):

| Runtime | Throughput | Por quê |
|---|---|---|
| **Jint (.NET puro)** | **~13.000 req/s** | engine cria em ~10 µs, sem P/Invoke |
| ClearScript (V8 nativo) | 1.700 req/s | V8 isolate custa ~1 ms por criação |
| Python py_mini_racer (V8) | 1.450 req/s | mesmo do ClearScript + overhead Python |
| Cloudflare Workers (HTTP) | 1.500 req/s | latência de rede + cold start |

**Para scripts curtos (< 1.000 statements), Jint vence sempre.** V8 só compensaria com pool de engines reutilizadas E scripts pesados — não é nosso caso.

### Por que HS256 (e não RS256)

Testamos RS256. Custo no LB: njs precisa de `crypto.subtle.verify` (async, Web Crypto API) — não cabe no `js_set` (PREACCESS sync). Workaround: mover pro `auth_request` (async) e fazer rate limit per-tenant operar em tenantId NÃO-verificado (extraído do payload sem checar assinatura).

Trade-off de RS256: ~30% mais memória no LB (libgrpc carregada), throughput menor sob saturação. **Não vale enquanto emissor e LB estão sob o mesmo controle operacional.**

Se compliance exigir assimétrico no futuro, o caminho documentado é **sidecar Go** (~70 linhas usando `golang-jwt/jwt/v5`) que faz verify sync; nginx usa `auth_request` pro sidecar via loopback.

### `CpuTimeConstraint` substitui `TimeoutInterval`

O Jint padrão mede wall-clock. Pra FaaS faz mais sentido cobrar **só o CPU JS**, descontando esperas de I/O.

Implementamos um `Constraint` custom:
1. `Reset()` marca o início (Jint chama antes do script)
2. `Check()` (entre statements): `cpu_time = wall_clock - host_time_acumulado`
3. Cada host call (Redis, fetch) chama `BeginHostCall()` + `EndHostCall(token)` em volta

Resultado: `await fetch('/delay/5s')` consome 5s de wall-clock mas **zero do budget de script**.

Veja [`CodeNode/CpuTimeConstraint.cs`](CodeNode/CpuTimeConstraint.cs).

### Engine pool — `MemoryCache` com eviction TTL/LRU

Engine do Jint **não é thread-safe**. Pool por `(tenantId, code)` em `MemoryCache`:
- `EnginePoolSizeLimit = 200` (chaves únicas)
- `MaxEnginesPerPool = 4` (engines retidas por pool)
- `SlidingExpiration = 15 min` (pools inativos evicted)
- Eviction → `Dispose()` automático das engines retidas (via `DisposableObjectPool`)

Total no pior caso: 200 × 4 × ~40 KB = **~32 MiB managed** — calibrado pro pod de 128 MiB.

Cada engine só executa o código pelo qual foi instanciada → globalThis pollution fica contida.

Veja [`CodeNode/JsExecutor.cs`](CodeNode/JsExecutor.cs).

### State: 1 stateId = 1 valor

Cada `stateId` mapeia pra UMA chave Redis com UM valor. Sem sub-keys. Pra estrutura, o script faz `JSON.stringify` do lado dele (`state.set(obj)` faz isso automaticamente, AOT-safe via Jint).

Vantagens:
- Atomicidade trivial (1 SET, sem MULTI/EXEC)
- Sem partial commit
- Padrão idiomatico do JS (estado é um objeto)

`StateSession` é lazy — scripts que não tocam state não alocam nada.

### `ctx.after` — fire-and-forget arquiteturado

Sub-script é uma **sub-request** com:
- Escopo de DI próprio (`IServiceScopeFactory.CreateAsyncScope`)
- Mesma pipeline (`JsExecutor.ExecuteAsync`, validações, métricas)
- Channel bounded entre foreground e BG worker (`Parallel.ForEachAsync` consumindo)
- Span OTel **filho** do parent (mesma trace no Tempo)

Trade-offs:
- Cliente não bloqueia (response imediato)
- BG worker tem cap (10% do pool) → uso abusivo derruba scheduled count
- Sub-script não vê closures do parent (forçado a ser autocontido via `params`)

### Sandbox: validação AST + override de globals

Duas camadas:
1. **`ScriptValidator`** (AST walk via Acornima): rejeita `import` statement e `import()` expression (únicos constructs que não dá pra override em runtime).
2. **`BuildEngine`** override: `eval`, `Function`, `require`, `XMLHttpRequest`, `setTimeout`, `setInterval` viram funções que jogam erro.

`process`, `window`, `globalThis` (escrita), `Buffer` etc. nem existem no Jint → `ReferenceError` automático.

### nginx LB — `worker_processes 1` (não `auto`)

**Importante:** `worker_processes 1` fixo. `auto` cria 1 worker por CPU visível — em compose com cgroup v1 vê os 24 cores do host e cria 16+ workers; cada um carrega ~50 MiB de libgrpc/abseil (ngx_otel_module) → estoura o cap do pod → OOM kill em loop. 1 worker basta pra 1 CPU alocada.

Em k8s com cgroup v2, `auto` veria o limite (1) e seria equivalente. Fixamos pra reproduzir em ambos ambientes.

Veja [`infra/nginx/api-lb.conf`](infra/nginx/api-lb.conf).

### `ThreadPool.SetMinThreads(64, 64)`

Sob CPU limit do cgroup, .NET sobe ThreadPool gradualmente. Sob burst, requests viram queue. Forçamos piso decente no startup.

## Limites de recurso

Resultado de testes empíricos (k6, 200 VUs, 75s):

### Pod da API

| Aspecto | Valor | Observação |
|---|---|---|
| CPU request/limit | 1 / 1 | rate-limit cap absorve excesso |
| Memory request/limit | **128 MiB / 128 MiB** | sweet spot, working set peak ~90-115 MiB |
| Pool de engines | 200 × 4 = 800 max | ~32 MiB native |
| Working set sob carga | ~90-115 MiB (70-90%) | tail growth aceitável |

### Pod do LB

| Aspecto | Valor | Observação |
|---|---|---|
| CPU request/limit | 500m / 1 | 1 worker = 1 core suficiente até 6k RPS |
| Memory request/limit | 48 MiB / 96 MiB | nginx + njs + libs OTel |
| `worker_processes` | **1** (fixo) | ver decisão arquitetural acima |
| Sob carga | ~33 MiB / 96 MiB (34%) | folga grande |

### Pod do Redis (k8s)

3 nós StatefulSet + 3 Sentinels — failover automático em ~10s.
| Aspecto | Valor |
|---|---|
| CPU request/limit | 200m / 1 |
| Memory request/limit | 256 / 768 MiB |
| Persistência | AOF appendfsync everysec + RDB snapshots |
| Storage | PVC 5 Gi (ajustar `storageClassName`) |

## Performance — números do bench

Bench k6 (200 VUs, 75s, 3 réplicas × 1 CPU × 128 MiB):

```
Throughput:         5.000–6.000 req/s     (rate-limit cap = 1.2k × 5 tenants)
http_req_failed:    0%                     (sob cap)
HTTP p50:           9 ms
HTTP p95:           28-80 ms
HTTP avg:           12-30 ms
Script time avg:    ~70 µs                 (CPU JS real, exclui I/O)
Pods da API memory: 87-94% de 128 MiB     (sob saturação)
LB memory:          ~34% de 96 MiB
```

Em testes "flood" (>6k r/s do k6), 85% das requests batem 429 no LB — comportamento intencional pra validar o rate limit.

## Estrutura do repositório

```
.
├── CodeNode/                       # API .NET
│   ├── Program.cs                  # endpoints + DI + OTel + middleware
│   ├── JsExecutor.cs               # engine pool + state/fetch/ctx.after injection
│   ├── CpuTimeConstraint.cs        # constraint custom (CPU minus I/O)
│   ├── StateProxy.cs               # Redis read/set + StateSession (lazy)
│   ├── ScriptValidator.cs          # AST walk (Acornima) — bloqueia import
│   ├── BackgroundExecution.cs      # Channel + worker (Parallel.ForEachAsync) pro ctx.after
│   ├── RequestLimits.cs            # Validação + bounds dos limits
│   ├── FaasMetrics.cs              # Prometheus counters/histograms
│   ├── TraceSources.cs             # ActivitySource pra spans manuais
│   ├── AppJsonContext.cs           # System.Text.Json source-gen (AOT-safe)
│   ├── JsExecutorBenchmarks.cs     # BenchmarkDotNet hot path
│   └── JwtVerifyBenchmarks.cs      # Microbench HS256 vs RS256
├── CodeNode.Tests/                 # 54 tests E2E (xUnit + Testcontainers Redis)
├── infra/
│   ├── nginx/                      # Dockerfile + api-lb.conf + jwt.js (HS256)
│   ├── jwt/                        # mkjwt.sh (HS256) + dev secret + README
│   ├── prometheus/prometheus.yml
│   ├── grafana/                    # dashboards + datasources (Prometheus + Tempo)
│   ├── tempo/tempo.yaml            # config OTLP standalone
│   ├── k6/                         # bench.js + bench_under_limit.js + run-bench.sh
│   └── k8s/                        # manifests PRD (Deployment, HPA, PDB, Redis Sentinel, NetworkPolicy)
├── Dockerfile                      # JIT (default)
├── Dockerfile.aot                  # AOT opt-in (-30% memória, -14% throughput long-run)
├── docker-compose.yml
├── CLAUDE.md                       # contexto pra Claude Code
└── README.md
```

## Testes E2E

```bash
dotnet test CodeNode.Tests/CodeNode.Tests.csproj -c Release
```

**54 tests passando em ~920 ms** (sem build). Sobe Redis via Testcontainers, faz requests via HttpClient na API in-process.

Cobertura:

| Suite | Cobre |
|---|---|
| `ExecuteEndpointTests` | Aritmética, params, validação tenant/stateId |
| `MultitenancyTests` | Isolamento state + engine globals entre tenants |
| `BlockedApisTests` | eval, Function, require, setTimeout, XMLHttpRequest, import, process/window/Buffer |
| `TimeoutTests` | Loop infinito → `[Timeout/Script]` |
| `StateValueTypesTests` | string, objeto, número, bool, null, pending writes, round-trip |
| `StateTtlTests` | TTL range (60s..86400s) |
| `CtxAfterTests` + `CtxAfterValidationTests` | post-commit, ctx.after 2x throw, params objeto, stateId default+explícito, sub-script sem ctx, anti-spoof tenant |
| `LimitsValidationTests` | memoryLimit, scriptTimeout, totalTimeout, code > 5000 |
| `ObservabilityTests` | /metrics expõe `faas_*`, /debug/memory estrutura |
| `CostTests` | Cost.ScriptTime ≤ TotalTime, Units ≥ 1 |
| `BodySizeTests` | Body > 256 KiB → 413 |
| `TraceIdTests` | X-Request-Id aceito |
| `HealthTests` | /health/live + /health/ready |

Não cobre: nginx LB (rate limit, JWT verify, OTel spans). Pra isso → `infra/k6/` + smoke manual.

## Comandos úteis

```bash
# Stack inteiro
docker compose up -d --build

# Rebuild só API
docker compose build api && docker compose up -d api

# Tests
dotnet test CodeNode.Tests/CodeNode.Tests.csproj -c Release

# Bench (gera tokens HS256 + dispara k6 com 200 VUs por 75s)
./infra/k6/run-bench.sh

# Bench under-limit (não satura rate limit)
BENCH_SCRIPT=bench_under_limit.js ./infra/k6/run-bench.sh

# Microbench BenchmarkDotNet (host, sem Docker)
dotnet run -c Release --project CodeNode -- --bench --filter "*"

# AOT build (opt-in)
docker build -f Dockerfile.aot -t faas-api:aot .

# Stats containers
docker stats $(docker compose ps -q)

# Gerar JWT pra teste manual
TOKEN=$(./infra/jwt/mkjwt.sh tenant-a)
curl -H "Authorization: Bearer $TOKEN" http://localhost:8080/execute -d '{...}'
```

## Configuração via env

### API

| Env var | Default | Notas |
|---|---|---|
| `Redis__ConnectionString` | `redis:6379` | StackExchange.Redis format; se incluir `serviceName=`, usa Sentinel |
| `ASPNETCORE_URLS` | `http://+:8080` | porta de escuta |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | `http://tempo:4317` | collector OTLP gRPC |
| `OTEL_TRACES_SAMPLER_ARG` | 1.0 dev / 0.10 prod | fração de root spans sampled |
| `DOTNET_GCConserveMemory` | 3 | 0=throughput, 9=conserva (testar antes de mudar) |

### LB (nginx)

| Env var | Default | Notas |
|---|---|---|
| `JWT_SECRET` | dev fallback | secret HS256 — usar Secret do k8s em PRD |
| `JWT_ISSUER` | `faas` | validado contra claim `iss` |
| `JWT_AUDIENCE` | `faas-api` | validado contra claim `aud` |

Rate limit é configurado **no nginx config**, não via env.

## Deploy em Kubernetes

Manifests em [`infra/k8s/`](infra/k8s/):

| Arquivo | O que tem |
|---|---|
| `namespace.yaml` | Namespace `faas` |
| `deployment.yaml` | Pod spec API + probes + preStop |
| `lb-deployment.yaml` | Pod spec LB + sidecar nginx-prometheus-exporter |
| `service.yaml` | ClusterIPs |
| `hpa.yaml` | autoscale por CPU 70% (3→30 pods) |
| `pdb.yaml` | PodDisruptionBudget |
| `redis.yaml` | StatefulSet 3 nós + 3 Sentinels |
| `configmap.yaml` | Config não-secreta |
| `secret.yaml` | JWT secret (template) |
| `network-policy.yaml` | Restringe ingress no app a só LB; egress só pra Redis + internet pública |
| `servicemonitor.yaml` | kube-prometheus scrape (opcional) |

Veja [`infra/k8s/README.md`](infra/k8s/README.md) pros comandos.

**Health endpoints (sem auth):**

| Endpoint | O que checa |
|---|---|
| `GET /health/live` | Processo respondendo |
| `GET /health/ready` | Redis reachable (PING) |

## Próximos passos (não implementados)

- TLS termination (Ingress + cert-manager) em PRD
- Alertas Prometheus (`faas_requests_total{success=false}` rate, mem > 90%, etc.)
- CI/CD pipeline (build + scan trivy + push versionado)
- JWT_SECRET rotation com duplo-aceite (~10 linhas no [jwt.js](infra/nginx/jwt.js))
- Backup Redis além do AOF (snapshot diário pra S3)
- Runbook operacional
