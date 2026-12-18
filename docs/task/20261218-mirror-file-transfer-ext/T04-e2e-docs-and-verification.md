# Task / 子任务 T04：e2e-docs-and-verification

最后修改时间: 2026-12-18 20:11:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-mirror-file-transfer-ext.md`、`docs/plan/20261218-mirror-file-transfer-ext.md`、`T04`、`rev1`
- 交付与验收：跨进程目录递归/压缩/`cp` E2E 验证、文档同步与最终验收报告（`A01`–`A06`）
- 工作范围与直接依赖：仅修改 `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/mirror-usage.md`、`docs/verification/20261218-mirror-file-transfer-ext.md` 及本任务文档；依赖 `T02` 与 `T03` 全部验收通过。
- 技术方案与检查：
  1. 在 `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorFileTransferE2ETests.cs`（或新增 `MirrorFileTransferExtE2ETests.cs`）覆盖真实跨进程：`push -R -z --exclude` + `pull -R -z`（含多级子目录、空目录、E2EE、压缩率与文件完整性验证）、目录默认覆盖保护与 `--overwrite`、单文件 `--compress` 显著压缩大文本文件并还原一致、`dotrack mirror cp` 双向文件与目录传输（兼容 Windows 盘符路径）；
  2. 更新 `README.md` 与 `docs/guides/mirror-usage.md`；
  3. 运行全量 Go `-race` + `.NET` 双目标单测 + 双目标全量 E2E + `scripts/pack-plugins.sh`，生成验收报告 `docs/verification/20261218-mirror-file-transfer-ext.md`。

## Handoff and reception / 交接与接收

- 分配与授权：`E-T04-1`，主责（`产品`），依据 `<internal-id>` `messageSeq: 178`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（分支 `develop`，基线 `a3301a4` + 已验收 `T01`、`T02`、`T03`）
- 回报位置与渠道：回写本文件并发布验收报告至 Conflua 频道 `<internal-id>`
- 接收记录：`2026-12-18 20:07`，`产品`（`E-T04-1`）

## Progress and submission / 进展与交付

- 进展与阻塞：已完成，全量门禁一次全绿
- 交付：`2026-12-18 20:11`（`E-T04-1`）：
  1. 新增 `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorFileTransferExtE2ETests.cs`；
  2. 同步更新 `README.md` 与 `docs/guides/mirror-usage.md`（第 8.4 节补全 `-R` / `-z` / `--exclude` / `cp` 用法）；
  3. 生成验收报告 `docs/verification/20261218-mirror-file-transfer-ext.md`。
- 版本和证据：Go `vet` + Docker `go test -race` 6/6 PASS；`.NET` 0 Warning/0 Error；双目标单测 122/122 × 2 PASS；全量跨进程 E2E 17/17 × 2 PASS；`dotrack-mirror-plugin.0.1.0.nupkg` 打包成功
- 检查和验收：全部验收标准 `A01`–`A06` 核验通过
- 风险与未完成项：待用户授权提交及决定是否刷新 Orbit/OBS 或启动公开发布
