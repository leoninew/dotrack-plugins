# Task / 子任务 T01：baseline-anatomy

最后修改时间: 2026-12-21 15:56:00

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

- 进展与阻塞：已完成（无阻塞）。
- 交付：
  - 已完成 `win-x64` 与 `linux-x64` `0.2.3` 绿色便携包基线复现构建与字节级构成剖析（含 `PublishSingleFile=false` 参照构建与 `.NET` SingleFile v6.0 内部 manifest 精确解包），机器可读原始明细位于 `<workspace>/dotrack-plugins-bundle-size/artifacts/size-audit/baseline-anatomy.json`，脚本位于 `artifacts/size-audit/analyze_baseline.py`。
  - **关键实测结果（A01）**：
    - `win-x64` 基线 `.zip`：**`40,176,438 B`（38.32 MiB）**，解压后 **`52,712,611 B`（50.27 MiB）**；`dotrack.exe` 单文件 `39,540,740 B`（37.71 MiB，其中 `singlefilehost` 原生体+表头 `9.54 MiB` 未压缩，207 个托管程序集内部 zlib 压缩后 `28.13 MiB`）。
    - `linux-x64` 基线 `.tar.gz`：**`40,129,351 B`（38.27 MiB）**，解压后 **`54,371,654 B`（51.85 MiB）**；`dotrack` 单文件 `41,199,783 B`（39.29 MiB，其中 `singlefilehost` 原生体+表头 `11.43 MiB` 未压缩，207 个托管程序集内部 zlib 压缩后 `27.82 MiB`）。
    - 宿主参照展开（`PublishSingleFile=false`，226 文件，`win-x64` `81.46 MiB` / `linux-x64` `83.40 MiB`）：
      - BCL 托管程序集（187 DLL）：`win-x64` `60.84 MiB`（74.7%）/ DEFLATE-9 `26.54 MiB`（74.1%）；`linux-x64` `59.30 MiB`（71.1%）/ DEFLATE-9 `26.24 MiB`（73.1%）。
      - .NET Runtime Native（17 文件，含单文件自动剥离的 `mscordaccore`/`mscordbi`/`DiaSymReader`/`createdump`）：`win-x64` `16.59 MiB` / DEFLATE-9 `7.71 MiB`；`linux-x64` `20.07 MiB` / DEFLATE-9 `8.07 MiB`（单文件宿主实际嵌入的静态原生体仅 `9.54 MiB` / `11.43 MiB` 未压缩）。
      - `NuGet.*` + `Newtonsoft.Json`（7 DLL）：`2.92 MiB`（3.6%）/ DEFLATE-9 `1.09 MiB`（3.0%）。
      - 其他宿主依赖（`System.CommandLine` + `Microsoft.Extensions.*`，9 DLL）：`0.58 MiB`（0.7%）/ DEFLATE-9 `0.27 MiB`（0.8%）。
      - `Dotrack.*` 自身（4 DLL）：`0.50 MiB`（0.6%）/ DEFLATE-9 `0.20 MiB`（0.6%）。
    - 便携包插件目录 `bundled-plugins/dotrack-plugin-mirror/`（11 文件）：合计 `13,171,741 B`（**12.56 MiB** 未压缩）/ DEFLATE-9 `6,178,957 B`（**5.89 MiB**，占总压缩包 **15.4%**）：
      - `dotrack/net10.0/`（5 文件）：`6,585,876 B`（6.28 MiB）raw / `3,089,523 B`（2.95 MiB）deflate-9，其中 `BouncyCastle.Cryptography.dll` 占 `5,155,728 B`（4.92 MiB）raw / `2,608,966 B`（2.49 MiB）deflate-9，`Dotrack.Plugin.Mirror.dll` 仅 `1,179,136 B`（1.12 MiB）raw / `377,912 B`（0.36 MiB）deflate-9，`.pdb` 占 `245,052 B` raw / `101,164 B` deflate-9。
      - `dotrack/net8.0/`（5 文件，对 `net10.0` 便携宿主完全冗余）：`6,584,615 B`（6.28 MiB）raw / `3,088,900 B`（2.95 MiB）deflate-9（另含第二份 `BouncyCastle.Cryptography.dll`）。
  - **单 TFM 校验规则源码核查结论**：`PayloadChecksumCalculator.VerifyDirectoryIntegrity` 遍历 `manifest.Targets` 中声明的所有 TFM 校验入口 DLL SHA-256，并对 `dotrack/` 下全部文件按相对路径 Ordinal 升序计算聚合 `checksum.filesHash`；`ManifestValidator` 仅要求 `targets.Count >= 1`。因此打包便携包时剔除 `dotrack/net8.0/`、同步裁剪 `dotrack-plugin.json` 的 `targets.net8.0` 并重算 `checksum.filesHash`，即可在**零改动 `Dotrack.Host 0.0.3`** 前提下 100% 通过 `IsolatedPluginRuntime` 与 `dotrack doctor` 校验。
- 版本和证据：工作区 `<workspace>/dotrack-plugins-bundle-size`（`conflua/bundle-size` @ `c5c40d4`），参考仓 `<workspace>/dotrack`（`develop` @ `64f976f`，核验 `git status` 干净无修改）。
- 检查和验收：已满足 A01 全部要求；详细 Top 20 BCL 表同步汇入 `docs/verification/20261221-bundle-size-reduction.md`。
- 风险与未完成项：无。
