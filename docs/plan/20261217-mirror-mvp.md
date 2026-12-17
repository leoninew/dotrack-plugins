# Plan / 计划：mirror-mvp

最后修改时间: 2026-12-17 12:58:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：`docs/intent/20261217-mirror-mvp.md`（状态：`Accepted`，频道 `<internal-id>` 消息 `#2`、`#3` 确认全部细节并授予连续实施权限）。
- 验收标准覆盖：`A01`、`A02`、`A03`、`A04`、`A05`、`A06`。
- 明确非目标：不实现受限命令白名单、不实现设备密钥与确认码配对（留待阶段 2 `mirror-device-auth`）、不实现 PTY 交互终端、不实现 E2EE。

## Technical decisions / 技术设计与决策

### 1. 仓库多插件布局与本地底座联调

- 根解决方案 `DotRack.Mirror.sln` 管理以下项目，并保留 `plugins/` 平级扩展空间：
  - `plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj`（双目标 `net8.0;net10.0`，仅引用 `DotRack.Sdk 0.0.2`，严禁引用宿主内部包）；
  - `tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj`（双目标 `net8.0;net10.0`，协议契约与插件单元测试）；
  - `tests/DotRack.Plugin.Mirror.E2E.Tests/DotRack.Plugin.Mirror.E2E.Tests.csproj`（双目标 `net8.0;net10.0`，真实 Go 中继 + 真实 `DotRack.Host` 双目标跨进程 E2E）。
- `DotRack 0.0.2` 本地 feed 联调约定：`./artifacts/dotrack-feed`（通过 `bash ../dotrack/scripts/pack-release.sh --skip-tests --output ./artifacts/dotrack-feed` 生成），命令行构建统一传入 `-p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"`，不污染 `NuGet.config`。

### 2. 跨语言 `mirror-v1` 二进制帧协议（`protocol/mirror-v1/`）

- 权威规范位于 `protocol/mirror-v1/SPEC.md`，共享夹具位于 `protocol/mirror-v1/fixtures/frames.json`（含大端 wire bytes、字段定义、常量限额、错误码与非法帧样本），Go 与 .NET 测试必须共同读取同一份夹具并验证双向编解码一致性。
- **8 字节大端帧头**：`[Version:1B=1][Type:1B][StreamID:4B BE][Flags:2B BE][Payload:0..N B]`。
  - `FlagNone = 0x0000`、`FlagFin = 0x0001`、`FlagBinary = 0x0002`。
  - 常量：`MaxChunkBytes = 65536`、`StreamWindowBytes = 524288`、`WindowReplenishThresholdBytes = 262144`、`MaxConcurrentStreams = 64`、`MaxWSMessageSize = 1048576`、`HeartbeatIntervalSeconds = 20`、`HeartbeatTimeoutSeconds = 10`。
- **帧类型**：
  - 控制帧（`StreamID == 0`）：`1=AUTH_HELLO`、`2=AUTH_OK`、`3=AUTH_ERROR`、`4=PING`、`5=PONG`（`10..19` 预留给阶段 2 `mirror-device-auth`）；
  - 执行流帧（`StreamID >= 1`，在 `/exec/v1` 上调用端固定为 `1` 并由中继改写映射至隧道分配的 `StreamID`）：`20=EXEC_OPEN`、`21=EXEC_STARTED`、`22=STDIN_DATA`、`23=STDOUT_DATA`、`24=STDERR_DATA`、`25=EXEC_SIGNAL`、`26=EXEC_EXIT`；
  - 流控与复位：`40=STREAM_WINDOW`、`41=STREAM_RESET`。
- **抢占与排序原则**：`StreamID == 0` 控制帧以及 `EXEC_SIGNAL`、`STREAM_WINDOW`、`STREAM_RESET` 走高优先级控制队列，严格抢占数据队列（`EXEC_OPEN`、`EXEC_STARTED`、`STDIN_DATA`、`STDOUT_DATA`、`STDERR_DATA`、`EXEC_EXIT`），保证既不打乱单流输出顺序又绝不发生心跳/中断/补窗饿死死锁。
- **双向端到端滑动窗口流控**：每流初始上下行窗口各 `512 KiB`；接收端消费满 `256 KiB` 立即回发 `STREAM_WINDOW`，同时中继每个 `StreamHandle` 设收件箱上限防止恶意无视窗口的节点打爆内存。
- **`agentId` 校验规则**：`^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`。

### 3. Go 多平台中继（`relays/mirror-relay/`）

- 独立 Go module：`github.com/leoninew/dotrack-mirror/relays/mirror-relay`，仅依赖 `github.com/coder/websocket v1.8.15`。
- 部署三模式（互斥校验，对标 `conflua/gate`）：
  1. 直连 TLS（`--tls-cert` + `--tls-key`）；
  2. 反向代理终止 TLS（`--trusted-proxy` + `--public-origin https://...` + 可选 `--trusted-proxy-cidrs`）；
  3. 局域网/本地明文模式（显式 `--allow-insecure-http`）。
- 凭据与端点安全：
  - `agents.json` 仅存 `sha256:<hex>` 摘要，原子 temp+fsync+rename 写入，Unix 下权限 `0600`；`--auto-register`（默认开启，可关闭）仅允许长度 `>= 16` 的新 secret 首次 TOFU 注册且受 `--max-agents` 上限约束，绝不复活已 `revoke` 的节点。
  - `GET /tunnel/v1`（WSS）：`AUTH_HELLO` 验权、单调 `generation` 原子替换旧会话（旧连接以 WS 状态码 `4001` 关闭）、双向心跳与超时踢出。
  - `GET /exec/v1`（WSS）：支持两种首帧：
    - `EXEC_OPEN`：分配隧道 `StreamID`，透传全部执行与流控帧（绝不记录或落盘 `callerToken`），关闭时自动清理流并向 A 端发 `STREAM_RESET`；
    - `PING`（`StreamID == 0`）：中继向对应在线 A 端发关联 `PING` 并等待 `PONG`，向 B 端返回带 `relayRttMs`、`agentOnline`、`generation` 的 `PONG` 载荷。
  - `GET /v1/agents`（需鉴权）：校验 `Authorization: Bearer <token>`（常量时间 SHA-256 比对中继 `--api-token` 或任一有效未撤销 `agentSecret`），未带/错误返回 `401`。
  - `GET /healthz`：健康检查返回 JSON 状态、运行模式、版本与在线节点数。
- 发布产物与命名约定：
  - 5 平台裸二进制：`mirror-relay-<version>-<os>-<arch>`（Windows 带 `.exe`），支持 `linux/amd64`、`linux/arm64`、`windows/amd64`、`darwin/arm64`、`darwin/amd64` + 标准 `sha256sum` 格式 `checksums.txt`。
  - 默认 GitHub Releases 仓库：`leoninew/dotrack-mirror`，默认下载 URL 模板：`https://github.com/<repo>/releases/download/v<version>/<assetName>`。

### 4. `DotRack.Plugin.Mirror` 插件设计（`plugins/DotRack.Plugin.Mirror/`）

- 严格遵守 DotRack `0.0.2` 契约：
  - `IDotRackPlugin.Configure` 仅做服务与命令注册，绝不 `BuildServiceProvider()`；
  - 所有标准流经 `ICommandContext.Streams`（`ICommandStreams`）与 `ICommandContext.Output` 访问，禁止直接耦合静态 `Console`；
  - 机密凭据全部走 `ICommandContext.Secrets`（scope `dotrack.mirror`，支持 `agent-secret[:<agentId>]`、`caller-token[:<agentId>]`、`relay-api-token`）或环境变量（`DOTRACK_MIRROR_AGENT_SECRET`、`DOTRACK_MIRROR_CALLER_TOKEN`、`DOTRACK_MIRROR_RELAY_API_TOKEN`），严禁写入 `config.json`。
- 命令树（顶层 `mirror`）：
  - `mirror relay download|path|start|status`：强校验 `checksums.txt` SHA-256、缓存至 `<DataDir>/mirror/relay/<version>/`、支持 `--repo`/`--base-url`/`--binary` 兜底与前台子进程 `Ctrl+C` 优雅退出；
  - `mirror auth set|show|clear`：管理 `ISecretStore` 作用域凭据（支持 `--token-stdin` 与 `--allow-cleartext-fallback`）；
  - `mirror targets` / `mirror ping`：在线节点查询与端到端 RTT 探测（支持 `--output text|json`）；
  - `mirror agent`：主动出站连接中继、指数退避 + 抖动自动重连、A 端本地常量时间 SHA-256 校验 `callerToken`（默认 fail-closed，需 `--allow-no-caller-token` 才允许空 token）、默认 `argv[]` 直接拉起子进程（支持 `--shell`）、并发上限与超时上限、单流背压、优雅中断 + `Process.Kill(entireProcessTree: true)` 进程树清理、`0600` 本地审计日志（`<DataDir>/mirror/audit.jsonl`）；
  - `mirror exec`：`AllowUnmatchedTokens = true` 承接 `--` 透传参数、`stdin`/`stdout`/`stderr` 原始二进制无损流式收发、`Ctrl+C` 远端进程树中止、`--output json` 纯净结构化输出、退出码严格遵守：远端退出 `0–255` 原样透传 / 传输层错误 `255` / 用法错误 `2` / 本地取消未得远端退出 `130`。

## Implementation steps / 实施步骤

1. **`T01`（主责直推）**：建立 `DotRack.Mirror.sln`、空骨架项目占位（确保后续分目录无共享冲突）与 `protocol/mirror-v1/SPEC.md` + `protocol/mirror-v1/fixtures/frames.json` 权威协议契约。
2. **`T02` 与 `T03` 并行**：
   - `T02`（`Go中继开发`，`agy+neon`）：完成 `relays/mirror-relay/` 全部代码、协议夹具测试、并发/背压/重连/鉴权测试、`Dockerfile` 与 `scripts/build-relay.sh`。
   - `T03`（`插件开发`，`agy+neon`）：完成 `plugins/DotRack.Plugin.Mirror/` 协议编解码器、配置与凭据解析、`mirror relay`（download/path/start/status）、`mirror auth`（set/show/clear）、`mirror targets`、`mirror ping` 及 `tests/DotRack.Plugin.Mirror.Tests/` 契约与单元测试。
3. **`T04`（`插件开发`，依赖 `T03`）**：完成 `mirror agent` 与 `mirror exec` 完整流式执行引擎、进程树清理、窗口背压、重连、审计日志及对应单元测试。
4. **`T05`（依赖 `T02`、`T04`）**：完成 `tests/DotRack.Plugin.Mirror.E2E.Tests/` 跨进程真实 Go 中继 + 双目标 `DotRack.Host` E2E、打包与安装闭环脚本 `scripts/pack-plugins.sh` 及使用/运维文档。
5. **整体验证与收尾**：主责汇总所有变更、复跑 Go 全量测试 + 双目标 .NET build/test/pack + 多平台中继构建 + `dotrack doctor --skip-network` 核验并输出 `docs/verification/20261217-mirror-mvp.md`。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-1`、`<workspace>/dotrack-mirror`、主责 `产品（<internal-id>）`（频道 `<internal-id>`）。
- 阶段授权：用户于频道 `<internal-id>` 消息 `#1`、`#3` 明确授权直接组织实施阶段 1（`mirror-mvp`）全部子任务 `T01`–`T05` 至整体验证交付（不含擅自 `git commit`/`push`）。

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261217-mirror-mvp/T01-solution-and-protocol-v1.md` | 无（基线 `7ddff7c`） | `DotRack.Mirror.sln`、多插件与测试工程骨架、`protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/frames.json`（归属 `A01`） |
| T02 | `docs/task/20261217-mirror-mvp/T02-go-mirror-relay.md` | `T01`（协议规范与夹具定稿） | `relays/mirror-relay/` 完整实现与单测、`Dockerfile`、`scripts/build-relay.sh`（归属 `A01`、`A02`、`A03`） |
| T03 | `docs/task/20261217-mirror-mvp/T03-dotnet-plugin-core-relay-ops.md` | `T01`（解决方案与协议夹具定稿） | `DotRack.Plugin.Mirror` 协议层、配置/凭据解析、`mirror relay/auth/targets/ping` 与契约/单测（归属 `A01`、`A03`、`A06`） |
| T04 | `docs/task/20261217-mirror-mvp/T04-dotnet-agent-and-exec.md` | `T03`（协议层与插件骨架验收通过） | `mirror agent` 与 `mirror exec` 流式引擎、进程树终止、背压、重连、审计日志与单测（归属 `A04`、`A05`） |
| T05 | `docs/task/20261217-mirror-mvp/T05-cross-process-e2e-and-docs.md` | `T02`、`T04`（中继与插件验收通过） | 真实跨进程 E2E 测试套件、双目标 `.nupkg` 打包脚本与安装验证、README 与使用运维文档（归属 `A03`、`A04`、`A05`、`A06`） |

依赖图：
- `T01` → `T02`
- `T01` → `T03` → `T04`
- `T02`, `T04` → `T05`

动态执行状态以 Conflua 频道 `<internal-id>` 的频道 `Task` 为准；静态基线与审查结果同步回写下表：

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | 产品（Lead） | `A-T01-1` | `develop @ 7ddff7c + T01` | 已验收：fixtures 12+6+6 校验通过、双目标 build 0 警告、`.nupkg` 打包通过 |
| T02 | accepted | Go中继开发（`<internal-id>`） | `A-T02-1` | `relays/mirror-relay/`、`scripts/build-relay.sh` | 已验收：5/5 包 PASS（含 Docker `-race`）、5 平台产物 `checksums.txt` 5/5 OK |
| T03 | accepted | 插件开发（`<internal-id>`） | `A-T03-1` | `plugins/DotRack.Plugin.Mirror/`、`tests/DotRack.Plugin.Mirror.Tests/` | 已验收：双目标 0 警告、28/28 PASS；主责顺手补齐 `RelayProcessRunner` 传 `serve` 与默认 `agents.json` 路径 |
| T04 | accepted | 插件开发（`<internal-id>`） | `A-T04-1` | `plugins/DotRack.Plugin.Mirror/`、`tests/DotRack.Plugin.Mirror.Tests/` | 已验收：双目标 0 警告、44/44 PASS；控制帧抢占、512 KiB 滑窗、fail-closed、进程树清理、0600 审计与退出码全达标 |
| T05 | accepted | 产品（Lead）+ Go中继开发（文档） | `A-T05-1` | `tests/DotRack.Plugin.Mirror.E2E.Tests/`、`scripts/pack-plugins.sh`、`README.md`、`docs/guides/mirror-usage.md` | 已验收：双目标 E2E 4/4×2 + 单测 44/44×2 + 打包脚本 + 文档代码核对全通过 |

- 集成顺序与责任：
  - 写入边界硬隔离：`T02` 仅写 `relays/mirror-relay/**` 与 `scripts/build-relay.sh`；`T03`/`T04` 仅写 `plugins/DotRack.Plugin.Mirror/**` 与 `tests/DotRack.Plugin.Mirror.Tests/**`；`T05` 仅写 `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`scripts/pack-plugins.sh` 与用户文档（`docs/guides/`、`README.md`）。任何涉及 `protocol/mirror-v1/` 或根目录 `Directory.*.props`/`DotRack.Mirror.sln` 的变更须交回主责统一裁决。
- 分配历史：
  - `2026-12-17 12:58`：`T01` 分配给主责 `产品`（`A-T01-1`），依据频道 `<internal-id>` 消息 `#3` 连续实施授权。
  - `2026-12-17 13:02`：`T01` 验收通过；并行派发 `T02` 给 `Go中继开发`（`A-T02-1`，任务 `T2`）与 `T03` 给 `插件开发`（`A-T03-1`，任务 `T3`）。
  - `2026-12-17 13:16`：`T02` 与 `T03` 实测验收通过；立即派发 `T04` 给 `插件开发`（`A-T04-1`，任务 `T4`）。
  - `2026-12-17 13:26`：`T04` 实测验收通过；启动 `T05`（主责负责真实跨进程 E2E 与打包验证，`Go中继开发` 并行负责使用/运维文档）。
  - `2026-12-17 13:31`：`T05` 与全量整体验证通过，已落盘 `docs/verification/20261217-mirror-mvp.md`。

## Checks and review / 检查与审查记录

- **Go 质量门禁**：`cd relays/mirror-relay && go test -race -count=1 ./...`、`go vet ./...`、`bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist`。
- **.NET 双目标质量门禁**：
  - `dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"`（零警告）
  - `dotnet test DotRack.Mirror.sln -c Release --no-build`（覆盖 `net8.0` 与 `net10.0`）
  - `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"`
- **跨语言与端到端核验**：双目标 `DotRack.Plugin.Mirror.E2E.Tests`（真实 `mirror-relay` + 真实 `DotRack.Host` 隔离 `DOTRACK_HOME` 安装 + `dotrack doctor --skip-network`）。
- 审查状态：依据频道消息 `#3` 授权，计划与 `T01`–`T05` 子任务方案同步接受并立即进入实施。
