// Bench direto num container (bypassa LB). Usa X-Tenant-Id header.
// Uso: k6 run -e TARGET=faas-aot-test:8080 bench_direct.js
import http from "k6/http";
import { check } from "k6";

const TARGET = __ENV.TARGET || "faas-aot-test:8080";
const TENANTS = ["tenant-a", "tenant-b", "tenant-c", "tenant-d", "tenant-e"];

const SCRIPTS = [
  { name: "math",  stateId: "bench-math",  code: `return params.a * params.b + Math.sqrt(params.a);`, params: { a: 1337, b: 42 } },
  { name: "state", stateId: "bench-state", code: `const v = parseInt(await state.read() ?? "0") + 1; state.set(String(v)); return v;`, params: {} },
];

export const options = {
  scenarios: {
    main: {
      executor: "ramping-vus", startVUs: 0,
      stages: [
        { duration: "15s", target: 200 },
        { duration: "45s", target: 200 },
        { duration: "15s", target: 0 },
      ],
      exec: "run", gracefulRampDown: "5s",
    },
  },
};

export function run() {
  const s   = SCRIPTS[Math.floor(Math.random() * SCRIPTS.length)];
  const t   = TENANTS[__VU % TENANTS.length];
  const sid = s.stateId + "-" + __VU;
  const body = JSON.stringify({ scriptName: s.name, stateId: sid, code: s.code, params: s.params, scriptTimeoutSeconds: 0.01 });
  const res  = http.post(`http://${TARGET}/execute`, body, {
    headers: { "Content-Type": "application/json", "X-Tenant-Id": t },
    timeout: "30s",
  });
  check(res, { "200": (r) => r.status === 200, "ok": (r) => r.json("success") === true });
}
