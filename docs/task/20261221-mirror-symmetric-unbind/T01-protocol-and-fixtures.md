# Task / 子任务 T01：protocol-and-fixtures

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：[docs/intent/20261221-mirror-symmetric-unbind.md](../../intent/20261221-mirror-symmetric-unbind.md)、[docs/plan/20261221-mirror-symmetric-unbind.md](../../plan/20261221-mirror-symmetric-unbind.md)，任务 `T01`，方案修订 `rev-1`。
- 交付与验收：完成 `mirror-v1` 对等解绑协议扩展规范与确定性跨语言夹具，对应 `A01`。
- 工作范围与直接依赖：
  - 可写文件：`protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/symmetric_unbind.json`；
  - 直接依赖：无。
- 技术方案与检查：
  1. 在 `SPEC.md` 定义 `GRANT_SELF_REVOKE (8)`、`GRANT_SELF_REVOKE_RESULT (9)` 帧契约、`dotrack-mirror-v1:self-revoke` 规范签名原文及 `POST /v1/auth/revoke` HTTP 契约；
  2. 使用确定性 RFC 8032 测试密钥对生成 `fixtures/symmetric_unbind.json`（含规范原文、有效签名、错误签名、二进制帧 hex 与 JSON 样例），确保 Go 与 .NET 双方可直接复用校验。

## Handoff and reception / 交接与接收

- 分配与授权：尚未分配（`Draft`）。
- 工作区、基线和前置版本：待派发时核对。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：待接收。

## Progress and submission / 进展与交付

- 进展与阻塞：待启动。
- 交付：待交付。
- 版本和证据：待记录。
- 检查和验收：待执行。
- 风险与未完成项：帧号 `8`/`9` 须在夹具落盘前再次核验与全部既有 `fixtures/*.json` 无冲突。
