# nginx + njs + ngx_otel_module.
# - njs: validar JWT (HS256) no LB antes do rate limit por tenant.
# - ngx_otel_module: emite spans OTLP (gRPC) pro Tempo. Necessário pra ver o
#   tempo do LB no trace (rate limit, JWT verify, proxy upstream).
#
# Base: Debian (bookworm) em vez de Alpine — abseil/musl tem incompatibilidades
# conhecidas (off64_t missing), e o tempo de build é menor. Custo: ~80 MB extra.

FROM nginx:1.27-bookworm AS otel-build

RUN apt-get update && apt-get install -y --no-install-recommends \
    curl ca-certificates git build-essential cmake pkg-config \
    libpcre2-dev zlib1g-dev libssl-dev \
    libc-ares-dev libre2-dev \
 && rm -rf /var/lib/apt/lists/*

RUN NGINX_VER=$(nginx -v 2>&1 | sed 's|.*nginx/||') \
 && echo "Building nginx-otel for nginx $NGINX_VER" \
 && curl -fsSL "https://nginx.org/download/nginx-${NGINX_VER}.tar.gz" \
    | tar xz -C /tmp \
 && mv /tmp/nginx-${NGINX_VER} /tmp/nginx \
 && curl -fsSL "https://github.com/nginxinc/nginx-otel/archive/refs/heads/main.tar.gz" \
    | tar xz -C /tmp \
 && mv /tmp/nginx-otel-main /tmp/nginx-otel

WORKDIR /tmp/nginx
RUN ./configure --with-compat --add-dynamic-module=/tmp/nginx-otel \
 && make -j$(nproc) modules

# ── Final image (Debian também — mesma libc) ────────────────────────────────
FROM nginx:1.27-bookworm

RUN apt-get update && apt-get install -y --no-install-recommends \
    nginx-module-njs \
    libc-ares2 libre2-9 \
 && rm -rf /var/lib/apt/lists/*

COPY --from=otel-build /tmp/nginx/objs/ngx_otel_module.so /usr/lib/nginx/modules/

COPY api-lb.conf /etc/nginx/nginx.conf
COPY jwt.js      /etc/nginx/jwt.js

# nginx master normalmente roda root pra bindar :80/:443. Como aqui escutamos
# :8080 (unprivileged), podemos rodar full non-root.
RUN chown -R nginx:nginx /var/cache/nginx /var/log/nginx /etc/nginx \
 && touch /var/run/nginx.pid && chown nginx:nginx /var/run/nginx.pid
USER nginx
