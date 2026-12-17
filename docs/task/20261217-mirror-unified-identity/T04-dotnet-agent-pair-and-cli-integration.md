# Task / 任务：T04 - dotnet-agent-pair-and-cli-integration

最后修改时间: 2026-12-17 17:26:00

## Review status / 审查状态

Accepted

## Goal / 目标

在 `T03` 基础上完成 .NET 插件全部命令与运行引擎的统一 Ed25519 身份集成：`mirror agent` 零配置自动 hostname + Ed25519 三步握手、`mirror pair` 钉扎 Agent 公钥、`mirror exec --e2ee` 强制防 MITM 验签、`mirror targets`/`capabilities` 自动设备签名鉴权、`mirror auth` 彻底移除 `agent-secret`，并补齐双目标单元测试。

## Scope & writable boundaries / 范围与可写边界

- **仅允许修改**：`plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档 `docs/task/20261217-mirror-unified-identity/T04-dotnet-agent-pair-and-cli-integration.md`。
- **严禁修改**：`protocol/mirror-v1/**`、`relays/**`、`tests/DotRack.Plugin.Mirror.E2E.Tests/**`、根目录文件。

## Detailed requirements / 详细实现要求

1. **`Agent/MirrorAgentRunner.cs` & `Agent/RemoteProcessExecutor.cs` & `Commands/MirrorAgentCommand.cs`**：
   - `AgentRunnerOptions` 删除 `AgentSecret`，改用 `AgentDeviceId`、`AgentPublicKey`、`AgentFingerprint`、`AgentPrivateKeySeed`；
   - `MirrorAgentRunner.RunSingleSessionAsync` 实现三步隧道握手：`AUTH_HELLO` → 接收 `AUTH_CHALLENGE (6)`（收到 `AUTH_ERROR` 立即快速失败返回 `255`）→ Ed25519 签名发送 `AUTH_RESPONSE (7)` → 接收 `AUTH_OK (2)`（收到 `AUTH_ERROR` 快速失败返回 `255`）；连接日志输出 `agentId`、`deviceId`、`fingerprint`、`generation`；
   - `RunControlPollLoopAsync` 发送 `PAIR_DECISION (approved=true)` 时填充 `AgentDeviceId`、`AgentPublicKey`、`AgentFingerprint`；
   - `RemoteProcessExecutor` 在处理 `EXEC_OPEN.e2ee` 时用 Agent 的 Ed25519 私钥签名 `EXEC_STARTED.e2ee`；
   - `MirrorAgentCommand`：`-a|--agent-id` 改为可选（`Required = false`，未传时通过 `AgentIdValidator.ResolveDefaultFromHostname()` 自动获取本机 hostname），新增 `--allow-cleartext-fallback`，自动调用 `DeviceIdentityStore.EnsureInitialized` 获取或创建本机 Ed25519 身份，彻底移除 `agent-secret` 解析。
2. **`Commands/MirrorAuthCommands.cs`**：
   - 更新帮助文案与校验，仅支持 `caller-token` 与 `relay-api-token`（`agent-secret` 返回用法错误退出 `2`）；`mirror auth show` 不再展示 `agent-secret`。
3. **`Commands/MirrorPairCommand.cs`**：
   - 收到 `approved` 后校验 `statusResp.AgentPublicKey` 与 `statusResp.AgentFingerprint` 一致（若存在不一致视为异常并退出 `255`），将其持久化钉扎写入 `<DataDir>/mirror/paired-targets.json` 并在文本/JSON 输出中体现 `agentDeviceId`/`agentFingerprint`。
4. **`Exec/MirrorExecRunner.cs` & `Commands/MirrorExecCommand.cs`**：
   - `MirrorExecCommand` 在启用 `--e2ee` 时读取 `paired-targets.json` 中目标节点的钉扎 `AgentPublicKey`/`AgentDeviceId` 透传给 `MirrorExecOptions`；
   - `MirrorExecRunner` 收到 `EXEC_STARTED.e2ee` 后调用 `MirrorE2eeSession.CreateForClient` 强制验签与钉扎公钥核对，失败时直发 `STREAM_RESET("e2ee_handshake_failed")` 并返回退出码 `255`。
5. **`Commands/MirrorTargetsCommand.cs` & `Commands/MirrorCapabilitiesCommand.cs`**：
   - 优先使用 `relay-api-token`（`--api-token` / `DOTRACK_MIRROR_RELAY_API_TOKEN` / `ISecretStore`）；
   - 若未配置 `relay-api-token`，自动尝试加载本机 `device.json` + `device-private-key` 并以 `RelayApiDeviceAuth`（`AgentId = --agent-id ?? ResolveDefaultFromHostname()`）签名调用 `/v1/agents*`；输出展示 `deviceId`/`fingerprint`。
6. **全量双目标单元测试与重新打包**：
   - 覆盖：`mirror agent` 缺省 hostname + 自动创建 Ed25519 身份 + 三步握手成功/错签 `AUTH_ERROR` 快速失败、`mirror pair` 钉扎 Agent 公钥与篡改指纹拒绝、`mirror exec --e2ee` 验签成功/无签名拒绝/中继替换公钥 MITM 拒绝、`mirror targets`/`capabilities` 无 token 时自动设备签名成功、`mirror auth set agent-secret` 报用法错误退出 `2`。

## Acceptance checks / 验收命令

```bash
dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"
dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build
dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"
```

## Execution & delivery log / 接收与交付记录

- 2026-12-17 17:16 由 `插件开发（<internal-id>）` 接收（分配编号 `D-T04-1`，基线 `develop @ 786dd44 + Stage 4 T01`，随 `T03` 连续推进）。
- 2026-12-17 17:26 已完成全量命令/引擎集成、双目标单测与打包：
  - **Agent 运行引擎与命令（`Agent/MirrorAgentRunner.cs`、`Agent/RemoteProcessExecutor.cs`、`Agent/AuditLogWriter.cs`、`Commands/MirrorAgentCommand.cs`）**：
    - `MirrorAgentCommand` 将 `-a|--agent-id` 改为可选（缺省取 `AgentIdValidator.ResolveDefaultFromHostname()`），新增 `--allow-cleartext-fallback`，自动调用 `DeviceIdentityStore.EnsureInitialized` 获取/创建本机 Ed25519 身份，零 `agent-secret` 依赖。
    - `MirrorAgentRunner` 实现 `AUTH_HELLO` → `AUTH_CHALLENGE(6)` → `AUTH_RESPONSE(7)` → `AUTH_OK(2)` 三步握手（`AUTH_ERROR` 快速失败返回 `255`），日志输出 `deviceId`/`fingerprint`，并在审批 `PAIR_DECISION(approved=true)` 中附加 `AgentDeviceId`/`AgentPublicKey`/`AgentFingerprint`。
    - `RemoteProcessExecutor` 在处理 `EXEC_OPEN.e2ee` 时强制使用 Agent Ed25519 私钥签名 `EXEC_STARTED.e2ee`。
  - **客户端命令与防 MITM（`Commands/MirrorAuthCommands.cs`、`Commands/MirrorPairCommand.cs`、`Commands/MirrorExecCommand.cs`、`Commands/MirrorRunCommand.cs`、`Exec/MirrorExecRunner.cs`、`Commands/MirrorTargetsCommand.cs`、`Commands/MirrorCapabilitiesCommand.cs`）**：
    - `MirrorAuthCommands` 彻底移除 `agent-secret`（传入返回用法错误退出 `2`）。
    - `MirrorPairCommand` 校验 `agentPublicKey` 与 `agentFingerprint` 一致性并持久化钉扎至 `paired-targets.json`（不匹配返回 `255` 且不写入）。
    - `MirrorExecCommand`/`MirrorRunCommand`/`MirrorExecRunner` 在 `--e2ee` 路径加载钉扎公钥强制防 MITM 验签，失败直发 `STREAM_RESET("e2ee_handshake_failed")` 并返 `255`。
    - `MirrorTargetsCommand`/`MirrorCapabilitiesCommand` 优先 `relay-api-token`（Bearer），否则自动以本机 Ed25519 设备身份签名并展示 `deviceId`/`fingerprint`。
  - **双目标验证与打包证据**：
    - `dotnet build plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"` → **0 Warning(s), 0 Error(s)**（`net8.0` & `net10.0`）。
    - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"` → **`net8.0`: 94/94 PASS、`net10.0`: 94/94 PASS**（含新增 `Stage4UnifiedIdentityTests.cs` 及全部升级单测）。
    - `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"` → 成功产出 `artifacts/packages/DotRack.Plugin.Mirror.0.1.0.nupkg`。
    - 静态红线扫描 `Console\.|BuildServiceProvider|DotRack\.(Core|Plugins|Host)|agent-secret|DOTRACK_MIRROR_AGENT_SECRET|AgentSecret` → 0 命中。
