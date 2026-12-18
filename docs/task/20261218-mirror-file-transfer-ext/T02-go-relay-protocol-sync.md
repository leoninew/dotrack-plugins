# Task / 子任务 T02：go-relay-protocol-sync

最后修改时间: 2026-12-18 19:55:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-mirror-file-transfer-ext.md`、`docs/plan/20261218-mirror-file-transfer-ext.md`、`T02`、`rev1`
- 交付与验收：Go 中继同步二期文件传输协议可选字段、`handleFileOpen` 轻量校验、`file_transfer_ext.json` 契约测试与 `-race` 验证（`A06`）
- 工作范围与直接依赖：
  - 严格限定仅写 `relays/mirror-relay/**` 与本任务文档；
  - 依赖 `T01` 产物 `protocol/mirror-v1/SPEC.md` §12.4 与 `protocol/mirror-v1/fixtures/file_transfer_ext.json`；
  - `go.mod` 零新增外部依赖（仍仅 `github.com/coder/websocket`），中继零落盘、零解析内容、不写测试不存在业务的反向断言。
- 技术方案与检查：
  1. `protocol/v1/file_transfer.go` 新增常量（`FileEntryTypeFile`/`FileEntryTypeDirectory`、`FileCompressionNone`/`FileCompressionGzip`、`MaxDirectoryExcludePatterns=64`、`MaxDirectoryEntries=100000`）、校验函数（`IsValidFileEntryType`、`IsValidFileCompression`）与可选字段（`FileOpenPayload`：`EntryType`/`Compression`/`FileCount`/`TotalUncompressedBytes`/`Excludes`；`FileReadyPayload`：`EntryType`/`Compression`/`FileCount`/`TotalUncompressedBytes`；`FileDonePayload`：`FilesTransferred`/`WireBytesTransferred`）；
  2. `protocol/v1/protocol_test.go` 读取 `../../../../protocol/mirror-v1/fixtures/file_transfer_ext.json` 校验全部常量、有效/无效枚举与 4 条 `jsonSamples`；
  3. `internal/server/exec.go` `handleFileOpen`：对非空 `EntryType`、`Compression` 及 `len(Excludes) <= MaxDirectoryExcludePatterns` 做轻量校验（非法返 `STREAM_RESET("invalid_request")`），继续原样盲透传原始载荷字节；在 `file_transfer_test.go` 增补目录 + Gzip 流盲透传与非法参数单测；
  4. 本机 `go vet ./... && go test -count=1 ./...` 与 Docker `golang:1.25` `go test -race -count=1 ./...` 全绿。

## Handoff and reception / 交接与接收

- 分配与授权：`E-T02-1`，派发给 `Go中继开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 178`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（基线 `a3301a4` + `T01` 产物）
- 回报位置与渠道：回写本文件并在 Conflua 频道 `<internal-id>` 回报 `@产品`
- 接收记录：2026-12-18 19:53，`Go中继开发（<internal-id>）` 接收 `E-T02-1`（频道任务 `T37`），基线 `develop @ a3301a4 + T01`，开始同步 `protocol/v1` 可选字段、`file_transfer_ext.json` 契约测试与 `/exec/v1` `handleFileOpen` 校验及单测。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部实现与跨平台 `-race` 验证，无阻塞，待产品验收。
- 交付：
  - `relays/mirror-relay/protocol/v1/file_transfer.go`：新增常量 `FileEntryTypeFile`/`FileEntryTypeDirectory`、`FileCompressionNone`/`FileCompressionGzip`、`MaxDirectoryExcludePatterns=64`、`MaxDirectoryEntries=100000`；新增校验函数 `IsValidFileEntryType`、`IsValidFileCompression`；向后兼容扩展 `FileOpenPayload`（`EntryType`/`Compression`/`FileCount`/`TotalUncompressedBytes`/`Excludes`）、`FileReadyPayload`（`EntryType`/`Compression`/`FileCount`/`TotalUncompressedBytes`）与 `FileDonePayload`（`FilesTransferred`/`WireBytesTransferred`），全部 `omitempty`；
  - `relays/mirror-relay/protocol/v1/protocol_test.go`：新增 `TestSharedFileTransferExtFixtureContract`，读取 `../../../../protocol/mirror-v1/fixtures/file_transfer_ext.json` 校验 6 项常量、`validEntryTypes`/`invalidEntryTypes`、`validCompressions`/`invalidCompressions` 及全部 4 条 `jsonSamples`（`headerHex` 与类型化 JSON 往返一致）；
  - `relays/mirror-relay/internal/server/exec.go`：`handleFileOpen` 对非空 `EntryType`、非空 `Compression` 及 `len(Excludes) <= v1.MaxDirectoryExcludePatterns` 执行轻量校验（非法返回 `STREAM_RESET("invalid_request")`），继续原样盲透传原始载荷字节；
  - `relays/mirror-relay/internal/server/file_transfer_test.go`：新增 `TestFileTransferDirectoryGzipBlindPassthrough`（验证目录 + Gzip 扩展字段与原始压缩字节盲透传及收口释槽），并在 `TestFileOpenValidationErrorsDoNotLeakSlots` 增补非法 `entryType`、非法 `compression`、超限 `excludes`（65 条）三项拒绝与零槽位泄漏用例。
- 版本和证据：
  - 工作区 `<workspace>/dotrack-plugins`（基线 `develop @ a3301a4 + T01`，严格隔离在 `relays/mirror-relay/**` 与本任务文档，未提交）；
  - `relays/mirror-relay/go.mod` 零新增外部依赖（仍仅 `github.com/coder/websocket v1.8.15`）。
- 检查和验收：
  - Windows `cd relays/mirror-relay && go vet ./...` -> PASS（0 警告）；
  - Windows `go test -v -count=1 ./protocol/v1 -run TestSharedFileTransferExtFixtureContract` -> 4/4 子用例 PASS；
  - Windows `go test -v -count=1 ./internal/server -run "TestFileTransferDirectoryGzip|TestFileOpenValidation"` -> 全部 PASS（含 8 个校验子用例与目录+Gzip 盲透传）；
  - Windows `go test -count=1 ./...` -> 6/6 包全部 PASS；
  - Docker `golang:1.25` `go vet ./... && go test -race -count=1 ./...` -> 6/6 包全部 PASS（0 data race）。
- 风险与未完成项：无
