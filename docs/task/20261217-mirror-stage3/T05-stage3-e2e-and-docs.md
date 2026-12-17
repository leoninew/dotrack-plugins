# Task / 子任务 T05：stage3-e2e-and-docs

最后修改时间: 2026-12-17 14:25:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-stage3.md`、`docs/plan/20261217-mirror-stage3.md`（任务 `T05`，方案修订 `rev-1`）。
- 交付与验收：新增阶段 3 真实跨进程双目标 E2E 测试（策略白名单与沙箱拦截、能力声明与发现、E2EE 端到端加密与 `--require-e2ee`、本地别名/`run`/`export-shims`、`--detach` 与 `mirror jobs` 完整生命周期与进程树清理），更新 `README.md` 与 `docs/guides/mirror-usage.md`，执行全量门禁并输出 `docs/verification/20261217-mirror-stage3.md`；归属验收 `C03`、`C04`、`C05`、`C06`。
- 工作范围与直接依赖：写 `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/mirror-usage.md`、`docs/verification/20261217-mirror-stage3.md`；依赖 `T02`、`T04`。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `C-T05-1`（对应频道任务 `T15`，`<internal-id>`）；主责 `产品` 负责 `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorStage3E2ETests.cs` 与全量验收报告，`Go中继开发（<internal-id>）` 并行负责更新 `README.md` 与 `docs/guides/mirror-usage.md`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 0992bca + Stage 3 T01..T04` 已验收）。
- 回报位置与渠道：本文件与频道 `<internal-id>`。
- 接收记录：2026-12-17 14:55 主责启动 `T05` 并派发文档更新给 `Go中继开发`。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成并通过全量验收（无阻塞）。
- 交付：
  - `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorStage3E2ETests.cs`：新增 3 组阶段 3 真实跨进程双目标 E2E（策略白名单/黑名单/目录穿越/`--no-shell`/危险环境变量 + `audit.jsonl` `policyReason` 与 `targets --tag`/`capabilities`/`caps`；`--require-e2ee` 拒明文 + `--e2ee` 原始二进制 `stdin`→`stdout` 与 1 MiB 加密流 SHA-256 校验；`mirror alias set/list/show/remove/export-shims` + `mirror run` E2EE 透传 + `--detach`/`--e2ee` 互斥 + `mirror jobs list/status/logs/cancel` 完整闭环与孙进程树清理）。
  - `README.md` & `docs/guides/mirror-usage.md`（由 `Go中继开发` 并行交付并经主责逐项对照真实源码核验）：补齐阶段 3 策略、能力发现、命令映射/垫片、E2EE 与后台任务完整文档。
  - `docs/verification/20261217-mirror-stage3.md`：阶段 3 完整验收报告（状态 `Accepted`）。
- 版本和证据：
  - Go `go vet ./... && go test -count=1 ./...`（Windows 6/6 PASS）+ Docker `golang:1.25` `go test -race -count=1 ./...`（6/6 PASS）；
  - `scripts/build-relay.sh --version 0.1.0`（5 平台 + `checksums.txt` 5/5 OK）；
  - `dotnet build DotRack.Mirror.sln -c Release`（0 Warning, 0 Error）+ `dotnet test DotRack.Mirror.sln -c Release --no-build`（单测 `net8.0` 80/80、`net10.0` 80/80；跨进程 E2E `net8.0` 10/10、`net10.0` 10/10）；
  - `scripts/pack-plugins.sh --skip-tests`（产出 `DotRack.Plugin.Mirror.0.1.0.nupkg`）；
  - 递归静态红线扫描 0 命中，`git diff --check` 0 错误。
- 检查和验收：**Accepted（2026-12-17 15:00）**，详见 `docs/verification/20261217-mirror-stage3.md`。
- 风险与未完成项：外部未实测环境（公网 GitHub Releases、多架构 Docker 推送、原生 Linux/macOS 实机终端）已在验收报告如实披露；未擅自执行 `git commit`/`git push`。
