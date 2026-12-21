# Intent / 意图：20261221-bundle-tier-b-lite

最后修改时间: 2026-12-21 17:02:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **场景与依据**：步骤 1（[20261221-bundle-tier-a-slim](20261221-bundle-tier-a-slim.md)）将标准通用便携包从 `~38.3 MiB` 压至 `~32.8 MiB` 并保持 100% 完整 BCL 与任意第三方插件兼容；但在公网低带宽（`1–2 MiB/s`）、临时容器 / K8s Pod 救急上线被控机场景下，32.8 MiB 仍需 ~20 秒下载。
- 经 [docs/verification/20261221-bundle-size-reduction.md](../verification/20261221-bundle-size-reduction.md) 实测验证，采用 **Tier 2D（宿主与 `Dotrack.Plugin.Mirror.dll` 编译期联合 `TrimMode=partial` 裁剪）** 可在不重写技术栈、不修改 `../dotrack` 源码的前提下，产出 **`~10.1–10.4 MiB`（`.zip`/`.tar.gz`） / `~7.5–7.7 MiB`（`.tar.xz`）** 的 Mirror 专用轻量便携包（解压仅 `~16 MiB`），下载耗时缩短至 5–7 秒！
- **目标（步骤 2：档位 B `lite` 专版落地）**：
  1. 在保留标准版（`dotrack-plugin-mirror-bundle-<ver>-<rid>.{zip,tar.gz}`，`~32.8 MiB`，100% 完整 BCL 兼容任意第三方插件）的同时，新增独立的 **Mirror 轻量专版** **`dotrack-plugin-mirror-lite-<ver>-<rid>.{zip,tar.gz}`**（及可选 `.tar.xz`，约 `~7.5–10.4 MiB`）；
  2. 利用 MSBuild `CustomAfterMicrosoftCommonTargets` 注入联合裁剪目标，实现 **零改动 `../dotrack` 宿主仓源码**（直接复用 `release-mirror-plugin.yml` 检出的 `dotrack-src` / 本地 `../dotrack`）；
  3. 强制建立 **全量 18 项跨进程 E2E 门禁**（直接以构建出的 `lite` 便携二进制驱动全量 `Dotrack.Plugin.Mirror.E2E.Tests`），杜绝因 ILLink 裁剪导致任何反射 JSON、命令发现、服务管理、作业或对等自撤销分支在运行期出现 `MissingMethodException`。
- **约束**：
  - 严禁修改 `../dotrack` 仓库工作树；
  - 严禁覆盖或削弱标准通用便携包（`dotrack-plugin-mirror-bundle-*`），两类产物命名清晰隔离、共用统一 `checksums.txt`，文档与 Release 说明明确标注 `lite` 专版“仅保证内置 `dotrack-plugin-mirror` 及其升级，不保证安装任意未知第三方插件”；
  - 仅在步骤 1（`20261221-bundle-tier-a-slim`）验证无问题并阶段性提交后启动实施。

## Scope / 范围

- **本步纳入（档位 B）**：
  1. **联合裁剪构建支持（`scripts/build-bundle.sh` + 辅助 targets 模板）**：
     - `scripts/build-bundle.sh` 新增 `--variant standard|lite`（默认 `standard`）：
       - `--variant lite` 时默认 `--bundle-name` 为 `<packageId>-lite`（单插件如 `dotrack-plugin-mirror-lite`）；
       - 先完成档位 A 插件瘦身（`net10.0` + 去 `.pdb` + 60.5 KiB `BouncyCastle`），再动态生成 MSBuild `cotrim.targets` 将瘦身后的插件程序集作为 `<TrimmerRootAssembly>` 注入 `Dotrack.Host.csproj` 发布（`PublishSingleFile=true`、`PublishTrimmed=true`、`TrimMode=partial`、`JsonSerializerIsReflectionEnabledByDefault=true`、`TreatWarningsAsErrors=false`、`InvariantGlobalization=true`），尝试避免单文件宿主内重复打包插件 DLL（若 SDK 支持 `<ExcludeFromSingleFile>true</ExcludeFromSingleFile>` 或保持零风险实测最优）；
       - 明确拦截 `--variant lite` 与 `--host-dist` 的冲突参数（退出码 `2`，因 `lite` 必须从 `--dotrack-repo` 联合裁剪发布）；
       - 支持 `--extra-format tar.xz`（或针对 Unix `lite` 可选产出 `Comp=false` `.tar.xz` 约 `~7.5–7.7 MiB`，默认先保准 `.zip`/`.tar.gz` 清晰契约，按需附带 `.tar.xz`）。
  2. **全量 18 项跨进程 E2E 便携二进制门禁**：
     - 扩展 `tests/Dotrack.Plugin.Mirror.E2E.Tests/MirrorE2EFixture.cs`，支持环境变量 `DOTRACK_E2E_PORTABLE_BIN`（指向解压后的便携 `dotrack(.exe)` 路径）：配置该环境变量时，E2E 测试直接执行真实便携单文件二进制（使用内嵌 `bundled-plugins/`，跳过 `dotnet Dotrack.Host.dll` 与 `plugin install`），让现有全部 **18 项跨进程 E2E 测试** 零重写即可直接验证 `lite` 专版！
  3. **发布流水线与文档同步**：
     - 更新 `.github/workflows/release-mirror-plugin.yml`：构建 6 平台 `standard`（~32.8 MiB）与 6 平台 `lite`（~9.8–10.0 MiB），在 `linux-x64` 上对 `standard` 与 `lite` 仅做正向行为冒烟（`--version`/`plugin list`/`mirror --help`/`mirror status`/`doctor --skip-network`/`mirror device init`，不引入 `Setup Go` 重复跑 E2E，不写反向断言或静态文件体积/目录布局测试），统一汇总至 `checksums.txt` 并发布至 GitHub Releases；
     - 同步更新 `README.md`、`AGENTS.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`（清晰区分标准版 vs `lite` 专版适用场景与边界）。
- **本步不包含**：
  - 不改造 `../dotrack` 为 NativeAOT 或全量 `JsonSerializerContext`；
  - 不制作 Go 中继二进制或容器镜像流水线（遵守 `AGENTS.md` 分渠道发布契约）。

## Acceptance criteria / 验收标准

- A01：`bash scripts/build-bundle.sh --variant lite --rid win-x64,linux-x64 --skip-tests` 产出 `dotrack-plugin-mirror-lite-<ver>-win-x64.zip` ≤ `11.0 MiB`（目标 `~10.1 MiB`）与 `dotrack-plugin-mirror-lite-<ver>-linux-x64.tar.gz` ≤ `11.0 MiB`（目标 `~10.4 MiB`），解压占用 ≤ `18.5 MiB`；且不修改 `../dotrack` 工作树（`git status` 干净）。
- A02：**全量 18/18 跨进程 E2E 门禁通过**：设置 `DOTRACK_E2E_PORTABLE_BIN` 指向构建出的 `win-x64` `lite` 便携二进制，运行 `Dotrack.Plugin.Mirror.E2E.Tests (net10.0)` **18/18 全部通过**（覆盖 `up`/`join`/`exec(E2EE)`/`push`/`pull`/`service`/`jobs`/`hosts remove` 自撤销/`status`/`disconnect`/`--output json`）；未设置该环境变量时既有 `dotnet test` 行为 100% 不变。
- A03：**真实 Linux 容器冒烟通过**：`linux-x64` `lite` 便携包在 Debian 12 容器（`teleport-agent-shell`）通过 `--version`、`plugin list`、`doctor --skip-network --output json`（`healthy: true`）、`mirror status`、`mirror device init/show` 全部校验。
- A04：`.github/workflows/release-mirror-plugin.yml`、文档与 `dotrack-mirror` skill（`SKILL.md` ≤ `24,000` B，`scripts/agent.py check` 零漂移）同步更新，标准版（`*-bundle-*`）与轻量专版（`*-lite-*`）定位与兼容边界清晰无歧义。

## Workload and decomposition / 工作量与拆分

- 前置依赖：`20261221-bundle-tier-a-slim` 完成验收并提交后再实施本步骤。
- 实施范围全部位于 `dotrack-plugins`（`scripts/`、`tests/Dotrack.Plugin.Mirror.E2E.Tests/MirrorE2EFixture.cs`、`.github/workflows/release-mirror-plugin.yml`、文档/Skill），可单人端到端闭环实施并由主责全量 18 项 E2E 验收后阶段性提交。

## Questions and decisions / 未决问题与决定

- **产物命名与兼容定位**：
  - 标准版：`dotrack-plugin-mirror-bundle-<ver>-<rid>.{zip,tar.gz}`（`~32.8 MiB`，100% 完整 BCL，适合通用多插件用户）；
  - 轻量专版：`dotrack-plugin-mirror-lite-<ver>-<rid>.{zip,tar.gz}`（`~10.1–10.4 MiB`，联合裁剪，专供 Mirror 快速下载与容器上线）。
- **`.tar.xz` 归档处理**：默认先保持各平台统一 `.zip`（Windows）/ `.tar.gz`（Linux/macOS）以保持极简下载体验（`10.1–10.4 MiB` 已较 `38.3 MiB` 缩减 73%）；如后续确有 `< 8 MiB` 极致带宽诉求，脚本可支持可选 `--archive-format tar.xz` 随时开启。

## Risks and review / 风险与审查记录

- **风险**：
  1. `Dotrack.Host` 与 `Dotrack.Plugin.Mirror` 中存在 `55` 条 `IL2xxx` 反射裁剪告警（主要是 `System.Text.Json` 反射序列化与命令扫描），必须显式传递 `-p:JsonSerializerIsReflectionEnabledByDefault=true` 并以 **全量 18 项跨进程 E2E** 代替浅层冒烟，确保每条反射 DTO 与命令链路都被真实触发验证；
  2. `MirrorE2EFixture` 在 `DOTRACK_E2E_PORTABLE_BIN` 模式下需确认是否兼容需要 `plugin install` 或多隔离 home 的测试（如便携二进制通过 `DOTRACK_HOME` 自动隔离用户态目录并自动加载同目录 `bundled-plugins/`，所有测试隔离 home 均可共用同一只读便携二进制路径）。
