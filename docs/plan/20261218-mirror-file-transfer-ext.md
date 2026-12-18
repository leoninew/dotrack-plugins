# Plan / 计划：20261218-mirror-file-transfer-ext

最后修改时间: 2026-12-18 20:11:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261218-mirror-file-transfer-ext.md](../intent/20261218-mirror-file-transfer-ext.md)（状态 `Accepted`，授权依据 `<internal-id>` `messageSeq: 178`）
- 前置阶段依赖：[docs/plan/20261218-mirror-file-transfer.md](20261218-mirror-file-transfer.md)（已于提交 `a3301a4` 全部验收完成）
- 覆盖验收编号：`A01`–`A06`

## Technical decisions / 技术设计与决策

### 1. 协议前向兼容扩展（零新增帧类型、零中继路由变动）

- 在一期 `FILE_OPEN (30)` 与 `FILE_READY (31)` 载荷上新增可选前向兼容字段（缺省值保持一期单文件语义）：
  - `entryType?: "file" | "directory"`（缺省 `"file"`）；
  - `compression?: "none" | "gzip"`（缺省 `"none"`）；
  - `fileCount?: int`（目录传输时扫描得到的总文件数，供对端与进度条展示）；
  - `totalUncompressedBytes?: long`（目录或压缩流时的原始总字节估算，供百分比/ETA 计算）。
- `FILE_CHUNK (32)` 仍承载受双向滑动窗口背压的二进制分片（支持可选 `FlagEncrypted`）；`FILE_DONE (33)` 携带流式 `SHA-256`、`filesTransferred`、`bytesTransferred` 与 `wireBytesTransferred`。
- Go 中继继续按一期逻辑盲透传 `FILE_*` 帧，仅需在 `protocol/v1` 同步可选字段与夹具测试，**无架构改动**。

### 2. 纯 `.NET` 流式目录打包与 Tar Slip 防护

- 依托 `.NET 8` / `.NET 10` 内置 `System.Formats.Tar`（`TarWriter`/`TarReader`）与 `System.IO.Compression.GZipStream`（零外部依赖、零外部 `tar` 命令）：
  - **发送端**：先快速遍历源目录（应用 `--exclude` glob 过滤）汇总 `fileCount` 与 `totalUncompressedBytes`，随后启动异步生产者管道将文件逐一写入 `TarWriter`（POSIX `/` 相对路径）→ 可选 `GZipStream` → 分片缓冲（`chunkSize`）→ 经 `StreamSendWindow` 与可选 `MirrorE2eeSession` 发送 `FILE_CHUNK`；
  - **接收端**：边收 `FILE_CHUNK` 边经可选解密/解压流入 `TarReader`，逐条核验：
    1. 拒绝绝对路径、驱动器前缀、含 `..` 路径段或非法控制字符；
    2. `Path.GetFullPath(Path.Combine(destRoot, entryName))` 必须严格以 `destRoot` 边界前缀开头，且所有已存在父目录解析符号链接后仍在 `destRoot` 内；
    3. 默认拒绝指向根目录外的 `SymbolicLink`/`HardLink`；
    4. 累计写入字节与文件数不超过 `MaxFileSizeBytes` 与策略限额；
    5. 目标文件已存在且 `overwrite == false` 时拒绝并返回 `file_exists`；
    6. 单文件先写同目录 `.part` 再原子替换，避免半截文件残留。

### 3. 流式压缩（`--compress` / `-z`）与 `dotrack mirror cp` 语法糖

- `--compress`：单文件或目录均支持；开启后与 Agent 协商 `compression: "gzip"`；对已知高熵已压缩后缀（`.zip`/`.gz`/`.tgz`/`.7z`/`.xz`/`.zst`/`.nupkg`/`.jpg`/`.png`/`.mp4` 等），单文件自动降级为 `"none"` 并在诊断中说明（`--compress-force` 可强制）。
- `dotrack mirror cp <src> <dst>`：
  - 路径判定规则：仅当参数匹配 `^([A-Za-z0-9][A-Za-z0-9._-]{1,63}):(.+)$` 且冒号左侧长度 `>= 2`（避免把 Windows 盘符 `C:\...` / `D:/...` 误判为远端节点）时识别为 `<agentId>:<remotePath>`；
  - `local -> agent:remote` 路由至 `push` 引擎，`agent:remote -> local` 路由至 `pull` 引擎；两端均为本地或两端均为远端时抛 `CommandUsageException`（退出码 `2`）。

## Implementation steps / 实施步骤

1. **前置门禁**：确认批次 1（`20261218-mirror-file-transfer`）已通过验收、合入并完成二期未决细节确认，将本计划与意图更新为 `Accepted`。
2. **`T01`（Lead）**：在 `SPEC.md` §12 补充 `entryType`/`compression`/`fileCount` 扩展与夹具样本，同步生成二期子任务文档。
3. **`T02`（`插件开发` + `Go中继开发` 轻量夹具同步）**：实现 `.NET` 流式目录打包/解包与 Tar Slip 安全校验、`--exclude`、`--compress`、`cp` 命令及双目标单测；Go 侧同步协议字段与夹具契约验证。
4. **`T03`（Lead）**：编写跨进程目录/压缩/`cp` E2E 测试（含 Tar Slip 负向测试），更新 `README.md` 与 `docs/guides/mirror-usage.md`，完成全量门禁回归并产出 `docs/verification/20261218-mirror-file-transfer-ext.md`。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev1`、`<workspace>/dotrack-plugins`（分支 `develop`，基线 `a3301a4`）、主责 `产品`（`<internal-id>`）
- 阶段授权：用户已于 `<internal-id>` `messageSeq: 178` 授权启动二期实施（选项 A）；`-R|--recursive` 与 `-r|--relay` 解耦，目录覆盖保护默认遵循 `--overwrite`

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261218-mirror-file-transfer-ext/T01-protocol-and-fixtures.md` | 无（基线 `a3301a4`） | `SPEC.md` §12.4 + `fixtures/file_transfer_ext.json`（`A01`、`A04`、`A06`） |
| T02 | `docs/task/20261218-mirror-file-transfer-ext/T02-go-relay-protocol-sync.md` | `T01` | Go 中继 `protocol/v1` 可选字段、`handleFileOpen` 轻量校验、`file_transfer_ext.json` 契约与 `-race` 验证（`A06`） |
| T03 | `docs/task/20261218-mirror-file-transfer-ext/T03-dotnet-directory-compress-cp.md` | `T01` | `.NET` 流式目录传输（`-R|--recursive`）、Tar Slip 防护、`--exclude`、`-z|--compress`、`cp` 命令与双目标单测（`A01`–`A05`） |
| T04 | `docs/task/20261218-mirror-file-transfer-ext/T04-e2e-docs-and-verification.md` | `T02`、`T03` | 跨进程目录/压缩/`cp` E2E、文档同步与最终验收报告（`A01`–`A06`） |

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | 产品（Lead） | `E-T01-1` | `SPEC.md` §12.4、`fixtures/file_transfer_ext.json` | 已完成并验核确定性夹具 |
| T02 | accepted | Go中继开发 | `E-T02-1` | `relays/mirror-relay/**`（`go vet` + `go test -race` 6/6 全绿） | 已审查验收通过（`go.mod` 零新增依赖） |
| T03 | accepted | 插件开发 | `E-T03-1` | `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**`（122/122 × 2 全绿） | 已审查验收通过（0 Warning、0 新增包、0 红线命中） |
| T04 | accepted | 产品（Lead） | `E-T04-1` | `MirrorFileTransferExtE2ETests.cs`、`README.md`、`mirror-usage.md`、`docs/verification/20261218-mirror-file-transfer-ext.md` | 已完成跨进程 E2E（17/17 × 2）与全量门禁验收 |

- 集成顺序与责任：`T01` →（`T02` ∥ `T03`）→ `T04`。`T02` 与 `T03` 写边界完全互斥（`relays/mirror-relay/**` vs `plugins/**` + `tests/DotRack.Plugin.Mirror.Tests/**`）。
- 分配历史：
  - `2026-12-18 19:53`：`T01`（`E-T01-1`）由 `产品` 完成；
  - `2026-12-18 19:53`：`T02`（`E-T02-1`）派发给 `Go中继开发`，`T03`（`E-T03-1`）派发给 `插件开发`（依据 `messageSeq: 178`）。

## Checks and review / 检查与审查记录

- 待批次 1 验收通过后复核目录断点续传策略（文件级跳过 vs 重新流式传输）与符号链接策略，再进入实施与全量验证。
