English | [简体中文](../../zh-CN/dotrack-plugin-mirror/中继部署.md)

# Self-Hosted Go Relay (`dotrack-plugin-mirror-relay`)

Lightweight Go WebSocket relay server for [Dotrack Mirror](quickstart.md) (source in `relays/dotrack-plugin-mirror-relay/`), implementing the [`mirror-v1`](../../../../protocol/mirror-v1/SPEC.md) binary frame protocol.

- **Minimal footprint**: Single static binary with only one third-party dependency (`github.com/coder/websocket`).
- **Zero-trust passthrough**: Agents authenticate with Ed25519 challenge-response (`agents.json` Schema v2 stores public keys and fingerprints only); the relay never persists device tokens or secrets and relays `--e2ee` frames blindly as ciphertext.
- **Explicit transport security**: Startup requires exactly one mutually exclusive mode—direct TLS (`--tls-cert` + `--tls-key`), TLS-terminating reverse proxy (`--trusted-proxy --public-origin https://...`), or explicit local/LAN `--allow-insecure-http`.

> **Note**: GitHub Actions does not publish prebuilt relay binaries or container images. Build the binary or Docker image directly from this directory.

## 1. Build from Source or Docker

Requires Go 1.24+ (Dockerfiles use `golang:1.25-alpine` and runtime `alpine:3.21` as non-root user `relay`, UID `10001`).

```bash
# Test and build a native binary
cd relays/dotrack-plugin-mirror-relay
go vet ./...
go test -race -count=1 ./...
go build -trimpath -o dotrack-plugin-mirror-relay ./cmd/dotrack-plugin-mirror-relay
```

Cross-compile 5-platform binaries + `checksums.txt` from the repository root:

```bash
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
```

Build a Docker image from the repository root (use `Dockerfile.cn` for China mainland mirrors):

```bash
docker build -f relays/dotrack-plugin-mirror-relay/Dockerfile \
  --build-arg VERSION=0.1.0 \
  -t dotrack-plugin-mirror-relay:0.1.0 \
  relays/dotrack-plugin-mirror-relay

# Multi-arch image
docker buildx build --platform linux/amd64,linux/arm64 \
  --build-arg VERSION=0.1.0 \
  -f relays/dotrack-plugin-mirror-relay/Dockerfile \
  -t dotrack-plugin-mirror-relay:0.1.0 \
  relays/dotrack-plugin-mirror-relay
```

## 2. Deployment Modes

`dotrack-plugin-mirror-relay serve` refuses to start unless **exactly one** mode is enabled:

| Mode | `/healthz` `mode` | When to Use | Required Flags |
| --- | --- | --- | --- |
| Trusted Reverse Proxy | `trusted_proxy` | Behind Nginx / Caddy / Traefik (Recommended) | `--trusted-proxy` + `--public-origin https://...` (set `--trusted-proxy-cidrs` in production) |
| Direct TLS | `direct_tls` | Relay terminates TLS directly | `--tls-cert <pem>` + `--tls-key <pem>` |
| Plain HTTP | `http` | Localhost or isolated trusted LAN testing only | `--allow-insecure-http` |

### Mode 1: Behind a TLS Reverse Proxy (Recommended)

The image runs as non-root user `relay` (UID `10001`) with default `CMD ["serve", "--agents-file", "/var/lib/dotrack-plugin-mirror-relay/agents.json"]`. Grant ownership on the host mount before starting:

```bash
mkdir -p /srv/dotrack-plugin-mirror-relay
chown -R 10001:10001 /srv/dotrack-plugin-mirror-relay

docker run -d --name mirror-relay --restart unless-stopped \
  -p 127.0.0.1:8443:8443 \
  -v /srv/dotrack-plugin-mirror-relay:/var/lib/dotrack-plugin-mirror-relay \
  -e MIRROR_RELAY_LISTEN=:8443 \
  -e MIRROR_RELAY_TRUSTED_PROXY=true \
  -e MIRROR_RELAY_PUBLIC_ORIGIN=https://relay.example.com \
  -e MIRROR_RELAY_TRUSTED_PROXY_CIDRS=127.0.0.1/32,172.16.0.0/12 \
  -e MIRROR_RELAY_AUTO_REGISTER=false \
  -e MIRROR_RELAY_API_TOKEN="replace_with_strong_token" \
  dotrack-plugin-mirror-relay:0.1.0
```

When `--trusted-proxy-cidrs` is set, only peers inside those CIDRs carrying `X-Forwarded-Proto: https` (or `wss`) are accepted (except `/healthz`), and real client IPs are extracted from `X-Real-IP` / `X-Forwarded-For` for rate limiting. **If `--trusted-proxy-cidrs` is omitted**, forwarded headers from any connecting peer are trusted—always bind to a private interface (such as `127.0.0.1:8443`) and set `--trusted-proxy-cidrs` in production.

**Nginx snippet** (WebSocket upgrade headers + `proxy_buffering off` + long read/send timeouts are required):

```nginx
location / {
    proxy_pass http://127.0.0.1:8443;
    proxy_http_version 1.1;
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto https;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_buffering off;
    proxy_read_timeout 3600s;
    proxy_send_timeout 3600s;
}
```

**Caddy snippet**:

```caddy
relay.example.com {
    reverse_proxy 127.0.0.1:8443 {
        header_up X-Forwarded-Proto https
        flush_interval -1
    }
}
```

### Mode 2: Direct TLS

```bash
./dotrack-plugin-mirror-relay serve \
  --listen :8443 \
  --public-origin https://relay.example.com \
  --tls-cert /etc/mirror-relay/fullchain.pem \
  --tls-key /etc/mirror-relay/privkey.pem \
  --agents-file /var/lib/dotrack-plugin-mirror-relay/agents.json \
  --auto-register=false \
  --api-token "$MIRROR_RELAY_API_TOKEN"
```

### Mode 3: Local / Isolated LAN Testing Only

```bash
./dotrack-plugin-mirror-relay serve \
  --listen 127.0.0.1:18080 \
  --allow-insecure-http \
  --agents-file ./agents.json
```

### Verify Health & Point Agents to the Relay

```bash
curl -fsS https://relay.example.com/healthz
# Expected: {"status":"ok","mode":"trusted_proxy",...}
```

> **Note**: If you started the relay with `--auto-register=false` as shown above, first pre-register your agent's public key via `agent add` (Section 3) and restart the relay before running `dotrack mirror up`. Omit `--auto-register=false` if you prefer TOFU auto-registration (`true` by default).

Then configure your agent hosts once:

```bash
dotrack config set mirror:relayUrl https://relay.example.com --base
dotrack mirror up
```

## 3. Agent Public Key Registry (`agents.json` Schema v2)

`agents.json` (Schema `"version": 2`, atomic write, Unix `0600`) stores only Ed25519 public keys, device IDs, and fingerprints. Legacy Schema v1 files are rejected at startup.

- By default `--auto-register=true` uses TOFU (binds an agent's Ed25519 public key on first verified handshake up to `--max-agents`, blocking key hijacking afterward).
- For public production relays, set `--auto-register=false` and pre-register trusted agents explicitly:

```bash
# 1. On the agent host, inspect its Ed25519 deviceId and publicKey
dotrack mirror device init
dotrack mirror device show --output json

# 2. On the relay host, pre-register the agent public key
dotrack-plugin-mirror-relay agent add \
  --agents-file /var/lib/dotrack-plugin-mirror-relay/agents.json \
  --id build-linux-01 \
  --device-id build-linux-01-a3f9c2 \
  --public-key <ed25519-public-key-base64url>

# List registered agents and fingerprints
dotrack-plugin-mirror-relay agent list \
  --agents-file /var/lib/dotrack-plugin-mirror-relay/agents.json --json

# Rotate an active agent's public key (invalidates the old key immediately)
dotrack-plugin-mirror-relay agent rotate \
  --agents-file /var/lib/dotrack-plugin-mirror-relay/agents.json \
  --id build-linux-01 \
  --device-id build-linux-01-a3f9c2 \
  --public-key <new-ed25519-public-key-base64url>

# Permanently revoke an agent (never re-registered even if --auto-register=true)
dotrack-plugin-mirror-relay agent revoke \
  --agents-file /var/lib/dotrack-plugin-mirror-relay/agents.json \
  --id build-linux-01
```

> **Applying registry edits**: The relay loads `agents.json` on startup. Restart the relay after running `agent add`, `rotate`, or `revoke` (for Docker: run `docker exec mirror-relay dotrack-plugin-mirror-relay agent add ...` followed by `docker restart mirror-relay`).

## 4. Configuration Reference

Precedence (highest → lowest): **CLI flag** > **environment variable** > **`--config` JSON file** > **built-in default**.

| CLI Flag | Environment Variable | Default / Limit | Description |
| --- | --- | --- | --- |
| `--config` | — | — | Path to optional JSON config file |
| `--listen` | `MIRROR_RELAY_LISTEN` | `:8443` | Listen address (`127.0.0.1:0` supported for ephemeral port) |
| `--public-origin` | `MIRROR_RELAY_PUBLIC_ORIGIN` | — | Bare origin (e.g. `https://relay.example.com`; required for `--trusted-proxy`) |
| `--agents-file` | `MIRROR_RELAY_AGENTS_FILE` | `./agents.json` | Schema v2 Ed25519 agent registry path |
| `--api-token` | `MIRROR_RELAY_API_TOKEN` | — | Optional Bearer token for `GET /v1/agents` and `GET /v1/agents/{agentId}` (registered agents can also self-sign with `X-Mirror-*` Ed25519 headers) |
| `--tls-cert` / `--tls-key` | `MIRROR_RELAY_TLS_CERT` / `MIRROR_RELAY_TLS_KEY` | — | Direct TLS certificate and key file paths |
| `--trusted-proxy` | `MIRROR_RELAY_TRUSTED_PROXY` | `false` | Trust TLS termination from upstream reverse proxy |
| `--trusted-proxy-cidrs` | `MIRROR_RELAY_TRUSTED_PROXY_CIDRS` | — | Comma-separated proxy IPs/CIDRs allowed to supply forwarded headers |
| `--allow-insecure-http` | `MIRROR_RELAY_ALLOW_INSECURE_HTTP` | `false` | Explicit opt-in for plain HTTP/WS (local/LAN testing only) |
| `--auto-register` | `MIRROR_RELAY_AUTO_REGISTER` | `true` | Auto-register new agents on first verified connect (TOFU) |
| `--max-agents` | `MIRROR_RELAY_MAX_AGENTS` | `128` | Maximum active registered agents |
| `--max-concurrent-streams` | `MIRROR_RELAY_MAX_CONCURRENT_STREAMS` | `64` | Maximum concurrent streams per agent tunnel |
| `--max-transfer-streams` | `MIRROR_RELAY_MAX_TRANSFER_STREAMS` | `8` (`<= max-concurrent-streams`) | Maximum concurrent file transfer streams on the relay |
| `--heartbeat-interval` / `--heartbeat-timeout` | — | `20s` / `10s` | Tunnel heartbeat interval and timeout (flag or JSON config) |
| `--pairing-ttl` | `MIRROR_RELAY_PAIRING_TTL` | `120s` (max `180s`) | Pairing ticket TTL (startup rejects values `> 180s`) |
| `--claim-memory-ttl` | `MIRROR_RELAY_CLAIM_MEMORY_TTL` | `60s` | Retention window in memory for completed pairing decisions |
| `--pair-rate-limit` | `MIRROR_RELAY_PAIR_RATE_LIMIT_PER_MINUTE` | `10` | Per-client-IP limit per minute for pairing/auth/job control requests (`429` + `Retry-After: 30`) |
| `--pair-max-pending` | `MIRROR_RELAY_PAIR_MAX_PENDING_PER_AGENT` | `5` (global `256`) | Maximum pending pairing requests per target agent |

## 5. HTTP & WebSocket Endpoints

Full wire details are specified in [`protocol/mirror-v1/SPEC.md`](../../../../protocol/mirror-v1/SPEC.md).

| Endpoint | Method / Protocol | Purpose |
| --- | --- | --- |
| `/healthz` | `GET` / `HEAD` | Unauthenticated health check (`status`, `mode`, version) |
| `/v1/agents` | `GET` | List online agents (`?tag=<tag>` filter); Bearer token or registered agent `X-Mirror-*` Ed25519 signature |
| `/v1/agents/{agentId}` | `GET` | Online agent details and declared capabilities (same dual-mode auth) |
| `/tunnel/v1` | `GET` (WSS) | Agent outbound tunnel with 3-step Ed25519 challenge-response and monotonic `generation` replacement |
| `/exec/v1` | `GET` (WSS) | Multiplexed command execution, native file/directory streaming, and end-to-end `PING` |
| `/v1/pairings` | `POST` | Create a pairing ticket and forward `PAIR_REQUEST` to target online agent |
| `/v1/pairings/{requestId}` | `GET` | Poll pairing decision (`X-Mirror-Claim-Secret` constant-time auth) |
| `/v1/auth/challenge`, `/v1/auth/exchange`, `/v1/auth/revoke` | `POST` | Stateless passthrough for Ed25519 device auth and signed controller self-revocation |
| `/v1/jobs` | `POST` | Rate-limited passthrough for `JOB_CONTROL` (`list`/`status`/`logs`/`cancel`) |

## Related Documentation

- [End-to-End Quick Start](quickstart.md)
- [Advanced, Security & Operations](advanced.md)
- [Command Reference & Troubleshooting](reference-and-troubleshooting.md)
- [Wire Protocol Specification (`mirror-v1`)](../../../../protocol/mirror-v1/SPEC.md)
