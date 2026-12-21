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

- 分配与授权：频道任务 `T5`（`<internal-id>` / `alloc-up-t01-01`），由主责 `产品` 在 `messageSeq: 26` 派发。
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`，分支 `develop @ bdc60ae`。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：`开发`（`<internal-id>`）已接收并置为 `in_progress`。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部编码与双目标单元测试，无阻塞；未修改 `MirrorUpCommand.cs` 公开 CLI 选项（留给 `T02`），未改动 `docs/task/20261221-bundle-size-reduction/`，未执行 `git commit` / `git push`。
- 交付：
  1. `plugins/Dotrack.Plugin.Mirror/ControlPlane/ControlPlaneModels.cs`：`ControlPlaneSchema` 新增 `ProcessStartTimeToleranceSeconds`（`2`）、`HostingModeEnvVar`（`DOTRACK_MIRROR_HOSTING_MODE`）、`HostingModeForeground` / `HostingModeService` / `HostingModeDetached`；`AgentRuntimeState` 新增可选字段 `ProcessStartTimeUtc`、`InstanceNonce`、`HostingMode`（保持 `schemaVersion: 1` 前向兼容、零机密）。
  2. `plugins/Dotrack.Plugin.Mirror/ControlPlane/AgentRuntimeStateStore.cs`：新增 `ProcessProbeResult` 与兼容双参数的 `AgentRuntimeStateStore(isPidAlive, probeProcess)`；`DefaultProbeProcess` 安全读取 `Process.StartTime.ToUniversalTime()`（权限/平台异常降级为 `null`）；`IsAgentAlive` 在 `state.ProcessStartTimeUtc` 与实时 `StartTimeUtc` 均存在且绝对差值 `> 2s` 时判定 PID 复用返回 `false`，读取受限或旧快照则回退存活 + `UpdatedAt` 窗口。
  3. `plugins/Dotrack.Plugin.Mirror/Agent/MirrorAgentRunner.cs`：`AgentRunnerOptions` 新增可选 `ProcessStartTimeUtcOverride`、`InstanceNonceOverride`、`HostingModeOverride`，构造函数新增可选 `IEnvironmentVariableProvider? envProvider = null`；启动时生成一次性 16 字节小写 hex `instanceNonce`、采集 `TryGetCurrentProcessStartTimeUtc()`、解析 `DOTRACK_MIRROR_HOSTING_MODE`（缺省 `foreground`）并随每次状态/心跳原子写入 `runtime-state.json`。
  4. `plugins/Dotrack.Plugin.Mirror/Service/AgentServiceModels.cs`：`AgentServiceOperationResult` 新增 `HostingMode`、`FallbackUsed`、`Pid`；`AgentServiceStatusResult` 新增 `HostingMode`。
  5. `plugins/Dotrack.Plugin.Mirror/Service/AgentServiceManager.cs`：新增 `IsSystemdUserUnavailable()` 识别 Linux `systemctl` 缺失（exit `127`）或 user D-Bus 不可用特征，并在 `InstallAsync`（`StartImmediately=true`）中清理不可用 unit 文件后自动降级调用新增公开方法 `StartDetachedFallbackAsync`（Linux 优先 `setsid`，回退 `nohup` 或 `trap '' HUP`；通过 `ProcessStartInfo.ArgumentList` 调用 `/bin/sh -c` 避免 shell 注入，`</dev/null` 绑定空 stdin，`>>"$log" 2>&1` 追加写入 `<DataDir>/mirror/logs/agent-<profile>.log`，注入 `DOTRACK_MIRROR_HOSTING_MODE=detached`，短轮询等待新实例 `runtime-state.json` 就绪，快速退出/超时附日志尾部诊断）；`GetStatusAsync` 暴露 `HostingMode` 与 `serviceState="detached"`；`StopAsync` 对 `detached` 进程走 `IAgentControlPlane.StopAgent` 优雅停机并跳过 `systemctl`；保留 `BuildAgentArguments` 中的 `--foreground` 供 `T02` 协同切换。
  6. `tests/Dotrack.Plugin.Mirror.Tests/ServiceAndShortcutsTests.cs` & `tests/Dotrack.Plugin.Mirror.Tests/MultihostJoinTokenControlPlaneTests.cs`：新增 4 组单测并强化 `runtime-state.json` 元数据/零机密断言；同步更新原 `failServiceInstall` 用例为非 systemd 不可用错误（`Permission denied`）以保持 `--foreground` 失败提示覆盖。
- 版本和证据：基线 `develop @ bdc60ae`（工作区未提交交付）。
- 检查和验收：
  - `dotnet build Dotrack.Plugins.sln -c Release`：`Build succeeded. 0 Warning(s), 0 Error(s)`（`4.26s`）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build`：`net8.0` **137/137 PASS**（`11s`）、`net10.0` **137/137 PASS**（`11s`）
- 风险与未完成项：`detached` 路径已在 Windows 上通过可注入启动器单测覆盖，真实 Linux 容器下 `SIGHUP`/父终端关闭存活态留待 `T02` 集成验收时一并实测；`BuildAgentArguments` 的 `--foreground` 与服务启动器 `DOTRACK_MIRROR_HOSTING_MODE=service` 注入留给 `T02` 与 `MirrorUpCommand.cs` 同步切换。
