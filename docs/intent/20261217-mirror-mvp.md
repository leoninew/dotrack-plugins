# Intent / 意图：mirror-mvp

最后修改时间: 2026-12-17 12:56:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- 开发者与自动化 Agent 经常需要在当前环境（环境 B）调用位于另一台内网机器、构建机、容器或异构操作系统（环境 A）上的 CLI 工具并获取精确结果，但环境 A 往往位于 NAT/防火墙之后、无公网 IP、无 root 权限安装 SSHD 或 VPN 虚拟网卡。
- 本阶段构建 `DotRack` 平台的首个正式业务插件 **命令行镜像（`DotRack.Plugin.Mirror`，顶层命令 `mirror`）** 及其配套的轻量 Go 多平台中继服务 **`mirror-relay`**，打通「环境 A 主动出站连中继 → 环境 B 执行命令实时拿结果」的端到端可用闭环：
  - 复用 `conflua/gate` 已验证的隧道复用架构范式（单条出站 WSS、8 字节二进制帧、控制帧抢占数据帧、滑动窗口流控、心跳看门狗、单调 `generation` 替换、哈希凭据存储、TLS/反代/局域网三模式部署）；
  - 充分依托 `DotRack v0.0.2`（`HostApiVersion 0.2`）刚落地的前置底座能力：`ICommandStreams`（`stdin` 与原始二进制 `stdout`/`stderr`）、`--` 参数透传契约、`logging:level`、`ISecretStore` 作用域隔离机密存储及任意 `0–255` 退出码传播；
  - `mirror-relay` 发布为多平台单可执行文件（GitHub Releases + SHA-256 校验，外加多架构 Docker 镜像），插件内置 `dotrack mirror relay` 命令支持按需下载、校验并拉起本地/局域网中继。

## Scope / 范围

### 本阶段纳入范围（Stage 1：MVP）

1. **多插件可扩展仓骨架与跨语言协议基线（`protocol/mirror-v1/`）**：
   - 搭齐 `DotRack.Mirror.sln`、根目录构建基线与跨语言 `mirror-v1` 协议规范及共享 JSON/二进制测试夹具（覆盖帧编解码、流控窗口、鉴权与执行控制消息）。
2. **Go 多平台中继服务（`relays/mirror-relay/`）**：
   - 独立 Go module，极小依赖（`github.com/coder/websocket`）；
   - CLI 子命令：`mirror-relay serve`（直连 TLS / `trusted-proxy` / 局域网 `--allow-insecure-http`、支持 `--auto-register` 与 `--max-agents` 上限）、`mirror-relay agent <add|list|rotate|revoke>`（`agents.json` 仅存 SHA-256 摘要，原子写入 `0600`）；
   - 端点：
     - `GET /tunnel/v1`（WSS）：接收 A 端出站长连隧道（`AUTH_HELLO`/`AUTH_OK`/`AUTH_ERROR`、单调 `generation` 替换旧会话、双向心跳与控制帧优先队列）；
     - `GET /exec/v1`（WSS）：接收 B 端单次命令执行流，按 `agentId` 路由并桥接至 A 端单流 `StreamID`（双向透传 `EXEC_OPEN`/`EXEC_STARTED`/`STDIN_DATA`/`STDOUT_DATA`/`STDERR_DATA`/`EXEC_SIGNAL`/`EXEC_EXIT`/`STREAM_WINDOW`/`STREAM_RESET`）；
     - `GET /v1/agents`（需鉴权）：查询在线 A 端节点清单（`agentId`、OS/架构、主机名、工作目录、上线时间、最近心跳）；
     - `GET /healthz`：健康检查。
   - 多平台构建脚本与 CI/Release 产物矩阵：`linux/amd64`、`linux/arm64`、`windows/amd64`、`darwin/arm64`、`darwin/amd64` + `checksums.txt`（SHA-256）+ 多架构 `Dockerfile`。
3. **DotRack 命令行镜像插件（`plugins/DotRack.Plugin.Mirror/`，双目标 `net8.0;net10.0`，顶层命令 `mirror`）**：
   - **`dotrack mirror relay <download|start|status|path>`**：
     - 默认从 GitHub Releases 下载插件绑定的中继版本并强校验 `checksums.txt` SHA-256，缓存至 `<DataDir>/mirror/relay/<version>/`；
     - 支持通过配置或选项指定自定义下载基址（内网静态服/国内镜像）及 `--binary <local-path>` 本地二进制兜底；
     - 支持直接以前台子进程启动局域网/公网中继并透传 `Ctrl+C` 优雅退出。
   - **`dotrack mirror agent`**（运行在环境 A）：
     - 主动出站 WSS 连接中继，断线指数退避 + 抖动自动重连，实时向 `stderr` 输出连接与执行诊断；
     - **MVP 轻量预共享凭据鉴权**：使用 `(agentId, agentSecret)` 连接中继，并对 B 端传来的 `callerToken` 在 A 端本地执行常量时间 SHA-256 比对（中继不校验也不落盘 `callerToken` 明文；凭据通过 `ISecretStore` scope `dotrack.mirror` 或环境变量注入）；
     - **命令执行引擎**：默认以 `argv[]` 直接启动子进程（避免不必要的 shell 注入），支持显式 `--shell` 模式；支持并发流上限（`--max-concurrent`）、默认超时上限（`--max-timeout`）、单流背压窗口；收到 `EXEC_SIGNAL` 或断线/超时时先发优雅中断再 `Process.Kill(entireProcessTree: true)` 彻底清理进程树；本地落盘 `0600` 审计日志（`<DataDir>/mirror/audit.jsonl`）。
   - **`dotrack mirror exec`**（运行在环境 B）：
     - 语法：`dotrack mirror exec [-t <agent-id>] [--relay <url>] [--cwd <dir>] [--timeout <sec>] [--shell] [--raw] -- <cmd> [args...]`；
     - 依托 DotRack `0.0.2` 的 `--` 透传契约原样转发远端命令与全部参数；
     - 支持 `stdin` 管道流式上行、`stdout`/`stderr` 双通道实时流式下行（含原始二进制字节无损透传）、`Ctrl+C` 跨网触发远端进程树中止；
     - 退出码约定：远端命令正常结束时原样透传其退出码（`0–255`）；中继不可达/节点离线/鉴权失败/协议中断等传输层错误返回约定退出码 `255` 并在 `stderr` 输出明确错误码；`--output json` 模式下输出包含 `transportOk`、`remoteExitCode`、`durationMs`、`stdout`、`stderr`、`timedOut` 的结构化 JSON（`stdout` 绝对纯净）。
   - **`dotrack mirror targets`** / **`dotrack mirror ping`** / **`dotrack mirror auth`**（基础凭据管理）：
     - 查询在线 A 端列表与元信息、端到端 RTT 探测、管理预共享凭据（存入 `ISecretStore`，支持 `--token-stdin` / 环境变量）。
4. **跨语言测试与真实跨进程 E2E（`tests/`）**：
   - Go 中继单元/并发/背压/重连/鉴权测试；
   - .NET 协议夹具双向契约测试与插件单元测试；
   - 真实跨进程 E2E：拉起真实 Go `mirror-relay` + 真实 A 端 `dotrack mirror agent` + 真实 B 端 `dotrack mirror exec`，覆盖流式输出、二进制管道、`stdout`/`stderr` 分离、`--` 透传、自定义退出码、`Ctrl+C` 进程树终止、超时与鉴权失败。

### 明确排除（Non-Goals，留待后续独立 SpecFlow 阶段）

- **不实现受限白名单模式**（命令白名单 `--allow`、路径策略沙箱等按用户决策不在 MVP 实现，后续按需在阶段 3 单独评估）；
- **不实现设备密钥与确认码配对体系**（设备标识、Ed25519 密钥对、首次配对确认码、用户目录可信设备库免重批与即时撤销，按用户决策在 MVP 完成后作为**阶段 2 `mirror-device-auth`** 用 SpecFlow 单独记录实施）；
- **不实现全交互式 PTY 终端**（ConPTY / `openpty` / termios / `SIGWINCH`）；
- **不实现端到端载荷加密（E2EE）与远端能力发现/本地命令映射**（留待阶段 3 评估）。

## Acceptance criteria / 验收标准

- **A01（仓骨架与跨语言协议契约）**：`protocol/mirror-v1/fixtures/` 包含全部帧类型与边界样本，Go `go test ./...` 与 .NET `dotnet test -c Release`（`net8.0;net10.0`）双向契约测试 100% 通过。
- **A02（Go 中继核心能力与部署三模式）**：`mirror-relay` 支持直连 TLS、`trusted-proxy`、局域网 `--allow-insecure-http` 三种模式；`agent add/list/rotate/revoke` 仅保存 SHA-256 摘要；控制帧抢占、单流窗口流控、心跳断线检测、同 `agentId` 单调 `generation` 原子替换旧会话均通过自动化测试。
- **A03（多平台中继产物与插件按需下载运行）**：打包脚本可产出 5 平台中继二进制与 `checksums.txt`；`dotrack mirror relay download/start` 可从可配置下载源（本地 HTTP Mock 模拟 GitHub Releases）下载并校验 SHA-256（篡改哈希时拒绝运行），支持 `--binary` 本地路径直接拉起与 `Ctrl+C` 优雅停止。
- **A04（端到端非交互命令镜像闭环）**：在真实 Go 中继 + 双目标隔离 `dotrack` 宿主下跑通 `agent` ↔ `relay` ↔ `exec`，验证 `argv[]` 与 `--shell` 执行、`--` 参数透传、`stdout`/`stderr` 严格分流、原始二进制 `stdin`→`stdout` 无损透传、精确退出码（`0`/`1`/`42`/`127`）传播、`--output json` 管道纯净度、`targets` 与 `ping`。
- **A05（可靠性、取消中断与基础安全）**：验证错误 `agentSecret` / 错误 `callerToken` 被拒绝（`callerToken` 仅在 A 端本地验权）；验证 `Ctrl+C` 与 `--timeout` 触发远端整棵进程树清理（无孤儿孙进程残留）；验证中继重启后 A 端自动重连恢复；验证大输出在滑动窗口背压下不 OOM；验证凭据通过 `ISecretStore` 隔离落盘不进 `config.json` 且 A 端写入 `0600` 审计日志。
- **A06（双目标打包与安装闭环）**：`DotRack.Plugin.Mirror` 通过 `DotRack.Sdk 0.0.2` 无警告打包为双目标 `.nupkg`（`net8.0;net10.0`），可在独立 `DOTRACK_HOME` 下通过 `dotrack plugin install` 安装并经 `dotrack doctor --skip-network` 检测健康。

## Workload and decomposition / 工作量与拆分

- 阶段 1 横跨协议规范（Go & .NET 共享）、Go 中继服务、.NET 插件（Relay 下载器 + Agent + Exec/管理命令）及跨语言真实进程 E2E，模块边界清晰且天然支持并行推进，进入 Plan 时拟按 **5 个子任务**拆分：
  - `T01`：仓库 `.NET` 解决方案骨架 + `protocol/mirror-v1` 二进制帧协议规范与共享测试夹具；
  - `T02`：Go 中继 `relays/mirror-relay` 核心实现、CLI、多平台构建脚本与 Dockerfile（依赖 `T01`）；
  - `T03`：.NET 协议客户端与 `DotRack.Plugin.Mirror` 基础骨架 + `mirror relay` 按需下载/校验/运行 + `mirror auth`/`targets`/`ping`（依赖 `T01`，可与 `T02` 并行）；
  - `T04`：.NET A 端 `mirror agent` 与 B 端 `mirror exec` 完整流式执行、进程树清理、审计与退出码（依赖 `T03`）；
  - `T05`：Go 中继 + 双目标 `DotRack.Plugin.Mirror` 真实跨进程 E2E、打包安装闭环与使用/运维文档（依赖 `T02`、`T04`）。

## Questions and decisions / 未决问题与决定

1. **仓库名与目录定位（已确认）**：用户于原频道 `<internal-id>` 消息 `#3`、`#5` 拍板新建 `<workspace>/dotrack-mirror`（仓库名 `dotrack-mirror`），内部采用 `plugins/` + `relays/` + `protocol/` 多插件可扩展目录结构。
2. **中继选型与分发方式（已确认）**：采用方案 A（Go 多平台单二进制 + 多架构 Docker 镜像），默认经 GitHub Releases（5 平台 + `checksums.txt` SHA-256）分发，插件支持按需下载校验运行及自定义镜像/本地路径兜底（消息 `#3`、`#5`）。
3. **MVP 鉴权与策略边界（已确认）**：MVP 采用轻量预共享凭据过渡，暂不实现受限白名单模式，顶层插件命令名定为 `mirror`；零信任设备标识、Ed25519 密钥生成与确认码配对（用户目录存储可信设备免反复确认）在 MVP 完成后以独立 SpecFlow 阶段 `mirror-device-auth` 实施（消息 `#3`、`#5`）。
4. **Plan 阶段确认的最终细节（已于频道 `<internal-id>` 消息 `#2`、`#3` 确认）**：
   - 中继 GitHub Releases 默认仓库路径定为 `leoninew/dotrack-mirror`（与 `leoninew/dotrack` 保持一致），并支持配置项、`--repo`、`--base-url` 覆盖及 `--binary <path>` 本地兜底；
   - B 端 `mirror exec` 退出码契约：远端命令正常结束原样透传退出码（`0–255`）；传输层失败（离线/断连/超时/鉴权拒绝/协议异常）返回 `255`（对齐 SSH 惯例，并在 `stderr` 输出明确错误码，`--output json` 通过 `transportOk: false` + `errorCode` 区分）；参数校验错误返回 `2`；本地 `Ctrl+C` 中断且未取得远端退出码时返回 `130`。

## Risks and review / 风险与审查记录

- **风险 1（`DotRack.Sdk 0.0.2` 发布时机）**：`dotrack` 主仓已完成 `0.0.2` 代码推送，若尚未打 `v0.0.2` tag 触发 NuGet.org 发布，开发与 CI 阶段可先使用本地 `dotrack` 打包 feed（`RestoreAdditionalProjectSources`）无缝过渡，待 `v0.0.2` 上架 NuGet.org 后切换直连。
- **风险 2（跨平台控制台编码差异）**：Windows A 端默认代码页（如 CP936/GBK）与 Linux/macOS B 端 UTF-8 间转发文本命令时可能出现编码不一致；MVP 按原始字节透传保真，并在文档与 `--shell` 启动策略中说明 UTF-8 环境变量建议。
- **风险 3（进程树终止边界）**：Windows 与 Unix 优雅中断信号语义不同（Windows 无针对任意子进程的 SIGINT 组播），需在 `T04` 明确宽限期后统一走 `Process.Kill(entireProcessTree: true)` 兜底并用 E2E 验证无孙进程残留。
- **审查记录**：本意图文档依据原频道 `<internal-id>` 消息 `#3`、`#5`、`#11` 已拍板决策起草，并于 `dotrack-mirror` 频道 `<internal-id>` 消息 `#2`、`#3` 完成最终 2 项细节确认与连续实施授权，状态更新为 `Accepted`。
