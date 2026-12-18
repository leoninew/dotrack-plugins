# Verification / 验证：20261218-mirror-file-transfer

最后修改时间: 2026-12-18 19:01:00

## Review status / 审查状态

Accepted

## Scope and baseline / 验证范围与基线

- 意图文档：[docs/intent/20261218-mirror-file-transfer.md](../intent/20261218-mirror-file-transfer.md)（`Accepted`，`A01`–`A07`）
- 总计划：[docs/plan/20261218-mirror-file-transfer.md](../plan/20261218-mirror-file-transfer.md)（`Accepted`）
- 代码基线：`<workspace>/dotrack-plugins`（分支 `develop`，基线提交 `b8cacd5`）
- 子任务交付：
  - `T01`（`T32` / `F-T01-1`，`产品`）：`protocol/mirror-v1/SPEC.md` 第 12 节 + `protocol/mirror-v1/fixtures/file_transfer.json`
  - `T02`（`T33` / `F-T02-1`，`Go中继开发`）：Go 中继 `FILE_* (30..33)` 协议与夹具契约、`/exec/v1` 首帧分流盲透传、`FILE_READY.grantId` 绑定与 `--max-transfer-streams` 配额
  - `T03`（`T34` / `F-T03-1`，`插件开发`）：`.NET` 协议与 E2EE `FILE_CHUNK`、分片流控、默认 `--resume` 与前缀 SHA-256 校验、显式 `--overwrite`、目录拒绝、增量 SHA-256 原子落盘、路径/符号链接策略与审计、TTY/非 TTY/NDJSON 进度渲染与 `push`/`pull` 命令
  - `T04`（`T35` / `F-T04-1`，`产品`）：`MirrorFileTransferE2ETests.cs` 真实跨进程 E2E、`AgentFileTransferHandler.OpenPartStreamWithRetryAsync` Windows `.part` 重试竞态修复、`README.md` 与 `docs/guides/mirror-usage.md` 同步更新

## Checks and results / 检查命令与实测结果

| 检查项 | 命令 | 结果 |
| --- | --- | --- |
| Go 静态检查 | `cd relays/mirror-relay && go vet ./...` | PASS（0 警告） |
| Go 本机全量测试 | `cd relays/mirror-relay && go test -count=1 ./...` | PASS（6/6 包，含 `file_transfer.json` 10/10 子用例与 6 组文件流单测） |
| Go Linux 竞态测试 | `docker run --rm -v "<workspace>/dotrack-plugins:/src" -w /src/relays/mirror-relay golang:1.25 go test -race -count=1 ./...` | PASS（6/6 包，0 data race） |
| Go 依赖红线检查 | `git diff relays/mirror-relay/go.mod` | PASS（零新增外部依赖，仍仅 `github.com/coder/websocket v1.8.15`） |
| `.NET` 双目标构建 | `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"` | PASS（0 Warning(s), 0 Error(s)，`net8.0` + `net10.0`） |
| `.NET` 插件打包 | `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` | PASS（`dotrack-mirror-plugin.0.1.0.nupkg`，SHA-256 `e6fea6b5718e811844a16729c6de8fab78fe6a667bab4925a1aae55d0b0bba8d`） |
| `.NET` 双目标单测（连续 2 轮） | `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build` | PASS（第 1 轮 `net8.0` 115/115、`net10.0` 115/115；第 2 轮 `net8.0` 115/115、`net10.0` 115/115） |
| 真实跨进程 E2E（全量双目标） | `dotnet test tests/DotRack.Plugin.Mirror.E2E.Tests/DotRack.Plugin.Mirror.E2E.Tests.csproj -c Release --no-build` | PASS（`net8.0` 16/16、`net10.0` 16/16，含 6.5 MiB E2EE `push`、6.5 MiB 明文 `pull`、NDJSON 进度、`--resume`/`--no-resume`、`--overwrite`、`is_directory`、路径穿越/只读策略/大小上限、`trust revoke` 与 `audit.jsonl`） |
| 静态红线扫描 | 扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs`（`Console.`、`BuildServiceProvider(`、`DotRack.Core/Plugins/Host`） | PASS（0 命中） |
| 空白与格式检查 | `git diff --check` | PASS（0 错误） |

## Acceptance criteria trace / 验收标准逐项核对

- `A01`（跨语言规范与夹具契约）：**通过** — Go `TestSharedFileTransferFixtureContract` 与 `.NET` `ProtocolFixtureContractTests` 同步逐字节通过 `file_transfer.json`。
- `A02`（Go 中继零新依赖、零落盘、并发限额与撤销中断）：**通过** — `go.mod` 无变更，`--max-transfer-streams` 与 `GRANT_REVOKED` 实时断流均通过 `-race` 单测。
- `A03`（大文件分片流控、明文与 E2EE 完整 SHA-256）：**通过** — 跨进程 E2E 实测 6.5 MiB 随机二进制文件跨越多个 1 MiB 滑动窗口，`push --e2ee` 与 `pull --no-e2ee` 均字节完全一致。
- `A04`（默认 `--resume` 续传、前缀篡改防错拼与 `--no-resume`）：**通过** — 单测覆盖前缀篡改即刻返 `checksum_mismatch` 并提示 `--no-resume`，跨进程 E2E 实测上传（2 MiB 续传 3 MiB）、下载（1.5 MiB 续传 3 MiB）与 `--no-resume` 全绿；并修复了 Windows 下前一次上传收到 `STREAM_RESET` 后立即重试的 `.part` 句柄瞬态锁竞态。
- `A05`（默认不覆盖、`--overwrite` 原子替换与目录拒绝）：**通过** — 跨进程 E2E 实测重复上传默认返 `file_exists` 且保留原文件，`--overwrite` 原子替换，本地/远端目录均返 `is_directory`。
- `A06`（进度走 `stderr`、`stdout` 纯净、零静态 `Console.`）：**通过** — 跨进程 E2E 验证 `--progress-json --output json` 下 `stdout` 为单条可解析 JSON 且 NDJSON 进度全在 `stderr`，单测覆盖 TTY/非 TTY/NDJSON/Disabled 四种模式。
- `A07`（策略边界、符号链接逃逸、撤销与审计）：**通过** — 单测与跨进程 E2E 覆盖 `allowFileUpload=false`（`policy_denied`）、`../` 与符号链接越权（`path_denied`）、超 `maxFileSizeBytes`（`file_too_large`）、`trust revoke`（`device_revoked`）及 `audit.jsonl` 记录。

## Deviations, risks, and follow-ups / 偏差、风险与后续事项

- **门禁中发现并修复的真实缺陷**：初跑全量门禁时，`FileTransferEngineTests` 暴露了 Windows 下前一次上传流因 `checksum_mismatch` 发送 `STREAM_RESET` 后 1ms 内立即以 `--no-resume` 重试时，旧流尚未关闭 `.part` 独占句柄导致 `IOException` 的竞态。已在 `AgentFileTransferHandler.OpenPartStreamWithRetryAsync` 加入有界重试（最多 20×15ms），复跑连续两轮 `net8.0`/`net10.0` 115/115 单测与全量 16/16 × 2 跨进程 E2E 零抖动全绿。
- **未执行项**：按规范未自动执行 `git commit`、`git push`、OBS 上传或 Orbit 镜像重构，待用户明确授权后处理。
- **后续演进**：批次 2（`docs/intent/20261218-mirror-file-transfer-ext.md` — 目录递归传输、流式压缩与 `cp` 语法糖）已做好规划，可在一期提交后按需推进。
