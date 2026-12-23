# Plan / 计划：mirror-service-env-and-tunnel-watchdog

最后修改时间: 2026-12-23 10:18:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：`docs/intent/20261223-mirror-service-env-and-tunnel-watchdog.md`（状态：`Accepted`）
- 覆盖验收标准：`A01`、`A02`、`A03`、`A04`

## Technical decisions / 技术设计与决策

### 1. 后台服务白名单运行环境变量透传（对应 A01）
- **`IServicePlatformProvider`（`plugins/Dotrack.Plugin.Mirror/Service/IServiceProcessRunner.cs`）**：
  - 新增带默认返回 `null` 的属性 `IReadOnlyDictionary<string, string>? ServiceEnvironmentVariables => null;`（保持对已有测试桩的源码级兼容）。
  - `SystemServicePlatformProvider` 实现 `ServiceEnvironmentVariables`，按固定白名单从 `_envProvider` 读取非空值并剔除 `\r`/`\n`：
    - 全平台：`DOTNET_ROOT`、`DOTNET_ROOT_ARM64`、`DOTNET_ROOT_X64`；
    - Windows 额外包含：`DOTNET_ROOT(x86)`；
    - Unix（macOS / Linux）额外包含：`PATH`。
- **`AgentServiceManager`（`plugins/Dotrack.Plugin.Mirror/Service/AgentServiceManager.cs`）**：
  - 提取统一辅助方法 `BuildServiceEnvironment(string hostingMode)`：合并允许的白名单变量（再次校验白名单与单行非空，防止测试或扩展误注入敏感键），并由 `DOTRACK_MIRROR_HOSTING_MODE` 与 `DOTRACK_HOME` 最后写入以保证最高优先级。
  - 三平台安全渲染：
    - macOS `.plist`：在 `<key>EnvironmentVariables</key><dict>...</dict>` 中按顺序输出全部键值，统一 `XmlEscape`。
    - Linux `systemd` unit：输出 `Environment="<key>=<escaped>"`，新增 `% -> %%` 转义（防止 systemd specifier 误展开）并保留 `\`、`"` 转义。
    - Windows `.cmd`：输出 `set "<key>=<escaped>"`，新增 `% -> %%` 转义与 `"` 转义。
    - Linux detached 回退（`StartDetachedFallbackAsync`）：同样通过 `BuildServiceEnvironment(ControlPlaneSchema.HostingModeDetached)` 构造 `DetachedProcessRequest.EnvironmentVariables`。
- **`MirrorServiceInstallCommand`（`plugins/Dotrack.Plugin.Mirror/Commands/MirrorServiceCommands.cs`）**：
  - 在构建 `AgentServiceInstallOptions` 时透传 `AllowCleartextFallback = settings.AllowCleartextSecretFallback`。

### 2. OS 后台服务启动就绪探测（对应 A02）
- **`AgentServiceManager`**：
  - 保留原有 `DefaultDetachedReadyTimeoutSeconds = 5`；新增 `DefaultServiceReadyTimeoutSeconds = 10`、`ServiceFailureLogTailLines = 20`，并通过内部构造函数支持注入 `serviceReadyTimeout`（默认 `10s`，单测可注入短超时和零延迟 `delayAsync`）。
  - 在 `InstallAsync`（`StartImmediately == true`）与 `StartAsync` 启动命令返回 `0` 前，记录 `priorStatus = _agentControlPlane.GetStatus(dataDirectory)`（含 `priorWasAlive`、`priorNonce`、`priorStartedAt`）。
  - 抽取统一的 `WaitForServiceReadinessAsync(string action, string dataDirectory, AgentServiceSpec spec, bool priorWasAlive, string? priorNonce, string? priorStartedAt, CancellationToken cancellationToken)`：
    - 若 `_serviceReadyTimeout <= TimeSpan.Zero`，直接跳过等待（兼容仅测静态渲染/命令序列的测试，但生产默认始终为 `10s`）。
    - 轮询 `_agentControlPlane.GetStatus(dataDirectory)`：
      - 当 `status.IsAlive && runtime is not null` 且满足 `IsNewRuntime(runtime, priorNonce, priorStartedAt)`（或 `priorWasAlive` 且运行态保持活跃）时立即返回就绪（携带 `runtime.Pid`）。
      - 当观察到新实例（`InstanceNonce != priorNonce`）已经落盘为 `state == "stopped"` 时立即快失败。
      - 超时未就绪或快失败时，读取 `ReadLogs(dataDirectory, spec.Profile, ServiceFailureLogTailLines)` 并返回 `Failure(action, spec, installed: true, "service_start_failed", ...)`，附带日志尾部及排查提示（`dotrack mirror service logs` / `dotrack mirror service uninstall`）。
  - `MirrorUpCommand` 已检查 `if (!serviceResult.Ok)` 并在失败时直接返回 `ExitCodes.RuntimeError` 且不执行 `IssueJoinToken`，因此只需 `InstallAsync` 返回失败即可自然阻断假可用令牌签发。

### 3. Agent 隧道应用层心跳看门狗与 `.NET 9+` `KeepAliveTimeout`（对应 A03）
- **`ClientWebSocketConnector`（`plugins/Dotrack.Plugin.Mirror/Protocol/IMirrorWebSocketConnector.cs`）**：
  - 在 `#if NET9_0_OR_GREATER` 下设置 `socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(MirrorProtocolConstants.HeartbeatTimeoutSeconds);`。
- **`MirrorAgentRunner`（`plugins/Dotrack.Plugin.Mirror/Agent/MirrorAgentRunner.cs`）**：
  - 在 `AgentRunnerOptions` 新增两个可选超时覆盖项（仅用于测试或高级调优，默认 `null` 时按 `AUTH_OK` 自动计算）：
    - `TimeSpan? TunnelIdlePingInterval { get; init; }`（默认 `HeartbeatIntervalSec + HeartbeatTimeoutSec`，即 `30s`）
    - `TimeSpan? TunnelPingTimeout { get; init; }`（默认 `HeartbeatTimeoutSec`，即 `10s`）
  - 构造函数新增可选 `Func<DateTimeOffset>? utcNowProvider = null`（默认 `static () => DateTimeOffset.UtcNow`），零破坏兼容全部既有调用方。
  - 在 `RunSingleSessionAsync` 维护原子共享活性状态：
    - `lastInboundMonoTicks`（`Stopwatch.GetTimestamp()`）
    - `lastInboundUtcTicks`（`_utcNow().Ticks`）
    - `activePingSentMonoTicks`（`0` 表示当前无在途主动探针）
    - `activePingSequence`（递增探针序号，载荷 `agent-hb:<seq>`）
    - `heartbeatTimedOut`（`0/1` 标记）
  - 入站读循环收到任意非空 `MirrorFrame` 时刷新三项状态并清零 `activePingSentMonoTicks`。
  - 在 `RunControlPollLoopAsync` 每轮检查：
    - 若已有在途主动 `PING` 且 `Stopwatch.GetElapsedTime(activePingSentMonoTicks) >= pingTimeout`：标记 `heartbeatTimedOut = 1`，输出 `[mirror:tunnel_disconnected] Tunnel heartbeat timeout (...)`，调用 `sessionCts.CancelAsync()` 立即中止读循环。
    - 若无在途探针且满足 `monoElapsed >= idlePingInterval || wallForwardElapsed >= idlePingInterval`：记录 `activePingSentMonoTicks` 并通过 `sender.TryEnqueueControl` 发送高优先级 `PING`（载荷 `agent-hb:<seq>`）；若队列已关闭则立即取消会话。
    - 仅当 `Volatile.Read(ref activePingSentMonoTicks) == 0` 时执行 5 秒周期 `refreshRuntimeState()`，避免对疑似半开连接持续续期 `connected`。
  - 读循环捕获因 `heartbeatTimedOut == 1` 引起的 `OperationCanceledException` 时跳过冗余异常日志，走正常 `finally` 释放死套接字、发出 `tunnel_disconnected` 事件（`Reason = "heartbeat_timeout"`）并返回 `SessionOutcome.ConnectedThenDisconnected`，由外层循环立即转 `reconnecting` 并重连。

### 4. 回退策略
- 全部改动均为向后兼容增量修复，不改变任何既有文件格式、CLI 参数名或线缆协议帧结构；如遇回归可直接单提交回退对应类。

## Implementation steps / 实施步骤

1. 更新 `IServiceProcessRunner.cs`：新增 `ServiceEnvironmentVariables` 契约与 `SystemServicePlatformProvider` 白名单捕获实现。
2. 更新 `AgentServiceManager.cs` 与 `MirrorServiceCommands.cs`：实现三平台环境变量安全渲染、OS 服务启动就绪轮询与失败日志尾部透出、`AllowCleartextSecretFallback` 透传。
3. 更新 `IMirrorWebSocketConnector.cs` 与 `MirrorAgentRunner.cs`：添加 `NET9_0_OR_GREATER` `KeepAliveTimeout` 与跨双目标的应用层心跳探活/休眠自愈看门狗。
4. 更新并扩充 `tests/Dotrack.Plugin.Mirror.Tests/ServiceAndShortcutsTests.cs` 与 `tests/Dotrack.Plugin.Mirror.Tests/AgentExecutionTests.cs`：适配模拟运行器的就绪写盘，并新增覆盖 A01–A03 全部场景的确定性单元测试。
5. 运行完整多语言门禁（`dotnet build`、`dotnet test`、Go `vet`/`test -race`、`scripts/agent.py check`）并填写 `docs/verification/20261223-mirror-service-env-and-tunnel-watchdog.md`。

## Checks and review / 检查与审查记录

- 检查入口：
  - `dotnet build Dotrack.Plugins.sln -c Release`
  - `dotnet test Dotrack.Plugins.sln -c Release`
  - `go vet ./...` & `go test -race ./...`（目录：`relays/dotrack-plugin-mirror-relay`）
  - `python scripts/agent.py check`
- 实施与验收实测证据将在完成后同步记录于 `docs/verification/20261223-mirror-service-env-and-tunnel-watchdog.md`。
