/**
 * Benchmark de carga do FaaS Jint.
 *
 * Bate em http://api-lb:8080/execute (via nginx LB → 3 réplicas).
 * 200 VUs em ramping closed-loop, 75s no total (15s ramp + 45s plateau + 15s ramp-down).
 *
 * Multitenant: gera 5 tenants sintéticos, cada VU pega um round-robin.
 *
 * Uso: docker compose --profile bench run --rm k6
 *
 * Variáveis de ambiente:
 *   JWT_SECRET (default: o mesmo dev fallback do docker-compose)
 */

import http from "k6/http";
import { check } from "k6";
import { Trend, Rate, Counter } from "k6/metrics";

const duration   = new Trend("duration_ms", true);
const errorRate  = new Rate("error_rate");
const requests   = new Counter("requests");
const scriptTime = new Trend("script_time_ms", true);
const totalTime  = new Trend("total_time_ms",  true);

// k6 não tem RSA sign builtin — esperamos tokens pré-gerados via env JWT_TOKENS
// (lista CSV) OU JWT_TOKEN_FILE (arquivo, 1 token por linha). Gere com o script
// `infra/jwt/mkjwt.sh` (RS256).
// O bench runner (`infra/k6/run-bench.sh`) gera tokens e exporta o env.
const TOKENS_RAW = __ENV.JWT_TOKENS || "";
if (!TOKENS_RAW) {
  throw new Error(
    "JWT_TOKENS env var required. Use infra/k6/run-bench.sh ou setar manualmente."
  );
}
const TOKENS = TOKENS_RAW.split(",").map(s => s.trim()).filter(Boolean);

const SCRIPTS = [
  {
    name:    "math",
    stateId: "bench-math",
    code:    `return params.a * params.b + Math.sqrt(params.a);`,
    params:  { a: 1337, b: 42 },
  },
  {
    name:    "state",
    stateId: "bench-state",
    code:    `const v = parseInt(await state.read() ?? "0") + 1; state.set(String(v)); return v;`,
    params:  {},
  },
];

const URL = "http://api-lb:8080/execute";

export const options = {
  scenarios: {
    main: {
      executor:         "ramping-vus",
      startVUs:         0,
      stages: [
        { duration: "15s", target: 200 },
        { duration: "45s", target: 200 },
        { duration: "15s", target: 0   },
      ],
      exec:             "run",
      gracefulRampDown: "5s",
    },
  },
  thresholds: {
    error_rate: ["rate<0.01"],
  },
};

function pickScript() {
  return SCRIPTS[Math.floor(Math.random() * SCRIPTS.length)];
}

export function run() {
  const s     = pickScript();
  const token = TOKENS[__VU % TOKENS.length];
  // stateId único por VU pra evitar contenção entre concorrentes.
  const sid   = s.stateId + "-" + __VU;
  const body  = JSON.stringify({
    scriptName:           s.name,
    stateId:              sid,
    code:                 s.code,
    params:               s.params,
    scriptTimeoutSeconds: 0.01,
  });
  const headers = {
    "Content-Type":  "application/json",
    "Authorization": `Bearer ${token}`,
  };

  const res = http.post(URL, body, { headers, timeout: "30s" });
  const ok  = check(res, {
    "200":     (r) => r.status === 200,
    "success": (r) => r.json("success") === true,
  });

  duration.add(res.timings.duration);
  errorRate.add(!ok);
  requests.add(1);

  if (res.status === 200) {
    const cost = res.json("cost");
    if (cost) {
      scriptTime.add(cost.scriptTimeSeconds * 1000);
      totalTime.add(cost.totalTimeSeconds  * 1000);
    }
  }
}
