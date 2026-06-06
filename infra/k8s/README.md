# Manifests Kubernetes

Manifests prontos pra deploy em qualquer cluster k8s com CNI que suporte
NetworkPolicy (Calico, Cilium, Weave, etc.). Inclui Redis HA com Sentinel —
sem dependência de chart externo.

## Arquitetura

```
Ingress externo (k8s Ingress / LoadBalancer)
    ↓
faas-api-lb (Service ClusterIP, 2+ pods)
    ↓ JWT verify (HS256) + rate limit per-tenant
faas-api (Service ClusterIP, 3+ pods, HPA 3→30)
    ↓
Redis StatefulSet (3 nós) + Redis Sentinel (3 nós)
```

NetworkPolicy garante que SÓ o LB consegue alcançar o pod do API → ninguém
bypassa o JWT verify.

## Apply

```bash
# 1. Namespace
kubectl apply -f namespace.yaml

# 2. Secret JWT (HS256 — secret simétrico compartilhado entre emissor e LB).
# Em PRD: usar sealed-secrets / external-secrets / Vault.
kubectl create secret generic faas-jwt \
  --from-literal=secret="$(openssl rand -base64 32)" \
  -n faas

# 3. Redis HA (3 redis + 3 sentinels) — StatefulSet
kubectl apply -f redis.yaml

# 4. Config + API (ConfigMap, Service, Deployment, HPA, PDB)
kubectl apply -f configmap.yaml -f service.yaml \
              -f deployment.yaml -f hpa.yaml -f pdb.yaml

# 5. LB (nginx + njs HS256 verify + nginx-otel)
kubectl apply -f lb-deployment.yaml

# 6. NetworkPolicy (REQUER CNI compatível: Calico/Cilium/etc)
kubectl apply -f network-policy.yaml

# 7. (opcional, kube-prometheus) ServiceMonitor
kubectl apply -f servicemonitor.yaml
```

## Validar

```bash
# Pods up?
kubectl -n faas get pods

# Health
kubectl -n faas port-forward svc/faas-api 8080:8080
curl http://localhost:8080/health/live    # 200 {}
curl http://localhost:8080/health/ready   # 200 {"redis":0.5}

# Métricas
curl http://localhost:8080/metrics | head

# Bater no LB com JWT (ajustar secret pro mesmo do faas-jwt)
kubectl -n faas port-forward svc/faas-api-lb 8080:8080
JWT_SECRET="<secret>" TOKEN=$(./infra/jwt/mkjwt.sh tenant-a)
curl -H "Authorization: Bearer $TOKEN" \
     -H "Content-Type: application/json" \
     -d '{"stateId":"x","code":"return 42;","scriptTimeoutSeconds":0.01}' \
     http://localhost:8080/execute
```

## Resumo dos arquivos

| Arquivo | Conteúdo |
|---|---|
| `namespace.yaml` | namespace `faas` |
| `secret.yaml` | template do JWT secret (substituir antes de aplicar) |
| `configmap.yaml` | Redis endpoint + JWT issuer/audience |
| `deployment.yaml` | API Pod spec — resources (1 CPU / 128 Mi), probes (live/ready/startup), preStop, securityContext (non-root, RO root, capabilities dropped) |
| `service.yaml` | API ClusterIP — só acessível pelo LB via NetworkPolicy |
| `lb-deployment.yaml` | LB nginx (1 worker) + sidecar nginx-prometheus-exporter — Deployment + Service |
| `hpa.yaml` | autoscale API 3→30 baseado em CPU 70% |
| `pdb.yaml` | mínimo 2 pods sempre disponíveis (proteção contra drains) |
| `redis.yaml` | StatefulSet 3 nós Redis + 3 Sentinels — failover automático em ~10s |
| `network-policy.yaml` | API só aceita ingress do LB; Redis só do API; LB egress só pro API + internet pública |
| `servicemonitor.yaml` | scrape do /metrics via kube-prometheus (opcional) |

## Notas de operação

- **Rate limit é cross-cluster** (1 LB instância → todos os pods). Ajustar
  `rate=Xr/s` no [`api-lb.conf`](../nginx/api-lb.conf) quando escalar; NÃO
  escala automático com pods. Pra múltiplas instâncias de LB com store
  compartilhado: implementar Redis-backed (não trivial em nginx OSS).
- **CPU quota** é per-pod (1 CPU). HPA escala horizontal por CPU 70%.
- **Engine pool** tem eviction via `MemoryCache` (TTL 15min, SizeLimit 200
  pools × 4 engines). Pior caso ~32 MiB managed.
- **Memória do pod (API)**: 128 MiB hard. Sob carga peak ~90-115 MiB (~70-90%).
  Working set growth é estável após 1 bench. Se cruzar 95% sustained, considerar
  HPA mais agressivo ou subir limit pra 160 MiB.
- **LB memory**: 96 MiB. **Não** mudar `worker_processes auto` em vez de `1` —
  vê os cores do host e cria workers demais → OOM kill (ngx_otel_module carrega
  ~50 MiB de libs por worker).
- **Ingress**: depende do cluster (nginx-ingress, traefik, ALB, GCE). O Service
  interno é ClusterIP — adicione Ingress que aponta pra `faas-api-lb`.
- **TLS**: terminar no Ingress (cert-manager + Let's Encrypt). O LB interno
  fala HTTP em rede privada do cluster.
- **Sentinel failover**: app reconecta via `IConnectionMultiplexer` que descobre
  o primary dinamicamente. Conn string em `configmap.yaml` deve incluir
  `serviceName=mymaster` pra ativar o modo Sentinel no StackExchange.Redis.
- **Backup**: AOF cuida de durabilidade local (até 1s perdido em crash). Pra
  PRD real, scheduled snapshot (`BGSAVE`) → S3/GCS via cronjob.
