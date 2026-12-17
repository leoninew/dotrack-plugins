# DotRack Mirror

基于 [DotRack](https://github.com/leoninew/dotrack)（`v0.0.2` / `HostApiVersion 0.2`，双 LTS 目标 `net8.0` 与 `net10.0`）构建的首个正式插件仓，提供跨公网与局域网的**命令行镜像（CLI Mirror）**能力：在环境 A 运行 `dotrack mirror agent` 主动出站连接中继，通过零信任 Ed25519 首次 6 位确认码配对建立设备信任后，在当前环境 B 使用 `dotrack mirror exec` 免确认透明执行远端命令并无损流式获取 `stdin`/`stdout`/`stderr` 与精确退出码。

本仓库采用多插件平级扩展结构，后续可在 `plugins/` 下继续承接其他 DotRack 官方插件。

## 仓库目录结构

```text
dotrack-mirror/
├── docs/
│   ├── guides/mirror-usage.md          # 完整使用、零信任设备认证与生产运维指南
│   └── intent|plan|task|verification/  # 分阶段 SpecFlow 文档与验收记录
├── protocol/
│   └── mirror-v1/                      # 跨语言二进制帧协议规范（SPEC.md）与共享夹具（frames.json / device_auth.json）
├── relays/
│   └── mirror-relay/                   # 轻量 Go 多平台中继服务（仅依赖 github.com/coder/websocket）+ 多架构 Dockerfile
├── plugins/
│   └── DotRack.Plugin.Mirror/          # 命令行镜像插件（net8.0;net10.0，顶层命令 `mirror`）
├── tests/
│   ├── DotRack.Plugin.Mirror.Tests/      # 协议夹具、Ed25519、可信设备库与插件单元测试
│   └── DotRack.Plugin.Mirror.E2E.Tests/  # Go 中继 + DotRack.Host 真实跨进程 E2E 测试
├── scripts/
│   ├── build-relay.sh                  # 5 平台中继二进制构建与 checksums.txt 生成
│   └── pack-plugins.sh                 # 双目标插件构建、测试与 .nupkg 打包
├── DotRack.Mirror.sln
├── Directory.Build.props
├── Directory.Packages.props
├── global.json
└── NuGet.config
```

## 快速入口（零信任设备配对）

```bash
# 1. 启动局域网明文中继（生产环境请使用 --tls-cert/--tls-key 或 --trusted-proxy）
dotrack mirror relay start --listen 127.0.0.1:8080 --allow-insecure-http --api-token "relay_api_token_demo_01"

# 2. 环境 A 写入节点接入密钥并启动 Agent（默认 --auth-mode auto，fail-closed）
printf '%s' 'sec_demo_agent_secret_0123456789' | dotrack mirror auth set agent-secret -a dev-box-01 --token-stdin
dotrack mirror agent -r http://127.0.0.1:8080 -a dev-box-01 --workdir /workspace

# 3. 环境 B 发起 Ed25519 首次配对，并在环境 A 按 6 位确认码批准
dotrack mirror pair -r http://127.0.0.1:8080 -t dev-box-01 --label laptop-demo
# 在环境 A 执行：
dotrack mirror trust pending
dotrack mirror trust approve <6位确认码>

# 4. 环境 B 后续免确认静默执行远端命令（支持在线/离线撤销：dotrack mirror trust revoke <deviceId|grantId>）
dotrack mirror ping dev-box-01 -r http://127.0.0.1:8080
dotrack mirror exec -r http://127.0.0.1:8080 -t dev-box-01 -- git status --short
```

完整操作步骤（含设备轮换、在线/离线撤销、`--auth-mode` 兼容矩阵、生产三模式、离线镜像源下载兜底与退出码表）请见 [docs/guides/mirror-usage.md](docs/guides/mirror-usage.md)。

## 构建与测试

```bash
# Go 中继测试与 5 平台二进制打包
(cd relays/mirror-relay && go vet ./... && go test -race -count=1 ./...)
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist

# 若 DotRack.Sdk 0.0.2 尚未发布至 NuGet.org，先从同级 ../dotrack 生成本地 feed
bash ../dotrack/scripts/pack-release.sh --skip-tests --output ./artifacts/dotrack-feed

# .NET 双目标（net8.0 + net10.0）构建、全量测试与插件打包
dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"
dotnet test DotRack.Mirror.sln -c Release --no-build
bash scripts/pack-plugins.sh --output ./artifacts/packages
```

## 文档导航

- 使用与运维指南：[docs/guides/mirror-usage.md](docs/guides/mirror-usage.md)
- 跨语言线协议规范：[protocol/mirror-v1/SPEC.md](protocol/mirror-v1/SPEC.md)
- 阶段 1（`mirror-mvp`）：[意图](docs/intent/20261217-mirror-mvp.md)、[计划](docs/plan/20261217-mirror-mvp.md)、[验收报告](docs/verification/20261217-mirror-mvp.md)
- 阶段 2（`mirror-device-auth`）：[意图](docs/intent/20261217-mirror-device-auth.md)、[计划](docs/plan/20261217-mirror-device-auth.md)、[验收报告](docs/verification/20261217-mirror-device-auth.md)

## 分阶段演进路线

每个阶段按 SpecFlow 独立记录与验收：

1. **阶段 1（`mirror-mvp`，已实现）**：[docs/intent/20261217-mirror-mvp.md](docs/intent/20261217-mirror-mvp.md)
   - 跨语言 `mirror-v1` 8 字节大端二进制帧协议与 Go/.NET 共享夹具契约测试；
   - Go 轻量多平台中继 `mirror-relay`（直连 TLS / `--trusted-proxy` / `--allow-insecure-http` 三模式、`agents.json` SHA-256 哈希存储与 CLI、多架构 `Dockerfile`、5 平台单二进制 + `checksums.txt`）；
   - `DotRack.Plugin.Mirror` 双目标插件（`mirror relay` / `auth` / `agent` / `targets` / `ping` / `exec`），支持按需下载并强校验中继二进制、非交互二进制流式执行、`Ctrl+C` 远端进程树中止、双向滑动窗口背压、`--output json`、精确退出码传播、A 端 fail-closed `callerToken` 校验与 `0600` 本地审计日志。
2. **阶段 2（`mirror-device-auth`，已实现）**：[docs/intent/20261217-mirror-device-auth.md](docs/intent/20261217-mirror-device-auth.md)
   - 跨语言 `mirror-v1` 控制帧 `10..17` 与 RFC 8032 Ed25519 共享夹具（`protocol/mirror-v1/fixtures/device_auth.json`）；
   - Go 中继零信任配对代理（`POST /v1/pairings`、`GET /v1/pairings/{requestId}`、`POST /v1/auth/challenge`、`POST /v1/auth/exchange`、IP/单节点/全局限流、内存擦除）与 `GRANT_REVOKED` 在线即时清流（零新增第三方 Go 依赖）；
   - `DotRack.Plugin.Mirror` 新增 `mirror device <init|show|rotate>`、`mirror pair`、`mirror trust <list|pending|approve|reject|revoke>` 及 `--auth-mode auto|device|token`，支持私钥入 `ISecretStore`、首次 6 位确认码配对、后续静默 challenge-exchange 自动续期、在线/离线撤销及审计日志记录 `clientDeviceId`/`grantId`/`authMethod`。
3. **阶段 3（后续增强，规划中）**：
   - 远端命令策略/受限白名单模式、能力声明与发现、本地命令映射/透传、可选端到端加密（E2EE）与后台 detach 任务等。
