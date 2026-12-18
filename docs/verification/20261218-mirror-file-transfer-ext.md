# Verification / 验证：20261218-mirror-file-transfer-ext

最后修改时间: 2026-12-18 20:11:00

## Review status / 审查状态

Accepted

## Scope and baseline / 验证范围与基线

- 意图文档：[docs/intent/20261218-mirror-file-transfer-ext.md](../intent/20261218-mirror-file-transfer-ext.md)（`Accepted`，`A01`–`A06`）
- 总计划：[docs/plan/20261218-mirror-file-transfer-ext.md](../plan/20261218-mirror-file-transfer-ext.md)（`Accepted`）
- 代码基线：`<workspace>/dotrack-plugins`（分支 `develop`，基线提交 `a3301a4`）
- 子任务交付：
  - `T01`（`T36` / `E-T01-1`，`产品`）：`protocol/mirror-v1/SPEC.md` §12.4 + `protocol/mirror-v1/fixtures/file_transfer_ext.json`
  - `T02`（`T37` / `E-T02-1`，`Go中继开发`）：Go `protocol/v1` 可选字段与校验、`file_transfer_ext.json` 契约、`handleFileOpen` 轻量校验与盲透传单测
  - `T03`（`T38` / `E-T03-1`，`插件开发`）：纯 BCL `System.Formats.Tar` + `GZipStream` 流式目录打包/解包与 Tar Slip 强防护、`TransferGlobMatcher`、`--compress`/`--compress-force`、`-R|--recursive`、`dotrack mirror cp` 语法糖与双目标单测
  - `T04`（`T39` / `E-T04-1`，`产品`）：`MirrorFileTransferExtE2ETests.cs` 真实跨进程 E2E、`README.md` 与 `docs/guides/mirror-usage.md` 同步更新

## Checks and results / 检查命令与实测结果

| 检查项 | 命令 | 结果 |
| --- | --- | --- |
| Go 静态检查 | `cd relays/mirror-relay && go vet ./...` | PASS（0 警告） |
| Go 本机全量测试 | `cd relays/mirror-relay && go test -count=1 ./...` | PASS（6/6 包，含 `file_transfer_ext.json` 4/4 子用例与目录/Gzip 盲透传单测） |
| Go Linux 竞态测试 | `docker run --rm -v "<workspace>/dotrack-plugins:/src" -w /src/relays/mirror-relay golang:1.25 go test -race -count=1 ./...` | PASS（6/6 包，0 data race） |
| 依赖红线检查 | `git diff relays/mirror-relay/go.mod plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj Directory.Packages.props` | PASS（Go 与 `.NET` 均零新增外部依赖） |
| `.NET` 双目标构建 | `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"` | PASS（0 Warning(s), 0 Error(s)，`net8.0` + `net10.0`） |
| `.NET` 插件打包 | `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` | PASS（`dotrack-mirror-plugin.0.1.0.nupkg`，SHA-256 `d99a0a85eca856c8c8087411714224b7268c130f0868fb7d14cadccba5ba0ef8`） |
| `.NET` 双目标单测 | `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build` | PASS（`net8.0` 122/122、`net10.0` 122/122） |
| 真实跨进程 E2E（全量双目标） | `dotnet test tests/DotRack.Plugin.Mirror.E2E.Tests/DotRack.Plugin.Mirror.E2E.Tests.csproj -c Release --no-build` | PASS（`net8.0` 17/17、`net10.0` 17/17，含多级目录/空目录/`--exclude`/Gzip/E2EE 双向传输、目录覆盖保护与 `--overwrite`、单文件 `-z` 压缩与 `.zip` 智能跳过/`--compress-force`、`mirror cp` 含 Windows 盘符路径） |
| 静态红线扫描 | 扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs`（`Console.`、`BuildServiceProvider(`、`DotRack.Core/Plugins/Host`） | PASS（0 命中） |
| 空白与格式检查 | `git diff --check` | PASS（0 错误） |

## Acceptance criteria trace / 验收标准逐项核对

- `A01`（跨平台无外部 `tar` 的流式目录递归传输与空目录/进度保留）：**通过** — 双目标单测与跨进程 E2E 覆盖多级子目录、空目录、1.5 MiB 大日志流式传输及 `stderr` 进度与纯净 JSON `stdout`。
- `A02`（Tar Slip 与符号链接逃逸安全防护）：**通过** — `FileTransferExtTests` 覆盖 6 类恶意归档条目（绝对路径、`../`、Windows 盘符、`SymbolicLink`/`HardLink`、超 `MaxFileSizeBytes`）全部即时以 `path_denied`/`file_too_large` 拒绝。
- `A03`（`--exclude` 过滤与默认 `--overwrite` 保护）：**通过** — 跨进程 E2E 验证上传侧排除 `.git`/`node_modules/**`/`*.tmp`、下载侧由 Agent 排除 `*.skip`，未传 `--overwrite` 遇已有文件返 `file_exists`，传 `--overwrite` 原子替换。
- `A04`（`-z|--compress` 压缩率、智能跳过与 E2EE 兼容）：**通过** — 跨进程 E2E 实测 1.5 MiB 文本文件与目录流 `wireBytesTransferred < totalBytes / 5` 且还原后 SHA-256 完全一致，`.zip` 自动降级 `compression="none"`，`--compress-force` 强制启用 `gzip`，并与 `--e2ee` 全程兼容。
- `A05`（`dotrack mirror cp` 语法糖与 Windows 盘符安全）：**通过** — `MirrorCpPathParser` 单测与跨进程 E2E 实测 Windows 绝对盘符路径（`D:\...`）与 `<agentId>:<remotePath>` 双向文件及 `-R` 目录复制全绿。
- `A06`（Go 中继零新依赖与一期零回归）：**通过** — Go `-race` 6/6、`.NET` 单测 122/122 × 2、全量 E2E 17/17 × 2 全部通过，零回归。

## Deviations, risks, and follow-ups / 偏差、风险与后续事项

- **短选项调整说明**：递归短选项采用 `-R|--recursive`（保留全插件统一的 `-r|--relay` 短选项，消除冲突）。
- **未执行项**：按规范未自动执行 `git commit`、`git push`、Orbit 容器重建或 OBS 刷新，待用户明确指示后执行。
