#!/usr/bin/env bash
# Gera um JWT HS256 assinado com o segredo simétrico.
#
# Uso:
#   ./mkjwt.sh <tenantId> [exp_seconds=3600] [secret]
#
# Exemplo:
#   TOKEN=$(./infra/jwt/mkjwt.sh tenant-a)
#   curl -H "Authorization: Bearer $TOKEN" ...

set -euo pipefail

TENANT="${1:-tenant-a}"
EXP_S="${2:-3600}"
SECRET="${3:-${JWT_SECRET:-dev-secret-trocar-em-prd-nao-usar-essa-string-de-32-bytes-no-prd}}"

NOW=$(date +%s)
EXP=$((NOW + EXP_S))

# b64url(JSON header)
H=$(printf '{"alg":"HS256","typ":"JWT"}' | openssl base64 -A | tr -d '=' | tr '+/' '-_')

# b64url(JSON payload)
P=$(printf '{"iss":"faas","aud":"faas-api","tenantId":"%s","iat":%d,"exp":%d}' \
    "$TENANT" "$NOW" "$EXP" | openssl base64 -A | tr -d '=' | tr '+/' '-_')

# Assina header.payload com HMAC-SHA256 e b64url da assinatura.
SIG=$(printf '%s' "$H.$P" \
    | openssl dgst -sha256 -hmac "$SECRET" -binary \
    | openssl base64 -A | tr -d '=' | tr '+/' '-_')

echo "$H.$P.$SIG"
