# Dotrack Plugins

基于 [Dotrack](https://github.com/leoninew/dotrack)（`v0.0.2` / `HostApiVersion 0.2`，双 LTS 目标 `net8.0` 与 `net10.0`）构建的官方多插件仓库，首批承载**命令行镜像（CLI Mirror）**插件（NuGet 包名 **`dotrack-plugin-mirror`**，顶层命令 `dotrack mirror`）：在环境 A 零配置运行 `dotrack mirror agent` 主动出站连接中继，以统一双端 Ed25519 设备身份贯穿隧道认证、中继只读 API 签名、零信任设备配对与即时撤销、受限白名单执行策略、节点能力发现、本地命令映射/垫片、防中继 MITM 的端到端加密（X25519 + AES-256-GCM + Ed25519 握手签名）以及后台异步任务管理。

本仓库采用多插件平级扩展结构，后续可在 `plugins/` 下继续承接其他 Dotrack 官方插件。

## 仓库目录结构

```text
dotrack-plugins/
├── .github/workflows/                      # CI 与分渠道发布流水线（.nupkg 仅推 nuget.org，中继二进制仅发 GitHub Release）
├── docs/
│   ├── guides/mirror-usage.md              # 完整使用、零信任设备认证、策略/E2EE/后台任务与运维指南
│   └── intent|plan|task|verification/      # 分阶段 SpecFlow 文档与验收记录
├── protocol/
│   └── mirror-v1/                          # 跨语言二进制帧协议规范（SPEC.md）与共享夹具（frames / device_auth / stage3 / unified_identity / join_code / file_transfer / file_transfer_ext）
├── relays/
│   └── dotrack-plugin-mirror-relay/        # 轻量 Go 多平台中继服务（仅依赖 github.com/coder/websocket）+ 多架构 Dockerfile
├── plugins/
│   └── Dotrack.Plugin.Mirror/              # 命令行镜像插件（net8.0;net10.0，PackageId: dotrack-plugin-mirror，顶层命令 `mirror`）
├── tests/
│   ├── Dotrack.Plugin.Mirror.Tests/        # 协议夹具、Ed25519、X25519 E2EE、策略/别名/任务与插件单元测试
│   └── Dotrack.Plugin.Mirror.E2E.Tests/    # Go 中继 + Dotrack.Host 真实跨进程 E2E 测试
├── scripts/
│   ├── build-relay.sh                      # 5 平台中继二进制构建与 checksums.txt 生成
│   ├── pack-plugins.sh                     # 多插件双目标构建、测试与 .nupkg 打包（支持 --plugin 过滤）
│   └── dotrack-plugin-mirror-*.{bat,sh}    # Windows / Linux / macOS 一键引导脚本
├── Dotrack.Plugins.sln
├── Directory.Build.props
├── Directory.Packages.props
├── global.json
└── NuGet.config
```

## 命令概览（`dotrack mirror`）

- **一行配置与初始化**：`mirror setup <agent|client>`（别名 `init`，`setup agent` 默认出一次性接入码）、`mirror invite`（签发/列举/清理一次性接入码）
- **中继与凭据**：`mirror relay <download|path|start|status>`、`mirror auth <set|show|clear>`（仅 `caller-token` / `relay-api-token`）
- **统一 Ed25519 身份与信任**：`mirror device <init|show|rotate>`、`mirror pair [--join-code <code|->]`（含 Agent 公钥钉扎）、`mirror trust <list|pending|approve|reject|revoke>`
- **节点发现与探针**：`mirror agent`（零 `agent-secret`，`-a` 可选默认取规范化 `hostname`，支持 `--policy-file`/`--allow`/`--deny`/`--allow-cwd`/`--no-shell`/`--require-e2ee`/`--tag`/`--expose`）、`mirror targets [--tag]`、`mirror capabilities`（别名 `caps`）、`mirror ping`
- **远端执行与快捷映射**：`mirror exec [--e2ee | --no-e2ee | --detach]`、`mirror alias <set|list|show|remove|export-shims>`、`mirror run <name> [-- args...]`
- **文件与目录分片传输**：`mirror push` / `mirror pull` / `mirror cp`（支持单文件默认 `--resume` 断点续传、显式 `--overwrite` 保护、`-R|--recursive` 纯流式目录传输与 Tar Slip 防护、`--exclude`、`-z|--compress` 流式压缩、大窗口流控、流式 SHA-256 原子落盘、TTY/非 TTY/`--progress-json` 进度展示与 E2EE）
- **后台异步任务**：`mirror jobs <list|status|logs|cancel>`（`list` 别名 `ls`）

## 三步一行快速上手（免装 `.NET SDK` / `dotnet tool`）

```bash
# 第 1 步：一行安装自包含单文件 dotrack（Linux / macOS；Windows 请用 irm https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.ps1 | iex）
curl -fsSL https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.sh | sh

# 第 2 步：一行安装 mirror 插件（dotrack 内置 NuGet 客户端直连 nuget.org）
dotrack plugin install dotrack-plugin-mirror

# 第 3 步（被控机）：一行配置并上线（自动保存 Profile、初始化 Ed25519 身份、默认签发 5 分钟一次性接入码并打印控制机复制命令）
dotrack mirror setup agent -r https://your-relay.example.com --tag linux,dotnet --expose git,dotnet --start

# 第 3 步（控制机）：复制被控机屏幕打印的一行命令直接免审批完成配对、钉扎公钥与 PING（默认开启防 MITM --e2ee）
dotrack mirror setup client -r https://your-relay.example.com -t <被控机hostname> --join-code <XXXX-XXXX>
# 完成后控制机直接零冗余参数执行（后续新增控制机也可在被控机运行 `dotrack mirror invite` 签发新码，或继续使用 6 位确认码审批）：
dotrack mirror exec -- git status --short
# 上传与下载大文件或整个目录（默认开启 E2EE、进度展示，支持 -R 递归目录、-z 压缩与 cp 语法糖）：
dotrack mirror push ./release.bin /workspace/release.bin
dotrack mirror cp -R -z --exclude .git ./dist <被控机hostname>:/workspace/dist
```

> 本地局域网快速演练、策略 JSON 示例、本地垫片导出、在线/离线撤销、`--auth-mode` 兼容矩阵、生产三模式与退出码表请见 [docs/guides/mirror-usage.md](docs/guides/mirror-usage.md)。

## 构建与测试

```bash
# Go 中继测试与 5 平台二进制打包
(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist

# 若 Dotrack.Sdk 0.0.2 尚未发布至 NuGet.org，先从同级 ../dotrack 生成本地 feed
bash ../dotrack/scripts/pack-release.sh --skip-tests --output ./artifacts/dotrack-feed

# .NET 双目标（net8.0 + net10.0）构建、全量测试与插件打包（产出 dotrack-plugin-mirror.<ver>.nupkg）
dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"
dotnet test Dotrack.Plugins.sln -c Release --no-build
bash scripts/pack-plugins.sh --output ./artifacts/packages
```

## 发布渠道约定

- **插件 NuGet 包（`nuget.org`）**：推送标签 `dotrack-plugin-mirror-v<semver>` 触发 `.github/workflows/release-mirror-plugin.yml`，仅推送 `dotrack-plugin-mirror.<semver>.nupkg` 至 `nuget.org`（不附加到 GitHub Releases），用户通过 `dotrack plugin install dotrack-plugin-mirror` 安装。
- **中继多平台二进制（GitHub Releases）**：推送标签 `dotrack-plugin-mirror-relay-v<semver>` 触发 `.github/workflows/release-mirror-relay.yml`，仅上传 5 平台 `dotrack-plugin-mirror-relay` 可执行文件与 `checksums.txt` 至 GitHub Release。

## 文档导航

- 使用与运维指南：[docs/guides/mirror-usage.md](docs/guides/mirror-usage.md)
- 跨语言线协议规范：[protocol/mirror-v1/SPEC.md](protocol/mirror-v1/SPEC.md)
- 阶段 1（`mirror-mvp`）：[意图](docs/intent/20261217-mirror-mvp.md)、[计划](docs/plan/20261217-mirror-mvp.md)、[验收报告](docs/verification/20261217-mirror-mvp.md)
- 阶段 2（`mirror-device-auth`）：[意图](docs/intent/20261217-mirror-device-auth.md)、[计划](docs/plan/20261217-mirror-device-auth.md)、[验收报告](docs/verification/20261217-mirror-device-auth.md)
- 阶段 3（`mirror-stage3`）：[意图](docs/intent/20261217-mirror-stage3.md)、[计划](docs/plan/20261217-mirror-stage3.md)、[验收报告](docs/verification/20261217-mirror-stage3.md)
- 阶段 4（`mirror-unified-identity`）：[意图](docs/intent/20261217-mirror-unified-identity.md)、[计划](docs/plan/20261217-mirror-unified-identity.md)、[验收报告](docs/verification/20261217-mirror-unified-identity.md)
- 多插件仓库收敛（`dotrack-plugins-restructure`）：[意图](docs/intent/20261217-dotrack-plugins-restructure.md)、[计划](docs/plan/20261217-dotrack-plugins-restructure.md)、[验收报告](docs/verification/20261217-dotrack-plugins-restructure.md)
- 三步一行零门槛上手（`one-line-onboarding`）：[意图](docs/intent/20261217-one-line-onboarding.md)、[计划](docs/plan/20261217-one-line-onboarding.md)、[验收报告](docs/verification/20261217-one-line-onboarding.md)
- 一次性接入码免审批配对（`mirror-join-code`）：[意图](docs/intent/20261218-mirror-join-code.md)、[计划](docs/plan/20261218-mirror-join-code.md)、[验收报告](docs/verification/20261218-mirror-join-code.md)
- 原生单文件分片传输与断点续传（`mirror-file-transfer`，一期已实现）：[意图](docs/intent/20261218-mirror-file-transfer.md)、[计划](docs/plan/20261218-mirror-file-transfer.md)、[验收报告](docs/verification/20261218-mirror-file-transfer.md)
- 目录递归传输、流式压缩与 `cp` 语法糖（`mirror-file-transfer-ext`，二期已实现）：[意图](docs/intent/20261218-mirror-file-transfer-ext.md)、[计划](docs/plan/20261218-mirror-file-transfer-ext.md)、[验收报告](docs/verification/20261218-mirror-file-transfer-ext.md)

## 分阶段演进路线

每个阶段按 SpecFlow 独立记录与验收：

1. **阶段 1（`mirror-mvp`，已实现）**：[docs/intent/20261217-mirror-mvp.md](docs/intent/20261217-mirror-mvp.md)
   - 跨语言 `mirror-v1` 8 字节大端二进制帧协议与 Go/.NET 共享夹具契约测试；
   - Go 轻量多平台中继 `dotrack-plugin-mirror-relay`（直连 TLS / `--trusted-proxy` / `--allow-insecure-http` 三模式、`agents.json` 公钥存储与 CLI、多架构 `Dockerfile`、5 平台单二进制 + `checksums.txt`）；
   - `Dotrack.Plugin.Mirror` 双目标插件（`mirror relay` / `auth` / `agent` / `targets` / `ping` / `exec`），支持按需下载并强校验中继二进制、非交互二进制流式执行、`Ctrl+C` 远端进程树中止、双向滑动窗口背压、`--output json`、精确退出码传播、A 端 fail-closed `callerToken` 校验与 `0600` 本地审计日志。
2. **阶段 2（`mirror-device-auth`，已实现）**：[docs/intent/20261217-mirror-device-auth.md](docs/intent/20261217-mirror-device-auth.md)
   - 跨语言 `mirror-v1` 控制帧 `10..17` 与 RFC 8032 Ed25519 共享夹具（`protocol/mirror-v1/fixtures/device_auth.json`）；
   - Go 中继零信任配对代理（`POST /v1/pairings`、`GET /v1/pairings/{requestId}`、`POST /v1/auth/challenge`、`POST /v1/auth/exchange`、IP/单节点/全局限流、内存擦除）与 `GRANT_REVOKED` 在线即时清流（零新增第三方 Go 依赖）；
   - `Dotrack.Plugin.Mirror` 新增 `mirror device <init|show|rotate>`、`mirror pair`、`mirror trust <list|pending|approve|reject|revoke>` 及 `--auth-mode auto|device|token`，支持私钥入 `ISecretStore`、首次 6 位确认码配对、后续静默 challenge-exchange 自动续期、在线/离线撤销及审计日志记录 `clientDeviceId`/`grantId`/`authMethod`。
3. **阶段 3（`mirror-stage3`，已实现）**：[docs/intent/20261217-mirror-stage3.md](docs/intent/20261217-mirror-stage3.md)
   - 跨语言 `mirror-v1` 控制帧 `18..19`、`FlagEncrypted (0x0004)` 与 RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM 共享夹具（`protocol/mirror-v1/fixtures/stage3.json`）；
   - 远端执行策略与受限白名单（`--policy-file`/`--allow`/`--deny`/`--allow-cwd`/`--no-shell`/`--allow-env`/`--require-e2ee`、按设备策略覆盖、危险环境变量自动拦截与 `audit.jsonl` `policyReason` 审计）；
   - 节点能力声明与发现（`mirror agent --tag/--expose`、`mirror targets --tag`、`mirror capabilities`/`caps`、中继 `GET /v1/agents?tag=` 与 `GET /v1/agents/{agentId}`）；
   - 本地命令映射与跨平台垫片（`mirror alias <set|list|show|remove|export-shims>`、`mirror run`）；
   - 可选端到端加密（`mirror exec --e2ee`）与后台异步任务管理（`mirror exec --detach`、`mirror jobs <list|status|logs|cancel>` 与中继 `POST /v1/jobs`）。
4. **阶段 4（`mirror-unified-identity`，已实现）**：[docs/intent/20261217-mirror-unified-identity.md](docs/intent/20261217-mirror-unified-identity.md)
   - 彻底移除对称 `agentSecret` 与旧版 `agents.json v1`，统一使用一机一套 Ed25519 设备身份贯穿 Agent 隧道认证、中继只读 HTTP API 签名鉴权与调用端信任；
   - 跨语言 `mirror-v1` 新增控制帧 `AUTH_CHALLENGE (6)` / `AUTH_RESPONSE (7)`、HTTP 签名头规范与 RFC 8032 Vector 2 共享夹具（`protocol/mirror-v1/fixtures/unified_identity.json`）；
   - Go 中继升级至 `agents.json` Schema v2 纯公钥存储（`dotrack-plugin-mirror-relay agent add/rotate` 改用 `--id` + `--device-id` + `--public-key`）、`/tunnel/v1` 三步挑战-签名握手与 TOFU 防顶号、`GET /v1/agents*` Bearer + Ed25519 签名双模鉴权及 `PAIR_DECISION` 核验透传 Agent 公钥三元组；
   - `Dotrack.Plugin.Mirror` 实现零配置 `mirror agent`（`-a` 可选默认取规范化 `hostname`）、`mirror pair` 持久化钉扎 Agent 公钥至 `paired-targets.json`、`mirror exec --e2ee` 强制校验 Agent Ed25519 握手签名与钉扎公钥防中继 MITM、`mirror targets`/`caps` 自动 Ed25519 签名及移除 `agent-secret`。
