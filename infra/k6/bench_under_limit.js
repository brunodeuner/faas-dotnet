// Bench abaixo da capacidade — confirma latência real sem flood de 429.
// 50 VUs × 5 tenants ≈ 10 VUs/tenant. Com response ~1-2ms, cada VU ~500-1000 req/s.
// Total ~5.000 req/s ≈ dentro do budget de 6.000 req/s (5 tenants × 1200/s).
import http from "k6/http";
import { check } from "k6";
import { Trend, Rate, Counter } from "k6/metrics";

const duration   = new Trend("duration_ms", true);
const errorRate  = new Rate("error_rate");
const requests   = new Counter("requests");
const scriptTime = new Trend("script_time_ms", true);
const totalTime  = new Trend("total_time_ms",  true);

const TOKENS_RAW = __ENV.JWT_TOKENS || "";
if (!TOKENS_RAW) throw new Error("JWT_TOKENS env required — use infra/k6/run-bench.sh");
const TOKENS = TOKENS_RAW.split(",").map(s => s.trim()).filter(Boolean);

const SCRIPTS = [
  { name: "math",  stateId: "bench-math",  code: `return params.a * params.b + Math.sqrt(params.a);`, params: { a: 1337, b: 42 } },
  { name: "state", stateId: "bench-state", code: `const v = parseInt(await state.read() ?? "0") + 1; state.set(String(v)); return v;`, params: {} },
];

const URL = "http://api-lb:8080/execute";

export const options = {
  scenarios: {
    main: {
      executor:         "ramping-vus",
      startVUs:         0,
      stages: [
        { duration: "10s", target: 20 },
        { duration: "30s", target: 20 },
        { duration: "10s", target: 0  },
      ],
      exec:             "run",
      gracefulRampDown: "5s",
    },
  },
  thresholds: { error_rate: ["rate<0.01"] },
};

function pickScript() { return SCRIPTS[Math.floor(Math.random() * SCRIPTS.length)]; }

export function run() {
  const s     = pickScript();
  const token = TOKENS[__VU % TOKENS.length];
  const sid   = s.stateId + "-" + __VU;
  const body  = JSON.stringify({ scriptName: s.name, stateId: sid, code: s.code, params: s.params, scriptTimeoutSeconds: 0.01 });
  const headers = { "Content-Type": "application/json", "Authorization": `Bearer ${token}` };

  const res = http.post(URL, body, { headers, timeout: "30s" });
  const ok  = check(res, { "200": (r) => r.status === 200, "success": (r) => r.json("success") === true });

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
