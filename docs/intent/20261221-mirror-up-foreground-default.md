# Intent / 意图：20261221-mirror-up-foreground-default

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **场景与问题**：
  1. 在 `0.2.3` 中，`dotrack mirror up` 默认尝试安装并启动操作系统用户级后台服务（Windows Task Scheduler / Linux `systemd --user` / macOS `launchd`），需要显式传 `-f|--foreground` 才在前台运行。在 Docker、Kubernetes、WSL 或精简 Linux 容器（如实测 Debian 12 K8s Pod）中普遍不存在 `systemctl` 或 user D-Bus，导致用户首次运行 `dotrack mirror up` 直接报错 `[mirror:service_install_failed]`，不得不额外学习 `-f` 与 `nohup` 拼装命令。
  2. 同时，`AgentRuntimeStateStore.IsAgentAlive` 当前仅校验 `state`、`updatedAt`（60 秒窗口）与 `Process.GetProcessById(pid)`。在短生命周期容器或高频重启环境中，PID 极易被新进程复用，存在误判旧隧道存活或控制面误路由的风险。
- **预期目标**：
  1. **反转 `mirror up` 默认运行模式并精简参数**：`dotrack mirror up` 默认直接在前台建立隧道连接、输出 `dmj1_...` 口令并支持交互热键（`i`/`s`/`q`）；仅在用户显式传入 `--background`（短别名 `-b`）时才启用后台常驻模式，移除冗余的 `-f|--foreground` 开关。
  2. **妥当降级应对无 `systemd` 环境**：当 `--background` 在 Linux 环境中探测不到 `systemctl` 或 `systemd --user` D-Bus 会话时，不再直接报错中断，而是自动降级为独立脱离终端的后台常驻子进程（标准输入绑定空设备、日志统一落盘 `<DataDir>/mirror/logs/agent-<profile>.log`、写入 `runtime-state.json`），确保容器/K8s/WSL 一条命令稳定后台上线并可通过 `mirror status` / `mirror disconnect --agent` 管理。
  3. **加固 `runtime-state.json` 防 PID 复用**：新增 `processStartTimeUtc` 与 `instanceNonce` 字段，由被控端启动时写入并在 `IsAgentAlive` 判定中结合系统进程启动时间校验，消除 PID 复用误判。
- **约束**：
  - 严格遵守 `AGENTS.md` 架构约束，不引入新的第三方 NuGet 依赖，不向 `runtime-state.json` 写入任何私钥或敏感凭据；
  - 保留 `mirror up` 在已有活跃本机隧道时“智能复用隧道并仅签发新 `dmj1_...`”的反顶号能力；
  - 本变更属于早期快速迭代期 CLI 收口，不做旧版 `-f|--foreground` 永久双轨兼容（按需明确报错迁移提示即可）。

## Scope / 范围

- **本轮纳入**：
  - `MirrorUpCommand` 参数与默认行为重构：默认前台运行；新增 `-b|--background`；移除 `-f|--foreground`；调整 `--events-json`、`--list-codes`、`--clear-codes` 的互斥规则（`--events-json` 不允许与 `--background` 同传）；
  - `AgentServiceManager` 与后台启动器：系统服务安装命令同步改为调用不带 `-f` 的前台 `dotrack --profile <profile> mirror up --no-join-code --skip-probe ...`；新增 Linux 无 `systemd`/D-Bus 场景下的脱离终端子进程（detached process）后台降级启动与状态/停机衔接；
  - `AgentRuntimeState` 与 `AgentRuntimeStateStore`：新增 `processStartTimeUtc`、`instanceNonce` 与 `hostingMode`（`foreground | service | detached`），升级 `IsAgentAlive` 判活逻辑；
  - 单元测试、跨进程 E2E 测试及 `docs/guides/mirror-usage.md`、`README.md`、`dotrack-mirror` skill 文档同步更新。
- **本轮不包含**：
  - 不修改 Go 中继（`dotrack-plugin-mirror-relay`）及 `mirror-v1` 线协议；
  - 不改造 Windows 计划任务或 macOS `launchd` 的原生托管机制（仅同步其内嵌命令参数）；
  - 不在当前阶段引入 UDS / Named Pipe 替代 JSON 控制面文件。

## Acceptance criteria / 验收标准

- A01：无参数执行 `dotrack mirror up` 默认在前台连接中继、输出 `dmj1_...` 与 `i`/`s`/`q` 热键提示；配合 `--events-json` 正常向 `stderr` 输出 `schemaVersion: 1` NDJSON 事件；`--background` 与 `--events-json`/`--list-codes`/`--clear-codes` 互斥并报退出码 `2`。
- A02：在具备系统用户级服务管理器的 Windows / macOS / Linux 上执行 `dotrack mirror up --background`，正常安装并启动用户级服务、输出 `dmj1_...` 并立即退出 `0`；服务启动器内部执行前台 `mirror up --no-join-code --skip-probe`，不递归注册。
- A03：在缺少 `systemctl` 或无 `systemd --user` D-Bus 会话的 Linux 容器环境执行 `dotrack mirror up --background`，自动降级为独立后台常驻子进程并立即退出 `0`（输出日志路径、`hostingMode: detached` 与 `dmj1_...`），父 shell 退出后隧道保持存活，且后续重复执行 `dotrack mirror up`（含不带 `--background`）可命中智能复用并签发新口令，执行 `dotrack mirror disconnect --agent` 可优雅停机。
- A04：`runtime-state.json` 持久化 `processStartTimeUtc`（ISO-8601 UTC）、`instanceNonce`（随机 16+ hex）与 `hostingMode`（零机密）；当系统存在同 PID 但启动时间偏差超过容差（如 `> 2s`）的无关进程时，`IsAgentAlive` 返回 `false`，不发生误判。
- A05：`Dotrack.Plugins.sln` 双目标（`net8.0` + `net10.0`）构建零警告，单测与跨进程 E2E 测试全通过，且文档与 `dotrack-mirror` skill 同步刷新无漂移。

## Workload and decomposition / 工作量与拆分

- **拆分理由**：涉及两个边界清晰的层次——底层运行态契约与后台降级执行器（`ControlPlane` + `Service` + `Agent`）以及上层 CLI 入口与测试/文档刷新（`Commands` + E2E + 文档/Skill）。拆分为 `T01` 与 `T02` 两个串行子任务可降低单次审查 Diff 体积并清晰隔离验证范围：
  - `T01`：`runtime-state.json` 防 PID 复用字段与 Linux 无 `systemd` 脱离终端后台降级能力；
  - `T02`：`mirror up` 默认前台与 `--background` 参数重构、服务启动器参数同步、E2E 与文档/Skill 更新。

## Questions and decisions / 未决问题与决定

- **参数拼写规范**：用户反馈中写作 `--backgroud`，规范 CLI 选项名采用标准英文拼写 `--background`（短选项 `-b`），避免拼写错误固化进公开契约。
- **降级后 `mirror service status` 展示**：无 `systemd` 容器降级为 `detached` 后台模式时，`mirror status` 与 `mirror service status` 均展示 `hostingMode=detached` 及实时 `runtime-state.json` 状态，`mirror service stop` 仍优先走 `IAgentControlPlane.StopAgent` 优雅停机，保证运维命令面一致。
- **反顶号智能复用与默认前台的交互**：当本机已有活跃后台（`service` 或 `detached`）Agent 时，再执行 `dotrack mirror up`（不带 `--background`）依然先命中智能复用分支签发新口令并退出 `0`，避免误抢当前在线隧道。

## Risks and review / 风险与审查记录

- **风险**：
  1. 跨平台 `Process.StartTime` 在极少数受限沙箱或权限隔离进程上可能抛出 `Win32Exception` / `InvalidOperationException`；需按平台安全处理（仅在可读取目标进程启动时间且与记录偏差超容差时判死，读取权限异常时回退既有 `HasExited` + `UpdatedAt` 窗口判断，避免误杀健康进程）；
  2. Linux 脱离终端子进程需确保重定向 `stdin`（`/dev/null`）与 `stdout`/`stderr`（追加到 `agent-<profile>.log`），并验证 `SIGHUP` 免疫或子进程脱离进程组，避免 SSH/ttyd 会话关闭连带杀掉后台 Agent。
- **审查与授权来源**：源自 Conflua 频道 `<internal-id>` `messageSeq: 19`（`用户`），当前状态为 `Draft`，待用户审查确认后进入实施阶段。
