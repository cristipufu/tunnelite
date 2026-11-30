FROM caddy:2-builder AS builder
RUN xcaddy build --with github.com/caddy-dns/cloudflare

FROM caddy:2
COPY --from=builder /usr/bin/caddy /usr/bin/caddy
LABEL org.opencontainers.image.source="https://github.com/cristipufu/tunnelite" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.description="Caddy build for Tunnelite with the Cloudflare DNS module"
