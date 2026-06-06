import http from "k6/http";

// JWT pré-gerado via infra/jwt/mkjwt.sh — passar via env JWT_TOKEN.
const TOKEN = __ENV.JWT_TOKEN || "";
if (!TOKEN) throw new Error("JWT_TOKEN env required — gere com ./infra/jwt/mkjwt.sh tenant-smoke");

export const options = { vus: 1, iterations: 1 };

export default function () {
  const headers = { "Content-Type": "application/json", "Authorization": `Bearer ${TOKEN}` };

  // Parent escreve "from-parent". After lê, concatena, escreve de volta no
  // mesmo stateId. Final esperado: "from-parent-then-after".
  const afterCode  = `const v = await state.read(); state.set(v + "-then-after"); return v;`;
  const parentCode = `state.set("from-parent"); ctx.after({ code: ${JSON.stringify(afterCode)}, scriptName: "after-smoke" }); return { scheduled: true };`;

  const body = JSON.stringify({
    stateId:              "smoke-bg",
    code:                 parentCode,
    scriptName:           "parent-smoke",
    scriptTimeoutSeconds: 0.01,
  });

  // Warmup: 3 replicas × 4 engines = 12 slots no pior caso. Faz 20 calls pra
  // garantir engines quentes em todas as réplicas (round-robin via LB).
  console.log("=== Warmup ===");
  let warm = 0;
  for (let i = 0; i < 20; i++) {
    const r = http.post("http://api-lb:8080/execute", body, { headers });
    if (JSON.parse(r.body).success) warm++;
  }
  console.log(`warmup: ${warm}/20 succeeded`);

  console.log("=== Real run ===");
  const res = http.post("http://api-lb:8080/execute", body, { headers });
  console.log("status:", res.status);
  console.log("body:  ", res.body);
}
