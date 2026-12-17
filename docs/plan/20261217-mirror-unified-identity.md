# Plan / 计划：mirror-unified-identity

最后修改时间: 2026-12-17 17:32:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：`docs/intent/20261217-mirror-unified-identity.md`（状态：`Accepted`，依据频道 `<internal-id>` 消息 `#74`–`#75` 授权，明确不做 `agentSecret` 向前兼容）。
- 验收标准覆盖：`D01`、`D02`、`D03`、`D04`、`D05`。
- 基线提交：`develop @ 786dd44`。

## Technical decisions / 技术设计与决策

### 1. 跨语言 `mirror-v1` 统一 Ed25519 身份协议（`protocol/mirror-v1/`）

- **新增控制帧**：`6 = AUTH_CHALLENGE`（Relay → Agent）、`7 = AUTH_RESPONSE`（Agent → Relay），均为 `StreamID == 0`、`IsControlPriority == true`。
- **移除 `agentSecret`**：`AUTH_HELLO (1)` 替换为 `deviceId`、`keyAlgorithm: "ed25519"`、`publicKey`（32B 无填充 base64url）；`AUTH_OK (2)` 增加 `deviceId`、`fingerprint`。
- **三步隧道挑战-签名规范原文**：
  `dotrack-mirror-v1:tunnel-auth\n<agentId>\n<deviceId>\n<publicKey>\n<challengeId>\n<nonce>`
- **中继只读 HTTP API 设备签名鉴权**（`GET /v1/agents`、`GET /v1/agents/{agentId}`）：
  - 保留 `Authorization: Bearer <MIRROR_RELAY_API_TOKEN>`；
  - 新增 4 请求头：`X-Mirror-Agent-Id`、`X-Mirror-Device-Id`、`X-Mirror-Timestamp`（RFC3339 UTC，±300s 窗口）、`X-Mirror-Signature`；
  - 规范原文：`dotrack-mirror-v1:relay-api\n<METHOD>\n<PATH>\n<agentId>\n<deviceId>\n<timestamp>`（`PATH` 不含查询串）。
- **配对 Agent 公钥钉扎与 E2EE 防中继 MITM**：
  - `PAIR_DECISION (11)` 与 `GET /v1/pairings/{requestId}` 返回 `agentDeviceId`、`agentPublicKey`、`agentFingerprint`（中继校验与在线隧道已认证身份一致）；
  - `EXEC_STARTED.e2ee` 强制携带 `agentDeviceId`、`agentPublicKey`、`signature`；
  - 规范原文：`dotrack-mirror-v1:e2ee-handshake\n<requestId>\n<agentId>\n<agentDeviceId>\n<clientEphemeralPublicKey>\n<agentEphemeralPublicKey>`。
- **共享夹具**：更新 `frames.json`、`device_auth.json`、`stage3.json`，新增 `unified_identity.json`（RFC 8032 Vector 2 确定性向量）。

### 2. Go 中继重构（`relays/mirror-relay/`，零新增外部依赖）

- `protocol/v1`：新增 `FrameAuthChallenge(6)`、`FrameAuthResponse(7)`、`AuthChallengePayload`、`AuthResponsePayload`、HTTP 签名头常量与 3 个规范签名拼装/验签函数；更新 `AuthHelloPayload`（删除 `AgentSecret`，新增 `DeviceID`/`KeyAlgorithm`/`PublicKey`）、`AuthOKPayload`（新增 `DeviceID`/`Fingerprint`）、`PairDecisionPayload`/`PairingStatusResponse`（新增 `AgentDeviceID`/`AgentPublicKey`/`AgentFingerprint`）、`E2EEHandshakePayload`（新增 `AgentDeviceID`/`AgentPublicKey`/`Signature`）；新增 `unified_identity.json` 全量契约测试。
- `internal/config/agents.go`：升级至 `agentStoreVersion = 2`（拒绝 v1 旧文件），`AgentRecord` 仅存 `AgentID`/`DeviceID`/`KeyAlgorithm`/`PublicKey`/`Fingerprint`/`Revoked`/时间戳；提供 `PreCheckAgentKey`、`AuthenticateOrRegisterKey`、`VerifySignedAPIRequest`、`AddKey`、`RotateKey`、`Revoke`、`List`；彻底移除 `SecretHash`/`GenerateSecret`/`VerifyAnyActiveSecret`。
- `internal/registry`：`HandleTunnel` 改为 `AUTH_HELLO` → 预检 → `AUTH_CHALLENGE` → `AUTH_RESPONSE` 验签 → `AuthenticateOrRegisterKey` → `AUTH_OK`；`TunnelSession` 与 `AgentSnapshot` 保存并返回 `DeviceID`、`PublicKey`、`Fingerprint`。
- `internal/pairing` & `internal/server` & `cmd/mirror-relay`：
  - `Broker.HandlePairDecision` 校验并填充 `AgentDeviceID`/`AgentPublicKey`/`AgentFingerprint` 随 `GET /v1/pairings/{id}` 返回；
  - `handleListAgents`/`handleGetAgent` 同时支持 `Bearer <APIToken>` 与 Ed25519 签名头；
  - `mirror-relay agent <add|rotate|revoke|list>` 改用 `--id` + `--device-id` + `--public-key`（移除 `--secret`）。

### 3. .NET 插件统一身份与防 MITM（`plugins/DotRack.Plugin.Mirror/`，零新增 NuGet 包）

- **T03（核心协议、密码、存储与 HTTP 客户端）**：
  - `Protocol/`：新增 `MirrorFrameType.AuthChallenge(6)`、`AuthResponse(7)`（均为控制优先）、新 Payload 字段与 DTO；更新 `ProtocolFixtureContractTests` 全量验证 `frames.json`/`device_auth.json`/`stage3.json`/`unified_identity.json`；
  - `Security/Ed25519DeviceCrypto.cs`：新增 `BuildTunnelAuthMessage`、`BuildRelayApiMessage`、`BuildE2eeHandshakeMessage`；
  - `Security/MirrorSecretKeys.cs` & `MirrorCredentialResolver.cs`：移除 `AgentSecret` 与 `DOTRACK_MIRROR_AGENT_SECRET`，保留 `CallerToken` 与 `RelayApiToken`；
  - `Security/MirrorE2eeSession.cs`：`CreateForAgent` 接收 Agent Ed25519 身份并生成带 `agentDeviceId`/`agentPublicKey`/`signature` 的 `E2eeHandshakePayload`；`CreateForClient` 强制校验 Ed25519 签名与可选钉扎公钥，任何不匹配或缺失抛出 `MirrorProtocolException(E2eeHandshakeFailed)`；
  - `Device/TrustStoreModels.cs` & `DeviceIdentityStore.cs`：`PairedTargetRecord` 新增 `AgentDeviceId`/`AgentPublicKey`/`AgentFingerprint`；新增 `AgentIdValidator.ResolveDefaultFromHostname()` 辅助将本机 hostname 规范化为合法 `agentId`；
  - `Relay/RelayHttpModels.cs` & `RelayHttpClient.cs`：支持 `RelayApiDeviceSigner`（Ed25519 请求签名头）并解析 `PairingStatusResponse` 的 Agent 钉扎字段与 `RelayAgentInfo` 的 `DeviceId`/`Fingerprint`。
- **T04（Agent、Pair、Exec、Targets/Capabilities、Auth 命令集成）**：
  - `Agent/MirrorAgentRunner.cs` & `RemoteProcessExecutor.cs`：移除 `AgentSecret`，改用 `AgentIdentity`（`DeviceId`/`PublicKey`/`Fingerprint`/`PrivateKeySeed`）完成三步隧道挑战-签名握手，在 `PAIR_DECISION(approved=true)` 附加 Agent 公钥三元组，在 `EXEC_STARTED.e2ee` 强制签名；
  - `Commands/MirrorAgentCommand.cs`：`--agent-id` 变为可选（默认取规范化本机 hostname），自动调用 `DeviceIdentityStore.EnsureInitialized`，新增 `--allow-cleartext-fallback`，不再要求 `agent-secret`；
  - `Commands/MirrorAuthCommands.cs`：移除 `agent-secret` 种类；
  - `Commands/MirrorPairCommand.cs`：核验返回的 `agentPublicKey` 与 `agentFingerprint` 匹配并持久化钉扎到 `paired-targets.json`；
  - `Exec/MirrorExecRunner.cs` & `Commands/MirrorExecCommand.cs`：读取 `paired-targets.json` 钉扎公钥传入 `MirrorE2eeSession.CreateForClient` 强制验签与防 MITM；
  - `Commands/MirrorTargetsCommand.cs` & `MirrorCapabilitiesCommand.cs`：优先 `relay-api-token`（Bearer），否则自动使用本机 Ed25519 设备身份签名请求并展示 `deviceId`/`fingerprint`。

## Implementation steps / 实施步骤

1. **`T01`（主责直推）**：完成 `SPEC.md`、`frames.json`、`device_auth.json`、`stage3.json`、`unified_identity.json` 契约与确定性向量生成。
2. **`T02` 与 `T03` 并行**：
   - `T02`（`Go中继开发`）：重构 Go 中继 `protocol/v1`、`internal/config`、`internal/registry`、`internal/pairing`、`internal/server`、`cmd/mirror-relay` 及全部测试（Windows + Docker `-race`）。
   - `T03`（`插件开发`）：完成 .NET 协议/密码/E2EE 签名/`MirrorSecretKeys`/`TrustStoreModels`/`RelayHttpClient` 改造与跨语言夹具及核心单测。
3. **`T04`（`插件开发`，依赖 `T03`）**：完成 `MirrorAgentRunner`/`RemoteProcessExecutor`/`MirrorExecRunner`/`MirrorAgentCommand`/`MirrorAuthCommands`/`MirrorPairCommand`/`MirrorTargetsCommand`/`MirrorCapabilitiesCommand` 集成与双目标全量单测更新。
4. **`T05`（主责 + `Go中继开发` 并行，依赖 `T02`、`T04`）**：升级双目标跨进程 E2E（全套 Stage 1–4 切换为纯 Ed25519 + 新增防顶号/API 签名/E2EE 防 MITM 跨进程用例）、更新 `README.md` 与 `docs/guides/mirror-usage.md`、执行全量门禁并出具 `docs/verification/20261217-mirror-unified-identity.md`。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-1`、`<workspace>/dotrack-mirror`、主责 `产品（<internal-id>）`（频道 `<internal-id>`）。
- 阶段授权：用户于频道 `<internal-id>` 消息 `#74`–`#75` 明确授权 SpecFlow 拆解并实施，且明确不做向前兼容。

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261217-mirror-unified-identity/T01-protocol-unified-identity-v1.md` | 无（基线 `786dd44`） | `protocol/mirror-v1/SPEC.md`、`frames.json`、`device_auth.json`、`stage3.json`、`unified_identity.json`（归属 `D01`） |
| T02 | `docs/task/20261217-mirror-unified-identity/T02-go-relay-ed25519-tunnel-and-api.md` | `T01` | Go 中继纯 Ed25519 隧道握手、Schema v2 `AgentStore`、API 签名鉴权、配对公钥透传与 CLI 及单测/`-race`（归属 `D01`、`D02`） |
| T03 | `docs/task/20261217-mirror-unified-identity/T03-dotnet-protocol-identity-and-e2ee-sig.md` | `T01` | .NET 协议 `6..7`/载荷更新、`unified_identity.json` 夹具测试、Ed25519 原语、E2EE 防 MITM 签名/验签、移除 `agent-secret` 键与 `RelayHttpClient` 签名支持（归属 `D01`、`D03`、`D04`） |
| T04 | `docs/task/20261217-mirror-unified-identity/T04-dotnet-agent-pair-and-cli-integration.md` | `T03` | `mirror agent` 零配置 hostname/Ed25519 握手、`mirror pair` 钉扎、`mirror exec --e2ee` 强制验签、`targets`/`caps` 自动签名与全量双目标单测（归属 `D03`、`D04`） |
| T05 | `docs/task/20261217-mirror-unified-identity/T05-unified-identity-e2e-and-docs.md` | `T02`、`T04` | 双目标真实跨进程 E2E、文档更新（`README.md`、`docs/guides/mirror-usage.md`）与阶段验收报告（归属 `D05`） |

动态执行状态以频道 `<internal-id>` 任务 `T16`–`T20` 为准：

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | 产品（Lead） | `D-T01-1` | `develop @ 786dd44 + Stage4 T01` | 已验收：`SPEC.md`、`frames.json`、`device_auth.json`、`stage3.json`、`unified_identity.json`（RFC 8032 Vector 2 3 套确定性签名 + 6 帧样本）完成 |
| T02 | accepted | Go中继开发（`<internal-id>`） | `D-T02-1` | `develop @ 786dd44 + Stage4 T01/T02` | 已验收：真实 diff 审查 + 独立复跑 Go 6/6 与 Docker `-race` 6/6 全绿，`go.mod` 零新增依赖，零 `AgentSecret`/`SecretHash` 残留 |
| T03 | accepted | 插件开发（`<internal-id>`） | `D-T03-1` | `develop @ 786dd44 + Stage4 T01/T03` | 已验收：协议 `6..7`/载荷与 `unified_identity.json` 逐字节契约全绿，Ed25519 原语、E2EE 强制防 MITM 签名/验签、`RelayHttpClient` 签名头完成 |
| T04 | accepted | 插件开发（`<internal-id>`） | `D-T04-1` | `develop @ 786dd44 + Stage4 T01/T03/T04` | 已验收：零配置 `mirror agent`（hostname 默认 + Ed25519 三步握手）、移除 `agent-secret`、`mirror pair` 钉扎与 `--e2ee` 防 MITM、`targets`/`caps` 自动签名，双目标 94/94 单测 PASS |
| T05 | accepted | 产品 + Go中继开发 | `D-T05-1` | `develop @ 786dd44 + Stage4 T01–T05` | 已验收：双目标真实跨进程 E2E 12/12 × 2 PASS、文档清理更新、5 平台中继与插件打包及 `docs/verification/20261217-mirror-unified-identity.md` 全量收口 |

- 写入边界隔离：`T02` 仅写 `relays/mirror-relay/**` 与自身任务文档；`T03`/`T04` 仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与自身任务文档；`T05` 写 `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/mirror-usage.md` 与 `docs/verification/20261217-mirror-unified-identity.md`。

## Checks and review / 检查与审查记录

- Go 质量门禁：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` + Docker `golang:1.25` `go test -race -count=1 ./...`；
- .NET 双目标质量门禁：`dotnet build DotRack.Mirror.sln -c Release`（0 警告）、`dotnet test DotRack.Mirror.sln -c Release --no-build`（`net8.0` + `net10.0` 全量单测 + 跨进程 E2E）、`bash scripts/pack-plugins.sh`、`bash scripts/build-relay.sh`；
- 静态红线检查：`plugins/DotRack.Plugin.Mirror/` 中 `Console\.`、`BuildServiceProvider`、`DotRack\.(Core|Plugins|Host)`、`agent-secret`、`DOTRACK_MIRROR_AGENT_SECRET` 均 0 命中。
