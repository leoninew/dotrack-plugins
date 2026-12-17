# DotRack Mirror 使用与运维指南

本指南涵盖 `DotRack.Plugin.Mirror`（顶层命令 `dotrack mirror`）与轻量 Go 中继 `mirror-relay` 的本地快速上手、零信任双端设备认证与配对、生产部署、凭据管理、`mirror exec` 用法细节以及构建测试流程。

## 1. 前置条件

- 已安装 `DotRack` 宿主（`v0.0.2+` / `HostApiVersion 0.2`，`.NET 8` 或 `.NET 10`）及 `DotRack.Plugin.Mirror` 插件。
- 目标机器（环境 A）可主动出站访问中继的 HTTPS/WSS（或局域网 HTTP/WS）端口，无需开放入站端口。
- 标识符格式约束：
  - `agentId`：`^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`（2–64 位，字母或数字开头，允许 `.`、`_`、`-`）；
  - `clientDeviceId`：`^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$`（4–64 位，默认自动生成 `dev-<16位小写hex>`）。

## 2. 快速上手（局域网明文模式，5 分钟跑通）

明文模式仅适用于本机或受信任局域网测试，必须显式传入 `--allow-insecure-http`。以下示例使用**零信任设备配对（默认推荐）**在局域网内跑通完整链路。

### 步骤 1：启动本地中继

```bash
# 首次运行如未缓存对应平台二进制，会自动从 GitHub Releases 下载并校验 SHA-256；
# 离线或本地开发可通过 --binary 指定已编译的 mirror-relay 可执行文件。
dotrack mirror relay start \
  --listen 127.0.0.1:8080 \
  --allow-insecure-http \
  --api-token "relay_api_token_local_demo_01"
```

另开终端验证中继健康状态：

```bash
dotrack mirror relay status -r http://127.0.0.1:8080
```

### 步骤 2：环境 A 配置节点密钥并启动 Agent

不要将凭据写入 `config.json`，统一使用 `dotrack mirror auth set` 写入 `ISecretStore`（作用域 `dotrack.mirror`）。无桌面密钥环的 Headless Linux 主机需追加 `--allow-cleartext-fallback`（落盘为 `0600` 文件）。

```bash
# 环境 A：配置节点接入密钥（TOFU 自动注册要求长度 >= 16）
printf '%s' 'sec_demo_agent_secret_0123456789' | \
  dotrack mirror auth set agent-secret -a dev-box-01 --token-stdin

# 环境 A：启动 Agent（默认 --auth-mode auto，无需 caller-token 但保持 fail-closed）
dotrack mirror agent \
  -r http://127.0.0.1:8080 \
  -a dev-box-01 \
  --workdir /workspace
```

### 步骤 3：环境 B 首次配对并在环境 A 确认

```bash
# 环境 B：发起配对（未初始化设备身份时自动生成 Ed25519 密钥对，并输出 6 位确认码与指纹）
dotrack mirror pair -r http://127.0.0.1:8080 -t dev-box-01 --label laptop-leon
```

```bash
# 环境 A（另开终端）：查看待审批请求并按 6 位确认码（或 pair_<hex>）批准
dotrack mirror trust pending
dotrack mirror trust approve <6位确认码>
```

### 步骤 4：环境 B 查询、探测并免确认执行远端命令

```bash
# 配置中继查询令牌（仅 targets 查询需要；也可复用有效 agent-secret）
printf '%s' 'relay_api_token_local_demo_01' | \
  dotrack mirror auth set relay-api-token --token-stdin

# 查看在线节点与端到端 RTT 探测
dotrack mirror targets -r http://127.0.0.1:8080
dotrack mirror ping dev-box-01 -r http://127.0.0.1:8080

# 透明执行远端命令（自动静默走 Ed25519 challenge-exchange 获取短期令牌并缓存复用）
dotrack mirror exec -r http://127.0.0.1:8080 -t dev-box-01 -- git status --short
```

可在 DotRack 配置中设置非机密默认值以省略 `-r` 与 `-t`：
- `mirror:relayUrl`：默认中继基址（如 `https://relay.example.com`）
- `mirror:defaultTarget`：默认目标 `agentId`（如 `dev-box-01`）

## 3. 零信任双端设备认证与配对（阶段 2）

阶段 2 基于 RFC 8032 Ed25519 签名实现调用端（环境 B）与受控节点（环境 A）的端到端设备信任。中继仅负责限流与协议透传，无法伪造签名，也不持久化短期会话令牌。

### 3.1 本地设备身份管理（`mirror device`）

- 私钥种子（32 字节 raw base64url）**仅**保存在 `ISecretStore`（作用域 `dotrack.mirror`，键名 `device-private-key`），绝不写入普通 JSON 文件或输出到终端。
- 公开元数据（`deviceId`、`label`、`keyAlgorithm: "ed25519"`、`publicKey`、16 位小写十六进制 `fingerprint`）以原子方式持久化在 `<DataDir>/mirror/device.json`。

```bash
# 显式初始化本地设备身份（可选自定义 --id / --label；--force 强制重新生成 ID 与密钥对）
dotrack mirror device init --id dev-laptop-01 --label "Leon Laptop"

# Headless Linux 无桌面密钥环时显式允许 0600 文件回退
dotrack mirror device init --allow-cleartext-fallback

# 查看公开设备信息与指纹（支持 --output json，绝不打印私钥）
dotrack mirror device show

# 轮换密钥对（保留原 deviceId，自动清理 ISecretStore 中全部 device-grant-token:* 缓存）
dotrack mirror device rotate --label "Leon Laptop (2026)"
```

> 注意：执行 `mirror device rotate` 或 `mirror device init --force` 后，本地已缓存的短期设备授权令牌会自动清除，需使用 `dotrack mirror pair` 与目标节点重新配对。

### 3.2 首次 6 位确认码配对（`mirror pair` 与 `mirror trust`）

1. 环境 A 启动 `dotrack mirror agent -r <relay> -a <agentId>`（默认 `--auth-mode auto` 无需预共享 `callerToken`，未授权请求仍按 fail-closed 拒绝）。
2. 环境 B 执行配对请求（确认码、设备 ID、指纹及操作提示写入 `stderr`，`--output json` 时 `stdout` 保持纯净 JSON）：

```bash
dotrack mirror pair \
  -r https://relay.example.com \
  -t build-linux-01 \
  --label "Leon Laptop" \
  --timeout 120
```

3. 环境 A 核对 6 位确认码与 16 位公钥指纹后批准或拒绝：

```bash
# 查看待审批队列（可选 --include-expired）
dotrack mirror trust pending

# 按 6 位确认码或 pair_<32hex> 请求 ID 批准
dotrack mirror trust approve 482913

# 或拒绝并附带原因
dotrack mirror trust reject 482913 --reason "unexpected device"
```

4. 批准后，环境 A 将该设备持久化至 `<DataDir>/mirror/trusted-devices.json`（含 `grantId`），环境 B 将配对记录保存至 `<DataDir>/mirror/paired-targets.json`。

### 3.3 后续免确认静默执行与令牌自动刷新

配对完成后，环境 B 每次执行 `dotrack mirror exec -t <agentId> -- <cmd...>` 无需再次人工确认：

1. 插件优先从 `ISecretStore` 键 `device-grant-token:<agentId>` 读取缓存的短期绑定令牌（`mdt_...`，默认 TTL 10 分钟）；
2. 若本地无缓存、令牌已过期或目标 Agent 重启导致旧令牌失效，插件自动静默调用中继 `POST /v1/auth/challenge` 获取一次性 `nonce`（30 秒 TTL）→ 本地使用 Ed25519 私钥签名 → 调用 `POST /v1/auth/exchange` 换取新短期令牌，写入 `ISecretStore` 并自动重试一次执行；
3. 若目标节点已撤销该设备（`device_revoked`）或未信任（`device_not_trusted`），插件立即清理本地缓存令牌并以退出码 `255` 失败返回。

### 3.4 在线与离线撤销（`mirror trust list` / `revoke`）

```bash
# 查看已信任设备（默认仅活跃设备；加 --include-revoked 显示已撤销记录）
dotrack mirror trust list
dotrack mirror trust list --include-revoked --output json

# 按 clientDeviceId 或 grantId (grt_...) 撤销授权
dotrack mirror trust revoke dev-laptop-01
# 或
dotrack mirror trust revoke grt_0123456789abcdef
```

- **在线即时生效**：Agent 运行中会持续感知 `<DataDir>/mirror/revocations.json` 撤销事件，立刻本地终止所有关联该 `grantId` 的活跃子进程树，同时通过高优先级控制帧向中继发送 `GRANT_REVOKED`；中继立即中止所有绑定该 `grantId` 的在途 `/exec/v1` 执行流（向调用端发送 `STREAM_RESET("device_revoked")`）并回发 `GRANT_REVOKED_ACK { grantId, closedStreams }`，不影响同一隧道上其他受信任设备的活跃流。
- **离线持久化生效**：即使撤销时 Agent 未运行，撤销状态已原子落盘至 `<DataDir>/mirror/trusted-devices.json`；Agent 后续启动或收到新挑战/执行请求时即刻拒绝（`device_revoked`）。

### 3.5 `--auth-mode` 认证模式与阶段 1 向后兼容

`mirror agent` 与 `mirror exec` 均提供 `--auth-mode auto|device|token`（默认 `auto`），精确行为差异如下：

| `--auth-mode` | `dotrack mirror agent`（受控端 A） | `dotrack mirror exec`（调用端 B） |
| --- | --- | --- |
| `auto`（默认） | 同时支持阶段 2 设备鉴权与阶段 1 `callerToken`（若已配置）；未配 `callerToken` 时仍可启动但 fail-closed（仅放行受信任设备；传 `--allow-no-caller-token` 才允许匿名） | 本地存在设备身份且目标已配对（或未配置 `callerToken`）时自动使用设备鉴权；否则回退使用 `callerToken` |
| `device` | 严格仅允许阶段 2 Ed25519 设备鉴权，忽略 `callerToken`；**禁止**与 `--allow-no-caller-token` 组合（退出码 `2`） | 强制使用阶段 2 设备鉴权；未初始化设备身份直接返回 `device_not_trusted`（退出码 `255`） |
| `token` | 仅使用阶段 1 `callerToken`（未配置且未传 `--allow-no-caller-token` 时拒绝启动，退出码 `2`） | 强制使用阶段 1 `callerToken` |

## 4. 生产部署三模式与节点管理

`mirror-relay serve` 强制在以下三种部署模式中**互斥三选一**；未指定任何模式或同时启用多种模式会直接拒绝启动。

| 模式 | `GET /healthz` `mode` | 适用场景 | 必需参数 |
| --- | --- | --- | --- |
| 直连 TLS | `direct_tls` | 公网裸机直连终止 TLS | `--tls-cert <pem>` + `--tls-key <pem>` |
| 可信反代 | `trusted_proxy` | Nginx / Caddy / Traefik 终止 TLS | `--trusted-proxy` + `--public-origin https://...`（推荐配 `--trusted-proxy-cidrs`） |
| 显式明文 | `http` | 本机联调或受信任局域网 | `--allow-insecure-http` |

### 模式 A：直连 TLS

```bash
mirror-relay serve \
  --listen :8443 \
  --tls-cert /etc/mirror-relay/fullchain.pem \
  --tls-key /etc/mirror-relay/privkey.pem \
  --agents-file /var/lib/mirror-relay/agents.json \
  --auto-register=false \
  --api-token "$MIRROR_RELAY_API_TOKEN"
```

### 模式 B：反向代理终止 TLS（`--trusted-proxy`）

配置 `--trusted-proxy-cidrs` 后，中继仅放行来自白名单代理且携带 `X-Forwarded-Proto: https`（或 `wss`）的流量（`/healthz` 例外，方便本机探活），并从 `X-Real-IP`/`X-Forwarded-For` 提取真实客户端 IP 用于配对与认证限流。

```bash
mirror-relay serve \
  --listen 127.0.0.1:8443 \
  --trusted-proxy \
  --public-origin https://relay.example.com \
  --trusted-proxy-cidrs 127.0.0.1,10.0.0.0/8 \
  --agents-file /var/lib/mirror-relay/agents.json \
  --auto-register=false \
  --pairing-ttl 120s \
  --claim-memory-ttl 60s \
  --pair-rate-limit 10 \
  --pair-max-pending 5
```

Nginx 关键反代配置（必须透传 WebSocket 升级头并关闭响应缓冲）：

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

Caddy 等价配置：

```caddy
relay.example.com {
    reverse_proxy 127.0.0.1:8443 {
        header_up X-Forwarded-Proto https
        flush_interval -1
    }
}
```

### 模式 C：多架构 Docker 部署

`relays/mirror-relay/Dockerfile` 基于 `alpine:3.21` 无根用户 `relay`（UID `10001`）运行，默认工作目录 `/var/lib/mirror-relay`，暴露端口 `8443`。

```bash
# 构建多架构镜像（构建上下文为 relays/mirror-relay）
docker buildx build \
  --platform linux/amd64,linux/arm64 \
  --build-arg VERSION=0.1.0 \
  -f relays/mirror-relay/Dockerfile \
  -t ghcr.io/leoninew/mirror-relay:0.1.0 \
  relays/mirror-relay

# 在反代后以持久化卷运行
docker run -d \
  --name mirror-relay \
  --restart unless-stopped \
  -p 127.0.0.1:8443:8443 \
  -v /srv/mirror-relay:/var/lib/mirror-relay \
  -e MIRROR_RELAY_TRUSTED_PROXY=true \
  -e MIRROR_RELAY_PUBLIC_ORIGIN=https://relay.example.com \
  -e MIRROR_RELAY_TRUSTED_PROXY_CIDRS=172.16.0.0/12,10.0.0.0/8 \
  -e MIRROR_RELAY_AUTO_REGISTER=false \
  -e MIRROR_RELAY_API_TOKEN="replace_with_strong_token" \
  ghcr.io/leoninew/mirror-relay:0.1.0
```

### 中继配对/认证配置项、环境变量与 HTTP 端点

`mirror-relay serve` 配置优先级：命令行 flag > 环境变量 > `--config` JSON 文件。

| 命令行 flag | 环境变量 | 默认值 / 约束 | 说明 |
| --- | --- | --- | --- |
| `--listen` | `MIRROR_RELAY_LISTEN` | `:8443` | 监听地址（支持 `127.0.0.1:0` 随机端口，实际地址输出到启动 `slog` 日志） |
| `--public-origin` | `MIRROR_RELAY_PUBLIC_ORIGIN` | 空 | `--trusted-proxy` 模式下必填 `https://...` 裸 origin |
| `--agents-file` | `MIRROR_RELAY_AGENTS_FILE` | `./agents.json` | 节点 SHA-256 凭据库路径 |
| `--api-token` | `MIRROR_RELAY_API_TOKEN` | 空 | 保护 `GET /v1/agents` 的管理 Bearer 令牌 |
| `--tls-cert` / `--tls-key` | `MIRROR_RELAY_TLS_CERT` / `MIRROR_RELAY_TLS_KEY` | 空 | 直连 TLS 证书与私钥路径 |
| `--trusted-proxy` / `--trusted-proxy-cidrs` | `MIRROR_RELAY_TRUSTED_PROXY` / `MIRROR_RELAY_TRUSTED_PROXY_CIDRS` | `false` / 空 | 可信反向代理模式与代理 CIDR 白名单 |
| `--allow-insecure-http` | `MIRROR_RELAY_ALLOW_INSECURE_HTTP` | `false` | 局域网/本地测试显式允许明文 HTTP |
| `--auto-register` / `--max-agents` | `MIRROR_RELAY_AUTO_REGISTER` / `MIRROR_RELAY_MAX_AGENTS` | `true` / `128` | TOFU 自动注册开关与活跃节点上限 |
| `--max-concurrent-streams` | `MIRROR_RELAY_MAX_CONCURRENT_STREAMS` | `64` | 单条隧道最大并发执行流数 |
| `--pairing-ttl` | `MIRROR_RELAY_PAIRING_TTL` | `120s`（上限 `180s`） | 配对票据有效期（超过 `180s` 拒绝启动） |
| `--claim-memory-ttl` | `MIRROR_RELAY_CLAIM_MEMORY_TTL` | `60s` | 已审批/已拒绝票据在内存中的保留期（到期自动擦除） |
| `--pair-rate-limit` | `MIRROR_RELAY_PAIR_RATE_LIMIT_PER_MINUTE` | `10` | 单客户端 IP 每分钟最大配对/挑战/交换请求次数（超限 `429` + `Retry-After: 30`） |
| `--pair-max-pending` | `MIRROR_RELAY_PAIR_MAX_PENDING_PER_AGENT` | `5` | 单个目标 Agent 最大待审配对数（全局上限 `256`） |

中继暴露的 HTTP / WebSocket 端点：
- `GET /healthz`：健康检查（无需鉴权）。
- `GET /v1/agents`：在线节点查询（须携带 `Authorization: Bearer <token>`）。
- `GET /tunnel/v1`（WSS）：Agent A 主动出站隧道。
- `GET /exec/v1`（WSS）：执行命令与端到端 `PING` 探针。
- `POST /v1/pairings`：创建配对票据并下发 `PAIR_REQUEST` 至目标在线 Agent。
- `GET /v1/pairings/{requestId}`：轮询配对状态（须带请求头 `X-Mirror-Claim-Secret` 常量时间鉴权）。
- `POST /v1/auth/challenge`：向目标在线 Agent 透传设备认证挑战 RPC。
- `POST /v1/auth/exchange`：向目标在线 Agent 透传 Ed25519 签名校验并换取短期设备令牌（中继严禁记录或落盘 `deviceToken`）。

### 节点凭据管理（`mirror-relay agent`）

`agents.json` 仅存储 `sha256:<hex>` 摘要，采用同目录临时文件 + `fsync` + 原子重命名写入（Unix 权限 `0600`），绝不落盘明文。

```bash
# 预注册节点（自动生成高熵 sec_... 密钥，也可传 --secret 指定 >=16 字符密钥）
mirror-relay agent add --agents-file /var/lib/mirror-relay/agents.json \
  --id build-linux-01 --relay-url https://relay.example.com

# 查看全部节点及状态（支持 --json）
mirror-relay agent list --agents-file /var/lib/mirror-relay/agents.json --json

# 轮换未撤销节点密钥（旧密钥立即失效）
mirror-relay agent rotate --agents-file /var/lib/mirror-relay/agents.json \
  --id build-linux-01 --relay-url https://relay.example.com

# 撤销节点（即使开启 --auto-register=true，已撤销节点也绝不会被重新注册复活）
mirror-relay agent revoke --agents-file /var/lib/mirror-relay/agents.json \
  --id build-linux-01
```

默认开启 `--auto-register=true`（TOFU 首次连接注册），仅允许长度 `>= 16` 字符的新 `agentSecret` 注册且受 `--max-agents`（默认 `128`）上限限制；公网生产环境建议关闭 `--auto-register=false` 并使用 `mirror-relay agent add` 显式发放凭据。

## 5. 中继二进制按需下载与离线/镜像源兜底

插件内置多平台中继管理器，按 `<DataDir>/mirror/relay/<version>/<assetName>` 缓存对应平台的单文件二进制：

- 默认仓库：`leoninew/dotrack-mirror`（可通过 `mirror:relayRepo` 或 `--repo` 覆盖）
- 默认版本：`0.1.0`（可通过 `mirror:relayVersion` 或 `--version` 覆盖）
- 默认基址：`https://github.com/<repo>/releases/download/v<version>`
- 支持平台资产名：
  - `mirror-relay-<version>-linux-amd64`
  - `mirror-relay-<version>-linux-arm64`
  - `mirror-relay-<version>-windows-amd64.exe`
  - `mirror-relay-<version>-darwin-arm64`
  - `mirror-relay-<version>-darwin-amd64`
- 强校验流程：先下载同目录下的 `checksums.txt`（标准 `sha256sum` 格式），再将二进制下载到临时文件并执行常量时间 SHA-256 校验；校验不通过会立即删除临时文件并返回 `checksum_mismatch` 错误，通过后才赋可执行权限（Unix `0755`）并原子重命名落盘。

```bash
# 仅下载并校验，不启动
dotrack mirror relay download --version 0.1.0

# 查看本地解析路径与缓存是否存在
dotrack mirror relay path --version 0.1.0 --output json

# 镜像源 / 内网制品库兜底（该 URL 下需同时提供 checksums.txt 与目标平台二进制）
dotrack mirror relay download \
  --version 0.1.0 \
  --base-url https://artifacts.internal.example.com/mirror-relay/0.1.0

# 完全离线兜底：直接指定本地已部署好的可执行文件，跳过下载与缓存
dotrack mirror relay start \
  --binary /opt/mirror-relay/mirror-relay \
  --allow-insecure-http \
  --listen 127.0.0.1:8080

# 禁止自动下载（未命中缓存则直接报错退出）
dotrack mirror relay start --no-download --allow-insecure-http --listen 127.0.0.1:8080
```

## 6. 凭据安全、解析优先级与审计日志

### 6.1 `ISecretStore` 键清单与解析优先级

所有插件机密均通过 `ISecretStore` 作用域 `dotrack.mirror` 或环境变量管理，**绝不写入 `config.json`**。

| 凭据 / 作用域 Key | 对应环境变量 | 用途 |
| --- | --- | --- |
| `device-private-key` | 无（仅存 `ISecretStore`） | 阶段 2 本地设备 Ed25519 32 字节私钥种子 |
| `device-grant-token:<agentId>` | 无（自动缓存管理） | 阶段 2 针对目标节点的短期授权令牌缓存 |
| `agent-secret:<agentId>` 或 `agent-secret` | `DOTRACK_MIRROR_AGENT_SECRET` | A 端连接 `/tunnel/v1`，也可用作 `GET /v1/agents` 鉴权 |
| `caller-token:<agentId>` 或 `caller-token` | `DOTRACK_MIRROR_CALLER_TOKEN` | 阶段 1 兼容模式：B 端在 `EXEC_OPEN` 中透传给 A 端校验 |
| `relay-api-token`（全局，不支持 `-a`） | `DOTRACK_MIRROR_RELAY_API_TOKEN` | 查询 `GET /v1/agents` 的管理 Bearer 令牌 |

阶段 1 共享凭据统一解析优先级（高 → 低）：
1. 显式命令行选项（仅 `dotrack mirror targets --api-token` 支持，防止密钥暴露在进程命令行参数中）
2. 环境变量（`DOTRACK_MIRROR_*`）
3. `ISecretStore` 节点级 Key（`<kind>:<agentId>`）
4. `ISecretStore` 默认 Key（`<kind>`）

说明：`dotrack mirror targets` 还会按 `relay-api-token` → `agent-secret`（按 `-a` / `mirror:defaultTarget` / 默认 Key）→ 作用域内首个已存 `agent-secret:<id>` 顺序回退解析 `Authorization: Bearer` 令牌。

查看当前生效来源（绝不打印明文）与清理凭据：

```bash
dotrack mirror auth show -a dev-box-01
dotrack mirror auth clear caller-token -a dev-box-01
dotrack mirror auth clear --all
```

### 6.2 中继盲透传与本地审计日志（`audit.jsonl`）

- `mirror-relay` **严禁**校验、打印日志或落盘 `callerToken`、`deviceToken`、`deviceAuthToken` 与 `claimSecret`，仅做安全透传并在内存过期后立即擦除。
- A 端在 `<DataDir>/mirror/audit.jsonl`（Unix 权限 `0600`）以追加 JSON Lines 格式记录每次执行请求，包含字段：
  - 基础字段：`timestamp`、`requestId`、`agentId`、`generation`、`outcome`、`argv`、`shell`、`cwd`、`envKeys`（仅记录追加环境变量的**键名**，不记录值）、`exitCode`、`durationMs`、`timedOut`、`cancelled`、`errorCode`；
  - 阶段 2 鉴权字段：`clientDeviceId`、`grantId`、`authMethod`（`device`、`token` 或 `none`）。
- 审计日志绝不记录私钥、`callerToken`、`deviceAuthToken`、`agentSecret` 或任何环境变量值。

## 7. `mirror exec` 用法细节

### 7.1 `--` 透传契约与常用选项

`mirror exec` 开启 `AllowUnmatchedTokens = true`，本地选项写在 `--` 之前，远端可执行文件及全部参数写在 `--` 之后，避免远端标志（如 `-v`、`--help`、`-h`）被本地 CLI 解析拦截。

```bash
# 默认 argv[] 直接拉起子进程（不经 shell 解释，避免命令注入）
dotrack mirror exec -t dev-box-01 -- git log -n 5 --oneline

# 显式强制走阶段 2 设备鉴权或阶段 1 共享令牌模式
dotrack mirror exec -t dev-box-01 --auth-mode device -- uname -a
dotrack mirror exec -t dev-box-01 --auth-mode token -- uname -a

# 通过远端平台 shell 执行管道/重定向（Windows: cmd.exe /d /s /c；Unix: /bin/sh -c）
dotrack mirror exec -t dev-box-01 --shell -- 'ls -la | head -n 5'

# 指定远端工作目录、超时（秒）并注入多个环境变量
dotrack mirror exec -t dev-box-01 \
  --cwd /workspace/app \
  --timeout 120 \
  -e LC_ALL=C.UTF-8 \
  -e BUILD_ENV=ci \
  -- dotnet test -c Release

# 流式透传本地标准输入（仅在 stdin 被重定向时自动转发；传 --no-stdin 强制关闭）
cat payload.bin | dotrack mirror exec -t dev-box-01 -- sha256sum
dotrack mirror exec -t dev-box-01 --no-stdin -- my-tool

# 纯净 JSON 结构化输出（供脚本或 Agent 消费，stdout 仅包含一个 JSON 对象）
dotrack mirror exec -t dev-box-01 --output json -- uname -a

# 即使全局配置为 JSON 输出，传 --raw 仍强制直接输出原始二进制字节流
dotrack mirror exec -t dev-box-01 --raw -- cat archive.tar.gz > local.tar.gz
```

`--output json` 返回字段：`transportOk`、`agentId`、`requestId`、`remoteExitCode`、`durationMs`、`timedOut`、`cancelled`、`stdout`、`stderr`、`errorCode`、`errorMessage`。

### 7.2 退出码契约

| 退出码 | 含义 | 说明 |
| --- | --- | --- |
| `0–255` | 远端进程退出码 | 传输正常完成收到 `EXEC_EXIT` 后原样透传（钳位在 `0–255`） |
| `2` | 本地用法/参数错误 | 缺少 `--target`、缺少 `--` 后命令、非法 `--env`、`--auth-mode` 或 `--timeout < 0` |
| `124` | 远端执行超时 | 超过 `min(--timeout, agent --max-timeout)`，A 端终止整棵进程树并返回 `timedOut: true` |
| `127` | 远端命令未找到 | 远端可执行文件不存在，A 端输出 `stderr` 诊断并返回 `exitCode: 127` |
| `130` | 本地 `Ctrl+C` 中断 | 本地发送 `EXEC_SIGNAL(SIGINT)`，若 3 秒宽限期内未收到远端 `EXEC_EXIT` 则回发 `STREAM_RESET` 并以 `130` 退出 |
| `255` | 传输/鉴权/离线错误 | 中继不可达、节点离线、`device_not_trusted`、`device_revoked`、`caller_auth_failed`、隧道断开或并发超限；`stderr` 打印 `[mirror:<errorCode>] <message>`，`--output json` 中 `transportOk: false` |

### 7.3 Windows / Unix 控制台编码差异说明

- 默认流式模式（及 `--raw` 模式）经 `ICommandStreams` **逐字节无损透传** `stdin`、`stdout`、`stderr`，不做字符集转码，确保二进制文件与含 NUL (`0x00`) 字节流完全保真。
- 跨平台文本互调（例如在 Windows 传统代码页控制台调用 Linux/macOS UTF-8 远端，或在 Linux 调用输出 GBK/CP936 的 Windows `cmd.exe`）可能因两端默认控制台编码不同导致中文等非 ASCII 字符显示乱码：
  - 在 Windows 终端作为调用端或受控端时，建议统一启用 UTF-8（例如执行 `chcp 65001` 或在 PowerShell 设置 `[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new()`）；
  - 可按需通过 `-e LC_ALL=C.UTF-8`、`-e PYTHONUTF8=1` 约束远端工具输出 UTF-8；
  - `--output json` 模式始终将捕获的 `stdout`/`stderr` 按 UTF-8 解码为 JSON 字符串。

## 8. 本地构建、双目标打包与跨语言测试

### 8.1 Go 中继测试与 5 平台构建

```bash
# 协议夹具（frames.json + device_auth.json）、配对限流、并发/背压/重连/撤销全量测试
cd relays/mirror-relay
go vet ./...
go test -race -count=1 ./...

# 返回仓库根，构建 5 平台裸二进制 + checksums.txt（含自动校验）
cd ../..
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
```

> 说明：在未安装 C 编译器（`gcc`）的 Windows 环境上，`-race` 可通过 Docker 运行：`docker run --rm -v "$(pwd):/src" -w /src/relays/mirror-relay golang:1.25 go test -race -count=1 ./...`。

### 8.2 .NET 插件双目标构建、测试与打包（`net8.0` & `net10.0`）

若 `DotRack.Sdk 0.0.2` 尚未推送至公有 NuGet.org，先从同级 `../dotrack` 仓库生成本地 feed：

```bash
bash ../dotrack/scripts/pack-release.sh --skip-tests --output ./artifacts/dotrack-feed
```

执行双目标构建、全量测试（含跨语言夹具、单元测试与真实跨进程 E2E）：

```bash
dotnet build DotRack.Mirror.sln -c Release \
  -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"

dotnet test DotRack.Mirror.sln -c Release --no-build
```

打包全部插件 `.nupkg`（自动识别 `./artifacts/dotrack-feed`，默认先跑单元测试并输出 SHA-256）：

```bash
bash scripts/pack-plugins.sh --output ./artifacts/packages
```

使用 `--skip-tests` 可跳过测试直接打包，使用 `--version <semver>` 可覆盖包版本号。
