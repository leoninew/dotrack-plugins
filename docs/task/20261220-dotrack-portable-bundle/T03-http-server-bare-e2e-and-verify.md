# Task / 子任务 T03：http-server-bare-e2e-and-verify

最后修改时间: 2026-12-20 12:06:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261220-dotrack-portable-bundle.md`、`docs/plan/20261220-dotrack-portable-bundle.md`（`rev1`）
- 交付与验收：合流审查 `T01`、`T02` 真实 diff，基于新底座打包绿色包，起本地 `python -m http.server` 在 Windows 与无 `.NET SDK`/无 `libicu` 的 Docker Linux 容器实测解压即用与 NuGet 覆盖回退，出具验收报告 `docs/verification/20261220-dotrack-portable-bundle.md`（覆盖 `A01`–`A04`）
- 工作范围与直接依赖：依赖 `T01`、`T02`；可写 `docs/**`；测试完成后务必关闭临时 `python -m http.server`，绝不上传 OBS

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `P1-T03-1`，执行者 `产品`（Lead，`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 258`
- 工作区、基线和前置版本：`<workspace>/dotrack` 与 `<workspace>/dotrack-plugins`，前置 `T01`、`T02`
- 回报位置与渠道：本任务文档、验收报告与 Conflua 频道 `<internal-id>`
- 接收记录：2026-12-20 12:01，`产品`（Lead）在 `T01`、`T02` 全部交付后接收 `P1-T03-1` 并执行合流审查与双平台裸机实测

## Progress and submission / 进展与交付

- 进展与阻塞：已完成双仓 diff 审查、Linux `InvariantGlobalization=true` 修复、双平台构建与本地临时 `python -m http.server` 裸机实测，已出具验收报告，无阻塞。
- 交付：
  - 验收报告：[docs/verification/20261220-dotrack-portable-bundle.md](../../verification/20261220-dotrack-portable-bundle.md)（覆盖 `A01`–`A04`）；
  - 修复 `<workspace>/dotrack/scripts/publish-host-binaries.sh:203`：`-p:InvariantGlobalization=false` → `-p:InvariantGlobalization=true`，实现无 `libicu` 极简 Linux 容器零环境变量直接运行。
- 版本和证据：
  - `dotrack`：`dotnet build Dotrack.sln -c Release`（0 Warning / 0 Error），`dotnet test Dotrack.sln -c Release --no-build` **510/510 PASS**；
  - `dotrack-plugins`：清理 `~/.nuget/packages/dotrack.*` 后基于刷新后的 `./artifacts/dotrack-feed` 构建（0 Warning / 0 Error），`Dotrack.Plugin.Mirror.Tests` **244/244 PASS**（`net8.0` 122 + `net10.0` 122）；
  - 绿色便携包：`scripts/build-bundle.sh --rid win-x64,linux-x64 --skip-tests` 产出 `dotrack-plugin-mirror-bundle-0.1.0-win-x64.zip`（SHA-256 `a571248c...`）与 `dotrack-plugin-mirror-bundle-0.1.0-linux-x64.tar.gz`（SHA-256 `b4ae4d51...`），`checksums.txt` 2/2 OK；
  - 本地 `python -m http.server` 实测（测后已关停并清理临时目录，未上传 OBS）：Windows 裸机（`DOTNET_ROOT=""`）与 Docker `golang:1.25` 裸 Linux（无 `.NET SDK`、无 `libicu`、无 `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT`）均验证解压即用、`[bundled]`/`BundledDefault`、`mirror --help`、`doctor --skip-network`（`healthy: true`）、只读卸载拦截及 NuGet 覆盖/卸载回退全通过。
- 检查和验收：`A01`–`A04` 全部 PASS，第 1 期验收通过。
- 风险与未完成项：无。
