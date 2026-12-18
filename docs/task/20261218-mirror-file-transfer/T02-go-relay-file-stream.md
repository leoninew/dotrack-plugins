# Task / 子任务 T02：go-relay-file-stream

最后修改时间: 2026-12-18 18:48:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-mirror-file-transfer.md`、`docs/plan/20261218-mirror-file-transfer.md`、`T02`、`rev1`
- 交付与验收：Go 中继支持 `FILE_*` 帧盲透传、在线撤销绑定与内存/并发流预算保护（`A01`、`A02`）
- 工作范围与直接依赖：
  - 仅允许修改 `relays/mirror-relay/**` 与本任务文档；
  - 直接依赖 `T01` 产出的 `protocol/mirror-v1/SPEC.md` 与 `protocol/mirror-v1/fixtures/file_transfer.json`；
  - 严禁新增第三方 Go 依赖（`go.mod` 仍仅保留 `github.com/coder/websocket`），严禁中继落盘或打印凭据/文件内容。
- 技术方案与检查：
  1. `protocol/v1` 新增帧类型 `30..33`、9 个错误码、文件流常量与 DTO，并在 `protocol_test.go` 读取 `file_transfer.json` 完成逐字节契约测试（含 E2EE `FILE_CHUNK` 加解密核验）；
  2. `internal/config` 与 `cmd/mirror-relay` 新增 `--max-transfer-streams`（默认 `8`，环境变量 `MIRROR_RELAY_MAX_TRANSFER_STREAMS`）；
  3. `internal/registry` 与 `internal/server/exec.go` 扩展：`/exec/v1` 识别首帧 `FILE_OPEN (30)`，校验 `agentId` 与文件传输流并发配额后复用 `StreamHandle` 盲透传 `FILE_OPEN`/`FILE_READY`/`FILE_CHUNK`/`FILE_DONE`/`STREAM_WINDOW`/`STREAM_RESET`；在转发 `FILE_READY` 时绑定 `StreamHandle.SetGrantID(grantId)` 使在线 `GRANT_REVOKED` 可即时中断传输；在 `FILE_DONE(FlagFin)` 后干净收口；
  4. 单测覆盖双向大文件分片透传、E2EE 盲透传、`--max-transfer-streams` 超限拒绝、在线 `GRANT_REVOKED` 实时中断、零凭据/文件内容日志泄漏；
  5. 检查入口：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` 与 Docker `golang:1.25` `go test -race -count=1 ./...`。

## Handoff and reception / 交接与接收

- 分配与授权：`F-T02-1`，派发给 `Go中继开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 165`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（分支 `develop`，基线 `b8cacd5` + 已验收 `T01` 产物 `protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/file_transfer.json`）
- 回报位置与渠道：回写本文件并在 Conflua 频道 `<internal-id>` 回报 `@产品`
- 接收记录：2026-12-18 18:40，`Go中继开发（<internal-id>）` 接收 `F-T02-1`（频道任务 `T33`），基线 `develop @ b8cacd5 + T01`，开始实现 `protocol/v1`、`internal/config`、`cmd/mirror-relay`、`internal/registry`、`internal/server` 与全量 `-race` 单测。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部实现与跨平台 `-race` 验证，无阻塞，待产品验收。
- 交付：
  - `relays/mirror-relay/protocol/v1/frames.go`、`errors.go`、`file_transfer.go`、`protocol_test.go`：新增 `FrameFileOpen (30)`/`FrameFileReady (31)`/`FrameFileChunk (32)`/`FrameFileDone (33)`（全部归入 Data 队列，`IsControlPriority == false`）、8 项文件流常量、9 个标准错误码、`FileOpenPayload`/`FileReadyPayload`/`FileDonePayload` DTO，以及 `TestSharedFileTransferFixtureContract` 读取 `../../../../protocol/mirror-v1/fixtures/file_transfer.json` 完成全部常量、错误码、4 条 `jsonSamples`、2 条 `binarySamples` 与 4 条 `e2eeVector.encryptedFrames`（含 Ed25519 握手签名与 X25519/HKDF-SHA256/AES-256-GCM 双向加解密及篡改拒绝）逐字节核验；
  - `relays/mirror-relay/internal/config/config.go`、`config_test.go`、`cmd/mirror-relay/main.go`：新增 `MaxTransferStreams`（默认 `8`，CLI `--max-transfer-streams`，环境变量 `MIRROR_RELAY_MAX_TRANSFER_STREAMS`，强校验 `>= 1` 且 `<= MaxConcurrentStreams`）；
  - `relays/mirror-relay/internal/registry/session.go`：`TunnelSession.handleFrame` 在转发 `FrameFileReady (31)` 时解析 `grantId` 并调用 `StreamHandle.SetGrantID(grantId)` 绑定至流句柄，确保在线 `GRANT_REVOKED` 实时中断在途文件传输流；同时透传 `FrameFileChunk (32)` 与 `FrameFileDone (33)`；
  - `relays/mirror-relay/internal/server/server.go`、`exec.go`：`RelayServer` 通过通道信号量 `transferSem` 实施并发文件传输流配额（`ActiveTransferStreams()` 可观测，超限返回 `STREAM_RESET("max_streams_reached")`，通过 `sync.Once` 在 `FILE_DONE(FlagFin)`/`STREAM_RESET` 或流退出时即刻释放槽位）；`/exec/v1` 新增首帧 `FrameFileOpen`（要求 `streamId >= 1`）分流盲透传，仅在 Agent → Caller 收到 `FILE_DONE` 且 `FlagFin != 0` 时收口关闭 WS，全程严禁打印或落盘 `callerToken`/`deviceAuthToken`/文件内容；
  - `relays/mirror-relay/internal/server/file_transfer_test.go`：新增 6 组单测覆盖 upload 多片 + `STREAM_WINDOW` + 双 `FILE_DONE` 收口 + 零凭据/文件内容日志泄漏、download 多片 + query `agentId` 回退、E2EE `FlagEncrypted` 盲透传、`MaxTransferStreams` 并发配额拒绝与释放复用、在线 `GRANT_REVOKED` 实时中止匹配传输流且不影响其他授权、以及非法参数/离线节点零槽位泄漏。
- 版本和证据：
  - 工作区 `<workspace>/dotrack-plugins`（基线 `develop @ b8cacd5 + T01`，严格隔离在 `relays/mirror-relay/**` 与本任务文档，未提交）；
  - `relays/mirror-relay/go.mod` 零新增外部依赖（仍仅 `github.com/coder/websocket v1.8.15`）。
- 检查和验收：
  - Windows `cd relays/mirror-relay && go vet ./...` -> PASS（0 警告）；
  - Windows `go test -v -count=1 ./protocol/v1 -run TestSharedFileTransferFixtureContract` -> 10/10 子用例 PASS；
  - Windows `go test -v -count=1 ./internal/server -run "TestFile|TestGrantRevokedTerminatesActiveFile"` -> 6 组（含 5 子用例）全部 PASS；
  - Windows `go test -count=1 ./...` -> 6/6 包全部 PASS；
  - Docker `golang:1.25` `go vet ./... && go test -race -count=1 ./...` -> 6/6 包全部 PASS（0 data race）。
- 风险与未完成项：无
