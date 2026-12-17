# DotRack Mirror 使用与运维指南

本指南涵盖 `DotRack.Plugin.Mirror`（顶层命令 `dotrack mirror`）与轻量 Go 中继 `mirror-relay` 的本地快速上手、生产部署、凭据管理、`mirror exec` 用法细节以及构建测试流程。

## 1. 前置条件

- 已安装 `DotRack` 宿主（`v0.0.2+` / `HostApiVersion 0.2`，`.NET 8` 或 `.NET 10`）及 `DotRack.Plugin.Mirror` 插件。
- 目标机器（环境 A）可主动出站访问中继的 HTTPS/WSS（或局域网 HTTP/WS）端口，无需开放入站端口。
- 所有 `agentId` 必须匹配正则 `^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`（2–64 位，字母或数字开头，允许 `.`、`_`、`-`）。

## 2. 快速上手（局域网明文模式，5 分钟跑通）

明文模式仅适用于本机或受信任局域网测试，必须显式传入 `--allow-insecure-http`。以下示例演示在同一局域网内通过中继完成远端命令执行。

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

### 步骤 2：配置凭据（环境 A 与环境 B）

不要将凭据写入 `config.json`，统一使用 `dotrack mirror auth set` 写入 `ISecretStore`（作用域 `dotrack.mirror`）。无桌面密钥环的 Headless Linux 主机需追加 `--allow-cleartext-fallback`（落盘为 `0600` 文件）。

```bash
# 环境 A：配置节点接入密钥（TOFU 自动注册要求长度 >= 16）与调用端校验令牌
printf '%s' 'sec_demo_agent_secret_0123456789' | \
  dotrack mirror auth set agent-secret -a dev-box-01 --token-stdin

printf '%s' 'tok_demo_caller_token_0123456789' | \
  dotrack mirror auth set caller-token -a dev-box-01 --token-stdin

# 环境 B：配置相同的调用端令牌与中继查询令牌
printf '%s' 'tok_demo_caller_token_0123456789' | \
  dotrack mirror auth set caller-token -a dev-box-01 --token-stdin

printf '%s' 'relay_api_token_local_demo_01' | \
  dotrack mirror auth set relay-api-token --token-stdin
```

### 步骤 3：在环境 A 启动 Agent

```bash
dotrack mirror agent \
  -r http://127.0.0.1:8080 \
  -a dev-box-01 \
  --workdir /workspace
```

### 步骤 4：在环境 B 查询、探测并执行远端命令

```bash
# 查看在线节点
dotrack mirror targets -r http://127.0.0.1:8080

# 端到端 RTT 探测
dotrack mirror ping dev-box-01 -r http://127.0.0.1:8080

# 透明执行远端命令（远端命令与参数全部放在 -- 之后）
dotrack mirror exec -r http://127.0.0.1:8080 -t dev-box-01 -- git status --short
```

可在 DotRack 配置中设置非机密默认值以省略 `-r` 与 `-t`：
- `mirror:relayUrl`：默认中继基址（如 `https://relay.example.com`）
- `mirror:defaultTarget`：默认目标 `agentId`（如 `dev-box-01`）

## 3. 生产部署三模式与节点管理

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

配置 `--trusted-proxy-cidrs` 后，中继仅放行来自白名单代理且携带 `X-Forwarded-Proto: https`（或 `wss`）的流量（`/healthz` 例外，方便本机探活）。

```bash
mirror-relay serve \
  --listen 127.0.0.1:8443 \
  --trusted-proxy \
  --public-origin https://relay.example.com \
  --trusted-proxy-cidrs 127.0.0.1,10.0.0.0/8 \
  --agents-file /var/lib/mirror-relay/agents.json \
  --auto-register=false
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

# 在反代后以只读配置 + 持久化卷运行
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

`mirror-relay serve` 支持的环境变量（命令行 flag 优先级高于环境变量，环境变量高于 `--config` JSON 文件）：
- `MIRROR_RELAY_LISTEN`、`MIRROR_RELAY_PUBLIC_ORIGIN`、`MIRROR_RELAY_AGENTS_FILE`、`MIRROR_RELAY_API_TOKEN`
- `MIRROR_RELAY_TLS_CERT`、`MIRROR_RELAY_TLS_KEY`
- `MIRROR_RELAY_TRUSTED_PROXY`、`MIRROR_RELAY_TRUSTED_PROXY_CIDRS`、`MIRROR_RELAY_ALLOW_INSECURE_HTTP`
- `MIRROR_RELAY_AUTO_REGISTER`、`MIRROR_RELAY_MAX_AGENTS`、`MIRROR_RELAY_MAX_CONCURRENT_STREAMS`

> 提示：传入 `--listen 127.0.0.1:0` 可由操作系统分配随机空闲端口，中继会在启动 `slog` 日志（`stderr`）中输出实际监听地址 `addr=<ip>:<port>`，便于自动化脚本与 E2E 测试发现端口。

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

## 4. 中继二进制按需下载与离线/镜像源兜底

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

## 5. 凭据安全、解析优先级与审计日志

### 5.1 凭据类型与解析优先级

所有插件机密均通过 `ISecretStore` 作用域 `dotrack.mirror` 或环境变量管理，**绝不写入 `config.json`**。

| 凭据种类（`auth set <kind>`） | 作用域 Key | 对应环境变量 | 用途 |
| --- | --- | --- | --- |
| `agent-secret` | `agent-secret:<agentId>` 或 `agent-secret` | `DOTRACK_MIRROR_AGENT_SECRET` | A 端连接 `/tunnel/v1`，也可用作 `GET /v1/agents` 鉴权 |
| `caller-token` | `caller-token:<agentId>` 或 `caller-token` | `DOTRACK_MIRROR_CALLER_TOKEN` | B 端在 `EXEC_OPEN` 中透传给 A 端做本地鉴权 |
| `relay-api-token` | `relay-api-token`（全局，不支持 `-a`） | `DOTRACK_MIRROR_RELAY_API_TOKEN` | 查询 `GET /v1/agents` 的管理 Bearer 令牌 |

统一解析优先级（高 → 低）：
1. 显式命令行选项（仅 `dotrack mirror targets --api-token` 支持，防止其他命令把密钥暴露在进程命令行参数中）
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

### 5.2 A 端 `callerToken` Fail-Closed 保护与中继盲透传

- `dotrack mirror agent` 默认开启 **fail-closed**：若未配置对应 `caller-token` 且未显式传入 `--allow-no-caller-token`，Agent 拒绝启动（退出码 `2`）。
- 每次收到 `EXEC_OPEN` 时，A 端使用常量时间 SHA-256 比对 `callerToken`，不匹配则立即回发 `STREAM_RESET`（`caller_auth_failed`）并记入审计日志。
- `mirror-relay` **严禁**校验、打印日志或落盘 `callerToken`，仅原样透传给目标 Agent A。

### 5.3 本地审计日志（`audit.jsonl`）

A 端在 `<DataDir>/mirror/audit.jsonl`（Unix 权限 `0600`）以追加 JSON Lines 格式记录每次执行请求，包含字段：`timestamp`、`requestId`、`agentId`、`generation`、`outcome`、`argv`、`shell`、`cwd`、`envKeys`（仅记录追加环境变量的**键名**，不记录值）、`exitCode`、`durationMs`、`timedOut`、`cancelled`、`errorCode`。绝不记录 `callerToken`、`agentSecret` 或任何环境变量值。

## 6. `mirror exec` 用法细节

### 6.1 `--` 透传契约与常用选项

`mirror exec` 开启 `AllowUnmatchedTokens = true`，本地选项写在 `--` 之前，远端可执行文件及全部参数写在 `--` 之后，避免远端标志（如 `-v`、`--help`、`-h`）被本地 CLI 解析拦截。

```bash
# 默认 argv[] 直接拉起子进程（不经 shell 解释，避免命令注入）
dotrack mirror exec -t dev-box-01 -- git log -n 5 --oneline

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

### 6.2 退出码契约

| 退出码 | 含义 | 说明 |
| --- | --- | --- |
| `0–255` | 远端进程退出码 | 传输正常完成收到 `EXEC_EXIT` 后原样透传（钳位在 `0–255`） |
| `2` | 本地用法/参数错误 | 缺少 `--target`、缺少 `--` 后命令、非法 `--env` 或 `--timeout < 0` |
| `124` | 远端执行超时 | 超过 `min(--timeout, agent --max-timeout)`，A 端终止整棵进程树并返回 `timedOut: true` |
| `127` | 远端命令未找到 | 远端可执行文件不存在，A 端输出 `stderr` 诊断并返回 `exitCode: 127` |
| `130` | 本地 `Ctrl+C` 中断 | 本地发送 `EXEC_SIGNAL(SIGINT)`，若 3 秒宽限期内未收到远端 `EXEC_EXIT` 则回发 `STREAM_RESET` 并以 `130` 退出 |
| `255` | 传输/鉴权/离线错误 | 中继不可达、节点离线、`caller_auth_failed`、隧道断开或并发超限；`stderr` 打印 `[mirror:<errorCode>] <message>`，`--output json` 中 `transportOk: false` |

### 6.3 Windows / Unix 控制台编码差异说明

- 默认流式模式（及 `--raw` 模式）经 `ICommandStreams` **逐字节无损透传** `stdin`、`stdout`、`stderr`，不做字符集转码，确保二进制文件与含 NUL (`0x00`) 字节流完全保真。
- 跨平台文本互调（例如在 Windows 传统代码页控制台调用 Linux/macOS UTF-8 远端，或在 Linux 调用输出 GBK/CP936 的 Windows `cmd.exe`）可能因两端默认控制台编码不同导致中文等非 ASCII 字符显示乱码：
  - 在 Windows 终端作为调用端或受控端时，建议统一启用 UTF-8（例如执行 `chcp 65001` 或在 PowerShell 设置 `[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new()`）；
  - 可按需通过 `-e LC_ALL=C.UTF-8`、`-e PYTHONUTF8=1` 约束远端工具输出 UTF-8；
  - `--output json` 模式始终将捕获的 `stdout`/`stderr` 按 UTF-8 解码为 JSON 字符串。

## 7. 本地构建、双目标打包与跨语言测试

### 7.1 Go 中继测试与 5 平台构建

```bash
# 协议夹具契约、配置、并发/背压/重连/鉴权全量测试
cd relays/mirror-relay
go vet ./...
go test -race -count=1 ./...

# 返回仓库根，构建 5 平台裸二进制 + checksums.txt（含自动校验）
cd ../..
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
```

> 说明：在未安装 C 编译器（`gcc`）的 Windows 环境上，`-race` 可通过 Docker 运行：`docker run --rm -v "$(pwd):/src" -w /src/relays/mirror-relay golang:1.25 go test -race -count=1 ./...`。

### 7.2 .NET 插件双目标构建、测试与打包（`net8.0` & `net10.0`）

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
