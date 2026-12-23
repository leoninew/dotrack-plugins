# Verification / 验证：20261223-mirror-service-env-and-tunnel-watchdog

最后修改时间: 2026-12-23 10:25:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- 意图与计划：[docs/intent/20261223-mirror-service-env-and-tunnel-watchdog.md](../intent/20261223-mirror-service-env-and-tunnel-watchdog.md)、[docs/plan/20261223-mirror-service-env-and-tunnel-watchdog.md](../plan/20261223-mirror-service-env-and-tunnel-watchdog.md)
- 实际代码与测试 diff 范围（7 个已跟踪文件，`+1045 / -54` 行）：
  - `plugins/Dotrack.Plugin.Mirror/Service/IServiceProcessRunner.cs`：新增 `IServicePlatformProvider.ServiceEnvironmentVariables` 默认属性与 `SystemServicePlatformProvider` 白名单非敏感运行环境变量捕获（`DOTNET_ROOT`、`DOTNET_ROOT_ARM64`、`DOTNET_ROOT_X64`、Windows `DOTNET_ROOT(x86)`、Unix `PATH`），自动过滤含 `\r`/`\n`/`\0` 的异常多行值。
  - `plugins/Dotrack.Plugin.Mirror/Service/AgentServiceManager.cs`：实现 `BuildServiceEnvironment(...)` 双重白名单收敛与三平台安全转义渲染（macOS `.plist` XML 转义、Linux `systemd` `\`/`"`/`%` 转义、Windows `.cmd` `"`/`%` 转义、Linux detached 回退透传）；为 `InstallAsync`（`StartImmediately=true`）与 `StartAsync` 新增 `WaitForServiceReadinessAsync`（默认 `10s` 上限、`150ms` 轮询、`state=stopped` 新实例快失败、失败附带 `agent-<profile>.log` 尾部 20 行与操作建议）。
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorServiceCommands.cs`：`MirrorServiceInstallCommand` 补齐透传 `settings.AllowCleartextSecretFallback`。
  - `plugins/Dotrack.Plugin.Mirror/Protocol/IMirrorWebSocketConnector.cs`：`NET9_0_OR_GREATER` 下设置 `ClientWebSocket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(MirrorProtocolConstants.HeartbeatTimeoutSeconds)`。
  - `plugins/Dotrack.Plugin.Mirror/Agent/MirrorAgentRunner.cs`：新增 `TunnelIdlePingInterval` / `TunnelPingTimeout` 可选配置、`utcNowProvider` 可注入时钟与内部 `TunnelLivenessState` 看门狗；支持单调时钟静默与 UTC 墙钟前向跳变（休眠唤醒）触发主动 `PING`（`agent-hb:<seq>`），收到 `PONG` 或任意入站帧即复位，超时未应答则记日志、发 `tunnel_disconnected`（`reason=heartbeat_timeout`）、取消僵死会话并自动重连；探活在途期间暂停续期 `runtime-state.json` 的 `connected` 心跳。
  - `tests/Dotrack.Plugin.Mirror.Tests/ServiceAndShortcutsTests.cs`：适配 4 个 OS 后台服务既有单测以验证真实启动就绪流，并新增 2 个完整单测（`AgentServiceManager_PropagatesAllowlistedRuntimeEnvAndExcludesSecretsAcrossAllPlatforms`、`AgentServiceManager_ServiceStartupReadiness_FailsWithLogTailAndBlocksJoinTokenWhenServiceCrashes`）。
  - `tests/Dotrack.Plugin.Mirror.Tests/AgentExecutionTests.cs`：新增 `MirrorAgentRunner_TunnelHeartbeatWatchdog_DetectsSleepWakeAndHalfOpenSocketAndReconnects` 覆盖健康墙钟前跳保活与休眠半开连接超时重连。
- 范围边界核对：未改动 Go 中继与 `mirror-v1` 线缆协议；未改动 `<VersionPrefix>`（保持 `0.2.6`）；未引入新第三方依赖；隐私与私有基础设施扫描命中数为 `0`。

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | `AgentServiceManager_PropagatesAllowlistedRuntimeEnvAndExcludesSecretsAcrossAllPlatforms` 在 `net8.0` 与 `net10.0` 双目标通过：验证 `SystemServicePlatformProvider` 仅捕获白名单非敏感运行变量并拒绝多行值，验证 macOS `.plist` / Linux `systemd` / Windows `.cmd` 特殊字符（`&`、`%`、`"`）转义、禁止覆盖 `DOTRACK_MIRROR_HOSTING_MODE`/`DOTRACK_HOME`、完全剔除 `DOTRACK_MIRROR_JOIN_TOKEN`/`GITHUB_TOKEN`/`AWS_SECRET_ACCESS_KEY`，并验证 `MirrorServiceInstallCommand` 正确透传 `--allow-cleartext-fallback`。 |
| A02 | 通过 | `AgentServiceManager_ServiceStartupReadiness_FailsWithLogTailAndBlocksJoinTokenWhenServiceCrashes` 及 4 个三平台服务/后台 `mirror up -b` 单测双目标通过：验证正常启动返回 `Pid`；复现 macOS `.NET location: Not found` 崩溃场景时 `InstallAsync` 返回 `service_start_failed` 并附带日志尾部，`mirror up -b` 返回 `ExitCodes.RuntimeError` 且 `joinCodeStore.ListActive` 为空（零 `joinToken` 输出）；验证新实例写入 `state=stopped` 时 `StartAsync` 立即快失败。 |
| A03 | 通过 | `ClientWebSocketConnector` 在 `net10.0` 条件编译启用 `KeepAliveTimeout`；`MirrorAgentRunner_TunnelHeartbeatWatchdog_DetectsSleepWakeAndHalfOpenSocketAndReconnects` 在 `net8.0` 与 `net10.0` 双目标通过：验证 +10h 墙钟跳变下中继回显 `PONG`（`agent-hb:1`）保持 `generation=1` 不误断；半开静默下 `agent-hb:2` 无应答后触发 `Tunnel heartbeat timeout`、`tunnel_disconnected (reason=heartbeat_timeout)` 并自动重连至 `generation=2`。 |
| A04 | 通过 | `dotnet build Dotrack.Plugins.sln -c Release`（`net8.0;net10.0`）0 警告 0 错误；全量双目标单测 `158/158 × 2` 与跨进程 E2E `18/18 × 2` 全绿；`python scripts/agent.py check` 通过；Go 中继 `go vet ./...` 与 `go test ./...` 6/6 包通过（本机 Windows `CGO_ENABLED=0` 未启用 `-race`，CI Linux 作业将自动覆盖 `-race`）。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `dotnet build Dotrack.Plugins.sln -c Release` | **PASS**（`0 Warning(s), 0 Error(s)`，双目标 `net8.0` + `net10.0`，耗时 `5.27s`） |
| `dotnet test Dotrack.Plugins.sln -c Release --no-build --verbosity minimal` | **PASS**（`Dotrack.Plugin.Mirror.Tests`: `net8.0` `158/158`、`net10.0` `158/158`；`Dotrack.Plugin.Mirror.E2E.Tests`: `net8.0` `18/18`、`net10.0` `18/18`） |
| `go vet ./...`（`relays/dotrack-plugin-mirror-relay`，`go1.25.8 windows/amd64`） | **PASS**（退出码 `0`） |
| `go test -race ./...`（`relays/dotrack-plugin-mirror-relay`，Windows 本机） | **未运行（环境限制）**：本机 Windows 默认 `CGO_ENABLED=0`（`go: -race requires cgo`）；已用 `go test ./...` 替代验证全部 6 个包 **PASS**，CI `ubuntu-latest` 作业会运行完整 `go test -race ./...` |
| `python scripts/agent.py check` | **PASS**（派生清单零漂移） |
| `git diff --check` | **PASS**（零空白与行尾异常） |
| 私有基础设施/隐私信息扫描 | **PASS**（`0` 命中） |

## Risks and conclusion / 风险与结论

- **结论**：`A01`–`A04` 全部达成，代码、测试与 SpecFlow 文档已完成闭环；工作区变更保持未提交状态，等待用户确认是否提交（`/conflua:commit`）、推送及是否后续发布补丁版本（如 `0.2.7`）。
- **剩余注意事项**：
  1. 本机 Windows 未启用 CGO，`-race` 竞态检测待推送触发 GitHub Actions Linux CI 复验（本轮未修改任何 Go 代码）。
  2. macOS `launchd` 后台服务的 TCC 权限属于系统安全机制，建议文档或运维中避免将后台 `--workdir` 设为 `~/Documents` 等受保护目录，或在系统设置中显式授予 `dotrack` 文件夹访问权限。
