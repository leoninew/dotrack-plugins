English | [简体中文](README.zh-CN.md)

# dotrack-plugin-mirror-relay

Lightweight Go WebSocket relay server for [`dotrack-plugin-mirror`](../../plugins/Dotrack.Plugin.Mirror/README.md), implementing the [`mirror-v1`](../../protocol/mirror-v1/SPEC.md) binary frame protocol.

- **Minimal footprint**: Single static binary with only one third-party dependency (`github.com/coder/websocket`).
- **Zero-trust design**: Agents authenticate with Ed25519 challenge-response (`agents.json` Schema v2 stores public keys and fingerprints only); end-to-end encrypted (`--e2ee`) traffic is relayed blindly as ciphertext.
- **Secure by default**: Requires an explicit deployment mode — direct TLS (`--tls-cert` + `--tls-key`), TLS-terminating reverse proxy (`--trusted-proxy --public-origin https://...`), or explicit local/LAN `--allow-insecure-http`.

## Build from Source

Requires Go 1.25+.

```bash
cd relays/dotrack-plugin-mirror-relay
go vet ./...
go test -race -count=1 ./...
go build -trimpath -o dotrack-plugin-mirror-relay ./cmd/dotrack-plugin-mirror-relay
```

Or cross-compile multi-platform binaries + `checksums.txt` from the repository root:

```bash
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
```

## Build & Run with Docker

```bash
# Build image from repository root (use Dockerfile.cn for China mainland mirrors)
docker build -f relays/dotrack-plugin-mirror-relay/Dockerfile \
  --build-arg VERSION=0.1.0 \
  -t dotrack-plugin-mirror-relay:0.1.0 \
  relays/dotrack-plugin-mirror-relay
```

### Mode 1: Behind a TLS Reverse Proxy (Recommended: Caddy / Nginx / Traefik)

```bash
docker run -d --name mirror-relay --restart unless-stopped \
  -p 127.0.0.1:8443:8443 \
  -v mirror-relay-data:/var/lib/dotrack-plugin-mirror-relay \
  -e MIRROR_RELAY_LISTEN=:8443 \
  -e MIRROR_RELAY_TRUSTED_PROXY=true \
  -e MIRROR_RELAY_PUBLIC_ORIGIN=https://relay.example.com \
  -e MIRROR_RELAY_TRUSTED_PROXY_CIDRS=127.0.0.1/32,172.16.0.0/12 \
  dotrack-plugin-mirror-relay:0.1.0
```

Ensure your reverse proxy forwards WebSocket upgrades (`Upgrade`, `Connection`) and `X-Forwarded-Proto: https` / `X-Forwarded-For`, with read/write timeouts above the heartbeat interval (e.g. `>= 120s`).

### Mode 2: Direct TLS

```bash
./dotrack-plugin-mirror-relay serve \
  --listen :8443 \
  --public-origin https://relay.example.com \
  --tls-cert /etc/certs/fullchain.pem \
  --tls-key /etc/certs/privkey.pem \
  --agents-file /var/lib/dotrack-plugin-mirror-relay/agents.json
```

### Mode 3: Local / Isolated LAN Testing Only

```bash
./dotrack-plugin-mirror-relay serve \
  --listen 127.0.0.1:18080 \
  --allow-insecure-http \
  --agents-file ./agents.json
```

## Verify Health & Connect Clients

```bash
curl -fsS https://relay.example.com/healthz
# Expected: {"status":"ok","mode":"trusted_proxy",...}
```

Then configure your agent hosts once:

```bash
dotrack config set mirror:relayUrl https://relay.example.com --base
dotrack mirror up
```

## Key Environment Variables

| Variable | Default | Description |
| --- | --- | --- |
| `MIRROR_RELAY_LISTEN` | `:8443` | Listen address |
| `MIRROR_RELAY_PUBLIC_ORIGIN` | — | Bare public origin (e.g. `https://relay.example.com`; required for `--trusted-proxy`) |
| `MIRROR_RELAY_AGENTS_FILE` | `./agents.json` | Schema v2 Ed25519 agent registry path |
| `MIRROR_RELAY_TRUSTED_PROXY` | `false` | Trust TLS termination from upstream reverse proxy |
| `MIRROR_RELAY_TRUSTED_PROXY_CIDRS` | — | Comma-separated proxy IPs/CIDRs allowed to supply forwarded headers |
| `MIRROR_RELAY_TLS_CERT` / `MIRROR_RELAY_TLS_KEY` | — | Direct TLS certificate and key file paths |
| `MIRROR_RELAY_ALLOW_INSECURE_HTTP` | `false` | Explicit opt-in for plain HTTP/WS (local/LAN testing only) |
| `MIRROR_RELAY_API_TOKEN` | — | Optional Bearer token required for `/api/v1/targets` & management endpoints |
| `MIRROR_RELAY_AUTO_REGISTER` | `true` | Allow agents to auto-register Ed25519 keys on first connect (`false` for strict pre-registration) |
| `MIRROR_RELAY_MAX_AGENTS` | `128` | Maximum registered/concurrent agents |
| `MIRROR_RELAY_PAIR_RATE_LIMIT_PER_MINUTE` | `20` | Pairing attempt rate limit per client IP per minute |

For full production hardening, Nginx/Caddy snippets, and `agents.json` management, see [docs/guides/mirror-usage.md](../../docs/guides/mirror-usage.md).
