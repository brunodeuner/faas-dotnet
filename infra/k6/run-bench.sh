#!/usr/bin/env bash
# Wrapper que gera tokens HS256 pra 5 tenants e roda o k6 bench.
#
# Uso (na raiz do repo):
#   ./infra/k6/run-bench.sh
#
# Variáveis:
#   JWT_SECRET      — secret HS256 (default = fallback do docker-compose)
#   BENCH_SCRIPT    — bench.js | bench_under_limit.js (default bench.js)

set -euo pipefail

JWT_SECRET="${JWT_SECRET:-dev-secret-trocar-em-prd-nao-usar-essa-string-de-32-bytes-no-prd}"
BENCH_SCRIPT="${BENCH_SCRIPT:-bench.js}"
export JWT_SECRET

TENANTS=(tenant-a tenant-b tenant-c tenant-d tenant-e)
TOKENS=()
for t in "${TENANTS[@]}"; do
  TOKENS+=("$(./infra/jwt/mkjwt.sh "$t" 3600)")
done

# CSV
JWT_TOKENS=$(IFS=,; echo "${TOKENS[*]}")
export JWT_TOKENS

# k6 dentro do compose (já tem volume montado em /scripts)
docker compose --profile bench run --rm \
  -e JWT_TOKENS \
  k6 run "/scripts/$BENCH_SCRIPT"
