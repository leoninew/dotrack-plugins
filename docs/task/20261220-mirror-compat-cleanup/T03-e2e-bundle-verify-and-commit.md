# Task / 任务：T03 Diff 审查、E2E 迁移验证、绿色便携包双端终验与提交

最后修改时间: 2026-12-20 13:35:00

## 元信息

- **批次**：`20261220-mirror-compat-cleanup`
- **负责人**：`产品`（Lead，`<internal-id>`）
- **工作仓库**：`<workspace>/dotrack-plugins`
- **依赖**：`T01`、`T02`
- **可写范围**：
  - `tests/Dotrack.Plugin.Mirror.E2E.Tests/**`
  - `docs/verification/20261220-mirror-compat-cleanup.md`
  - `docs/task/20261220-mirror-compat-cleanup/T03-e2e-bundle-verify-and-commit.md`
  - `README.md`（仅补充验收报告链接）

## 任务清单

1. **真实 Diff 审查与静态红线核验**：
   - 核对 `T01`、`T02` 实际 `git diff`，确认无越界修改、无新增第三方依赖、零 `Console.` / `BuildServiceProvider` / 兼容构造函数 / 旧命令与旧脚本残留；
   - 核验 `protocol/mirror-v1/fixtures/**` 与 `relays/dotrack-plugin-mirror-relay/**` 零变更，并复跑 Go 中继 `go test -count=1 ./...` 确保 100% 互通。
2. **跨进程 E2E 测试迁移与双目标全量验证**：
   - 迁移 `tests/Dotrack.Plugin.Mirror.E2E.Tests/**`：
     - 删除仅测试已删 `setup agent`/`setup client` 的 `MirrorOneLineOnboardingE2ETests.cs`；
     - 迁移其余 E2E 测试（`MirrorEndToEndTests.cs`、`MirrorDeviceAuthE2ETests.cs`、`MirrorStage3E2ETests.cs`、`MirrorUnifiedIdentityE2ETests.cs`、`MirrorJoinCodeE2ETests.cs`、`MirrorFileTransferE2ETests.cs`、`MirrorFileTransferExtE2ETests.cs`、`MirrorMultihostAndJoinTokenE2ETests.cs`），统一改用 `mirror up --foreground`（及 `up` 智能复用、`--list-codes`/`--clear-codes`）+ `mirror join <dmj1_...>` + 纯 Ed25519 设备鉴权，移除所有 `caller-token`、`--auth-mode`、6 位确认码 `mirror pair`、`trust pending/approve/reject`、`mirror invite` 与 `mirror agent`；
   - 全量运行 `dotnet build Dotrack.Plugins.sln -c Release` 与 `dotnet test Dotrack.Plugins.sln -c Release --no-build`（含 `Dotrack.Plugin.Mirror.Tests` 与 `Dotrack.Plugin.Mirror.E2E.Tests` 双目标 `net8.0` + `net10.0`）。
3. **重打绿色便携包与双端 HTTP 裸机实测**：
   - 执行 `scripts/build-bundle.sh --rid win-x64,linux-x64 --skip-tests`；
   - 启动本地临时 `python -m http.server`，在 Windows 裸目录（隔离 `DOTRACK_HOME`）与无 `.NET SDK`/无 `libicu` 的 Docker Linux 容器（`golang:1.25`）实测下载、校验、解压与运行：
     - `dotrack m --help`（确认无 `setup`/`init`/`invite`/`agent`/`pair`）；
     - `dotrack m up --help`（确认包含 `-f|--foreground`、`--no-join-code`、`--list-codes`、`--clear-codes`，无 `--background`/`-d`、`--auth-mode`）；
     - `dotrack m trust --help`（确认仅含 `list`、`revoke`）；
     - `dotrack m auth set caller-token --value x`（确认返回 exit 2 拒绝 `caller-token`）；
     - `dotrack m shortcut install` + `dm --help` / `dm.cmd --help` 与 `dotrack doctor`；
   - 实测后立即关闭临时 `python -m http.server` 并清理临时目录。
4. **验收报告与独立本地提交**：
   - 出具 `docs/verification/20261220-mirror-compat-cleanup.md`，补充 `README.md` 验收索引；
   - 将本批次 Conflua 任务全部置为 `done`；
   - 按 `dev-commit` 规范执行本地单批次清晰提交（严禁暂存 `tmp-readme.md` 与 `artifacts/`，不推送远端、不上传 OBS），并在频道向 `@用户` 汇报完整验收证据。

## 交付记录

- 状态：已完成
- 完成时间：2026-12-20 13:57:00
- 核心验证证据：
  - `T01`/`T02` 写边界隔离与静态红线扫描：`0` 命中，`relays/**`/`protocol/**`/`scripts/build-*.sh`/`scripts/pack-plugins.sh` 零变更；
  - Go 中继回归：`go test -count=1 ./...` → `6/6` PASS；
  - .NET 双目标全溶液构建与测试：`dotnet build Dotrack.Plugins.sln -c Release` → `0 Warning(s), 0 Error(s)`；`Dotrack.Plugin.Mirror.Tests` → `net8.0 129/129 PASS`、`net10.0 129/129 PASS`；`Dotrack.Plugin.Mirror.E2E.Tests` → `net8.0 17/17 PASS`、`net10.0 17/17 PASS`；
  - 最新绿色便携包双端 HTTP 裸机实测（Windows + `golang:1.25` 裸 Linux）全项 PASS，并依用户指令上传 Cloudflare R2（`https://downloads.example.com/releases/dotrack/bundles/0.1.0/`）完成 HTTP 200 校验；
  - 验收报告已落盘：`docs/verification/20261220-mirror-compat-cleanup.md`。
