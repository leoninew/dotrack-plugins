# Plan / 计划：20261220-mirror-multihost-and-join-token

最后修改时间: 2026-12-20 12:12:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261220-mirror-multihost-and-join-token.md](../intent/20261220-mirror-multihost-and-join-token.md)（`Accepted`）
- 覆盖验收编号：`A01`–`A04`
- 基线版本：`dotrack` @ `b97b038`、`dotrack-plugins` @ `149c15e`

## Technical decisions / 技术设计与决策

1. **自包含接入令牌（`Security/JoinTokenCodec.cs` & Go `protocol/v1/join_token.go`）**：
   - `JoinTokenPayload` 字段：`v=1`、`r`（规范化中继基地址）、`a`（`agentId`）、`c`（格式化 `XXXX-XXXX`）、`f?`（16 位小写十六进制被控端指纹）；
   - `JoinTokenCodec.Encode` / `TryParse` / `ParseOrThrow` 严格校验前缀 `dmj1_`、总长 `<= 1024`、无填充 Base64Url、协议版本、URI scheme（`http`/`https`）、`AgentIdValidator`、`JoinCodeCrypto.TryNormalize` 与可选指纹十六进制格式；
   - 新增常量 `MirrorProtocolConstants.JoinTokenPrefix = "dmj1_"`、`JoinTokenVersion = 1`、`MaxJoinTokenLength = 1024`、`UpDefaultJoinCodeTtlSeconds = 900`（不改动 `JoinCodeDefaultTtlSeconds = 300` 以保持第 11 节夹具兼容）；新增 `MirrorSecretKeys.EnvJoinToken = "DOTRACK_MIRROR_JOIN_TOKEN"` 与错误码 `MirrorErrorCodes.AgentIdentityMismatch = "agent_identity_mismatch"`。
2. **配置优先级修复（`Configuration/MirrorSettings.cs` & `MirrorSetupConfigShadowDetector.cs`）**：
   - `MirrorSettings.FromContext(ICommandContext context, ...)` 统一按以下顺序解析（由高到低）：
     1. 显式 CLI 参数（由命令层优先覆盖）；
     2. 环境变量（经 `context.GetEnvironmentVariable("DOTRACK_MIRROR__<KEY>")` 读取，保持单测隔离）；
     3. 目标主机记录（当解析到 `paired-targets.json` 中的目标主机时，采用其 `RelayUrl`）；
     4. 插件 Profile（`<DataDir>/mirror/profiles/<profile>.json`）；
     5. 宿主 `IConfiguration`（用户 `<ConfigDir>/config.json`、`<ConfigDir>/profiles/<profile>.json` 与随包 `<AppDir>/defaults/config.json` `BundledDefault`）；
     6. 内置默认常量。
   - `MirrorSetupConfigShadowDetector` 仅当环境变量覆盖刚写入的 Profile 字段时才输出提示，彻底消除随包默认配置或旧宿主配置触发的 `config_shadowed` 误报；
   - 保留 `MirrorSettings.FromConfiguration(IConfiguration)` 向后兼容签名。
3. **一控多多机清单与别名路由（`Device/TrustStoreModels.cs`、`TrustedDeviceStore.cs`、`Commands/MirrorHostsCommands.cs`、`MirrorUseCommand.cs`）**：
   - `PairedTargetRecord` 向后兼容新增 `Alias`（可选）、`Tags`（可选列表）、`LastUsedAt`（可选 UTC RFC3339）；
   - `TrustedDeviceStore` 新增 `ResolvePairedTarget(dataDir, selector)`（按 `Alias` 不区分大小写或 `AgentId` 查找）、`UpdateHostAlias`（校验 `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$` 且不与其他主机别名或 `AgentId` 冲突）、`TouchHostLastUsed`、`RemovePairedTargetBySelector`；
   - 命令层新增：
     - `dotrack mirror hosts`（别名 `ls`）：列举已配对主机，标记 `*` 当前默认主机，支持 `--tag`、`--probe`（按唯一中继并发探活 / 端到端 `PING`，输出 `online/offline` 与 `rttMs`）、`--timeout`、`--output json`（`schemaVersion: 1`）；
     - `dotrack mirror hosts rename <selector> <newAlias>`；
     - `dotrack mirror hosts remove <selector>`（别名 `rm`）；
     - `dotrack mirror use <selector>`：切换活跃 Profile 的 `DefaultTarget`（存 `AgentId`）与 `RelayUrl`；
   - 全部客户端命令（`exec`/`push`/`pull`/`cp`/`ping`/`capabilities`/`jobs`/`run`）通过公共解析助手支持 `-t <alias|agentId>` 与 `cp <alias>:<path>` 自动解析出 `(AgentId, TargetRelayUrl, PairedTargetRecord)` 并更新 `LastUsedAt`。
4. **极简 `up` 与 `join` 命令（`Commands/MirrorUpCommand.cs`、`MirrorJoinCommand.cs`）**：
   - **`dotrack mirror up`**：
     - 检测 `<DataDir>/mirror/runtime-state.json` 是否存在活跃同 `agentId` 进程（`state` 为 `connected`/`connecting`、进程 PID 存活且 `updatedAt` 距今 `<= 60s`）；若活跃则**智能复用**，不抢占隧道，直接签发 15 分钟新 `dmj1_...` 令牌并退出 `0`（支持 `--output json` 含 `schemaVersion: 1, alreadyRunning: true`）；
     - 若无活跃实例，则初始化 Ed25519 身份、保存非机密 Profile、探测 `/healthz`（支持 `--skip-probe`）、签发 `dmj1_...`（默认 900s，可 `--no-join-code`/`--join-code-ttl`/`--join-code-uses`）、输出精简提示并启动 `MirrorAgentRunner`；
     - 前台交互热键循环严格经 `context.Streams.StandardInput.ReadLineAsync` 实现（零静态 `Console.`）：`i` 热签发新 `dmj1_...` 不断连、`s` 输出当前隧道/会话/信任数状态、`q` 优雅退出；若 stdin 立即 EOF（后台/重定向）则静默退出热键循环且不影响隧道。
   - **`dotrack mirror join [token]`**：
     - 支持位置参数 `dmj1_...`、`"-"`（从 `context.Streams.StandardInput` 读行）或环境变量 `DOTRACK_MIRROR_JOIN_TOKEN`；支持 `--as <alias>`、`--tag`、`--no-default`、`--no-e2ee`、`--force-pair`、`--skip-probe`、`--timeout`；
     - 核验令牌中的可选指纹 `f` 与 Agent 返回的 `agentFingerprint` 严格一致（不匹配即 `agent_identity_mismatch` 返回 `255` 且不写入 `paired-targets.json`）；
     - 写入 `paired-targets.json`（含 `Alias`/`RelayUrl`/`Tags`）、更新 Profile 默认目标（除非 `--no-default`）并执行端到端 `PING` 验证。
   - `mirror invite` 保留为二级运维命令，同步在输出中增加 `joinToken`（`dmj1_...`）与 `dotrack mirror join <dmj1_...>` 提示。
5. **可视化控制面、状态文件、事件流与双向断开（`ControlPlane/**`、`Agent/MirrorAgentRunner.cs`、`Commands/MirrorStatusAndDisconnectCommands.cs`）**：
   - `AgentRuntimeStateStore`（`<DataDir>/mirror/runtime-state.json`，`schemaVersion: 1`，零机密）：记录 `pid`、`agentId`、`agentDeviceId`、`agentFingerprint`、`relayUrl`、`state`、`generation`、`startedAt`、`connectedAt`、`updatedAt` 与实时 `activeSessions[]`（含 `streamId`、`kind`、`clientDeviceId`、`grantId`、`e2ee`、`summary`、`startedAt`）；
   - `AgentControlCommandStore`（`<DataDir>/mirror/control-commands.json`）与 `MirrorAgentRunner` 150ms 控制循环联动：支持 `disconnect_session(streamId)`（精准取消单条 exec/文件流）、`disconnect_device(deviceIdOrGrantId, revoke)`（断开该设备全部活跃流，可选吊销信任）、`stop_agent()`（优雅停止 Agent）；
   - `IMirrorEventSink` / `NdjsonMirrorEventSink`：当 `mirror up`/`mirror agent` 传入 `--events-json` 时向 `stderr` 输出标准单行 NDJSON 生命周期事件（`schemaVersion: 1`）；
   - 抽离 `IAgentControlPlane` / `IClientControlPlane` 及其默认实现注册进 DI，由 `dotrack mirror status` 与 `dotrack mirror disconnect`（`--stream` / `--device [--revoke]` / `--agent` / `--host`）消费。

## Implementation steps / 实施步骤

1. **`T01`（`插件开发`）∥ `T02`（`Go中继开发`）并行实施**（严格文件隔离，零冲突）：
   - `T01` 负责 `plugins/Dotrack.Plugin.Mirror/**` 与 `tests/Dotrack.Plugin.Mirror.Tests/**` 全部实现与双目标单测；
   - `T02` 负责 `relays/dotrack-plugin-mirror-relay/protocol/v1/**` 的 `join_token.go` 与 `TestSharedJoinTokenFixtureContract`（零新增依赖、不改线上中继运行时行为）。
2. **`T03`（`产品` Lead，依赖 `T01`、`T02`）**：
   - 审查 `T01`/`T02` 真实 diff 与静态红线；
   - 编写并运行真实跨进程 **一控二（1 Client → 2 Agents）** E2E 测试（含 `up`/`join --as`、`hosts --probe`、`use`、`-t <alias>`、`cp <alias>:`、热签发与智能复用、`runtime-state.json`、`--events-json`、`status`、`disconnect`）；
   - 出具 `docs/verification/20261220-mirror-multihost-and-join-token.md`，按授权独立提交第 2 期并向用户汇报。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev1`、`<workspace>/dotrack-plugins`（基线 `149c15e`）、主责 `产品`（`<internal-id>`）
- 阶段授权：`<internal-id>` `messageSeq: 258`

| ID | 任务文档 | 写入范围与直接前置 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261220-mirror-multihost-and-join-token/T01-join-token-multihost-and-control-plane.md` | `plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**`、本任务文档；无前置 | `dmj1_` 编解码、配置优先级修复、`up`/`join`/`hosts`/`use`/`status`/`disconnect`、控制面与 `runtime-state.json`/`--events-json` 及双目标单测（`A01`–`A04`） |
| T02 | `docs/task/20261220-mirror-multihost-and-join-token/T02-go-join-token-fixture-contract.md` | `relays/dotrack-plugin-mirror-relay/protocol/v1/**`、本任务文档；无前置 | Go `protocol/v1/join_token.go` 与 `TestSharedJoinTokenFixtureContract` 逐项核验 `fixtures/join_token.json`（`A01`） |
| T03 | `docs/task/20261220-mirror-multihost-and-join-token/T03-multihost-e2e-and-verify.md` | `tests/Dotrack.Plugin.Mirror.E2E.Tests/**`、`docs/**`；前置 `T01`、`T02` | Diff 审查、一控二真实跨进程 E2E 实测、验收报告与第 2 期独立提交（`A01`–`A04`） |

## Checks and review / 检查与审查记录

- Go 侧：`go vet ./...`、`go test -count=1 ./...`、Docker `golang:1.25` `go test -race -count=1 ./...`；
- .NET 侧：`dotnet build Dotrack.Plugins.sln -c Release`（0 Warning / 0 Error）、`Dotrack.Plugin.Mirror.Tests` 双目标全绿、`Dotrack.Plugin.Mirror.E2E.Tests` 跨进程一控二全绿；
- 静态红线扫描：`plugins/Dotrack.Plugin.Mirror/**/*.cs` 中 `Console\.`、`BuildServiceProvider`、`Dotrack\.(Core|Plugins|Host)` 全部 0 命中。
