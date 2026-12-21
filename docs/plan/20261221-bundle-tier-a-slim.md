# Plan / 计划：20261221-bundle-tier-a-slim

最后修改时间: 2026-12-21 17:14:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261221-bundle-tier-a-slim.md](../intent/20261221-bundle-tier-a-slim.md)
- 已确认范围：在 `dotrack-plugins` 便携包构建链路落地档位 A（单 TFM `net10.0` + 去 `.pdb` + 重算 `filesHash` + ILLink 定向裁剪官方 `BouncyCastle.Cryptography.dll` 至 ~60.5 KiB），零改动 `../dotrack`，保持 `.nupkg` 原貌。
- 覆盖验收编号：`A01`–`A04`。

## Technical decisions / 技术设计与决策

1. **离线零外部恢复的 ILLink 依赖裁剪器（`scripts/slim-bundled-plugin.py` 或内嵌辅助）**：
   - 将复杂的 JSON 校验清单裁剪、`filesHash` 重算（严格复刻 `PayloadChecksumCalculator.ComputeDirectoryFilesHash`：扫描 `dotrack/` 下全部文件，按相对路径 POSIX 形式 `Ordinal` 升序拼接 `"{rel}\n{sha256_lower}\n"` 求 SHA-256）以及 ILLink 裁剪封装进清晰可测的 Python 辅助脚本 `scripts/slim-bundled-plugin.py`（仅用 Python 标准库，无第三方依赖），由 `scripts/build-bundle.sh` 在 Step 2 拆包后调用；
   - **关键离线设计**：ILLink 临时工程直接通过 `<Reference HintPath="...">` 引用拆包后的 `dotrack/net10.0/<EntryAssembly>.dll` 与 `dotrack/net10.0/BouncyCastle.Cryptography.dll`（加 `Dotrack.Abstractions.dll` 如需要或通过插件 `.csproj` / `<ProjectReference>`），优先验证**纯 HintPath 零 NuGet 恢复**或使用已构建依赖目录，确保 CI `build-portable-bundles`（只有 `.nupkg` + `dotnet 10 SDK`）稳定、快速、确定性产出 `~60.5 KiB` `BouncyCastle.Cryptography.dll`；
   - 严禁裁剪插件主程序集（`<TrimmerRootAssembly Include="<EntryAssembly>" />`），仅将 `<TrimmableAssembly Include="BouncyCastle.Cryptography" />` 设为可裁剪，且设置 `<PublishTrimmed>true</PublishTrimmed>`、`<TrimMode>partial</TrimMode>`、`<DebugType>none</DebugType>`、`<DebugSymbols>false</DebugSymbols>`；
   - 替换 `BouncyCastle.Cryptography.dll` 后校验体积确实缩小且非空，再执行 `filesHash` 重算并写回 `dotrack-plugin.json`。
2. **`scripts/build-bundle.sh` 参数与向后兼容**：
   - 默认启用档位 A 优化（`HOST_TFM="net10.0"`、`KEEP_ALL_TFMS="false"`、`KEEP_PDB="false"`、`TRIM_DEPS="true"`）；
   - 新增显式逃生参数：`--keep-all-tfms`、`--keep-pdb`、`--no-trim-deps`，保持既有所有参数与默认值（含多插件 `--plugin` 与自动版本解析）完全兼容；
   - 若某未来插件不含 `net10.0` 目标，安全回退保留其原始目录并记录提示，不阻断多插件构建。
3. **CI 与回归门禁**：
   - 新增轻量化脚本测试 `scripts/test_slim_bundled_plugin.py`（或纳入 `pytest` 验证 `filesHash` 算法一致性、单 TFM `targets` 裁剪、去 `.pdb` 与回退行为）；
   - 在 `.github/workflows/release-mirror-plugin.yml` 的 `linux-x64` 冒烟步骤增加：
     - 断言解压目录不含 `dotrack/net8.0` 与 `*.pdb`；
     - 断言 `BouncyCastle.Cryptography.dll` 体积 `< 150 KiB`；
     - 运行 `DOTNET_ROOT="" DOTRACK_HOME="${HOME_DIR}" "${BIN}" mirror device init --allow-cleartext-fallback --output json` 验证裁剪后的 BouncyCastle Ed25519 运行期可用。
   - 在验收阶段，将裁剪后 `BouncyCastle.Cryptography.dll` 覆盖到临时测试输出目录，运行全量 `Dotrack.Plugin.Mirror.Tests (net10.0)` 142/142 用例（验证全部 Ed25519 / X25519 / 自撤销 / E2EE 测试全绿），并实产 `win-x64` + `linux-x64` 便携包做真机与 Debian 12 容器冒烟。

## Implementation steps / 实施步骤

1. 实现 `scripts/slim-bundled-plugin.py`（单 TFM 精简、去 `.pdb`、`filesHash` 重算、ILLink 定向裁剪 `BouncyCastle.Cryptography.dll`）与单元测试 `scripts/test_slim_bundled_plugin.py`。
2. 更新 `scripts/build-bundle.sh` 接入 `scripts/slim-bundled-plugin.py` 并新增 `--keep-all-tfms`、`--keep-pdb`、`--no-trim-deps` 选项。
3. 更新 `.github/workflows/release-mirror-plugin.yml` 强化 `linux-x64` 便携包冒烟断言（不含 `net8.0`/`.pdb`、BC 体积断言、Ed25519 `device init` 实跑）。
4. 同步更新 `README.md`、`AGENTS.md`、`docs/guides/mirror-usage.md` 的便携包说明与脚本参数文档。
5. 全量验证（`pytest`、`bash -n`、实际构建 `win-x64`/`linux-x64` 便携包、裁剪后 BC 覆盖全量 142/142 单测、`win-x64` + Debian 12 容器冒烟、`dotnet build && test`、`scripts/agent.py check`），产出 `docs/verification/20261221-bundle-tier-a-slim.md` 并阶段性提交。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-1`，权威根 `<workspace>/dotrack-plugins`，主责 `产品`，执行成员 `开发`（`<internal-id>`）。
- 阶段授权：源自频道 `<internal-id>` `messageSeq: 38` 用户授权，先完成本步骤并阶段性提交，再推进 `20261221-bundle-tier-b-lite`。

## Checks and review / 检查与审查记录

- **检查入口**：
  - `bash -n scripts/build-bundle.sh`
  - `uv run --with pytest python -m pytest scripts/test_slim_bundled_plugin.py scripts/test_agent.py -q`
  - `bash scripts/build-bundle.sh --plugin dotrack-plugin-mirror --rid win-x64,linux-x64 --skip-tests --output ./artifacts/verify-tier-a`（核对体积与 `checksums.txt`，验证后清理）
  - 裁剪版 `BouncyCastle.Cryptography.dll` 覆盖运行全量 `Dotrack.Plugin.Mirror.Tests (net10.0)`（142/142）
  - `win-x64` 本机与 Debian 12 容器（`teleport-agent-shell`）冒烟实测（`--version`/`plugin list`/`doctor`/`mirror device init`）
- **当前状态**：`Accepted`，验收报告见 [docs/verification/20261221-bundle-tier-a-slim.md](../verification/20261221-bundle-tier-a-slim.md)。
