# tunnelite-helm

One Tunnelite relay pod. Caddy runs in the same pod and dials the relay on localhost, so the relay port is not a Service. The chart is published to `oci://ghcr.io/cristipufu/tunnelite-helm` from release tags.

Wildcard DNS for the domain and `*.domain` must point at the Service before certificates can be used. The Cloudflare token is the DNS-01 credential for the included Caddy build.

```bash
kubectl create secret generic tunnelite-dns --from-literal=CLOUDFLARE_API_TOKEN="$TOKEN"
helm install tunnelite oci://ghcr.io/cristipufu/tunnelite-helm --version 1.2.3 \
  --set domain=tunnel.example.com \
  --set email=you@example.com \
  --set cloudflare.existingSecret=tunnelite-dns
```

Replace `1.2.3` with a published release. The pod count is fixed at one: tunnels live in that process.

The Packages workflow publishes on a `v*` tag. The first push creates the GitHub packages, and a user-owned registry keeps them private until you mark `tunnelite`, `tunnelite-caddy`, and `tunnelite-helm` public in the repository package settings.
