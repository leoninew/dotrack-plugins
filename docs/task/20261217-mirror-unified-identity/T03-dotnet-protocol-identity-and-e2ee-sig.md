# Task / 任务：T03 - dotnet-protocol-identity-and-e2ee-sig

最后修改时间: 2026-12-17 17:26:00

## Review status / 审查状态

Accepted

## Goal / 目标

完成 .NET 插件的统一 Ed25519 身份基础层改造（协议 `6..7`、跨语言夹具契约、Ed25519 签名原语、防 MITM E2EE 握手签名/验签、移除 `agent-secret` 凭据定义、设备存储与 `RelayHttpClient` 签名请求），为 `T04` 全量命令与引擎集成做好接口基线。

## Scope & writable boundaries / 范围与可写边界

- **仅允许修改**：`plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档 `docs/task/20261217-mirror-unified-identity/T03-dotnet-protocol-identity-and-e2ee-sig.md`。
- **严禁修改**：`protocol/mirror-v1/**`、`relays/**`、`tests/DotRack.Plugin.Mirror.E2E.Tests/**`、根目录文件。
- **架构红线**：零新增 NuGet 包；严禁静态 `Console.`、`BuildServiceProvider`、引用 `DotRack.Core/Plugins/Host`；双目标 `net8.0;net10.0` 编译 0 警告。

## Detailed requirements / 详细实现要求

1. **协议层扩展（`Protocol/`）**：
   - `MirrorFrameType` 新增 `AuthChallenge = 6`、`AuthResponse = 7`（均归属 `IsControlPriority == true`）；
   - `MirrorProtocolConstants` 新增 4 个 HTTP 签名头常量与 3 个规范签名前缀（`dotrack-mirror-v1:tunnel-auth`、`dotrack-mirror-v1:relay-api`、`dotrack-mirror-v1:e2ee-handshake`）；
   - `MirrorPayloads.cs`：
     - 新增 `AuthChallengePayload`、`AuthResponsePayload`；
     - `AuthHelloPayload` **删除 `AgentSecret`**，新增 `DeviceId`、`KeyAlgorithm`、`PublicKey`；
     - `AuthOkPayload` 新增 `DeviceId`、`Fingerprint`；
     - `PairDecisionPayload` 新增 `AgentDeviceId`、`AgentPublicKey`、`AgentFingerprint`；
     - `E2eeHandshakePayload` 新增 `AgentDeviceId`、`AgentPublicKey`、`Signature`；
   - `AgentIdValidator` 新增 `ResolveDefaultFromHostname(string? machineName = null)`：优先清理规范化 `Environment.MachineName` 为合法 `agentId`（非法字符替换为 `-`，截断至 64 字符，确保以字母/数字开头且长度 >= 2，极端情况回退 `"mirror-host"`）。
2. **Ed25519 密码原语与 E2EE 防 MITM（`Security/`）**：
   - `Ed25519DeviceCrypto.cs` 新增 `BuildTunnelAuthMessage`、`BuildRelayApiMessage`、`BuildE2eeHandshakeMessage`；
   - `MirrorE2eeSession.cs`：
     - 新增 `SignAgentHandshake(string requestId, string agentId, string agentDeviceId, string agentPublicKey, string agentPrivateKeySeed, string clientEphemeralPub, string agentEphemeralPub)` 生成带 Ed25519 签名的 `E2eeHandshakePayload`；
     - `CreateForClient(string requestId, string agentId, X25519KeyPair clientEphemeral, E2eeHandshakePayload? agentHandshake, string? pinnedAgentPublicKey = null, string? pinnedAgentDeviceId = null)`：**强制校验** `agentHandshake` 必须携带 `AgentDeviceId`、`AgentPublicKey` 与合法 `Signature`（不再接受无签名握手），且若提供了 `pinnedAgentPublicKey`（或 `pinnedAgentDeviceId`）必须逐字节相等，否则立即抛出 `MirrorProtocolException(MirrorErrorCodes.E2eeHandshakeFailed, ...)`；
   - `MirrorSecretKeys.cs` & `MirrorCredentialResolver.cs`：**移除 `AgentSecret` 枚举项、键前缀及 `DOTRACK_MIRROR_AGENT_SECRET`**（保留 `CallerToken` 与 `RelayApiToken`）。
3. **存储模型与中继 HTTP 客户端（`Device/`、`Relay/`）**：
   - `PairedTargetRecord` 新增 `AgentDeviceId`、`AgentPublicKey`、`AgentFingerprint`；
   - `RelayAgentInfo` 新增 `DeviceId`、`Fingerprint`；`PairingStatusResponse` 新增 `AgentDeviceId`、`AgentPublicKey`、`AgentFingerprint`；
   - `IRelayHttpClient` / `RelayHttpClient` 支持可选 `RelayApiDeviceAuth`（`AgentId`、`DeviceId`、`PrivateKeySeed`）：当未提供 `bearerToken` 但提供了 `deviceAuth` 时，自动计算并附加 `X-Mirror-Agent-Id`、`X-Mirror-Device-Id`、`X-Mirror-Timestamp`、`X-Mirror-Signature` 四个签名头（`PATH` 不含查询串）。
4. **同步保证解决方案可编译与契约单测全绿**：
   - 更新受影响调用点（如现有 `Agent`/`Commands`/`Exec` 中因移除 `AgentSecret` 或 `CreateForClient` 签名变化引起的最小编译同步——或仅做编译桩，把完整运行时改造留给 `T04`；确保 `DotRack.Mirror.sln` 双目标 0 警告编译通过）；
   - `ProtocolFixtureContractTests` 全量核验 `frames.json`、`device_auth.json`、`stage3.json` 与 `unified_identity.json`（RFC 8032 Vector 2 公钥、指纹、3 套签名 + 篡改拒绝、6 帧样本 + E2EE 签名验证与钉扎公钥不匹配拒绝）。

## Acceptance checks / 验收命令

```bash
dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"
dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build
```

## Execution & delivery log / 接收与交付记录

- 2026-12-17 17:16 由 `插件开发（<internal-id>）` 接收（分配编号 `D-T03-1`，基线 `develop @ 786dd44 + Stage 4 T01`，与 `T04` 连续推进）。
- 2026-12-17 17:26 已完成交付与双目标验证：
  - **协议层（`Protocol/`）**：
    - `MirrorFrameType.cs` 新增 `AuthChallenge = 6`、`AuthResponse = 7`（`IsDefined` 与 `IsControlPriority == true`）。
    - `MirrorProtocolConstants.cs` 新增 4 个 HTTP 签名头常量、3 个域隔离签名前缀与 `AgentStoreSchemaVersion = 2`。
    - `MirrorPayloads.cs` 移除 `AuthHelloPayload.AgentSecret` 改用 `DeviceId`/`KeyAlgorithm`/`PublicKey`，新增 `AuthChallengePayload`/`AuthResponsePayload`，扩展 `AuthOkPayload`（`DeviceId`/`Fingerprint`）、`PairDecisionPayload`（`AgentDeviceId`/`AgentPublicKey`/`AgentFingerprint`）与 `E2eeHandshakePayload`（`AgentDeviceId`/`AgentPublicKey`/`Signature`）。
    - `AgentIdValidator.cs` 新增 `ResolveDefaultFromHostname(string? machineName = null)`。
  - **密码与凭据层（`Security/`）**：
    - `Ed25519DeviceCrypto.cs` 新增 `BuildTunnelAuthMessage`、`BuildRelayApiMessage`、`BuildE2eeHandshakeMessage`。
    - `MirrorE2eeSession.cs` 新增 `SignAgentHandshake(...)`，升级 `CreateForClient(...)` 强制验签并核对可选钉扎 `agentPublicKey`/`agentDeviceId`（拒绝无签、错签或钉扎不匹配并抛 `e2ee_handshake_failed`）。
    - `MirrorSecretKind.cs`、`MirrorSecretKeys.cs`、`MirrorCredentialResolver.cs` 彻底移除 `AgentSecret`、`agent-secret` 与 `DOTRACK_MIRROR_AGENT_SECRET`。
  - **存储与中继 HTTP 客户端（`Device/`、`Relay/`）**：
    - `PairedTargetRecord`、`PairingStatusResponse` 扩展 `AgentDeviceId`/`AgentPublicKey`/`AgentFingerprint`；`RelayAgentInfo` 扩展 `DeviceId`/`Fingerprint`。
    - `RelayHttpClient.cs` 支持可选 `RelayApiDeviceAuth`，无 Bearer 时自动计算并附加 4 个 `X-Mirror-*` Ed25519 签名头（`PATH` 不含查询串）。
  - **跨语言契约测试（`tests/DotRack.Plugin.Mirror.Tests/ProtocolFixtureContractTests.cs`）**：全量核验 `frames.json`、`device_auth.json`、`stage3.json` 与 `unified_identity.json`（RFC 8032 Vector 2 三套确定性签名与篡改拒绝、6 帧样本与 E2EE 防 MITM 验签/钉扎拒绝）。
  - **验证结果**：`DotRack.Plugin.Mirror.csproj` 双目标 0 Warning / 0 Error；`DotRack.Plugin.Mirror.Tests.csproj` **`net8.0` 94/94 PASS、`net10.0` 94/94 PASS**；静态红线扫描 0 命中。
