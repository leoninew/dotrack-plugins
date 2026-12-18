# Task / 子任务 T01：dotrack-core-rename-and-feed

最后修改时间: 2026-12-18 21:35:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-dotrack-naming-unification.md`、`docs/plan/20261218-dotrack-naming-unification.md`、`T01`、`rev1`
- 交付与验收：`<workspace>/dotrack` 全局 `DotRack` → `Dotrack` 更名、全量单测、重打本地 `0.0.2` NuGet feed（`dotrack-plugins/artifacts/dotrack-feed`）与 5 平台单文件宿主归档（`A01`）
- 工作范围与直接依赖：仅操作 `<workspace>/dotrack/**` 与 `<workspace>/dotrack-plugins/artifacts/dotrack-feed/`（被 `.gitignore` 忽略），与 `T02` 零冲突。

## Handoff and reception / 交接与接收

- 分配与授权：`N-T01-1`，主责（`产品`），依据 `<internal-id>` `messageSeq: 197`
- 工作区、基线和前置版本：`<workspace>/dotrack`（分支 `develop`，基线 `bc376f8`）
- 回报位置与渠道：写入本文件并立即启动 `T03` 派发
- 接收记录：`2026-12-18 21:35`，`产品`（`N-T01-1`）

## Progress and submission / 进展与交付

- 进展与阻塞：已完成，无阻塞
- 交付：`2026-12-18 21:36`（`N-T01-1`）：
  1. 在 `<workspace>/dotrack` 执行两步 `git mv` 全局更名 9 个目录与 253 个文本文件（`DotRack` → `Dotrack`、`dotRack` → `dotrack`），`git ls-files` 与 `git grep DotRack` 均 0 残留；
  2. 双目标 `dotnet build Dotrack.sln -c Release` 0 Warning/0 Error；`dotnet test Dotrack.sln -c Release --no-build` 498/498 PASS（`Abstractions` 58×2、`Core` 113×2、`Plugins` 58×2、`Host` 20×2）；
  3. 重新打包本地 0.0.2 NuGet feed 至 `<workspace>/dotrack-plugins/artifacts/dotrack-feed`（`Dotrack.{Abstractions,Core,Plugins,Host,Sdk}.0.0.2.nupkg`）并清理 `~/.nuget/packages/dotrack.*` 旧缓存。
- 版本和证据：`<workspace>/dotrack` 工作区（待用户授权提交）+ `artifacts/dotrack-feed`
- 检查和验收：`A01` 通过（5 平台单文件归档同步在 `T04` OBS 刷新前产出）
- 风险与未完成项：无
