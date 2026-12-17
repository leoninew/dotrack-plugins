# Task / 子任务 T02：go-relay-pairing-and-auth

最后修改时间: 2026-12-17 13:45:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-device-auth.md`、`docs/plan/20261217-mirror-device-auth.md`（任务 `T02`，方案修订 `rev-1`）。
- 交付与验收：在 `relays/mirror-relay/` 实现阶段 2 零信任配对与设备认证代理（零新增第三方依赖），覆盖 `protocol/v1` `10..17` 帧与 `device_auth.json` Ed25519 契约测试、`internal/pairing` 代理与限流、`internal/registry` 控制 RPC 与 `GRANT_REVOKED` 即时清流、`internal/server` `/v1/pairings` 与 `/v1/auth/*` 端点及全量单测/`-race`；归属验收 `B01`、`B02`。
- 工作范围与直接依赖：仅写 `relays/mirror-relay/**` 与本任务文档进度区；依赖 `T01`。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `B-T02-1`，执行者 `Go中继开发（<internal-id>）`，授权依据频道 `<internal-id>` 消息 `#15`，频道任务短号 `T7`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 8cd31bc + Stage 2 T01`），前置 `T01` 已验收完成。
- 回报位置与渠道：本文件与频道 `<internal-id>`（@ `产品`）。
- 接收记录：2026-12-17 13:38，执行者 `Go中继开发（<internal-id>）` 已接收分配 `B-T02-1`（频道任务 `T7`），已核对 `protocol/mirror-v1/SPEC.md`、`frames.json`、`device_auth.json` 与写入边界，进入实施。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部实现与验证（`done`），无阻塞。
- 交付：
  - `relays/mirror-relay/protocol/v1/`（`frames.go`、`errors.go`、`device_auth.go`、`protocol_test.go`）：新增帧类型 `10..17`（全归入控制优先级队列）及对应 8 种载荷结构体、`ExecOpenPayload` 可选字段 `clientDeviceId`/`deviceAuthToken`、`ExecStartedPayload` 可选字段 `grantId`、9 种新错误码、`IsValidClientDeviceID`、`ClaimSecretHeader = "X-Mirror-Claim-Secret"`、基于标准库 `crypto/ed25519` 的公钥解码/指纹/规范签名验签辅助函数；测试同时读取 `frames.json` 与 `device_auth.json`，逐字节校验 RFC 8032 Ed25519 确定性密钥派生、指纹、pair-proof/device-auth 签名与全部 8 帧 `headerHex`。
  - `relays/mirror-relay/internal/config/`（`config.go`、`config_test.go`）与 `cmd/mirror-relay/main.go`：新增 `PairingTTL`（默认 `120s`、上限 `180s` 强制校验）、`ClaimMemoryTTL`（默认 `60s`）、`PairRateLimitPerMinute`（默认 `10`）、`PairMaxPendingPerAgent`（默认 `5`）及环境变量/CLI 覆盖。
  - `relays/mirror-relay/internal/registry/`（`stream.go`、`session.go`、`registry.go`）：`StreamHandle` 新增原子 `SetGrantID`/`GrantID` 并在转发 `EXEC_STARTED` 时自动绑定；`TunnelSession` 新增 `SendPairRequest`、`RequestDeviceAuthChallenge`、`RequestDeviceAuthExchange` 控制 RPC、`onPairDecision` 回调，以及收到 `GRANT_REVOKED` 时立即中止全部匹配 `grantId` 活跃流（发 `STREAM_RESET("device_revoked")`）并经控制队列回发 `GRANT_REVOKED_ACK { grantId, closedStreams }`。
  - `relays/mirror-relay/internal/pairing/`（`broker.go`、`handlers.go`、`broker_test.go`）与 `relays/mirror-relay/internal/server/`（`server.go`、`device_auth_test.go`）：实现 `Broker`（票据存储、IP 滑动窗口限流 `429` + `Retry-After: 30`、单节点待审上限、全局 256 上限、定时清理与 `wipe()` 敏感内存擦除）及 `POST /v1/pairings`、`GET /v1/pairings/{requestId}`（常量时间校验 `X-Mirror-Claim-Secret`）、`POST /v1/auth/challenge`、`POST /v1/auth/exchange`（精准 `401`/`403`/`429`/`503` 错误映射，零日志打印或落盘 `deviceToken`/`deviceAuthToken`/`claimSecret`）。
- 版本和证据：
  - 工作基线：`develop @ 8cd31bc + Stage 2 T01`（严格仅写入 `relays/mirror-relay/**` 与本任务文档；`go.mod` 外部依赖仍仅 `github.com/coder/websocket v1.8.15`，Ed25519 全用标准库 `crypto/ed25519`）。
- 检查和验收：
  - Windows 本机（`go1.25.12`）：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` — **6/6 包全部 PASS**；
  - Linux 容器完整竞态检测（`golang:1.25`）：`docker run --rm -v "<workspace>/dotrack-mirror:/src" -w /src/relays/mirror-relay golang:1.25 sh -c "go vet ./... && go test -race -count=1 ./..."` — **6/6 包全部 PASS（0 race）**；
  - 覆盖全部新测试与阶段 1 既有测试零回归（含配对审批/拒绝/过期/离线、限流 `429`、`challenge`/`exchange` 正常与错误映射、`GRANT_REVOKED` 精准中止匹配 `grantId` 在途 `/exec/v1` 流而不影响其他授权流并回发 `ACK`、敏感令牌零日志泄漏断言）；
  - **主责验收结论（2026-12-17 13:47）**：已审查 `protocol/v1`、`internal/config`、`internal/registry/session.go`、`internal/pairing/{broker,handlers}.go`、`internal/server/{server,exec}.go` 及 `cmd/mirror-relay/main.go` 真实 diff，并独立复跑 Windows `go vet`/`go test`（6/6 PASS）及 Docker `golang:1.25` `go test -race`（6/6 PASS），**验收通过（Accepted）**。
- 风险与未完成项：无。
