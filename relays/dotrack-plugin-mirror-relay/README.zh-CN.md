[English](README.md) | 简体中文

# dotrack-plugin-mirror-relay

面向 [`dotrack-plugin-mirror`](../../plugins/Dotrack.Plugin.Mirror/README.zh-CN.md) 的轻量 Go WebSocket 中继服务，实现 [`mirror-v1`](../../protocol/mirror-v1/SPEC.zh-CN.md) 二进制帧协议。

- **极致轻量**：静态单二进制，全仓库仅依赖 `github.com/coder/websocket` 一个第三方库。
- **零信任架构**：被控机基于 Ed25519 挑战应答鉴权（`agents.json` Schema v2 仅存公钥与指纹）；开启端到端加密（`--e2ee`）后中继仅盲转发密文。
- **默认强制安全**：启动时必须三选一显式声明部署模式——直连 TLS（`--tls-cert` + `--tls-key`）、反向代理 TLS 终结（`--trusted-proxy --public-origin https://...`），或仅限本机/内网测试的 `--allow-insecure-http`。

## 源码构建

环境要求：Go 1.25+。

```bash
cd relays/dotrack-plugin-mirror-relay
go vet ./...
go test -race -count=1 ./...
go build -trimpath -o dotrack-plugin-mirror-relay ./cmd/dotrack-plugin-mirror-relay
```

也可在仓库根目录一键交叉编译多平台二进制并生成 `checksums.txt`：

```bash
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
```

## Docker 构建与运行

```bash
# 在仓库根目录构建镜像（中国大陆环境可改用 Dockerfile.cn）
docker build -f relays/dotrack-plugin-mirror-relay/Dockerfile \
  --build-arg VERSION=0.1.0 \
  -t dotrack-plugin-mirror-relay:0.1.0 \
  relays/dotrack-plugin-mirror-relay
```

### 模式 1：反向代理 TLS 终结后运行（推荐：Caddy / Nginx / Traefik）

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

请确保反向代理放行 WebSocket 升级头（`Upgrade`、`Connection`）并透传 `X-Forwarded-Proto: https` 与 `X-Forwarded-For`，读写超时配置大于心跳周期（建议 `>= 120s`）。

### 模式 2：直连 TLS

```bash
./dotrack-plugin-mirror-relay serve \
  --listen :8443 \
  --public-origin https://relay.example.com \
  --tls-cert /etc/certs/fullchain.pem \
  --tls-key /etc/certs/privkey.pem \
  --agents-file /var/lib/dotrack-plugin-mirror-relay/agents.json
```

### 模式 3：仅本机 / 隔离内网测试

```bash
./dotrack-plugin-mirror-relay serve \
  --listen 127.0.0.1:18080 \
  --allow-insecure-http \
  --agents-file ./agents.json
```

## 健康检查与接入客户端

```bash
curl -fsS https://relay.example.com/healthz
# 预期返回：{"status":"ok","mode":"trusted_proxy",...}
```

随后在被控机一次性配置中继地址即可上线：

```bash
dotrack config set mirror:relayUrl https://relay.example.com --base
dotrack mirror up
```

## 常用环境变量

| 变量名 | 默认值 | 说明 |
| --- | --- | --- |
| `MIRROR_RELAY_LISTEN` | `:8443` | 监听地址 |
| `MIRROR_RELAY_PUBLIC_ORIGIN` | — | 对外访问根源（如 `https://relay.example.com`；`--trusted-proxy` 必填） |
| `MIRROR_RELAY_AGENTS_FILE` | `./agents.json` | Schema v2 Ed25519 节点注册表路径 |
| `MIRROR_RELAY_TRUSTED_PROXY` | `false` | 信任前置反向代理终结 TLS |
| `MIRROR_RELAY_TRUSTED_PROXY_CIDRS` | — | 允许透传转发头的代理 IP/CIDR 列表（逗号分隔） |
| `MIRROR_RELAY_TLS_CERT` / `MIRROR_RELAY_TLS_KEY` | — | 直连 TLS 证书与私钥路径 |
| `MIRROR_RELAY_ALLOW_INSECURE_HTTP` | `false` | 显式允许明文 HTTP/WS（仅限本机或隔离内网测试） |
| `MIRROR_RELAY_API_TOKEN` | — | 可选 Bearer 令牌，用于保护 `/api/v1/targets` 等管理接口 |
| `MIRROR_RELAY_AUTO_REGISTER` | `true` | 允许被控机首次连接自动登记 Ed25519 公钥（设 `false` 仅允许预登记） |
| `MIRROR_RELAY_MAX_AGENTS` | `128` | 最大登记/并发被控机数 |
| `MIRROR_RELAY_PAIR_RATE_LIMIT_PER_MINUTE` | `20` | 单客户端 IP 每分钟配对限流次数 |

完整生产加固、Nginx/Caddy 反向代理配置与 `agents.json` 运维请参阅 [docs/guides/mirror-usage.zh-CN.md](../../docs/guides/mirror-usage.zh-CN.md)。
