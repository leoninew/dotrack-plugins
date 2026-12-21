# Intent / 意图：20261221-bundle-size-reduction

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **场景与问题**：
  - 当前 `dotrack-plugin-mirror 0.2.3` 绿色便携包体积约为 **36.3–38.4 MiB**（如 `linux-x64` 为 `38.3 MiB`，`win-x64` 为 `38.4 MiB`）。在公网低带宽（如 `1–2 MiB/s`）或频繁在临时容器/K8s Pod 拉取上线时，38 MiB 首次下载耗时约 20–40 秒，且对轻量运维容器有一定磁盘占用压力。
  - 用户要求在实施任何瘦身改动前，先系统**评估 38 MiB 的精确构成与可精简余地**，明确每档优化的真实收益、对动态插件生态的权衡与可行性。
- **初步源码核查发现（构成与已知杠杆）**：
  1. `dotrack/scripts/publish-host-binaries.sh` 当前发布宿主的参数为：`--self-contained true` + `PublishSingleFile=true` + `EnableCompressionInSingleFile=true` + `InvariantGlobalization=true` + **`PublishTrimmed=false`**。由于 `PublishTrimmed=false`，单个自包含宿主二进制包含了完整 .NET 10 BCL + `NuGet.*` 客户端依赖（约占总包体 `~35 MiB`）。
  2. `scripts/build-bundle.sh` 当前把插件 `.nupkg` 内的 `dotrack/` **原样全量复制**到 `bundled-plugins/dotrack-plugin-mirror/`，同时塞入了 `net8.0/` 与 `net10.0/` **两套完整 TFM 目录**，且每套均包含 `~4.5 MiB` 的 `BouncyCastle.Cryptography.dll`（仅用于 Ed25519 + X25519），造成明显的冗余体积。
  3. 内部已开启 `EnableCompressionInSingleFile=true`（DEFLATE），外层再打 `.zip` / `.tar.gz` 属于双重压缩，外层压缩率极低；关闭内部压缩改由外层压缩（或评估压缩算法）对下载体积与解压后磁盘占用的影响尚待实测量化。
- **预期目标**：
  1. 产出一份基于真实构建产物的**字节级体积拆解报告**（宿主单文件内部明细 + `bundled-plugins/` 明细 + 各压缩格式对比）；
  2. 对三档瘦身路径做实测 PoC 与定量评估（下载体积、解压体积、冷启动时间、对第三方 NuGet 插件兼容性的影响）；
  3. 形成可决策的推荐方案（区分“零风险立即可落地”与“需权衡动态插件生态的中长期选项”），供用户拍板是否进入实施。

## Scope / 范围

- **本轮纳入（评估与 PoC 验证）**：
  - 体积构成拆解脚本/实验：精确统计当前 `0.2.3` 便携包各组件未压缩与压缩后体积占比；
  - **Tier 1（零架构破坏，立即可评估落地）**：
    1. 便携包 `bundled-plugins/` 仅保留匹配宿主 TFM（`net10.0`）单份 payload，剔除冗余 `net8.0`（同步评估 `dotrack-plugin.json` SHA-256 校验过滤或便携包专用清单生成）；
    2. 评估用轻量纯托管/小体积密码库替代 `4.5 MiB` 的 `BouncyCastle.Cryptography`（或验证 .NET 10 原生/小依赖 Ed25519 + X25519 方案，保留跨平台零本机库依赖与 100% 夹具一致性）；
    3. 实测 `EnableCompressionInSingleFile=false` + 外层 `.tar.gz`/`.zip`（及 `.tar.zst`/`.tar.xz` 对比）对下载体积和启动耗时的真实差异。
  - **Tier 2（中等权衡，需明确与 NuGet 动态插件的边界）**：
    1. 实测 `PublishTrimmed=true`（`TrimMode=partial` + 宿主与 `Dotrack.Abstractions` 根保留 + `mirror` 插件依赖根保留）的压缩收益、trim warnings 数量与 E2E 通过率；
    2. 评估便携包内置模式是否需要完整 `NuGet.Protocol` / `Newtonsoft.Json` 依赖栈，或保持完整 NuGet 能力仅做 partial trimming。
  - **Tier 3（架构级极限参考，仅做可行性对比评估不默认实施）**：
    - 独立无插件 NativeAOT `dotrack-mirror` 单二进制或极简 Go 被控端 Agent（面向超轻容器，预估 `< 5–10 MiB`）的维护成本与双栈分叉风险评估。
- **本轮不包含**：
  - 在未拿到实测数据和用户拍板前，不修改线上发布流程或破坏现有 `0.2.3` 便携包与 NuGet 插件契约。

## Acceptance criteria / 验收标准

- A01：给出当前 `win-x64` 与 `linux-x64` `0.2.3` 便携包的精确体积拆解表（`dotrack(.exe)`、`bundled-plugins/net8.0`、`bundled-plugins/net10.0`、`BouncyCastle.Cryptography.dll`、`NuGet.*` 及 BCL 占比）。
- A02：对 Tier 1 三项与 Tier 2 `PublishTrimmed=partial` 分别给出真实本地构建实测数据（压缩包体积、解压后体积、`--version`/`mirror up`/`exec`/`push` 冒烟结果与已知限制）。
- A03：形成清晰的“收益 vs 风险/兼容性权衡矩阵”与明确落地建议，供用户一键决策下一阶段实施哪一档。

## Workload and decomposition / 工作量与拆分

- **拆分策略**：本阶段核心是“基准测量 + 多档 PoC 实验 + 决策报告”，属于聚焦的跨仓（`dotrack` + `dotrack-plugins`）性能评估任务，先用单一计划完成量化评估；待用户选定落地档位后，再按实际涉及的仓库单独拆实施子任务。

## Questions and decisions / 未决问题与决定

- **核心权衡问题（需结合实测数据决策）**：
  1. 绿色便携包是否必须保证“用户事后 `dotrack plugin install <任意第三方插件>` 时宿主保留 100% 未裁剪 BCL”？如果允许“便携包宿主按 `TrimMode=partial` 适度裁剪未用 BCL，或提供完整版/精简版分流”，精简空间会从 `3–6 MiB` 扩大到 `12–18 MiB`；
  2. 是否接受用轻量纯 C# Ed25519/X25519 实现替代 `BouncyCastle.Cryptography`（需权衡密码学审计可信度 vs 体积减少 ~4.5 MiB 未压缩 / ~2 MiB 压缩）。

## Risks and review / 风险与审查记录

- **风险**：
  1. .NET `PublishTrimmed=true` 与反射/DI/`System.Text.Json` 序列化/`AssemblyLoadContext` 动态加载插件组合时，容易产生仅在特定命令分支才暴露的运行期 `MissingMethodException` 或裁剪失败，必须通过全量 E2E 回归才能放行；
  2. 替换密码学库属于安全敏感变更，必须使用经过广泛审计的实现并 100% 通过 RFC 8032 / RFC 7748 跨语言测试向量（绝不手写未经验证的椭圆曲线算术）。
- **审查与授权来源**：源自 Conflua 频道 `<internal-id>` `messageSeq: 19`（`用户`），当前状态 `Draft`。
