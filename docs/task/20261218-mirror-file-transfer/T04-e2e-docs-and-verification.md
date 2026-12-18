# Task / 子任务 T04：e2e-docs-and-verification

最后修改时间: 2026-12-18 19:01:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-mirror-file-transfer.md`、`docs/plan/20261218-mirror-file-transfer.md`、`T04`、`rev1`
- 交付与验收：跨进程真实 E2E 验证、文档同步及最终验收报告（`A01`–`A07`）
- 工作范围与直接依赖：
  - 仅修改 `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/mirror-usage.md`、`docs/verification/20261218-mirror-file-transfer.md` 及本任务文档；
  - 直接依赖 `T02` 与 `T03` 全部验收通过。
- 技术方案与检查：
  1. 新增 `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorFileTransferE2ETests.cs`：启动真实 Go `mirror-relay` + `DotRack.Host` Agent + Client，覆盖：
     - `>= 6 MiB` 二进制大文件 `push` 与 `pull`（跨越多个滑动窗口，验证完整 `SHA-256`、`--output json` `stdout` 纯净及 `stderr` 进度输出）；
     - `--e2ee` 端到端加密大文件 `push` 与 `pull`；
     - 预置半截 `.part` 文件触发默认 `--resume` 断点续传（`resumedFrom > 0`），以及 `--no-resume` 全量重传；
     - 目标已存在默认拒绝（`file_exists`）与 `--overwrite` 原子替换、传入目录拒绝（`is_directory`）；
     - Agent 路径越权/只读策略拒绝（`path_denied` / `policy_denied`）及传输过程中 `trust revoke` 实时掐断；
  2. 更新 `README.md` 与 `docs/guides/mirror-usage.md`（新增 `push`/`pull` 命令用法、参数、续传/覆盖说明与策略配置）；
  3. 全量回归 Go `go vet` + Docker `go test -race` + `.NET` 双目标单测 + 双目标全量 E2E + `scripts/pack-plugins.sh`，生成 `docs/verification/20261218-mirror-file-transfer.md`。

## Handoff and reception / 交接与接收

- 分配与授权：`F-T04-1`，主责（`产品`），依据 `<internal-id>` `messageSeq: 165`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（分支 `develop`，基线 `b8cacd5` + 已验收 `T01`、`T02`、`T03`）
- 回报位置与渠道：回写本文件并发布验收报告至 Conflua 频道 `<internal-id>`
- 接收记录：`2026-12-18 18:55`，`产品`（`F-T04-1`）

## Progress and submission / 进展与交付

- 进展与阻塞：已完成，全量门禁通过
- 交付：`2026-12-18 19:01`（`F-T04-1`）：
  1. 新增 `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorFileTransferE2ETests.cs`（2 组综合真实跨进程 E2E）；
  2. 在全量回归中定位并修复 `AgentFileTransferHandler.cs` Windows `.part` 句柄瞬态竞态（`OpenPartStreamWithRetryAsync`）；
  3. 同步更新 `README.md` 与 `docs/guides/mirror-usage.md`（新增第 8.4 节 `mirror push`/`pull` 用法与策略说明）；
  4. 生成验收报告 `docs/verification/20261218-mirror-file-transfer.md`。
- 版本和证据：Go `vet` + Docker `go test -race` 6/6 PASS；`.NET` 0 Warning/0 Error；双目标单测连续 2 轮 115/115 × 2 PASS；全量跨进程 E2E 16/16 × 2 PASS；`dotrack-mirror-plugin.0.1.0.nupkg` 零警告打包成功
- 检查和验收：全部验收标准 `A01`–`A07` 核验通过
- 风险与未完成项：待用户授权提交/发布或启动二期（目录递归传输）
