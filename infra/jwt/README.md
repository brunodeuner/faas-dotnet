# JWT (HS256)

O LB verifica JWTs assinados em **HS256** (HMAC-SHA256) — secret simétrico
compartilhado entre emissor e LB. njs's crypto suporta HMAC nativamente e
sync, então cabe no `js_set` (PREACCESS, antes do rate limit).

> Por que não RS256? njs's `crypto.subtle.verify` é async — não cabe no `js_set`.
> Subir RS256 exigiria mover verify pra `auth_request` (async) e operar rate
> limit no tenantId não-verificado. Trade-off não vale enquanto o emissor e o
> LB estão sob o mesmo controle operacional.

## Gerar secret (dev/local)

```bash
JWT_SECRET="$(openssl rand -base64 32)"
export JWT_SECRET
docker compose up -d --build
```

## Gerar JWT

Bash:
```bash
TOKEN=$(./infra/jwt/mkjwt.sh tenant-a)
curl -H "Authorization: Bearer $TOKEN" http://localhost:8080/execute -d '{...}'
```

Inline em bash:
```bash
SECRET="$JWT_SECRET"
TENANT="tenant-a"
NOW=$(date +%s); EXP=$((NOW+3600))

H=$(printf '{"alg":"HS256","typ":"JWT"}' | openssl base64 -A | tr -d '=' | tr '+/' '-_')
P=$(printf "{\"iss\":\"faas\",\"aud\":\"faas-api\",\"tenantId\":\"$TENANT\",\"iat\":$NOW,\"exp\":$EXP}" | openssl base64 -A | tr -d '=' | tr '+/' '-_')
SIG=$(printf '%s' "$H.$P" | openssl dgst -sha256 -hmac "$SECRET" -binary | openssl base64 -A | tr -d '=' | tr '+/' '-_')

TOKEN="$H.$P.$SIG"
echo "$TOKEN"
```

## Em produção

- Secret vive no `Secret` do k8s `faas-jwt` (campo `secret`) — sealed-secrets,
  external-secrets ou Vault.
- LB e emissor recebem o mesmo Secret via `valueFrom.secretKeyRef`.
- Rotação: emite duplo-aceite (`JWT_SECRET_PREVIOUS` + `JWT_SECRET_CURRENT`)
  durante a janela de transição. Hoje o jwt.js só aceita um secret — adicionar
  segundo slot é diff de ~10 linhas.
