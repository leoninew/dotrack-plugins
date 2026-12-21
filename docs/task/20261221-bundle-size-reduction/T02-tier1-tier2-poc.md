# Task / 子任务 T02：tier1-tier2-poc

最后修改时间: 2026-12-21 16:28:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`<workspace>/dotrack-plugins/docs/intent/20261221-bundle-size-reduction.md`、`<workspace>/dotrack-plugins/docs/plan/20261221-bundle-size-reduction.md`，任务 `T02`，方案修订 `rev-2`。
- 交付与验收：完成 Tier 1（单 TFM / 轻量化密码依赖 / 压缩策略对比）与 Tier 2（`PublishTrimmed=partial`）PoC 实测及 Tier 3 桌面对比，输出量化收益/风险矩阵与推荐落地档位，对应 `A02`、`A03`。
- 工作范围与直接依赖：
  - 代码工作区：`<workspace>/dotrack-plugins-bundle-size`（分支 `conflua/bundle-size`）；所有 PoC 修改保留在 worktree 分支内供审查，不直接改动主仓 `develop` 与 `<workspace>/dotrack`；
  - 直接依赖：`T01` 基线数据。
- 技术方案与检查：
  1. **实验 1A（单 TFM 便携包）**：实测仅含 `net10.0` 插件 payload 的体积节省，明确 `dotrack-plugin.json` 校验兼容改造点；
  2. **实验 1B（压缩策略对比）**：实测 `EnableCompressionInSingleFile=true/false` 分别搭配 `.zip`、`.tar.gz (level 9)`、`.tar.xz`、`.tar.zst` 的归档体积、解压体积与 `--version` 冷启动耗时；
  3. **实验 1C（密码学依赖）**：评估替代 `BouncyCastle.Cryptography`（Ed25519 + X25519）的成熟轻量方案（如最小审计库或跨平台实现），给出现成可用候选、体积差值、安全审计情况与跨语言夹具验证结论；
  4. **实验 2A/2B（`PublishTrimmed=partial` PoC）**：通过额外 MSBuild 参数/临时试验测算裁剪体积、trim warnings 与 `mirror` 核心命令（`--version`、`plugin list`、`up`/`join`/`exec(E2EE)`/`push -R -z`）真实冒烟结果，并评估对未知第三方 NuGet 插件的兼容性边界；
  5. **Tier 3 桌面对比**：给出 NativeAOT 独立单二进制 / 纯 Go 极简被控端在体积、双栈维护成本与生态定位上的对比结论。

## Handoff and reception / 交接与接收

- 分配与授权：权威登记见 `<workspace>/dotrack-plugins/docs/plan/20261221-bundle-size-reduction.md`，分配编号 `alloc-bundle-t02-01`，执行者 `性能评估`（`<internal-id>`，`antigravity / gemini-4-neon`），授权依据 `<internal-id>` `messageSeq: 21`。
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins-bundle-size`，分支 `conflua/bundle-size`，接续 `T01` 结果推进。
- 回报位置与渠道：在 worktree 频道 `便携包瘦身评估`（`<internal-id>`）汇报最终量化结论与 PoC diff，并将完整验证报告写入 `docs/verification/20261221-bundle-size-reduction.md`。
- 接收记录：2026-12-21 15:46 由 `性能评估`（`<internal-id>`）接收；已核对工作区 `<workspace>/dotrack-plugins-bundle-size`，分支 `conflua/bundle-size`，基准提交 `c5c40d4`，对应分配编号 `alloc-bundle-t02-01`，按授权接续 `T01` 连续推进。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成（无阻塞）。
- 交付：
  - 完整量化评估与 PoC 验证报告已写入 `<workspace>/dotrack-plugins/docs/verification/20261221-bundle-size-reduction.md`。
  - **关键实测汇总（A02 / A03）**：
    1. **实验 1A（单 TFM `net10.0` + 去 `.pdb` + 重算 `filesHash`）**：零宿主代码改动通过 `Dotrack.Host 0.0.3` `dotrack doctor` 15/15 校验；`win-x64 .zip` 从 `38.32 MiB` → `35.37 MiB`（去 pdb `35.27 MiB`），`linux-x64 .tar.gz` 从 `38.27 MiB` → `35.32 MiB`（去 pdb `35.22 MiB`），解压体积立省 `6.28–6.51 MiB`。
    2. **实验 1B（`EnableCompressionInSingleFile` × 归档格式 × 冷热启动）**：维持 `.zip`/`.tar.gz` 时关闭内部压缩仅省 `0.35 MiB` 却增 `+37 MiB` 磁盘；但改用 `.tar.zst (-19)` / `.tar.xz (-6)` 时关闭内部压缩可把未裁剪宿主+Tier 1 全集下载体积压至 **`26.37 MiB` / `24.27 MiB`**（`-31%` / `-37%`），且 `--version` 与 `mirror --help` 热启动提速 **37%–45%**（`264.9→168.1 ms`，`388.4→215.4 ms`）。
    3. **实验 1C（密码学依赖）**：发现突破性最优解 **1C-1（ILLink 以 `Dotrack.Plugin.Mirror.dll` 为根定向裁剪官方 `BouncyCastle.Cryptography 2.7.0`）**，DLL 从 `5,155,728 B`（4.92 MiB）直降至 **`61,952 B`（60.5 KiB raw / 26.2 KiB deflate-9，-99.0%）**，零密码学源码改动、零审计降级，实跑全量 `Dotrack.Plugin.Mirror.Tests` **133/133 通过**（含全部 8 份跨语言 RFC 8032/7748 夹具）；全面优于 `Chaos.NaCl.Standard`（168 KiB）、`Rebex.Elliptic`（201 KiB）与 `NSec+libsodium`（5.06 MiB 原生库破坏纯托管契约）。叠加 1A+1C-1 构成 **Tier 1 全集**：`.zip`/`.tar.gz` **`32.81 / 32.75 MiB`**（`-14.4%`），**8/8 真实跨进程 E2E 冒烟全绿**，100% 兼容任意第三方插件。
    4. **实验 2A–2D（`PublishTrimmed=true` + `TrimMode=partial`）**：捕获完整 `55` 条 IL2xxx trim warnings（需 `JsonSerializerIsReflectionEnabledByDefault=true`）；实证裸裁剪（2A，`9.64 MiB`）、手工 23 根（2B，`10.37 MiB`）、手工 38 根（2C，`11.01 MiB`）均在插件激活或 `mirror up` 报 `MissingMethodException`；而 **2D（宿主与 `Dotrack.Plugin.Mirror.dll` 编译期联合裁剪）** 实测 **8/8 跨进程 E2E 冒烟全绿**（含 E2EE `exec` 与 `push/pull -R -z`），体积直降至 **`10.13 / 10.40 MiB`**（`.zip`/`.tar.gz`，**-73.6% / -72.8%**）、**`8.18 / 8.49 MiB`**（`.tar.zst`）、**`7.46 / 7.72 MiB`**（`.tar.xz`，**-80.5% / -79.8%**），解压仅 `16.06 / 17.97 MiB`；权衡为仅保证内置 Mirror 插件兼容、不保证未知第三方插件。
    5. **Tier 3 桌面对比**：基于本仓实测（Mirror C# 93 文件 33,346 LOC；Go 中继 12,620 LOC / `7.06 MiB` raw / `2.89 MiB` deflate-9），NativeAOT 改造成本高且收益有限，纯 Go 极简 Agent 存在高昂双栈维护成本，均建议暂缓。
- 版本和证据：工作区 `<workspace>/dotrack-plugins-bundle-size`（`conflua/bundle-size` @ `c5c40d4`，工作树干净）；参考仓 `<workspace>/dotrack`（`develop` @ `64f976f`，核验 `git status` 干净无修改）；所有 PoC 脚本与原始 JSON 结果保留于 `artifacts/size-audit/`。
- 检查和验收：已满足 A02 与 A03 全部验收标准，待主责 `产品` 复核并由 `用户` 拍板实施档位（推荐先落档位 A，按需增发档位 B `lite` 专版或档位 A+ `.tar.xz`/`.tar.zst`）。
- 风险与未完成项：所有 PoC 仅停留在 `artifacts/size-audit/` 评估隔离区，未修改主仓 `develop` 与 `<workspace>/dotrack`。
