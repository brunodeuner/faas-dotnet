// Validação JWT (HS256) executada no nginx via njs.
// Retorna o `tenantId` do payload se a assinatura HMAC-SHA256 for válida e os
// claims (iss/aud/exp/nbf) baterem. Caso contrário, retorna "invalid" — o
// config usa esse marker pra mandar 401 OU rate-limitar com um bucket único.
//
// Por que HS256 (em vez de RS256):
//   - Sync (njs's crypto.createHmac é sync) — `js_set $tenant_id` funciona
//     na PREACCESS phase, antes do rate limit. Tokens forjados batem na key
//     "invalid" do rate limit zone.
//   - RS256 em njs precisa de crypto.subtle.verify (async) → exige refactor
//     pra auth_request async; rate limit per-tenant operaria em tenant não-
//     verificado. Trade-off pior pra perf, melhor pra segurança. Adiado.

import crypto from "crypto";

const SECRET = process.env.JWT_SECRET;
const ISSUER = process.env.JWT_ISSUER   || "faas";
const AUD    = process.env.JWT_AUDIENCE || "faas-api";

function b64urlToBuffer(s) {
    s = s.replace(/-/g, "+").replace(/_/g, "/");
    while (s.length % 4) s += "=";
    return Buffer.from(s, "base64");
}

function verifyAndExtract(r) {
    if (!SECRET) return "invalid";

    const auth = r.headersIn.Authorization;
    if (!auth || !auth.startsWith("Bearer ")) return "invalid";

    const parts = auth.slice(7).split(".");
    if (parts.length !== 3) return "invalid";

    // 1) Verifica HMAC SHA256(signing_input) === sig
    const signingInput = parts[0] + "." + parts[1];
    const expected = crypto
        .createHmac("sha256", SECRET)
        .update(signingInput)
        .digest("base64")
        .replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
    if (expected !== parts[2]) return "invalid";

    // 2) Verifica claims básicos
    let payload;
    try {
        payload = JSON.parse(b64urlToBuffer(parts[1]).toString());
    } catch (e) {
        return "invalid";
    }
    if (payload.iss !== ISSUER) return "invalid";
    if (payload.aud !== AUD)    return "invalid";

    const now = Math.floor(Date.now() / 1000);
    if (payload.exp && payload.exp < now) return "invalid";
    if (payload.nbf && payload.nbf > now) return "invalid";

    const tenant = payload.tenantId;
    if (!tenant || typeof tenant !== "string" || tenant.length === 0 || tenant.length > 64) return "invalid";
    if (tenant.indexOf(":") !== -1) return "invalid";  // mesmo invariant do app

    return tenant;
}

// Handler do subrequest /_jwt — retorna 401 se inválido, 204 caso contrário.
// Lê $tenant_id (cacheado da chamada anterior via js_set), evita re-validar.
function assertValid(r) {
    if (r.variables.tenant_id === "invalid") {
        r.return(401, "invalid jwt\n");
    } else {
        r.return(204);
    }
}

export default { verifyAndExtract, assertValid };
