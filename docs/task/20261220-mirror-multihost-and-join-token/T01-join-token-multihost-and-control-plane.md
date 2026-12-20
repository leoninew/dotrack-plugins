# Task / 子任务 T01：join-token-multihost-and-control-plane

最后修改时间: 2026-12-20 12:12:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261220-mirror-multihost-and-join-token.md`、`docs/plan/20261220-mirror-multihost-and-join-token.md`（`rev1`）
- 交付与验收：在 `plugins/Dotrack.Plugin.Mirror/**` 实现 `dmj1_` 自包含接入令牌、配置优先级修复、一控多多机清单与别名路由、极简 `up`/`join` 命令，以及面向未来可视化的控制面契约（`runtime-state.json`、`--events-json`、`IAgentControlPlane`/`IClientControlPlane`、`status`、`disconnect`），并在 `tests/Dotrack.Plugin.Mirror.Tests/**` 补齐双目标单测，满足 `A01`–`A04`
- 工作范围与直接依赖：仅写 `plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**` 与本任务文档；**严禁修改 `relays/**`、`protocol/**`、`tests/Dotrack.Plugin.Mirror.E2E.Tests/**` 与 `../dotrack/**`**；严禁引入静态 `Console.`、`BuildServiceProvider()` 或新第三方 NuGet 包
- 技术方案与检查：
  1. **自包含接入令牌（`Security/JoinTokenCodec.cs`、`Protocol/MirrorProtocolConstants.cs`、`MirrorErrorCodes.cs`、`Security/MirrorSecretKeys.cs`）**：
     - 严格遵守 `protocol/mirror-v1/SPEC.md` §13 与 `protocol/mirror-v1/fixtures/join_token.json`；
     - 保留 `JoinCodeDefaultTtlSeconds = 300`（不破坏既有 `join_code.json` 契约），新增 `UpDefaultJoinCodeTtlSeconds = 900`、`JoinTokenPrefix = "dmj1_"`、`JoinTokenVersion = 1`、`MaxJoinTokenLength = 1024`、`MirrorSecretKeys.EnvJoinToken = "DOTRACK_MIRROR_JOIN_TOKEN"`、`MirrorErrorCodes.AgentIdentityMismatch = "agent_identity_mismatch"`；
     - 在 `ProtocolFixtureContractTests.cs` 逐项验证 `protocol/mirror-v1/fixtures/join_token.json` 全部常量、有效样本双向编解码与无效样本拒绝。
  2. **配置优先级修复（`Configuration/MirrorSettings.cs`、`MirrorSetupConfigShadowDetector.cs`）**：
     - `MirrorSettings.FromContext(ICommandContext, ...)` 优先级统一为：CLI 显式参数 > 环境变量（`DOTRACK_MIRROR__*`，经 `context.GetEnvironmentVariable` 读取）> 目标主机记录（`paired-targets.json` 逐主机 `RelayUrl`）> 插件 Profile（`MirrorProfileSettingsStore`）> 宿主 `IConfiguration`（含 `BundledDefault` 与旧宿主 `config.json`）> 内置默认；
     - `MirrorSetupConfigShadowDetector` 仅检测环境变量覆盖，不再对 `BundledDefault` 或历史宿主 `config.json` 误报 `config_shadowed`；同步更新受影响的旧单测。
  3. **一控多多机清单与别名路由（`Device/TrustStoreModels.cs`、`TrustedDeviceStore.cs`、`Commands/MirrorHostsCommands.cs`、`MirrorUseCommand.cs` 及全部客户端命令）**：
     - `PairedTargetRecord` 向后兼容新增可选 `Alias`、`Tags`、`LastUsedAt`；
     - `TrustedDeviceStore` 新增 `ResolvePairedTarget`、`UpdateHostAlias`（格式 `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$` 且唯一不冲突）、`TouchHostLastUsed`、`RemovePairedTargetBySelector`；
     - 新增 `dotrack mirror hosts`（别名 `ls`，支持 `--tag`、`--probe` 并发探活与 RTT、`--timeout`、`*` 默认标记、`--output json` 含 `schemaVersion: 1`）、`dotrack mirror hosts rename <selector> <newAlias>`、`dotrack mirror hosts remove <selector>`（别名 `rm`）、`dotrack mirror use <selector>`；
     - `exec`/`push`/`pull`/`cp`/`ping`/`capabilities`/`jobs`/`run` 统一支持 `-t <alias|agentId>` 与 `cp <alias>:<path>` 自动解析对应主机的 `AgentId` 与独立 `RelayUrl` 并更新 `LastUsedAt`。
  4. **极简 `up` 与 `join` 命令（`Commands/MirrorUpCommand.cs`、`MirrorJoinCommand.cs`、`MirrorInviteCommand.cs`）**：
     - `dotrack mirror up`：通过 `AgentRuntimeStateStore` 识别本机是否已有活跃同 `agentId` 进程（`state` 为 `connected`/`connecting`、PID 存活且 `updatedAt` 距今 `<= 60s`）；活跃时直接签发 15 分钟新 `dmj1_...` 不抢占隧道（JSON 含 `schemaVersion: 1, alreadyRunning: true`）；否则初始化身份、持久化 Profile、探活（可 `--skip-probe`）、签发 `dmj1_...`（默认 900s，支持 `--no-join-code`/`--join-code-ttl`/`--join-code-uses`/`--events-json`）并启动 `MirrorAgentRunner`；前台交互热键循环**严格通过 `context.Streams.StandardInput`** 响应 `i`（不断连热签发新 `dmj1_...`）、`s`（打印实时状态）、`q`（优雅退出），遇到 stdin EOF 时静默退出热键循环且不终止隧道；
     - `dotrack mirror join [token]`：支持位置参数、`"-"` 经 `ICommandStreams.StandardInput` 读取或 `DOTRACK_MIRROR_JOIN_TOKEN`，支持 `--as <alias>`、`--tag`、`--no-default`、`--no-e2ee`、`--force-pair`、`--skip-probe`、`--timeout`；核验令牌指纹 `f` 与 Agent 返回 `agentFingerprint` 严格一致（不匹配返 `255` 且不写入 `paired-targets.json`）；保存主机记录、设默认目标并执行端到端 `PING`；JSON 输出含 `schemaVersion: 1`；
     - `mirror invite` 保持兼容并同步在输出与 JSON 中补充 `joinToken` 与 `dotrack mirror join <dmj1_...>`。
  5. **可视化控制面预留、状态文件、事件流与双向断开（`ControlPlane/**`、`Agent/MirrorAgentRunner.cs`、`Commands/MirrorStatusAndDisconnectCommands.cs`）**：
     - 新增 `ControlPlane/AgentRuntimeStateStore.cs`（原子写 `<DataDir>/mirror/runtime-state.json`，`schemaVersion: 1`，零机密，维护 `state`/`generation`/`activeSessions[]`，优雅退出标 `stopped` 并清空 `activeSessions`）；
     - 新增 `ControlPlane/AgentControlCommandStore.cs`（`<DataDir>/mirror/control-commands.json`）并接入 `MirrorAgentRunner` 150ms 控制轮询循环：支持 `disconnect_session(streamId)` 精准中断单条活跃 exec/文件流、`disconnect_device(deviceIdOrGrantId, revoke)` 断开指定设备全部活跃流并可选撤销信任、`stop_agent()` 优雅停止运行中隧道；
     - 新增 `ControlPlane/IMirrorEventSink.cs` & `NdjsonMirrorEventSink`：当 `mirror up`/`mirror agent` 传入 `--events-json` 时向 `stderr` 输出单行 NDJSON 生命周期事件（`schemaVersion: 1`）；
     - 新增 `ControlPlane/IAgentControlPlane.cs`、`IClientControlPlane.cs` 及默认实现并注册进 `MirrorPlugin.cs`；
     - 新增 `dotrack mirror status` 与 `dotrack mirror disconnect`（`--stream <id>` / `--device <id> [--revoke]` / `--agent` / `--host <selector>`），JSON 均带 `schemaVersion: 1`。
  6. **必跑验证**：
     - `dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`（0 Warning / 0 Error）；
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build` 双目标（`net8.0` + `net10.0`）全部 PASS；
     - `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` 零警告打包；
     - 静态红线扫描 `plugins/Dotrack.Plugin.Mirror/**/*.cs`（`Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)`）0 命中。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `P2-T01-1`，执行者 `插件开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 258`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（`develop` @ `149c15e`）
- 回报位置与渠道：本任务文档「进展与交付」节及 Conflua 频道 `<internal-id>`（`message_publish` @ `产品`）
- 接收记录：2026-12-20 `插件开发`（`<internal-id>`）已认领 `P2-T01-1`（频道任务 `T54`），已核对意图/计划/任务文档及 `SPEC.md` §13 / `fixtures/join_token.json`，严格在可写范围内实施。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部编码、双目标构建、双目标单测、插件打包与静态红线自查（无阻塞）
- 交付：
  1. **自包含接入令牌（`dmj1_`）**：新增 `plugins/Dotrack.Plugin.Mirror/Security/JoinTokenCodec.cs`，扩展 `Protocol/MirrorProtocolConstants.cs`（保留 `JoinCodeDefaultTtlSeconds = 300`，新增 `JoinTokenPrefix = "dmj1_"`、`JoinTokenVersion = 1`、`MaxJoinTokenLength = 1024`、`UpDefaultJoinCodeTtlSeconds = 900`）、`Protocol/MirrorErrorCodes.cs`（新增 `AgentIdentityMismatch = "agent_identity_mismatch"`）与 `Security/MirrorSecretKeys.cs`（新增 `EnvJoinToken = "DOTRACK_MIRROR_JOIN_TOKEN"`）；`ProtocolFixtureContractTests.cs` 逐字节核验 `protocol/mirror-v1/fixtures/join_token.json` 全部 4 项常量、2 条有效样本与 7 条无效样本；
  2. **配置优先级修复**：更新 `Configuration/MirrorSettings.cs` 统一优先级为 `CLI > 环境变量 (DOTRACK_MIRROR__*) > 目标主机记录 (MirrorTargetResolver) > 插件 Profile (MirrorProfileSettingsStore) > Host IConfiguration (BundledDefault / legacy config.json) > 内置默认`；更新 `MirrorSetupConfigShadowDetector` 仅针对环境变量覆盖发出 `config_shadowed` 警告，消除对 `BundledDefault` 与历史宿主 `config.json` 的误报；
  3. **一控多多机清单与别名路由**：扩展 `Device/TrustStoreModels.cs`（`PairedTargetRecord` 新增 `Alias`/`Tags`/`LastUsedAt`）、`Device/TrustedDeviceStore.cs`（`ResolvePairedTarget`、`UpdateHostAlias`、`TouchHostLastUsed`、`RemovePairedTargetBySelector` 与唯一性校验）、`Device/MirrorPairingService.cs`（支持 `ExpectedAgentFingerprint` 严格 fail-closed 钉扎校验 `agent_identity_mismatch` 与 `Alias`/`Tags` 保存）；新增 `Configuration/MirrorTargetResolver.cs`、`Commands/MirrorHostsCommands.cs`（`hosts`/`ls`、`hosts rename`、`hosts remove`/`rm`）与 `Commands/MirrorUseCommand.cs`；全量客户端命令（`exec`/`push`/`pull`/`cp`/`ping`/`capabilities`/`jobs`/`run`）接入 `-t <alias|agentId>` 与 `cp <alias>:<path>` 逐主机 `RelayUrl` 路由并更新 `LastUsedAt`；
  4. **极简 `up` 与 `join` 命令**：新增 `Commands/MirrorUpCommand.cs`（防抢占复用活跃实例签发 15 分钟 `dmj1_...`、`--events-json`、经 `context.Streams.StandardInput` 的前台 `i`/`s`/`q` 热键循环与 EOF 静默退出不中断隧道）、`Commands/MirrorJoinCommand.cs`（支持位置参数 / `"-"` stdin / `DOTRACK_MIRROR_JOIN_TOKEN`、`--as` / `--tag` / `--no-default` / `--no-e2ee` / `--force-pair` / `--skip-probe`、指纹不匹配 fail-closed 退出 `255`），并更新 `Commands/MirrorInviteCommand.cs` 同步输出 `joinToken`/`joinCommand` 与 `Commands/MirrorAgentCommand.cs` 支持 `--events-json`；
  5. **可视化控制面契约与双向断开**：新增 `ControlPlane/ControlPlaneModels.cs`、`AgentRuntimeStateStore.cs`（原子写零机密 `runtime-state.json`，优雅退出标 `stopped` 并清空 `activeSessions`）、`AgentControlCommandStore.cs`、`IMirrorEventSink.cs`（`NdjsonMirrorEventSink`）、`IAgentControlPlane.cs`/`AgentControlPlane.cs`、`IClientControlPlane.cs`/`ClientControlPlane.cs` 与 `Commands/MirrorStatusAndDisconnectCommands.cs`（`status` 与 `disconnect --stream|--device [--revoke]|--agent|--host`）；挂载 `RemoteProcessExecutor`、`AgentFileTransferHandler` 与 `MirrorAgentRunner`（150ms 控制轮询执行 `disconnect_session`/`disconnect_device`/`stop_agent` 与 5s 心跳刷新），全部注册进 `MirrorPlugin.cs`（零 `BuildServiceProvider()`）；
  6. **双目标测试**：更新 `FakeCommandContext.cs`、`ProtocolFixtureContractTests.cs`、`MirrorPluginRegistrationTests.cs`、`SetupAndProfileSettingsTests.cs`，新增 `tests/Dotrack.Plugin.Mirror.Tests/MultihostJoinTokenControlPlaneTests.cs`。
- 版本和证据：
  - 工作区基线：`develop @ 149c15e`（未提交，严格隔离在 `plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**` 与本任务文档）
  - `dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`：`0 Warning(s), 0 Error(s)`（`net8.0` & `net10.0`）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build`：`net8.0` **129/129 PASS**、`net10.0` **129/129 PASS**（0 Failed, 0 Skipped）
  - `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed`：`0 Warning(s), 0 Error(s)`，产出 `artifacts/packages/dotrack-plugin-mirror.0.1.0.nupkg`（SHA-256：`9b9113732caa28a1cb667efd5d612b93c88382afaa2d03003112f3293bd341d3`）
  - 静态红线扫描 `plugins/Dotrack.Plugin.Mirror/**/*.cs`（`Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)`）：**0 命中**
- 检查和验收：待 `@产品` 审查验收
- 风险与未完成项：无
