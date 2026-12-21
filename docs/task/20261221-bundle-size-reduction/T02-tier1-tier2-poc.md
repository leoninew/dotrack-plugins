# Task / 子任务 T02：tier1-tier2-poc

最后修改时间: 2026-12-21 15:46:00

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

- 进展与阻塞：等待 `T01`。
- 交付：待交付。
- 版本和证据：待记录。
- 检查和验收：待执行。
- 风险与未完成项：禁止在未获用户批准前将 PoC 代码合并回 `develop` 或修改 `<workspace>/dotrack` 主分支工作树。
