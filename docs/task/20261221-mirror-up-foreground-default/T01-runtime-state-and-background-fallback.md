# Task / 子任务 T01：runtime-state-and-background-fallback

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：[docs/intent/20261221-mirror-up-foreground-default.md](../../intent/20261221-mirror-up-foreground-default.md)、[docs/plan/20261221-mirror-up-foreground-default.md](../../plan/20261221-mirror-up-foreground-default.md)，任务 `T01`，方案修订 `rev-1`。
- 交付与验收：完成 `runtime-state.json` 防 PID 复用校验与 Linux 无 `systemd` 脱离终端后台降级能力，对应 `A03`、`A04`。
- 工作范围与直接依赖：
  - 可写文件：`plugins/Dotrack.Plugin.Mirror/ControlPlane/ControlPlaneModels.cs`、`ControlPlane/AgentRuntimeStateStore.cs`、`Agent/MirrorAgentRunner.cs`、`Service/AgentServiceManager.cs`、`Service/AgentServiceModels.cs` 及对应单元测试 `tests/Dotrack.Plugin.Mirror.Tests/**`；
  - 共享约束：不改 `MirrorUpCommand.cs` 公开 CLI 选项（留给 `T02`），保持 `schemaVersion: 1` 与零机密约束；
  - 直接依赖：无。
- 技术方案与检查：
  1. 在 `AgentRuntimeState` 新增 `ProcessStartTimeUtc`、`InstanceNonce`、`HostingMode`，在 `MirrorAgentRunner` 初始化并随心跳原子写盘；
  2. 升级 `AgentRuntimeStateStore.IsAgentAlive` 支持比对系统进程启动时间（容差 `±2s`），在测试中覆盖同 PID 不同启动时间判死、同启动时间判活与读取受限回退三类用例；
  3. 在 `AgentServiceManager` 识别 Linux `systemctl` 缺失或 user D-Bus 不可用特征，提供 `StartDetachedFallbackAsync` 脱离终端启动后台子进程（绑定空 stdin、日志落盘 `agent-<profile>.log`、等待 `runtime-state.json` 就绪探活）并补充跨平台可模拟单测；
  4. 检查入口：`dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release`。

## Handoff and reception / 交接与接收

- 分配与授权：尚未分配（`Draft`）。
- 工作区、基线和前置版本：待派发时核对。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：待接收。

## Progress and submission / 进展与交付

- 进展与阻塞：待启动。
- 交付：待交付。
- 版本和证据：待记录。
- 检查和验收：待执行。
- 风险与未完成项：需重点验证 Linux 容器中父终端关闭（`SIGHUP`）后 `detached` 子进程不退出。
