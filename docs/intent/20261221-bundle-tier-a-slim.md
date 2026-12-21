# Intent / 意图：20261221-bundle-tier-a-slim

最后修改时间: 2026-12-21 17:02:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **场景与依据**：经 [docs/verification/20261221-bundle-size-reduction.md](../verification/20261221-bundle-size-reduction.md) 字节级实测评估，现行 `0.2.3` 标准绿色便携包（`~38.3 MiB`）中 `bundled-plugins/dotrack-plugin-mirror/` 占 `12.56 MiB` 未压 / `5.89 MiB` 压缩（15.4%），其中：
  1. `dotrack/net8.0/` 对 `net10.0` 自包含便携宿主 **100% 冗余**（占 `6.28 MiB` 未压 / `2.95 MiB` 压缩）；
  2. `BouncyCastle.Cryptography.dll`（`4.92 MiB` 未压 / `2.49 MiB` 压缩）在插件内仅使用 Ed25519 与 X25519 两个算法，使用 ILLink 以 `Dotrack.Plugin.Mirror.dll` 为根定向裁剪官方 `BouncyCastle.Cryptography 2.7.0` 可将其压至 **`~60.5 KiB`**（`-99%`）且零密码学源码替换；
  3. 便携包生产分发不需要 `*.pdb` 调试符号（`~245 KiB` 未压 / `~101 KiB` 压缩）。
- **目标（步骤 1：档位 A 落地）**：
  - 在 **零改动 `Dotrack` 宿主仓、100% 保留完整 BCL 与第三方插件兼容性、100% 保持 NuGet.org `.nupkg` 原貌（双 TFM + 原版官方 BouncyCastle）** 的前提下，通过升级 `dotrack-plugins` 便携包构建流水线，将标准 6 平台便携包压缩体积从 `~38.3 MiB` 降至 **`~32.8 MiB`（-5.5 MiB / -14.4%）**，解压后总占用从 `~50.3 MiB` 降至 **`~38.9 MiB`（-11.4 MiB / -22.6%）**。
- **约束**：
  - 严禁修改 `../dotrack` 仓库源码；
  - 发往 `nuget.org` 的 `.nupkg` 仍维持双 TFM（`net8.0;net10.0`）与未裁剪官方 `BouncyCastle.Cryptography.dll`；
  - 精简后的 `bundled-plugins/<pkgId>/dotrack-plugin.json` 必须与 `Dotrack.Plugins.Manifest.PayloadChecksumCalculator` 算法完全一致，通过 `dotrack doctor --skip-network` 100% 完整性校验；
  - 裁剪后的 `BouncyCastle.Cryptography.dll` 必须经过完整 Ed25519 / X25519 单元回归验证（含全部 RFC 8032 / RFC 7748 夹具与阶段 3 对等自撤销测试）。

## Scope / 范围

- **本步纳入（档位 A）**：
  1. **单 TFM `net10.0` + 去 `.pdb` + 重算 `checksum.filesHash`**：在 `scripts/build-bundle.sh` 组装便携包阶段默认仅保留 `dotrack/net10.0/`（兼容不含 `net10.0` 的插件回退完整拷贝）、移除 `*.pdb`、同步裁剪 `dotrack-plugin.json` 的 `targets` 并重算 `checksum.filesHash`；提供 `--keep-all-tfms`、`--keep-pdb` 调试逃生开关；
  2. **ILLink 定向裁剪便携包内 `BouncyCastle.Cryptography.dll`**：新增可复用脚本/轻量辅助逻辑，以目标插件 `net10.0` 程序集为 `<TrimmerRootAssembly>`、以 `BouncyCastle.Cryptography` 为 `<TrimmableAssembly>` 运行 `dotnet publish -p:PublishTrimmed=true -p:TrimMode=partial`，用裁剪后的 `BouncyCastle.Cryptography.dll`（`~60.5 KiB`）替换便携包内原 4.92 MiB DLL 并重算 `filesHash`；提供 `--no-trim-deps` 逃生开关；
  3. **发布流水线与质量门禁**：增强 `.github/workflows/release-mirror-plugin.yml` 的 `linux-x64` 冒烟步骤，补充校验 `mirror device init --allow-cleartext-fallback --output json`（真跑裁剪版 Ed25519）及便携包内不含 `dotrack/net8.0` 与 `*.pdb`；
  4. **自动化验证脚本 / 测试与文档同步**：新增可复现验证检查（单测替换裁剪版 BC 跑全量 142/142 用例 + 实产 `win-x64`/`linux-x64` 便携包 + Debian 12 容器实测），同步 `README.md`、`AGENTS.md`、`docs/guides/mirror-usage.md`。
- **本步不包含（留给步骤 2 `20261221-bundle-tier-b-lite`）**：
  - 不裁剪 `Dotrack.Host` 宿主 BCL（不生成 `lite` 专版）；
  - 不变更标准版 `.zip` / `.tar.gz` 归档格式（保持既有 6 平台文件名契约不变）。

## Acceptance criteria / 验收标准

- A01：`bash scripts/build-bundle.sh --rid win-x64,linux-x64 --skip-tests` 默认产出标准便携包：`win-x64 .zip` ≤ `33.5 MiB`（目标 `~32.8 MiB`）、`linux-x64 .tar.gz` ≤ `33.5 MiB`（目标 `~32.8 MiB`），解压体积较基线降低 ≥ `10 MiB`。
- A02：便携包内 `bundled-plugins/dotrack-plugin-mirror/` 仅含 `dotrack/net10.0/`（无 `dotrack/net8.0/`、无 `*.pdb`），`BouncyCastle.Cryptography.dll` ≤ `100 KiB`（目标 `~60.5 KiB`），且 `dotrack-plugin.json` 的 `targets` 与 `checksum.filesHash` 与目录实际文件完全一致。
- A03：将裁剪后的 `BouncyCastle.Cryptography.dll` 注入 `Dotrack.Plugin.Mirror.Tests (net10.0)` 运行全量单元测试（142/142，含全部跨语言 RFC 8032 / RFC 7748 夹具与对等自撤销测试）全部通过；`win-x64` 本机与 `linux-x64` Debian 12 容器均通过 `--version`、`plugin list`、`doctor --skip-network`（`healthy: true`）、`mirror device init/show` 实测。
- A04：`scripts/pack-plugins.sh` 产出的 NuGet `.nupkg` 保持双 TFM（`net8.0 + net10.0`）与未裁剪官方 `BouncyCastle.Cryptography.dll` 不受影响；`build-bundle.sh` 保留 `--keep-all-tfms`、`--keep-pdb`、`--no-trim-deps` 可选参数且 `bash -n` 零语法错误。

## Workload and decomposition / 工作量与拆分

- 单一可闭环工程任务（无须继续拆分子任务），全部改动集中于 `scripts/`、`.github/workflows/release-mirror-plugin.yml`、测试/文档，验证完成后立即做阶段性提交，再推进步骤 2（`20261221-bundle-tier-b-lite`）。

## Questions and decisions / 未决问题与决定

- **授权依据**：`用户` 于 Conflua 频道 `<internal-id>` `messageSeq: 38` 明确指示“分两步任务落实，先实施档位 A，验证无问题阶段性提交，再推进档位 B，拆分成两个 SpecFlow 文档”。
- **档位 A+（关闭单文件内部压缩 + `.tar.xz`）说明**：标准版维持现有 `.zip`/`.tar.gz` 零宿主改动契约，确保开箱兼容所有老旧环境；若需 10 MiB 以下极速下载，由紧接着的步骤 2（档位 B `lite` 专版，含 `.zip`/`.tar.gz` ~10.1–10.4 MiB 与可选 `.tar.xz` ~7.5–7.7 MiB）承接。

## Risks and review / 风险与审查记录

- **风险**：
  1. 在 `release-mirror-plugin.yml` 的 `build-portable-bundles` 矩阵中，ILLink 裁剪 `BouncyCastle.Cryptography.dll` 仅需 `net10.0` SDK（已安装）且为跨平台纯托管裁剪，只需确保离线/隔离恢复依赖时能正确定位插件 DLL 或 `BouncyCastle` 包（可直接从已解包的 `.nupkg` 目录引用 `Dotrack.Plugin.Mirror.dll` 与 `BouncyCastle.Cryptography.dll`，**零额外 NuGet 网络拉取**，速度更快且完全离线可复现！）；
  2. 裁剪仅作用于 `BouncyCastle.Cryptography`，严禁裁剪 `Dotrack.Plugin.Mirror.dll` 自身，防止命令反射发现受影响。
