# Task / 子任务 T02：go-relay-self-revoke

最后修改时间: 2026-12-21 15:40:00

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

- 分配与授权：尚未分配（`Draft`）。
- 工作区、基线和前置版本：待 `T01` 验收后登记。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：待接收。

## Progress and submission / 进展与交付

- 进展与阻塞：等待 `T01`。
- 交付：待交付。
- 版本和证据：待记录。
- 检查和验收：待执行。
- 风险与未完成项：需核对 `Broker.pruneLocked` 同步清理新增的限流 map，保证中继无内存泄漏。
