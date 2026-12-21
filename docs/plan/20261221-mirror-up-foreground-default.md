# Plan / 计划：20261221-mirror-up-foreground-default

最后修改时间: 2026-12-21 16:17:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261221-mirror-up-foreground-default.md](../intent/20261221-mirror-up-foreground-default.md)
- 已确认范围：`mirror up` 默认前台运行、`--background`（`-b`）后台托管及无 `systemd` 脱离终端降级、`runtime-state.json` 防 PID 复用（`processStartTimeUtc` + `instanceNonce` + `hostingMode`）、测试与文档同步。
- 覆盖验收编号：`A01`–`A05`。

## Technical decisions / 技术设计与决策

1. **`runtime-state.json` 防 PID 复用契约（保持 `schemaVersion: 1` 前向兼容）**：
   - 在 `AgentRuntimeState` 新增可选字段：`ProcessStartTimeUtc`（`string?`，ISO-8601 UTC）、`InstanceNonce`（`string?`，16 字节随机小写 hex）与 `HostingMode`（`string?`：`"foreground"` / `"service"` / `"detached"`）；
   - `MirrorAgentRunner` 启动时生成一次性 `instanceNonce`，采集当前进程 `Process.GetCurrentProcess().StartTime.ToUniversalTime()`（捕获平台异常允许降级为 `null`），并写入每次心跳刷新的 `runtime-state.json`；
   - `AgentRuntimeStateStore` 新增可注入探测委托（默认查询 `Process.GetProcessById(pid)` 的存活态与 `StartTimeUtc`）：当 `state.ProcessStartTimeUtc` 非空且系统进程 `StartTimeUtc` 可读取、两者绝对差值 `> 2s` 时判定 PID 已被复用，返回 `false`。
2. **`mirror up` CLI 参数与默认行为收口**：
   - 移除 `-f|--foreground`；新增 `-b|--background`（默认 `false`）；
   - 保留 `up` 开头的 `IsAgentAlive` 智能复用分支（已有活跃隧道时零中断出码并退出 `0`）；
   - 互斥校验：
     - `--list-codes`、`--clear-codes`、`--background` 彼此互斥；
     - `--events-json` 与 `--background`、`--list-codes`、`--clear-codes` 互斥（默认前台即可直接配 `--events-json`）；
   - 隐藏/内部标识或环境变量区分托管来源（如 `DOTRACK_MIRROR_HOSTING_MODE=service|detached`），避免向公开 CLI 增加多余参数。
3. **Linux 无 `systemd` 后台降级策略**：
   - `AgentServiceManager.InstallAsync` 在 Linux 尝试 `systemctl --user daemon-reload` / 启用服务前或失败返回 `systemctl` 不存在 / D-Bus 不可用（常见退出码 `127`、连接 bus 失败）时，由 `MirrorUpCommand`（或 `AgentServiceManager` 的 `StartDetachedAsync`）自动触发脱离终端的后台子进程启动；
   - 降级启动命令：通过 `setsid`（可用时）或 `nohup` / 独立 `ProcessStartInfo`（`UseShellExecute = false`，`RedirectStandardInput = false` 绑定 `/dev/null`，日志追加重定向到 `<DataDir>/mirror/logs/agent-<profile>.log`，环境注入 `DOTRACK_MIRROR_HOSTING_MODE=detached`）启动 `dotrack --profile <profile> mirror up --no-join-code --skip-probe ...`；
   - 启动后短轮询等待（上限如 `5s`，每 `150ms` 读一次 `runtime-state.json`）确认子进程已存活（或捕获快速退出错误并输出日志尾部），再签发 `dmj1_...` 并输出清晰提示（标明已从 `systemd` 降级为 `detached` 后台模式、PID、日志路径与停机命令 `dotrack mirror disconnect --agent`）。
4. **服务启动器与控制面统一**：
   - `AgentServiceManager.BuildAgentArguments` 去掉 `--foreground`（因 `mirror up` 默认即前台）；
   - Windows/macOS/Linux 原生服务启动器环境注入 `DOTRACK_MIRROR_HOSTING_MODE=service`；
   - `mirror status` 与 `mirror service status` 展示 `hostingMode`，且 `mirror disconnect --agent` 与 `mirror service stop` 对 `detached` 进程均能通过 `control-commands.json` 优雅停机。

## Implementation steps / 实施步骤

1. **T01（底层运行态与后台降级能力）**：扩展 `ControlPlaneModels.cs`、`AgentRuntimeStateStore.cs`、`MirrorAgentRunner.cs` 与 `AgentServiceManager.cs`，补齐防 PID 复用与 Linux 无 `systemd` 脱离终端后台降级逻辑及单元测试。
2. **T02（CLI 入口、测试与文档同步）**：重构 `MirrorUpCommand.cs` 参数契约与互斥校验，同步 `MirrorStatusAndDisconnectCommands.cs` 与 `MirrorServiceCommands.cs` 输出，刷新单元测试、跨进程 E2E 测试、仓库文档（`README.md`、`docs/guides/mirror-usage.md`）与 `dotrack-mirror` skill（并跑 `python scripts/agent.py sync && check`）。
3. **集成验收**：双目标（`net8.0` + `net10.0`）全量编译测试、容器无 `systemd` 场景实测验证并记录 `docs/verification/20261221-mirror-up-foreground-default.md`。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-1`，权威根 `<workspace>/dotrack-plugins`，主责 `产品`
- 阶段授权：源自频道 `<internal-id>` `messageSeq: 21, 23` 用户授权，由执行成员 `开发`（`<internal-id>`）串行实施 `T01 → T02`，主责审查并完成阶段 2 集成验收

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | [docs/task/20261221-mirror-up-foreground-default/T01-runtime-state-and-background-fallback.md](../task/20261221-mirror-up-foreground-default/T01-runtime-state-and-background-fallback.md) | 无 | `runtime-state.json` 防 PID 复用 + Linux 无 `systemd` 后台降级执行器与单测（A03, A04） |
| T02 | [docs/task/20261221-mirror-up-foreground-default/T02-up-cli-and-docs-sync.md](../task/20261221-mirror-up-foreground-default/T02-up-cli-and-docs-sync.md) | T01 审查接受 | `mirror up` 默认前台 / `--background` 入口、E2E、指南与 skill 同步（A01, A02, A03, A05） |

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | `开发`（`<internal-id>`） | `alloc-up-t01-01` | `develop @ bdc60ae` 工作区交付（频道任务 `T5`） | 已审查接受；`DetachedLaunchScript` 强制 LF 已随 `T02` 一并修复 |
| T02 | accepted | `开发`（`<internal-id>`） | `alloc-up-t02-01` | `develop @ bdc60ae + T5` 工作区交付（频道任务 `T8`） | 已审查接受；主责补齐 `docs/guides/mirror-usage.md` 2 处残留标题/步骤文案 |

- 集成顺序与责任：`T01 → T02 → 主责集成验收`（已完成）。
- 分配历史：`alloc-up-t01-01`（`T5`，`done`）→ `alloc-up-t02-01`（`T8`，`done`）。

## Checks and review / 检查与审查记录

- **检查入口**：
  - `dotnet build Dotrack.Plugins.sln -c Release`
  - `dotnet test Dotrack.Plugins.sln -c Release --no-build`
  - `python scripts/agent.py sync && python scripts/agent.py check`
  - `uv run --with pytest python -m pytest scripts/test_agent.py`
- **当前状态**：`Accepted`，验收报告见 [docs/verification/20261221-mirror-up-foreground-default.md](../verification/20261221-mirror-up-foreground-default.md)。
