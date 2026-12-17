# Task / 子任务 T02：go-relay-capabilities-and-jobs

最后修改时间: 2026-12-17 14:30:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-stage3.md`、`docs/plan/20261217-mirror-stage3.md`（任务 `T02`，方案修订 `rev-1`）。
- 交付与验收：在 `relays/mirror-relay/` 实现阶段 3 协议扩展与 `stage3.json` X25519+HKDF+AES-GCM 契约测试（零新增外部依赖）、`TunnelSession`/`AgentSnapshot` 能力透传与 `RequestJobControl` 控制 RPC、`GET /v1/agents?tag=`、`GET /v1/agents/{agentId}`、`POST /v1/jobs` 及全量单测/`-race`；归属验收 `C01`、`C02`。
- 工作范围与直接依赖：仅写 `relays/mirror-relay/**` 与本任务文档进度区；依赖 `T01`。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `C-T02-1`，执行者 `Go中继开发（<internal-id>）`，授权依据频道 `<internal-id>` 消息 `#26`，频道任务短号 `T12`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 0992bca + Stage 3 T01` 已验收）。
- 回报位置与渠道：本文件与频道 `<internal-id>`（@ `产品`）。
- 接收记录：2026-12-17 14:26，执行者 `Go中继开发（<internal-id>）` 已接收分配 `C-T02-1`（频道任务 `T12`），已核对 `protocol/mirror-v1/SPEC.md` 第 9 节、`frames.json`、`stage3.json` 与写入边界，进入实施。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部实现与验证（`done`），无阻塞。
- 交付：
  - `relays/mirror-relay/protocol/v1/`（`frames.go`、`errors.go`、`stage3.go`、`protocol_test.go`）：
    - 新增 `FlagEncrypted = 0x0004`、`Frame.IsEncrypted()`；
    - 新增帧类型 `FrameJobControl = 18`、`FrameJobControlResult = 19`（均纳入 `IsValidFrameType` 与 `IsControlPriority == true`）；
    - 新增 4 种标准错误码：`policy_denied`、`e2ee_required`、`e2ee_handshake_failed`、`job_not_found`；
    - 向后兼容扩展 `AuthHelloPayload`（`tags`、`capabilities`）、`ExecOpenPayload`（`e2ee`、`detach`）、`ExecStartedPayload`（`e2ee`、`jobId`），并新增 `ExposedToolPayload`、`AgentCapabilitiesPayload`、`E2EEHandshakePayload`、`JobSummary`、`JobControlPayload`、`JobControlResultPayload`、`JobControlHTTPRequest`；
    - `protocol_test.go` 同时读取 `frames.json` 与 `stage3.json`，核验全部 24 种帧类型与错误码、3 条 `stage3.json` `jsonSamples`，并用 Go 标准库 `crypto/ecdh` + `crypto/hkdf` + `crypto/aes` + `crypto/cipher` 逐字节验证 RFC 7748 X25519 共享密钥、SHA-256 salt、HKDF 双向密钥/IV 与 4 条加密帧 `wireHex`/nonce/AAD/加解密及篡改拒绝。
  - `relays/mirror-relay/internal/registry/session.go`：
    - `TunnelSession` 与 `AgentSnapshot` 保存并深拷贝返回 `tags`、`capabilities`；
    - 新增 `pendingJobControls` 与 `RequestJobControl(ctx, req)` 控制 RPC 及 `FrameJobControlResult` 分发处理。
  - `relays/mirror-relay/internal/pairing/broker.go` 与 `relays/mirror-relay/internal/server/`（`server.go`、`jobs.go`、`stage3_test.go`）：
    - `GET /v1/agents` 返回 `tags` 与 `capabilities` 并支持 `?tag=<tag>` 不区分大小写精确匹配过滤；
    - 新增 `GET /v1/agents/{agentId}`（Bearer 鉴权；非法 ID 返 `400`、在线返 `200 {"agent": ...}`、离线返 `404 agent_offline`）；
    - 新增 `POST /v1/jobs`（16 KiB 限长、校验 `agentId`/`action`/`jobId`/`tailBytes`、接入 `Broker.AllowJobControlAttempt` IP 限流超限返 `429 + Retry-After: 30`、经 `RequestJobControl` 盲透传且零日志/落盘 `callerToken`/`deviceAuthToken`、精准映射 `400`/`401`/`403`/`404`/`429`/`503`）；
    - `stage3_test.go` 覆盖能力与标签过滤、单节点详情、`/v1/jobs` 正常/错误映射/限流/零日志泄漏、`FlagEncrypted` 与 E2EE 握手帧盲透传。
- 版本和证据：
  - 工作基线：`develop @ 0992bca + Stage 3 T01`（严格仅写入 `relays/mirror-relay/**` 与本任务文档；`go.mod` 外部依赖仍仅 `github.com/coder/websocket v1.8.15`）。
- 检查和验收：
  - Windows 本机（`go1.25.12`）：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` — **6/6 包全部 PASS**；
  - Docker `golang:1.25`：`go vet ./... && go test -race -count=1 ./...` — **6/6 包全部 PASS（0 race）**；阶段 1/2/3 全部测试零回归；
  - **主责验收结论（2026-12-17 14:31）**：已审查 `protocol/v1/stage3.go`、`internal/server/jobs.go`、`internal/server/server.go` 及 `go.mod`（仅 `github.com/coder/websocket v1.8.15`），独立复跑 Windows 6/6 与 Docker `-race` 6/6 全绿，**验收通过（Accepted）**。
- 风险与未完成项：无。
