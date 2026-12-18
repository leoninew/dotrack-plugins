# T02: Go 中继 `joinProof` 盲透传与跨语言契约测试

- 状态：done
- 负责人：Go中继开发
- 工作区：`<workspace>/dotrack-plugins`
- 可写边界：`relays/mirror-relay/**` 与本任务文档

## 实施要求

1. **`protocol/v1` 扩展**：
   - 新增错误码 `ErrCodeJoinCodeInvalid = "join_code_invalid"`；
   - `PairRequestPayload`（Frame `10`）与 `CreatePairingRequest` 新增可选字段 `JoinProof string \`json:"joinProof,omitempty"\``；
   - 新增 `protocol/v1/join_code.go`：常量（`JoinCodeDomainPrefix`、`JoinCodeAlphabet`、`JoinCodeLength = 8`、`MaxJoinProofLength = 128`）及 `NormalizeJoinCode`、`BuildJoinProofMessage`、`ComputeJoinProof`、`VerifyJoinProof`（使用标准库 `crypto/hmac` + `crypto/sha256` + `hmac.Equal`）；
   - `protocol/v1/protocol_test.go` 读取 `../../../../protocol/mirror-v1/fixtures/join_code.json`，核验全部规范化样本、无效码、确定性 `joinProof` 向量（含篡改拒绝）及 `pair_request_with_join_proof` 帧双向编解码。
2. **`internal/pairing` 盲透传**：
   - `POST /v1/pairings` 接收可选 `joinProof`，校验长度 `<= 128`（超长返回 `400 invalid_request`），原样写入 `PairRequestPayload.JoinProof` 下发给目标 Agent；
   - **严禁**在任何 `slog` 日志或 `pairingTicket` 中记录/持久化 `joinProof`；
   - 单测覆盖：带 `joinProof` 透传到隧道帧 + Agent 立即 `PAIR_DECISION(approved=true)` 完成配对、Agent 返回 `PAIR_DECISION(approved=false, reason="join_code_invalid")` 时 `GET /v1/pairings/{requestId}` 透传 `rejected` 与 `reason="join_code_invalid"`、超长 `joinProof` 返回 `400`、以及日志缓冲区 0 处包含 `joinProof`。
3. **验证命令**：
   - `cd relays/mirror-relay && go vet ./... && go test -count=1 ./...`
   - Docker `golang:1.25`：`go vet ./... && go test -race -count=1 ./...`
   - 核验 `go.mod` 零新增第三方依赖（仍仅 `github.com/coder/websocket`）。

## 交付记录与验证证据

- **2026-12-18 13:29（交付）**：`Go中继开发（<internal-id>）` 完成 `J-T02-1`（频道任务 `T29`），严格隔离于 `relays/mirror-relay/**` 与本任务文档，`go.mod` 零新增外部依赖（仍仅 `github.com/coder/websocket v1.8.15`）：
  1. **`protocol/v1`**（`errors.go`、`frames.go`、`device_auth.go`、`join_code.go`、`protocol_test.go`）：
     - 新增错误码 `ErrCodeJoinCodeInvalid = CodeJoinCodeInvalid = "join_code_invalid"`；
     - `PairRequestPayload`（Frame `10`）与 `CreatePairingRequest` 新增可选 `JoinProof string \`json:"joinProof,omitempty"\``；`PairingStatusResponse` 新增可选 `Reason string \`json:"reason,omitempty"\``；
     - 新增 `protocol/v1/join_code.go`：常量（`JoinCodeDomainPrefix`、`JoinCodeAlphabet`、`JoinCodeLength = 8`、`MaxJoinProofLength = 128` 及策略常量）及 `NormalizeJoinCode`、`BuildJoinProofMessage`、`ComputeJoinProof`、`VerifyJoinProof`（标准库 `crypto/hmac` + `crypto/sha256` + `hmac.Equal`）；
     - `protocol_test.go` 新增 `TestSharedJoinCodeFixtureContract`，读取 `../../../../protocol/mirror-v1/fixtures/join_code.json` 逐项验证全部规范化样本、无效码、确定性 `joinProof` 向量（含篡改拒绝）及 `pair_request_with_join_proof` 帧双向编解码。
  2. **`internal/pairing`**（`broker.go`、`handlers.go`、`broker_test.go`）：
     - `POST /v1/pairings` 接收可选 `joinProof`，校验长度 `<= 128`（超长返回 `400 invalid_request`），盲透传至 `PairRequestPayload.JoinProof` 下发目标 Agent，**严禁**在 `pairRecord` 或任何 `slog` 日志中落盘/记录 `joinProof`；
     - `Broker.HandlePairDecision` 在拒绝时保存 `Reason`（并在 `wipe()` 清理），经 `GET /v1/pairings/{requestId}` 透传给调用端；
     - 新增 `TestPairingJoinProofBlindPassthroughApprovalRejectionAndZeroLog`，覆盖超长 `400`、带 `joinProof` 盲透传 + Agent 立即自动批准、Agent 拒绝 `reason="join_code_invalid"` 透传、以及 `slog` 日志缓冲区 0 处泄露 `joinProof`。
  3. **验收命令结果**：
     - Windows：`go vet ./... && go test -count=1 ./...` → **6/6 包 PASS**；
     - Docker `golang:1.25`：`go vet ./... && go test -race -count=1 ./...` → **6/6 包 PASS（0 race）**。
