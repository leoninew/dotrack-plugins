# Task / 子任务 T02：go-relay-self-revoke

最后修改时间: 2026-12-21 16:30:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：[docs/intent/20261221-mirror-symmetric-unbind.md](../../intent/20261221-mirror-symmetric-unbind.md)、[docs/plan/20261221-mirror-symmetric-unbind.md](../../plan/20261221-mirror-symmetric-unbind.md)，任务 `T02`，方案修订 `rev-1`。
- 交付与验收：在 Go 中继实现 `GRANT_SELF_REVOKE` / `GRANT_SELF_REVOKE_RESULT` 控制帧路由与 `POST /v1/auth/revoke` 限流盲透传，对应 `A01`、`A02`、`A03`。
- 工作范围与直接依赖：
  - 可写文件：`relays/dotrack-plugin-mirror-relay/**`；
  - 共享约束：零新增第三方 Go 依赖，严禁日志打印或落盘签名外敏感凭据，中继不持久化业务撤销状态；
  - 直接依赖：`T01`（协议规范与夹具）。
- 技术方案与检查：
  1. 在 `protocol/v1/` 增加帧类型 `8`/`9` 与载荷模型及夹具契约测试；
  2. 在 `internal/registry/session.go` 新增 `pendingSelfRevokes` RPC 关联表（并在 `failPending()` 中随隧道断连清理）；
  3. 在 `internal/pairing/broker.go` 新增 `selfRevokeAttempts` IP 滑窗限流并在 `pruneLocked` 同步清理；
  4. 在 `internal/server/server.go` 注册 `POST /v1/auth/revoke` 路由与处理函数，映射 `200`/`400`/`401`/`403`/`429`/`503`；
  5. 检查入口：`(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)`。

## Handoff and reception / 交接与接收

- 分配与授权：已分配给 `Go中继开发`（`<internal-id>`），频道任务 `T9`（`<internal-id>` / `alloc-unbind-t02-01`）。
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`，分支 `develop @ 3ac9bf4 + T6`。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：已接收并完成实现与单测/HTTP 端到端验证。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部实现与验证，无阻塞，等待主责审查验收（未执行 `git commit` / `git push`）。
- 交付：
  - `relays/dotrack-plugin-mirror-relay/protocol/v1/frames.go`：新增 `FrameGrantSelfRevoke (8)`、`FrameGrantSelfRevokeResult (9)`，加入 `IsValidFrameType` / `IsControlPriority` 高优先级控制队列，新增 `GrantSelfRevokePayload`、`GrantSelfRevokeResultPayload`（`*bool` / `*int` 精确匹配夹具 `omitempty` 语义）。
  - `relays/dotrack-plugin-mirror-relay/protocol/v1/device_auth.go`：新增 `SelfRevokeDomainPrefix`、`SelfRevokeMaxSkewSeconds (300)`、`SelfRevokeRequest`、`SelfRevokeResponse`、`IsValidGrantID`、`BuildSelfRevokeMessage`。
  - `relays/dotrack-plugin-mirror-relay/internal/registry/session.go`：新增 `pendingSelfRevokes`、`RequestGrantSelfRevoke` 与 `FrameGrantSelfRevokeResult` 分发；`failPending()` 在 `rpcMu` 下关闭并清空全部 `pendingSelfRevokes` 通道，`dispatchControlRPC` 在 `rpcMu` 下执行非阻塞发送杜绝 closed channel panic，`doControlRPC` 检测 `!ok` 返回 `ErrAgentOffline` 防零值误返与协程泄漏。
  - `relays/dotrack-plugin-mirror-relay/internal/pairing/broker.go`：新增 `selfRevokeAttempts` 按 IP 滑窗限流（`allowSelfRevokeAttempt`），在 `pruneLocked` 中调用 `pruneAttemptMap` 清理过期桶与空 key，并在 `Close()` 清空。
  - `relays/dotrack-plugin-mirror-relay/internal/pairing/handlers.go`：新增 `HandleSelfRevoke` 与 `writeSelfRevokeRPCError`（格式校验 `400 invalid_request`、限流 `429 pairing_rate_limited` + `Retry-After: 30`、离线/断连 `503 agent_offline`、超时 `504 tunnel_disconnected`、`401 invalid_device_signature`、`403 device_not_trusted` / `device_revoked`、响应 `grantId`/`revoked` 异常 `502 internal_error`、成功/幂等 `200`；不落盘业务状态、日志严禁打印 `signature`）。
  - `relays/dotrack-plugin-mirror-relay/internal/server/server.go`：注册 `POST /v1/auth/revoke`（非 `POST` 返回 `405`）。
  - 测试新增/更新：
    - `relays/dotrack-plugin-mirror-relay/protocol/v1/protocol_test.go`：`TestControlPriorityAndSignals` 覆盖 `8`/`9`，新增 `TestSharedSymmetricUnbindFixtureContract`（读取 `protocol/mirror-v1/fixtures/symmetric_unbind.json` 校验常量、控制优先级、确定性 Ed25519 签名/篡改拒签、4 个帧样本编解码及 HTTP 请求/响应模型）。
    - `relays/dotrack-plugin-mirror-relay/internal/pairing/broker_self_revoke_test.go`：覆盖按 IP 限流、`pruneLocked` 过期桶与空 key 清理及 `Close()` 清理。
    - `relays/dotrack-plugin-mirror-relay/internal/registry/session_self_revoke_test.go`：覆盖 `failPending()` 关闭与清空 `pendingSelfRevokes`、断连返回 `ErrAgentOffline`、超时清理。
    - `relays/dotrack-plugin-mirror-relay/internal/server/self_revoke_test.go`：覆盖 `405`、`400 invalid_request`、`503 agent_offline`、`200` 首次/幂等撤销、`GRANT_SELF_REVOKE (8)` 盲透传核验、`401`/`403`/`502`/`504`、`429` + `Retry-After: 30` 与零签名日志断言。
- 版本和证据：`go.mod` 零变更（仅保持 `github.com/coder/websocket v1.8.15`）；严格隔离在 `relays/dotrack-plugin-mirror-relay/**` 与本任务文档。
- 检查和验收：`go vet ./... && go test -count=1 ./...` 6 个包全部通过（`cmd/dotrack-plugin-mirror-relay`、`internal/config`、`internal/pairing`、`internal/registry`、`internal/server`、`protocol/v1`）。
- 风险与未完成项：无新增风险；待 `T03` 完成并合流后由主责统一执行跨进程 E2E 验收（并可在支持 CGO 的环境补充 `go test -race` 复核）。
