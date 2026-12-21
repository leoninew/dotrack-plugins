# Plan / 计划：20261221-bundle-size-reduction

最后修改时间: 2026-12-21 17:02:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261221-bundle-size-reduction.md](../intent/20261221-bundle-size-reduction.md)
- 已确认范围：在独立 Git Worktree 频道中对 `0.2.3` 38 MiB 绿色便携包进行字节级构成拆解与 Tier 1 / Tier 2 / Tier 3 精简余地实测评估及 PoC 尝试。
- 覆盖验收编号：`A01`–`A03`。

## Technical decisions / 技术设计与决策

1. **基线解剖方法（零改动复现）**：
   - 使用 `../dotrack/scripts/publish-host-binaries.sh --rid win-x64,linux-x64`（外加一份非 single-file 参照构建看清内部 DLL 大小）与 `scripts/build-bundle.sh` 采集准确基线：
     - 宿主侧各组件占比：.NET Runtime native binaries（`libcoreclr`/`libclrjit` 等）、BCL 托管程序集、`NuGet.*` + `Newtonsoft.Json`、`Dotrack.*` 自身；
     - 插件侧各组件占比：`Dotrack.Plugin.Mirror.dll`、`BouncyCastle.Cryptography.dll`、`net8.0` + `net10.0` 双份开销。
2. **Tier 1 实验设计（零破坏、低风险）**：
   - **实验 1A（单 TFM 便携包插件）**：核查 `IsolatedPluginRuntime` + `PayloadChecksumCalculator` 在便携包只含 `dotrack/net10.0/` 时对 `dotrack-plugin.json` 校验清单的影响，实测移除冗余 `net8.0/` 的压缩前后精确节省量；
   - **实验 1B（压缩策略对比）**：对比 `EnableCompressionInSingleFile=true` vs `false` 在 `.zip`、`gzip -9`、`.tar.xz`、`.tar.zst` 下的归档体积、解压后磁盘占用与首次启动耗时；
   - **实验 1C（密码学依赖评估）**：调研替代 `BouncyCastle.Cryptography`（4.5 MiB）的成熟轻量方案（如纯托管最小 Ed25519+X25519 库或 .NET 原生/轻量替代），核对许可证、安全审计声誉、跨平台无原生库依赖要求及实测体积节省。
3. **Tier 2 实验设计（裁剪与动态插件权衡）**：
   - **实验 2A（`PublishTrimmed=true` + `TrimMode=partial`）**：在独立实验构建参数下验证 partial trimming（保留 `Dotrack.*` 与核心 BCL 根），记录裁剪后体积、trim warnings 与 `mirror up`/`join`/`exec(E2EE)`/`push -R -z` 实测结果；
   - **实验 2B（裁剪边界判断）**：给出“标准通用便携包 vs 轻量 Mirror 专用包”的架构权衡与建议。
4. **Tier 3 远期路线对比（仅桌面分析，不写业务实现）**：
   - 对比“NativeAOT 独立无插件 `dotrack-mirror`”与“纯 Go 极简被控端 Agent（预计 `< 6 MiB`）”的体积上限、维护成本与协议双栈风险。

## Implementation steps / 实施步骤

1. **T01（基线解剖）**：在 worktree `<workspace>/dotrack-plugins-bundle-size`（`conflua/bundle-size`）复现 `win-x64` / `linux-x64` 便携包构建及非单文件宿主拆解，输出精确字节级占比表。
2. **T02（Tier 1 / Tier 2 PoC 实测与结论报告）**：在 worktree 内完成实验 1A / 1B / 1C / 2A / 2B 及 Tier 3 桌面对比，验证端到端冒烟，并将量化结论、收益/风险矩阵与建议落地档位写入 `docs/verification/20261221-bundle-size-reduction.md`（并同步回报主责）。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-2`，权威协调根 `<workspace>/dotrack-plugins`，执行 Worktree `<workspace>/dotrack-plugins-bundle-size`（分支 `conflua/bundle-size`，基准 `develop` `c5c40d4`），主责 `产品`
- 阶段授权：`用户` 在 Conflua 频道 `<internal-id>` `messageSeq: 21` 明确授权开独立 git worktree 并派发 `agy+neon` 成员（`性能评估`）开展评估与尝试；已创建独立 Worktree 频道 `便携包瘦身评估`（`<internal-id>`）与成员 `性能评估`（`<internal-id>`，`antigravity / gemini-4-neon / high`）

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | [docs/task/20261221-bundle-size-reduction/T01-baseline-anatomy.md](../task/20261221-bundle-size-reduction/T01-baseline-anatomy.md) | 无 | `win-x64`/`linux-x64` 便携包字节级体积基线拆解表（A01） |
| T02 | [docs/task/20261221-bundle-size-reduction/T02-tier1-tier2-poc.md](../task/20261221-bundle-size-reduction/T02-tier1-tier2-poc.md) | T01 完成 | Tier 1 / Tier 2 实测数据、冒烟证据、Tier 3 对比与决策建议报告（A02, A03） |

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | 性能评估 (`<internal-id>`) | alloc-bundle-t01-01 | `<workspace>/dotrack-plugins-bundle-size` (`conflua/bundle-size` @ `c5c40d4`) | 主责复核通过，已闭环 |
| T02 | accepted | 性能评估 (`<internal-id>`) | alloc-bundle-t02-01 | `<workspace>/dotrack-plugins-bundle-size` (`conflua/bundle-size` @ `c5c40d4`) | 主责复核并补测 Debian 12 通过，用户于 `messageSeq: 38` 拍板按档位 A → 档位 B 分两步实施 |

- 集成顺序与责任：`T01 → T02` 均由 `性能评估` 在独立 worktree 内连续完成，交付评估报告与可复现 PoC diff（严禁未经授权合并回 `develop` 或修改 `<workspace>/dotrack` 正式分支工作区）；完成后由 `产品` 审查并向 `用户` 汇报选型。
- 分配历史：
  - `2026-12-21 15:40`：创建 Worktree 频道 `<internal-id>`（`conflua/bundle-size`）并新增 `agy+neon` 成员 `性能评估`（`<internal-id>`），分配 `alloc-bundle-t01-01` 与 `alloc-bundle-t02-01`（授权来源：`<internal-id>` `messageSeq: 21`）。

## Checks and review / 检查与审查记录

- **检查入口**：PoC 产物须通过 `--version`、`plugin list`、`mirror up`、`mirror join`、`mirror exec`（含 E2EE）与 `mirror push/pull -R -z` 冒烟验证；评估报告明确列出精确字节/MiB 数据、冷启动耗时与兼容性限制。
- **当前状态**：`Accepted`，验收评估报告已收口见 [docs/verification/20261221-bundle-size-reduction.md](../verification/20261221-bundle-size-reduction.md)；后续工程实施已拆分为 `20261221-bundle-tier-a-slim` 与 `20261221-bundle-tier-b-lite`。
