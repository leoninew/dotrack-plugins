# Task / 子任务 T03：dotnet-ed25519-and-trust-store

最后修改时间: 2026-12-17 13:45:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-device-auth.md`、`docs/plan/20261217-mirror-device-auth.md`（任务 `T03`，方案修订 `rev-1`）。
- 交付与验收：实现 .NET 侧 `protocol` `10..17` 帧与 `device_auth.json` Ed25519 签名/验签契约测试、Ed25519 密钥原语、设备身份存储（`device.json` + `ISecretStore` `device-private-key`）、可信设备库/待审队列/审批与撤销状态原子存储、`dotrack mirror device <init|show|rotate>`、`dotrack mirror trust <list|pending|approve|reject|revoke>` 与双目标单测；归属验收 `B01`、`B03`、`B06`。
- 工作范围与直接依赖：仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档进度区；依赖 `T01`。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `B-T03-1`，执行者 `插件开发（<internal-id>）`，授权依据频道 `<internal-id>` 消息 `#15`，频道任务短号 `T8`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 8cd31bc + Stage 2 T01`），前置 `T01` 已验收完成，`BouncyCastle.Cryptography 2.7.0` 已配置并还原验证。
- 回报位置与渠道：本文件与频道 `<internal-id>`（@ `产品`）。
- 接收记录：2026-12-17 13:38 由 `插件开发（<internal-id>）` 接收（分配编号 `B-T03-1`，基线 `develop @ 8cd31bc + Stage 2 T01`，已核对 `SPEC.md`、`frames.json` 与 `device_auth.json` RFC 8032 共享夹具）。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成（无阻塞），待主责验收并派发阶段 2 `T04`。
- 交付：
  - `plugins/DotRack.Plugin.Mirror/Protocol/`：
    - `MirrorProtocolConstants.cs`：新增 `ClientDeviceIdPattern`、`ClaimSecretHeader = "X-Mirror-Claim-Secret"`、`DeviceKeyAlgorithmEd25519 = "ed25519"` 与全部 9 项配对/鉴权策略常量；
    - `MirrorFrameType.cs`：新增 `10..17`（`PairRequest`、`PairDecision`、`GrantRevoked`、`GrantRevokedAck`、`DeviceAuthChallenge`、`DeviceAuthChallengeResult`、`DeviceAuthExchange`、`DeviceAuthExchangeResult`），全部纳入 `IsDefined` 且 `IsControlPriority == true`；
    - `MirrorErrorCodes.cs`：新增全部 9 种阶段 2 错误码并同步至 `StandardErrorCodes`；
    - `ClientDeviceIdValidator.cs`：实现 `^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$` 正则校验与 `ValidateOrThrow`；
    - `MirrorPayloads.cs`：扩展 `ExecOpenPayload`（可选 `ClientDeviceId`、`DeviceAuthToken`）与 `ExecStartedPayload`（可选 `GrantId`），新增 8 种控制帧 JSON Payload DTO。
  - `plugins/DotRack.Plugin.Mirror/Security/`：
    - `Ed25519DeviceCrypto.cs`：基于 `BouncyCastle.Cryptography`（`Ed25519PrivateKeyParameters`、`Ed25519PublicKeyParameters`、`Ed25519Signer`）实现密钥对生成、32B raw seed base64url 无填充编解码、确定性公钥派生、16 位小写十六进制 SHA-256 指纹、规范 `BuildPairProofMessage` / `BuildDeviceAuthMessage` 与签名/验签；
    - `MirrorSecretKeys.cs`：新增 `DevicePrivateKey = "device-private-key"` 与 `DeviceGrantTokenPrefix = "device-grant-token:"`。
  - `plugins/DotRack.Plugin.Mirror/Device/`：
    - `AtomicJsonFileStore.cs`：同目录临时文件 + 落盘刷新 + 跨进程锁文件 + 有限重试 + `File.Move(overwrite: true)` + Unix `0600` 权限，彻底消除多进程 `SharingViolation`；
    - `DeviceIdentityStore.cs`：管理 `<DataDir>/mirror/device.json`（仅存公开元数据）与 `ISecretStore`（scope `dotrack.mirror` 键 `device-private-key`），提供 `EnsureInitialized`/`TryGet`/`TryGetPrivateKeySeed`/`Rotate`；
    - `TrustStoreModels.cs` & `TrustedDeviceStore.cs`：管理 `trusted-devices.json`、`pending-pairings.json`、`pair-decisions.json`、`revocations.json`、`paired-targets.json`，提供按 `confirmCode`/`requestId` 审批（强校验未过期并生成 `grt_<24hex>`）、拒绝、按 `deviceId`/`grantId` 撤销（在线事件队列 + 离线持久化）及 `DrainPendingDecisions`/`DrainPendingRevocations`/`SavePairedTarget` 等接口供 `T04` 直接复用。
  - `plugins/DotRack.Plugin.Mirror/Commands/` & `MirrorPlugin.cs`：
    - `MirrorDeviceCommands.cs`：`dotrack mirror device <init|show|rotate>`（`show` 严禁输出私钥明文，支持 `--output text|json`）；
    - `MirrorTrustCommands.cs`：`dotrack mirror trust <list|pending|approve|reject|revoke>`（支持 `--include-revoked`、`--include-expired`、`--reason` 与 `--output text|json`）；
    - 在 `MirrorPlugin.Configure` 注册上述全部命令与存储服务（零 `BuildServiceProvider()`、零静态 `Console`）。
  - `tests/DotRack.Plugin.Mirror.Tests/`：
    - 扩展 `ProtocolFixtureContractTests.cs` 读取 `protocol/mirror-v1/fixtures/device_auth.json`，逐字节校验 **RFC 8032 Ed25519 确定性公钥/指纹/`pair-proof`/`device-auth` 签名与验签**（含篡改签名拒绝）、全部 8 帧 `10..17` `headerHex` 与载荷双向编解码、全部 `valid/invalidClientDeviceIds`；
    - 新增 `DeviceIdentityAndTrustTests.cs` 覆盖 `device init/show/rotate`（零明文泄露）、`trust pending/approve/reject/list/revoke`、过期配对拒绝及 12 并发多任务原子读写压力测试；
    - 更新 `MirrorPluginRegistrationTests.cs`。
- 版本和证据：
  - 工作区基线：`develop @ 8cd31bc + Stage 2 T01`，写入范围严格限定在 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档。
  - 静态扫描 `plugins/DotRack.Plugin.Mirror/`：`Console.`、`BuildServiceProvider`、`DotRack.Core`/`Plugins`/`Host` 均 0 命中。
  - 产物包：`artifacts/packages/DotRack.Plugin.Mirror.0.1.0.nupkg`。
- 检查和验收：
  - `dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：通过（`0 Warning(s), 0 Error(s)`，`net8.0` + `net10.0`）。
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build`：通过（`net8.0`: `49/49 passed`；`net10.0`: `49/49 passed`）。
  - `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：通过。
  - **主责验收结论（2026-12-17 13:47）**：已审查全部核心文件（`Ed25519DeviceCrypto`、`AtomicJsonFileStore`、`DeviceIdentityStore`、`TrustedDeviceStore`、`MirrorDeviceCommands`、`MirrorTrustCommands`），主责顺手加固了 `AuditLogWriter`（`FileShare.ReadWrite`）与 `AgentExecutionTests.WaitForFileLinesAsync` 以消除 Windows 共享读竞态，独立复跑双目标 build（0 警告）与 test（`net8.0` 49/49、`net10.0` 49/49），**验收通过（Accepted）**。
- 风险与未完成项：无，已就绪接收阶段 2 `T04`。
