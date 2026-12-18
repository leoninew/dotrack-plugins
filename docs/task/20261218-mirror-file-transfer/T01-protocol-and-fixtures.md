# Task / 子任务 T01：protocol-and-fixtures

最后修改时间: 2026-12-18 18:40:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-mirror-file-transfer.md`、`docs/plan/20261218-mirror-file-transfer.md`、`T01`、`rev1`
- 交付与验收：落地 `mirror-v1` 文件流规范第 12 节与确定性跨语言夹具（`A01`）
- 工作范围与直接依赖：仅写 `protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/file_transfer.json` 及本任务文档；无前置任务
- 技术方案与检查：
  1. 在 `SPEC.md` 帧类型表登记 `30..33`（`FILE_OPEN`/`FILE_READY`/`FILE_CHUNK`/`FILE_DONE`）并补充第 12 节完整载荷、窗口协商、`.part` 续传校验、E2EE `FILE_CHUNK` 加密规则与 9 个新错误码；
  2. 生成 `protocol/mirror-v1/fixtures/file_transfer.json`，固化常量、错误码、`FILE_OPEN`/`FILE_READY`/`FILE_DONE` JSON 帧 `headerHex`、明文与 E2EE 加密 `FILE_CHUNK` `wireHex`（复用 RFC 7748 确定性测试向量）；
  3. 校验 JSON 合法性及夹具中所有 hex/哈希值由确定性脚本生成并自检一致。

## Handoff and reception / 交接与接收

- 分配与授权：`F-T01-1`，主责（`产品`），依据 `<internal-id>` `messageSeq: 165`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（分支 `develop`，基线 `b8cacd5`）
- 回报位置与渠道：写入本文件并同步更新总计划与 Conflua 频道任务
- 接收记录：`2026-12-18 18:38`，`产品`（`F-T01-1`）

## Progress and submission / 进展与交付

- 进展与阻塞：已完成，无阻塞
- 交付：`2026-12-18 18:40`（`F-T01-1`）：
  1. 更新 `protocol/mirror-v1/SPEC.md` 帧类型表（`30..33`）、标准错误码（9 个文件传输错误码）、`/exec/v1` `FILE_OPEN` 分流说明及新增第 12 节完整规范；
  2. 使用 Go 标准库 `crypto/ecdh`/`crypto/hkdf`/`crypto/aes`/`crypto/cipher`/`crypto/ed25519`/`crypto/sha256` 确定性生成 `protocol/mirror-v1/fixtures/file_transfer.json`（8,154 bytes，覆盖 4 种帧类型、8 项常量、9 个错误码、4 条 JSON 帧样本、2 条明文二进制 `FILE_CHUNK` 与 4 条 E2EE 加密 `FILE_CHUNK` `wireHex`）。
- 版本和证据：工作区 `protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/file_transfer.json`
- 检查和验收：Go 生成器零错输出且 JSON 合法，已交由 `T02` 与 `T03` 跨语言契约测试双向校验
- 风险与未完成项：无
