# Task / 子任务 T01：baseline-anatomy

最后修改时间: 2026-12-21 15:46:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`<workspace>/dotrack-plugins/docs/intent/20261221-bundle-size-reduction.md`、`<workspace>/dotrack-plugins/docs/plan/20261221-bundle-size-reduction.md`，任务 `T01`，方案修订 `rev-2`。
- 交付与验收：产出 `win-x64` 与 `linux-x64` `0.2.3` 绿色便携包字节级体积基线拆解表，对应 `A01`。
- 工作范围与直接依赖：
  - 代码工作区：`<workspace>/dotrack-plugins-bundle-size`（分支 `conflua/bundle-size`，基准 `develop` `c5c40d4`）；可只读参照相邻仓 `<workspace>/dotrack`（严禁直接改动 `<workspace>/dotrack` 工作区）；
  - 实验输出统一放于 worktree 下的 `artifacts/size-audit/`；
  - 直接依赖：无。
- 技术方案与检查：
  1. 在 worktree 内构建一份标准 `win-x64` / `linux-x64` 便携包以及一份 `PublishSingleFile=false` 的 `Dotrack.Host` 参照发布目录；
  2. 统计并列出：.NET Runtime native binaries、BCL 托管 DLL Top 20、`NuGet.*` + `Newtonsoft.Json`、`Dotrack.*`、`bundled-plugins/dotrack-plugin-mirror/dotrack/{net8.0,net10.0}` 及 `BouncyCastle.Cryptography.dll` 的未压缩与压缩后精确体积；
  3. 核验 `dotrack-plugin.json` 中 SHA-256 完整性清单与 `IsolatedPluginRuntime` 校验规则对单 TFM 便携包的约束。

## Handoff and reception / 交接与接收

- 分配与授权：权威登记见 `<workspace>/dotrack-plugins/docs/plan/20261221-bundle-size-reduction.md`，分配编号 `alloc-bundle-t01-01`，执行者 `性能评估`（`<internal-id>`，`antigravity / gemini-4-neon`），授权依据 `<internal-id>` `messageSeq: 21`。
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins-bundle-size`，分支 `conflua/bundle-size`，基准提交 `c5c40d4`（无前置任务）。
- 回报位置与渠道：在 worktree 频道 `便携包瘦身评估`（`<internal-id>`）向 `用户` 汇报，并将完整数据同步写入本文件及 `<workspace>/dotrack-plugins/docs/verification/20261221-bundle-size-reduction.md`（或 worktree 内对应路径交由主责汇总）。
- 接收记录：2026-12-21 15:46 由 `性能评估`（`<internal-id>`）接收；已核对工作区 `<workspace>/dotrack-plugins-bundle-size`，分支 `conflua/bundle-size`，基准提交 `c5c40d4`（工作树干净），对应分配编号 `alloc-bundle-t01-01`。

## Progress and submission / 进展与交付

- 进展与阻塞：进行中（开始基线便携包构建、非单文件宿主参照构建与校验规则源码核查）。
- 交付：待交付。
- 版本和证据：待记录。
- 检查和验收：待执行。
- 风险与未完成项：构建需读取 `<workspace>/dotrack` 本地源码，不得修改其分支状态。
