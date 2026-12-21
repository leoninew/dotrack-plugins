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

- 分配与授权：频道任务 `T6`（`<internal-id>` / `alloc-unbind-t01-01`），由主责 `产品` 在 `messageSeq: 30` 派发。
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`，分支 `develop @ 3ac9bf4`。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：`开发`（`<internal-id>`）已接收并置为 `in_progress`。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成帧号冲突核验、`SPEC.md` 扩展、`fixtures/symmetric_unbind.json` 确定性夹具生成及 Go/Python 交叉验签与既有协议夹具回归验证，无阻塞；未改动既有夹具、运行期代码或 `docs/task/20261221-bundle-size-reduction/`，未执行 `git commit` / `git push`。
- 交付：
  1. **帧号核验**：对照 `relays/dotrack-plugin-mirror-relay/protocol/v1/frames.go`、`plugins/Dotrack.Plugin.Mirror/Protocol/MirrorFrameType.cs`、`protocol/mirror-v1/SPEC.md` 与全部 8 份既有夹具，确认 `8 (GRANT_SELF_REVOKE)` 与 `9 (GRANT_SELF_REVOKE_RESULT)` 未被占用（`streamId = 0`，`Control` 高优先级队列，`flags = FlagFin`）。
  2. `protocol/mirror-v1/SPEC.md`：
     - 第 3 节帧类型表与队列抢占规则补录 `8 (GRANT_SELF_REVOKE)`、`9 (GRANT_SELF_REVOKE_RESULT)`；
     - 新增第 14 节 `## 14. 对等解除绑定与控制端自撤销（mirror-symmetric-unbind）`，定义域隔离签名原文（`dotrack-mirror-v1:self-revoke\n<agentId>\n<clientDeviceId>\n<grantId>\n<timestamp>`、`±300s` 窗口）、幂等与实时中止语义、`GRANT_SELF_REVOKE (8)` / `GRANT_SELF_REVOKE_RESULT (9)` 载荷、`POST /v1/auth/revoke` 无状态盲透传端点及错误码映射（`429` 复用既有 Go 中继 `pairing_rate_limited` + `Retry-After: 30`），以及离线/旧中继 `404` 直接清理本地返回 `0`（不引入 `--local-only`）。
  3. `protocol/mirror-v1/fixtures/symmetric_unbind.json`（7,076 B）：复用 `device_auth.json` 的 RFC 8032 Test Vector 1 密钥对，通过 Go 标准库 `crypto/ed25519` 真实生成有效签名 `0sXjJYVTxVz78if3W90BMD1ScrBqCqPJyAWeFyBFrWVdoQz-u_KnAJz0CY2v2_55TRaRXtSmyPIHbuB8n-RfDQ` 与末字节翻转篡改签名 `0sXjJYVTxVz78if3W90BMD1ScrBqCqPJyAWeFyBFrWVdoQz-u_KnAJz0CY2v2_55TRaRXtSmyPIHbuB8n-RfDA`（及 `tamperedGrantId`），含 4 个二进制帧样本（`grant_self_revoke` / `ok` / `already_revoked` / `invalid_signature`）与完整 `POST /v1/auth/revoke` HTTP 样例。
- 版本和证据：基线 `develop @ 3ac9bf4`（工作区未提交交付）。
- 检查和验收：
  - Python `cryptography` 独立交叉验签与帧头解码：`pubKey`/`fingerprint` 与 `device_auth.json` 完全一致，有效签名 **PASS**，篡改签名拒绝 **PASS**，4 份 `mirror-v1` 帧头（`0108000000000001` / `0109000000000001`）与载荷逐字节一致；
  - `(cd relays/dotrack-plugin-mirror-relay && go test -count=1 ./...)`：**6/6 包 PASS**；
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~Protocol|FullyQualifiedName~Fixture"`：`net8.0` **16/16 PASS**，`net10.0` **16/16 PASS**。
- 风险与未完成项：`429` 错误码统一沿用 Go 中继既有 `pairing_rate_limited`（`Retry-After: 30`），供后续 `T9` / `T11` 并行实现保持一致。
