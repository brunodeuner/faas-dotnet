#!/usr/bin/env bash
# Testa diferentes valores de DOTNET_GCConserveMemory.
# Pra cada valor: restart api, idle stats, bench 75s, post-bench stats.

set -e

for VAL in 0 3 5 7; do
  echo ""
  echo "============================================================"
  echo "=== GCConserveMemory=$VAL ==="
  echo "============================================================"

  GC_CONSERVE=$VAL docker compose up -d --force-recreate api > /dev/null 2>&1
  sleep 12

  # Warmup pra estabilizar (faz allocs iniciais)
  TOKEN=$(./infra/jwt/mkjwt.sh tenant-smoke 3600)
  for i in $(seq 1 20); do
    curl -s -X POST http://localhost:8080/execute -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" --data @infra/k6/smoke_trace.json > /dev/null 2>&1
  done

  echo "[idle pós warmup]"
  docker stats --no-stream --format "{{.Name}} {{.MemUsage}}" 2>&1 | grep "faas-api-[123]"

  # Bench full
  MSYS_NO_PATHCONV=1 ./infra/k6/run-bench.sh > /tmp/bench-gc-$VAL.log 2>&1 &
  BENCH_PID=$!

  # Captura peak
  sleep 45
  echo "[durante bench T+45s]"
  docker stats --no-stream --format "{{.Name}} {{.MemUsage}}" 2>&1 | grep "faas-api-[123]"

  wait $BENCH_PID 2>/dev/null

  # 10s pós-bench
  sleep 10
  echo "[10s pós bench]"
  docker stats --no-stream --format "{{.Name}} {{.MemUsage}}" 2>&1 | grep "faas-api-[123]"

  # Extrai RPS e p95 do bench
  echo "[bench result]"
  grep -E "(http_reqs|http_req_duration|iteration_duration)" /tmp/bench-gc-$VAL.log | head -5
done

echo ""
echo "============================================================"
echo "Done. Logs em /tmp/bench-gc-{0,3,5,7}.log"
echo "============================================================"
