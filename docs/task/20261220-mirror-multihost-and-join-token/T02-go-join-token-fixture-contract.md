# Task / 子任务 T02：go-join-token-fixture-contract

最后修改时间: 2026-12-20 12:12:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261220-mirror-multihost-and-join-token.md`、`docs/plan/20261220-mirror-multihost-and-join-token.md`（`rev1`）
- 交付与验收：在 `relays/dotrack-plugin-mirror-relay/protocol/v1/` 新增纯协议层 `join_token.go` 与跨语言夹具契约测试，逐项核验 `protocol/mirror-v1/fixtures/join_token.json`，满足 `A01`（零新增外部依赖、不改变中继运行时路由或帧行为，保持与线上 `v0.1.0` 中继 100% 兼容）
- 工作范围与直接依赖：仅写 `relays/dotrack-plugin-mirror-relay/protocol/v1/**` 与本任务文档；**严禁修改 `plugins/**`、`protocol/**`、`internal/**`、`cmd/**` 与 `go.mod`**
- 技术方案与检查：
  1. 新增 `relays/dotrack-plugin-mirror-relay/protocol/v1/join_token.go`：
     - 常量：`JoinTokenPrefix = "dmj1_"`、`JoinTokenVersion = 1`、`MaxJoinTokenLength = 1024`、`UpDefaultJoinCodeTtlSeconds = 900`；
     - 结构体 `JoinTokenPayload`（`V int`、`R string`、`A string`、`C string`、`F string omitempty`）与 `EncodeJoinToken`、`ParseJoinToken`（纯 Go 标准库 `encoding/base64`、`encoding/json`、`net/url`、复用 `ValidateAgentID` 与 `NormalizeJoinCode`）；
     - 严格校验前缀、最大长度、`v == 1`、`http`/`https` URL（去尾部 `/`）、合法 `agentId`、合法 join code（格式化 `XXXX-XXXX`）以及可选 `f` 为 16 位小写十六进制。
  2. 在 `relays/dotrack-plugin-mirror-relay/protocol/v1/protocol_test.go` 新增 `TestSharedJoinTokenFixtureContract`：
     - 读取 `../../../../protocol/mirror-v1/fixtures/join_token.json`，逐项核验常量、`validTokens` 双向编解码与精确字符串一致、以及全部 `invalidTokens` 拒绝返回错误。
  3. **必跑验证**：
     - Windows：`cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...`（6/6 包 PASS）；
     - Docker `golang:1.25`：`go vet ./... && go test -race -count=1 ./...`（6/6 包 PASS，0 race）；
     - 核查 `go.mod` 零变更（仍仅依赖 `github.com/coder/websocket v1.8.15`）。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `P2-T02-1`，执行者 `Go中继开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 258`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（`develop` @ `149c15e`）
- 回报位置与渠道：本任务文档「进展与交付」节及 Conflua 频道 `<internal-id>`（`message_publish` @ `产品`）
- 接收记录：2026-12-20 12:09，`Go中继开发（<internal-id>）` 接收 `P2-T02-1`（频道任务 `T55`），基线 `develop @ 149c15e`，开始在 `relays/dotrack-plugin-mirror-relay/protocol/v1/` 实现 `join_token.go` 与 `TestSharedJoinTokenFixtureContract`。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部纯协议层编解码实现与跨平台 `-race` 验证，无阻塞，待产品验收。
- 交付：
  - `relays/dotrack-plugin-mirror-relay/protocol/v1/join_token.go`：
    - 常量 `JoinTokenPrefix = "dmj1_"`、`JoinTokenVersion = 1`、`MaxJoinTokenLength = 1024`、`UpDefaultJoinCodeTtlSeconds = 900` 与哨兵错误 `ErrInvalidJoinToken`；
    - 结构体 `JoinTokenPayload`（`V`/`R`/`A`/`C`/`F omitempty`）与 `EncodeJoinToken`、`ParseJoinToken`（纯 Go 标准库，复用 `IsValidAgentID` 与 `NormalizeJoinCode`）；严格校验前缀、总长度上限、`v == 1`、`http`/`https` 绝对地址（去尾 `/`）、合法 `agentId`、合法 Crockford-30 接入码（格式化 `XXXX-XXXX`）与可选 16 位小写十六进制指纹 `f`。
  - `relays/dotrack-plugin-mirror-relay/protocol/v1/protocol_test.go`：
    - 新增 `TestSharedJoinTokenFixtureContract`，读取 `../../../../protocol/mirror-v1/fixtures/join_token.json`，逐项校验 4 项常量、全部 2 条 `validTokens` 双向编解码及规范化精确一致、全部 7 条 `invalidTokens` 与超长令牌返回 `ErrInvalidJoinToken`。
- 版本和证据：
  - 工作区 `<workspace>/dotrack-plugins`（基线 `develop @ 149c15e`，严格隔离仅改动 `relays/dotrack-plugin-mirror-relay/protocol/v1/{join_token.go,protocol_test.go}` 与本任务文档，未触碰 `internal/**`/`cmd/**`/`plugins/**`/`protocol/**`/`go.mod`，未提交/推送）；
  - `relays/dotrack-plugin-mirror-relay/go.mod` 零变更（仍仅 `github.com/coder/websocket v1.8.15`），不改变线上 `v0.1.0` 中继运行时行为。
- 检查和验收：
  - Windows `cd relays/dotrack-plugin-mirror-relay && go vet ./...` -> PASS（0 警告）；
  - Windows `go test -v -count=1 ./protocol/v1 -run TestSharedJoinTokenFixtureContract` -> 9/9 子用例 PASS（2 条 `validTokens` + 7 条 `invalidTokens` + 常量与超长保护）；
  - Windows `go test -count=1 ./...` -> 6/6 包全部 PASS；
  - Docker `golang:1.25` `go vet ./... && go test -race -count=1 ./...` -> 6/6 包全部 PASS（0 data race）。
- 风险与未完成项：无
