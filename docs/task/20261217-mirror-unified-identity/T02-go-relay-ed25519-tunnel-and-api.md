# Task / 任务：T02 - go-relay-ed25519-tunnel-and-api

最后修改时间: 2026-12-17 17:17:00

## Review status / 审查状态

Accepted

## Goal / 目标

将 Go 中继（`relays/mirror-relay/`）全面演进为**纯 Ed25519 统一设备身份模型**（明确不做对称 `agentSecret` / `agents.json v1` 向前兼容），并支持中继只读 HTTP API 的 Ed25519 签名鉴权及配对 Agent 公钥透传。

## Scope & writable boundaries / 范围与可写边界

- **仅允许修改**：`relays/mirror-relay/**` 与本任务文档 `docs/task/20261217-mirror-unified-identity/T02-go-relay-ed25519-tunnel-and-api.md`。
- **严禁修改**：`protocol/mirror-v1/**`、`plugins/**`、`tests/**`、根目录文档。
- **零新增外部依赖**：`go.mod` 仍仅允许 `github.com/coder/websocket v1.8.15` + Go 标准库。

## Detailed requirements / 详细实现要求

1. **`protocol/v1` 协议扩展与全夹具契约测试**：
   - 新增帧类型 `FrameAuthChallenge = 6`、`FrameAuthResponse = 7`（均归属 `IsControlPriority == true`）；
   - 新增载荷 `AuthChallengePayload { challengeId, nonce, expiresAt }`、`AuthResponsePayload { challengeId, signature }`；
   - 更新 `AuthHelloPayload`：**删除 `AgentSecret`**，新增 `DeviceID`、`KeyAlgorithm`、`PublicKey`；
   - 更新 `AuthOKPayload`：新增 `DeviceID`、`Fingerprint`；
   - 更新 `PairDecisionPayload` 与 `PairingStatusResponse`：新增可选 `AgentDeviceID`、`AgentPublicKey`、`AgentFingerprint`；
   - 更新 `E2EEHandshakePayload`：新增可选 `AgentDeviceID`、`AgentPublicKey`、`Signature`；
   - 新增 HTTP 签名头常量（`HeaderAgentID = "X-Mirror-Agent-Id"`、`HeaderDeviceID = "X-Mirror-Device-Id"`、`HeaderTimestamp = "X-Mirror-Timestamp"`、`HeaderSignature = "X-Mirror-Signature"`）及规范原文拼装与 Ed25519 验签函数：`BuildTunnelAuthMessage`、`BuildRelayAPIMessage`、`BuildE2EEHandshakeMessage`；
   - `protocol_test.go` 读取并逐字节验证 `frames.json`、`device_auth.json`、`stage3.json` 与 `unified_identity.json`（含 RFC 8032 Vector 2 公钥、指纹、3 套签名与篡改拒绝、6 条新帧样本）。
2. **`internal/config/agents.go`（Schema v2 纯公钥存储）**：
   - `agentStoreVersion = 2`；`Reload()` 遇到 `Version != 2` 或缺失合法 `DeviceID`/`KeyAlgorithm == "ed25519"`/`PublicKey` 时直接报错拒绝（不做 v1 兼容）；
   - `AgentRecord` 改为 `{ agentId, deviceId, keyAlgorithm, publicKey, fingerprint, revoked, createdAt, updatedAt, revokedAt }`，彻底删除 `SecretHash`/`GenerateSecret`/`HashSecret`/`VerifyAnyActiveSecret`；
   - 实现：
     - `PreCheckKey(agentID, deviceID, publicKey string, autoRegister bool, maxAgents int) error`（用于下发 `AUTH_CHALLENGE` 前快速拦截已撤销、公钥/设备 ID 不匹配、未注册且禁用 `autoRegister`、`maxAgents` 超限）；
     - `AuthenticateOrRegisterKey(agentID, deviceID, publicKey string, autoRegister bool, maxAgents int) (AgentRecord, error)`（加锁原子校验或首次 TOFU 注册，防止并发 TOFU 竞态且永不复活已撤销节点）；
     - `VerifySignedAPIRequest(method, path, agentID, deviceID, timestamp, signature string, now time.Time) bool`（校验 ±300s 时间窗、未撤销、`deviceId` 匹配与 Ed25519 签名）；
     - `AddKey(agentID, deviceID, publicKey string)`、`RotateKey(agentID, deviceID, publicKey string)`、`Revoke(agentID string)`、`List() []AgentSummary`（含 `DeviceID`、`Fingerprint`）。
3. **`internal/registry`（三步 Ed25519 隧道握手）**：
   - 更新 `AgentVerifier` 接口对接 `PreCheckKey` / `AuthenticateOrRegisterKey`；
   - `HandleTunnel` 改为三步握手（受 `HeartbeatTimeout` 约束）：
     1. 读 `AUTH_HELLO`，校验 `ProtocolVersion`、`AgentID`、`DeviceID`、`KeyAlgorithm=="ed25519"`、32B `PublicKey` 并调用 `PreCheckKey`；
     2. 生成 `tchl_<24hex>` + 32B base64url `nonce` + `expiresAt`，发送 `AUTH_CHALLENGE (6)`；
     3. 读 `AUTH_RESPONSE (7)`，校验 `challengeId` 一致、未超时、Ed25519 验签通过后调用 `AuthenticateOrRegisterKey`；
     4. 递增 `generation`、关闭旧连接 `4001`、发送 `AUTH_OK (2)`（含 `deviceId`、`fingerprint`）；任何失败发 `AUTH_ERROR("auth_failed", ...)` 并关闭 WS `4401`；
   - `TunnelSession` 与 `AgentSnapshot` 保存并返回 `DeviceID`、`PublicKey`、`Fingerprint`。
4. **`internal/pairing`、`internal/server` 与 `cmd/mirror-relay`**：
   - `Broker.HandlePairDecision`：批准时读取目标在线 `TunnelSession` 的 `DeviceID`/`PublicKey`/`Fingerprint`，校验 `decision` 中的 `AgentDeviceID`/`AgentPublicKey`/`AgentFingerprint`（如提供则必须与已认证会话一致，否则默认回填会话已认证值），并随 `GET /v1/pairings/{requestId}` 返回；
   - `handleListAgents` 与 `handleGetAgent`：支持 `Authorization: Bearer <APIToken>`（当 `s.cfg.APIToken != ""` 时常量时间 SHA-256 校验）**或** `X-Mirror-Agent-Id`/`X-Mirror-Device-Id`/`X-Mirror-Timestamp`/`X-Mirror-Signature` Ed25519 签名鉴权；
   - `mirror-relay agent <add|rotate|revoke|list>`：`add`/`rotate` 改为 `--id` + `--device-id` + `--public-key`（移除 `--secret`）。

## Acceptance checks / 验收命令

```bash
cd relays/mirror-relay && go vet ./... && go test -count=1 ./...
docker run --rm -v "$(pwd):/work" -w /work/relays/mirror-relay golang:1.25 go test -race -count=1 ./...
```

## Execution & delivery log / 接收与交付记录

- **2026-12-17 17:16（接收）**：`Go中继开发（<internal-id>）` 接收任务 `T17`（分配编号 `D-T02-1`），工作基线 `develop @ 786dd44 + Stage 4 T01`，开始重构 `relays/mirror-relay/**`。
- **2026-12-17 17:24（交付）**：已完成全部实现与验证（严格隔离可写边界，零新增外部依赖，`go.mod` 仍仅依赖 `github.com/coder/websocket v1.8.15`）：
  1. **`protocol/v1`**（`frames.go`、`device_auth.go`、`stage3.go`、`unified_identity.go`、`protocol_test.go`）：
     - 新增 `FrameAuthChallenge (6)`、`FrameAuthResponse (7)`（均归入 `IsValidFrameType` 与 `IsControlPriority == true`）、`AuthChallengePayload`、`AuthResponsePayload`；
     - `AuthHelloPayload` 彻底删除 `AgentSecret`，改用 `DeviceID`/`KeyAlgorithm`/`PublicKey`；`AuthOKPayload` 新增 `DeviceID`/`Fingerprint`；`PairDecisionPayload`/`PairingStatusResponse` 新增 `AgentDeviceID`/`AgentPublicKey`/`AgentFingerprint`；`E2EEHandshakePayload` 新增 `AgentDeviceID`/`AgentPublicKey`/`Signature`；
     - 新增 HTTP 签名头常量（`X-Mirror-Agent-Id` / `X-Mirror-Device-Id` / `X-Mirror-Timestamp` / `X-Mirror-Signature`）、规范原文函数（`BuildTunnelAuthMessage` / `BuildRelayAPIMessage` / `BuildE2EEHandshakeMessage`）及 `NewTunnelChallenge`；
     - `protocol_test.go` 全量核验 `frames.json`、`device_auth.json`、`stage3.json` 与 `unified_identity.json`（RFC 8032 Vector 2 公钥/指纹/3 套确定性签名及篡改拒绝、全部 6 条新帧样本）。
  2. **`internal/config`**（`agents.go`、`config_test.go`）：
     - 升级至 Schema v2（`AgentStoreSchemaVersion = 2`），`Reload()` 严格拒绝旧版 v1 `agents.json`；彻底移除 `SecretHash`/`GenerateSecret`/`HashSecret`/`VerifyAnyActiveSecret`；
     - 实现 `PreCheckKey`、`AuthenticateOrRegisterKey`（原子 TOFU + 撤销永不复活 + `maxAgents` 上限）、`VerifySignedAPIRequest`（±300s 窗口 + Ed25519 验签）、`VerifyAPIToken`、`AddKey`、`RotateKey`、`Revoke`、`List`。
  3. **`internal/registry`**（`registry.go`、`session.go`、`registry_test.go`）：
     - `/tunnel/v1` 重构为三步 Ed25519 挑战-签名握手（`AUTH_HELLO` → `PreCheckKey` → `AUTH_CHALLENGE (6)` → `AUTH_RESPONSE (7)` 验签 → `AuthenticateOrRegisterKey` → `AUTH_OK (2)`），失败统一发 `AUTH_ERROR` + WS `4401`，单调 `generation` 原子替换旧连 `4001`；
     - `TunnelSession` 与 `AgentSnapshot` 保存并返回 `DeviceID`、`PublicKey`、`Fingerprint`；新增防顶号（TOFU 后异钥被拒）与挑战验签异常单测。
  4. **`internal/pairing`、`internal/server`、`cmd/mirror-relay`**（`broker.go`、`handlers.go`、`broker_test.go`、`server.go`、`server_test.go`、`device_auth_test.go`、`stage3_test.go`、`main.go`、`main_test.go`）：
     - `Broker.HandlePairDecision` 校对并回填已认证会话的 `AgentDeviceID`/`AgentPublicKey`/`AgentFingerprint`（拒绝伪造身份），随 `GET /v1/pairings/{requestId}` 返回；
     - `GET /v1/agents` 与 `GET /v1/agents/{agentId}` 支持 `Authorization: Bearer <APIToken>` 与 4 个 Ed25519 签名头双模鉴权（不含查询串 `r.URL.Path`，撤销即失效）；
     - `mirror-relay agent <add|rotate|revoke|list>` 移除 `--secret`，`add`/`rotate` 改用 `--id` + `--device-id` + `--public-key`。
  5. **验收命令结果**：
     - Windows：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` → **6/6 包 PASS**；
     - Docker `golang:1.25`：`go vet ./... && go test -race -count=1 ./...` → **6/6 包 PASS（0 race，Linux `0600` 权限校验通过）**；
     - 静态核验：`relays/mirror-relay/` 生产代码 0 处 `AgentSecret`/`SecretHash`/`VerifyAnyActiveSecret` 残留。
