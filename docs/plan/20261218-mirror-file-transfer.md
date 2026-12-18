# Plan / 计划：20261218-mirror-file-transfer

最后修改时间: 2026-12-18 19:01:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261218-mirror-file-transfer.md](../intent/20261218-mirror-file-transfer.md)（状态 `Accepted`，用户确认 `<internal-id>` `messageSeq: 162`、`163`）
- 覆盖验收编号：`A01`–`A07`

## Technical decisions / 技术设计与决策

### 1. `mirror-v1` 文件流线协议（预留帧段 `30..33`，复用 `/exec/v1`）

- **复用现有入口**：调用端连接现有 `/exec/v1?agent=<agentId>`，首帧发送 `FILE_OPEN (30)`（`StreamID = 1`）。Go 中继根据首帧类型自动分流至文件流桥接，无需新增 HTTP 路由或改动 Nginx/Traefik 配置。
- **新增帧类型**（全部按 FIFO 走数据队列；既有 `STREAM_WINDOW (40)` 与 `STREAM_RESET (41)` 保持 Control 抢占队列）：
  - `30` `FILE_OPEN`（`fileOpen`，Caller → Relay → Agent，UTF-8 JSON）：
    - 字段：`agentId`, `requestId`, `direction`（`"upload"` | `"download"`）, `remotePath`, `fileSize`（upload 必填）, `chunkSize`（默认 `262144`，范围 `65536..524288`）, `windowBytes`（建议 `2097152`，范围 `524288..4194304`）, `resume`（bool，默认 `true`）, `overwrite`（bool，默认 `false`）, `resumeOffset`（download 续传时客户端本地 `.part` 已有字节）, `resumePrefixSha256`（download 续传时本地 `.part` 前 `resumeOffset` 字节或首尾校验哈希）, `mtimeUnixMs`（可选）, `callerToken?`, `clientDeviceId?`, `deviceAuthToken?`, `e2ee?`（复用 `E2eeHandshakePayload`）。
  - `31` `FILE_READY`（`fileReady`，Agent → Relay → Caller，UTF-8 JSON）：
    - 字段：`requestId`, `grantId?`（中继据此绑定 `StreamHandle.GrantID` 支持在线撤销中断）, `direction`, `remotePath`（规范化路径）, `fileSize`（download 返回真实大小；upload 回显）, `chunkSize`（协商后单片大小）, `windowBytes`（协商后单流滑动窗口大小）, `resumeOffset`（upload 时 Agent 检查本地 `.part` 后的可续传偏移；download 时核验客户端 `resumeOffset` 与前缀哈希通过后确认的起始偏移，否则返回 `0`）, `resumePrefixSha256?`（upload 时 Agent 返回已有 `.part` 前 `resumeOffset` 字节的 SHA-256 供客户端核验源文件未变）, `mtimeUnixMs?`, `e2ee?`（Agent Ed25519 签名回包，防中继 MITM）。
  - `32` `FILE_CHUNK`（`fileChunk`，双向按 `direction` 单向数据流，原始二进制，`FlagBinary` + 可选 `FlagEncrypted`，末片带 `FlagFin`）：
    - 载荷上限 `<= chunkSize`（加密时为 `[Seq BE64 (8B)] || [Ciphertext] || [GCM Tag (16B)]`，总长远小于 `MaxWSMessageSize = 1 MiB`）；
    - E2EE 通道复用既有 AES-256-GCM 规范（`SPEC.md` §9.2），`FILE_CHUNK (32)` 独立维护 `fileChunkSeq`（upload 用 `c2aKey`/`c2aBaseIv`，download 用 `a2cKey`/`a2cBaseIv`，`nonce[0] ^= 32`，AAD 含 `FrameType = 32` 与 `Flags`），空终结帧同样加密以认证 `FlagFin`。
  - `33` `FILE_DONE`（`fileDone`，数据发送方向接收方发送终结摘要后，接收方验证并落盘，再由 Agent 回发终结确认 `FILE_DONE` 带 `FlagFin`；具体握手为：发送方发完最后一片带 `FlagFin` 的 `FILE_CHUNK` 后发 `FILE_DONE { sha256, bytesTransferred, totalBytes, mtimeUnixMs? }`；接收方核验总长度与流式 `SHA-256` 一致后原子 `Move` 替换目标文件，若是 upload 由 Agent 回发 `FILE_DONE(FlagFin)` 确认落盘成功，若是 download 由客户端本地核验落盘后直接正常关闭，失败均发 `STREAM_RESET`）。
- **新增标准错误码**：
  - `file_not_found`、`file_exists`、`is_directory`、`path_denied`、`file_too_large`、`insufficient_space`、`checksum_mismatch`、`transfer_aborted`、`transfer_timeout`。

### 2. 分片、滑动窗口、断点续传与防错拼

- **默认参数**：
  - `DefaultFileChunkBytes = 262144`（256 KiB，允许范围 `64 KiB..512 KiB`）；
  - `DefaultFileWindowBytes = 2097152`（2 MiB，允许范围 `512 KiB..4 MiB`），补窗阈值 `windowBytes / 2`（默认 `1 MiB`）；
  - `DefaultFileIdleTimeoutSeconds = 60`（按无数据进展计算空闲超时，而非总耗时超时，允许传输数小时大文件）。
- **中继内存预算**：
  - Go 中继新增 `--max-transfer-streams`（默认 `8`，环境变量 `MIRROR_RELAY_MAX_TRANSFER_STREAMS`），防止 64 条大窗口文件流同时打满内存导致小规格容器 OOM；沿用 `StreamHandle` 有界 inbox 溢出保护。
- **`.part` 原子落盘与续传校验**：
  - 接收方在目标文件同目录创建 `.mirror-<sha256(normalizedTarget)[..12]>.part`（Unix `0600`），杜绝跨卷 `File.Move` 失败与脏文件暴露；
  - 续传时：
    - **upload**：Agent 若发现 `.part` 且 `0 < partLen <= fileSize`，流式计算 `.part` 的 `SHA-256` 返回 `resumeOffset = partLen` 与 `resumePrefixSha256`；客户端计算本地文件 `[0..resumeOffset)` 的 `SHA-256`，一致则直接 `Seek(resumeOffset)` 继续发送（并沿用同一增量 SHA-256 上下文计算整文件哈希）；不一致说明本地文件已修改，客户端中止当前续传或提示 `--no-resume`（更优：如果客户端发现前缀不匹配，直接以 `STREAM_RESET("checksum_mismatch")` 报错并提示用户使用 `--no-resume` 重传，绝不静默覆盖或拼接损坏文件）；
    - **download**：客户端在 `FILE_OPEN` 携带本地 `.part` 长度 `resumeOffset` 与 `resumePrefixSha256`；Agent 校验远端文件前 `resumeOffset` 字节哈希，一致则从 `resumeOffset` 开始发送并确认 `FILE_READY.resumeOffset`；不一致则安全回退 `resumeOffset = 0`（客户端截断 `.part` 从零重拉）。
  - 完成后验证整文件 `SHA-256` 与 `totalBytes` 完全一致，调用原子替换（若目标已存在且 `overwrite == false`，即使在 `FILE_OPEN` 阶段已前置拒绝，落盘前仍做二次守卫）。

### 3. CLI 契约与进度展示

- **新增命令**：
  - `dotrack mirror push <localPath> [remotePath]`
    - 选项：`-t|--target <agentId>`、`-r|--relay <url>`、`--resume` / `--no-resume`（默认开启续传）、`--overwrite`（默认 `false`）、`--e2ee` / `--no-e2ee`、`--chunk-size <bytes|64k|256k|512k>`、`--window-size <bytes|1m|2m|4m>`、`--idle-timeout <sec>`、`--no-progress`、`--progress-json`、`--auth-mode <auto|device|token>`、`--allow-cleartext-fallback`、`--output <text|json>`；
    - 省略 `remotePath` 时，默认落到 Agent 工作目录下与 `localPath` 同文件名；若 `remotePath` 以 `/` 或 `\` 结尾或指向远端已存在目录，自动拼接 `Path.GetFileName(localPath)`。
  - `dotrack mirror pull <remotePath> [localPath]`
    - 选项同上；省略 `localPath` 时，默认落到当前目录与 `remotePath` 同文件名；若 `localPath` 指向本地已存在目录，自动拼接文件名。
- **进度展示**：
  - 所有进度输出强制写向 `ICommandStreams.StandardError`（严禁写 `stdout`、严禁静态 `Console.`）；
  - TTY 模式：150ms 节流 `\r` 单行刷新 `[=========>----------]  46.2%  473.1 MiB / 1.00 GiB  18.4 MiB/s  ETA 00:29  (E2EE)`；
  - 非 TTY 模式：无 ANSI 控制符，每 10% 或每 5 秒输出一行进度里程碑；
  - `--progress-json`：向 `stderr` 输出 NDJSON 事件 `{ "event":"progress", "bytesTransferred":..., "bytesTotal":..., "percent":..., "bytesPerSec":..., "etaSeconds":... }`；
  - `--no-progress`：静默不输出进度；
  - `stdout`：`text` 模式输出简洁完成摘要（方向、路径、大小、续传偏移、平均速率、SHA-256 前缀）；`--output json` 输出单条纯净 JSON。
- **退出码**：`0` 成功、`2` 参数错误、`130` `Ctrl+C` 中断（保留 `.part` 方便下次续传）、`255` 传输/策略/鉴权/校验失败。

### 4. 安全策略与审计扩展

- `AgentPolicyConfig` 与 `DevicePolicyOverride` 新增可选字段（默认向后兼容）：
  - `AllowFileUpload`（`bool?`，默认 `true`）
  - `AllowFileDownload`（`bool?`，默认 `true`）
  - `AllowedTransferRoots`（`IReadOnlyList<string>?`，未配置时回退复用 `AllowedCwds`；若两者均为空则允许默认工作目录及常规路径）
  - `MaxFileSizeBytes`（`long?`，超限拒绝 `file_too_large`）
- 路径校验统一规范化全路径并解析已有父目录符号链接目标（`ResolveLinkTarget(returnFinalTarget: true)`），杜绝 `..` 与 symlink 逃逸。
- `AuditLogWriter` 记录文件传输事件（`action: "file_upload" | "file_download"`, `remotePath`, `bytesTotal`, `bytesTransferred`, `resumedFrom`, `e2ee`, `result`, `policyReason`, `clientDeviceId`, `grantId`），严禁记录凭据。

## Implementation steps / 实施步骤

1. **`T01`（Lead）**：更新 `protocol/mirror-v1/SPEC.md` 第 12 节，生成确定性跨语言夹具 `protocol/mirror-v1/fixtures/file_transfer.json`（含 `FILE_OPEN`/`FILE_READY`/`FILE_CHUNK` 明文与 E2EE 加密帧/`FILE_DONE` 样本与全部新错误码）。
2. **`T02`（`Go中继开发`）与 `T03`（`插件开发`）并行**：
   - `T02` 仅改 `relays/mirror-relay/**`：实现 `protocol/v1` 文件帧与夹具契约、`/exec/v1` `FILE_OPEN` 分流盲透传、`FILE_READY.grantId` 绑定、并发流上限与 `go vet` + `go test -race` 验证；
   - `T03` 仅改 `plugins/DotRack.Plugin.Mirror/**` 与 `tests/DotRack.Plugin.Mirror.Tests/**`：实现 `.NET` 协议/夹具契约、E2EE `FILE_CHUNK` 通道、分片与窗口流控、`.part` 续传与增量 SHA-256、路径策略与审计、TTY/非 TTY/JSON 进度渲染、`push`/`pull` 命令与双目标单测。
3. **`T04`（Lead）**：编写跨进程真实 E2E `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorFileTransferE2ETests.cs`，更新 `README.md` 与 `docs/guides/mirror-usage.md`，运行全量 Go `-race` + `.NET` 双目标单测与 E2E 并出具 `docs/verification/20261218-mirror-file-transfer.md`。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev1`、`<workspace>/dotrack-plugins`（分支 `develop`）、主责 `产品`（`<internal-id>`）
- 阶段授权：意图已于 `<internal-id>` `messageSeq: 162`、`163` 获确认；一期实施与派发已于 `messageSeq: 165` 获用户授权

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261218-mirror-file-transfer/T01-protocol-and-fixtures.md` | 无（基线 `b8cacd5`） | `SPEC.md` §12 + `fixtures/file_transfer.json`（`A01`） |
| T02 | `docs/task/20261218-mirror-file-transfer/T02-go-relay-file-stream.md` | `T01`（协议与夹具已落盘） | Go 中继 `FILE_*` 盲透传、内存限额与 `-race` 验证（`A01`、`A02`） |
| T03 | `docs/task/20261218-mirror-file-transfer/T03-dotnet-file-transfer-engine.md` | `T01`（协议与夹具已落盘） | `.NET` 分片续传引擎、进度渲染、策略审计、`push`/`pull` 命令与双目标单测（`A01`、`A03`–`A07`） |
| T04 | `docs/task/20261218-mirror-file-transfer/T04-e2e-docs-and-verification.md` | `T02`、`T03`（均已验收通过） | 跨进程 E2E、文档同步与最终验收报告（`A01`–`A07`） |

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | 产品（Lead） | `F-T01-1` | `protocol/mirror-v1/SPEC.md`、`fixtures/file_transfer.json` | 已完成并验核确定性夹具 |
| T02 | accepted | Go中继开发 | `F-T02-1` | `relays/mirror-relay/**`（`go vet` + `go test -race` 6/6 全绿） | 已审查验收通过（`go.mod` 零新增依赖） |
| T03 | accepted | 插件开发 | `F-T03-1` | `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**`（115/115 × 2 全绿） | 已审查验收通过（0 Warning、0 红线命中） |
| T04 | accepted | 产品（Lead） | `F-T04-1` | `MirrorFileTransferE2ETests.cs`、`README.md`、`mirror-usage.md`、`docs/verification/20261218-mirror-file-transfer.md` | 已完成跨进程 E2E（16/16 × 2）与全量门禁验收 |

- 集成顺序与责任：`T01` →（`T02` ∥ `T03`）→ `T04`。`T02` 与 `T03` 目录完全互斥，无共享写冲突；总体集成、跨进程 E2E 与文档合流由主责在 `T04` 统一完成。
- 分配历史：
  - `2026-12-18 18:40`：`T01`（`F-T01-1`）由 `产品` 完成交付并验收；
  - `2026-12-18 18:40`：`T02`（`F-T02-1`）派发给 `Go中继开发`，`T03`（`F-T03-1`）派发给 `插件开发`（依据 `messageSeq: 165`）。

## Checks and review / 检查与审查记录

- Go 质量门禁：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` 及 Docker `golang:1.25` `go test -race -count=1 ./...`；
- `.NET` 质量门禁：`dotnet build DotRack.Plugins.sln -c Release`（0 Warning/0 Error）、双目标单测 `net8.0` + `net10.0`、`scripts/pack-plugins.sh --skip-tests`；
- 跨进程 E2E：`tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorFileTransferE2ETests.cs`（双目标全绿）；
- 架构红线检查：零新增 Go 外部依赖、零静态 `Console.`、零 `BuildServiceProvider()`、零反向断言。
