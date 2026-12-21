# Plan / 计划：20261221-bundle-tier-b-lite

最后修改时间: 2026-12-21 17:33:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261221-bundle-tier-b-lite.md](../intent/20261221-bundle-tier-b-lite.md)
- 已确认范围：在步骤 1（`20261221-bundle-tier-a-slim`）提交基线上，新增 `--variant lite` 宿主+插件编译期联合 `TrimMode=partial` 裁剪便携包构建、全量 18 项跨进程 E2E 便携二进制门禁、发布流水线双产物支持与文档/Skill 同步（零改动 `../dotrack`）。
- 覆盖验收编号：`A01`–`A04`。

## Technical decisions / 技术设计与决策

1. **零侵入 `../dotrack` 联合裁剪构建机制**：
   - 在 `scripts/build-bundle.sh` 中新增 `--variant standard|lite`（默认 `standard`）：
     - 若 `--variant lite` 且同时传了 `--host-dist`，直接返回退出码 `2` 并提示 `lite` 变体需要从 `--dotrack-repo` 联合裁剪构建；
     - 未传 `--bundle-name` 时：`standard` 保持 `<pkgId>-bundle`（多插件 `dotrack-bundle`），`lite` 默认 `<pkgId>-lite`（多插件 `dotrack-lite`）；
     - 定位宿主工程：兼容 `${DOTRACK_REPO}/src/Dotrack.Host/Dotrack.Host.csproj` 与 `${DOTRACK_REPO}/src/DotRack.Host/Dotrack.Host.csproj`（兼容跨平台大小写）；
     - 动态生成临时 `cotrim.targets`：为每个已按档位 A 瘦身后的插件 `dotrack/net10.0/*.dll` 添加 `<Reference HintPath="...">` 与 `<TrimmerRootAssembly>`，同时保留 `Dotrack.Abstractions` / `Dotrack.Core` / `Dotrack.Plugins` 为根；
     - 调用 `dotnet publish` 传入：
       `-c Release -f net10.0 -r <rid> --self-contained true`
       `-p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true`
       `-p:PublishTrimmed=true -p:TrimMode=partial -p:JsonSerializerIsReflectionEnabledByDefault=true -p:TreatWarningsAsErrors=false`
       `-p:InvariantGlobalization=true -p:DebugType=none -p:DebugSymbols=false -p:Version=<HOST_VERSION>`
       `-p:CustomAfterMicrosoftCommonTargets=<cotrim.targets>`；
     - **重复插件 DLL 优化验证**：在 `cotrim.targets` 中实测对注入的插件引用加 `<ExcludeFromSingleFile>true</ExcludeFromSingleFile>`（或在单文件打包前移除拷贝到单文件列表的插件 DLL）；若 `.NET 10` SDK 稳定支持且全量 18 项 E2E 通过，可再省约 `~0.4 MiB` 并保持宿主单文件纯粹，否则回退标准 `<Private>true</Private>` 确保零风险。
2. **全量 18 项跨进程 E2E 便携二进制门禁（`MirrorE2EFixture.cs`）**：
   - 检查环境变量 `DOTRACK_E2E_PORTABLE_BIN`（指向已解压的便携 `dotrack` / `dotrack.exe` 绝对路径）：
     - 未设置时：100% 沿用既有 `dotnet Dotrack.Host.dll` + 本地 `.nupkg` `plugin install` 行为；
     - 已设置时：`CreateIsolatedInstalledHomeAsync` 仅初始化隔离的 `DOTRACK_HOME` 目录（不再运行 `plugin install`，直接复用便携二进制同级的 `bundled-plugins/`，且 `DOTNET_ROOT=""` 强制脱离宿主机 SDK），`StartDotrackBackground` / `RunDotrackAsync` 直接启动 `DOTRACK_E2E_PORTABLE_BIN`！
     - 验证既有全部 18 项 E2E 测试（含 `MirrorServiceAndShortcuts` / `MirrorDeviceAuth` / `MirrorEndToEnd` / `MirrorFileTransfer*` / `MirrorJoinCode` / `MirrorMultihostAndJoinToken` / `MirrorStage3` / `MirrorUnifiedIdentity` / `MirrorSymmetricUnbind`）在 `DOTRACK_E2E_PORTABLE_BIN` 模式下 18/18 全绿（若某些测试假定默认 `relayUrl` 未设置，因便携包 `defaults/config.json` 含默认公网中继，需确认测试是否显式传 `-r` 或按需在测试模式支持 clean defaults）。
3. **发布流水线（`.github/workflows/release-mirror-plugin.yml`）与文档/Skill 同步**：
   - 在 `build-portable-bundles` 矩阵中依次构建：
     - 标准版：`dotrack-plugin-mirror-bundle-<ver>-<rid>.{zip,tar.gz}`（`--variant standard`）；
     - 轻量专版：`dotrack-plugin-mirror-lite-<ver>-<rid>.{zip,tar.gz}`（`--variant lite`）；
   - 遵循 `testing-policy` 原则：`release-plugin` 作业已执行全量编译与测试，`build-portable-bundles` 仅对 `linux-x64` 的 `standard` 与 `lite` 执行快速正向行为冒烟（`--version`/`plugin list`/`mirror --help`/`mirror status`/`doctor --skip-network`/`mirror device init`），不增设 `Setup Go` 重复跑重型 E2E，也不在工作流中编写“目录不含 `net8.0`/`.pdb`”或静态体积阈值等反向/布局断言；`DOTRACK_E2E_PORTABLE_BIN` 仅保留在 `MirrorE2EFixture.cs` 作为按需手工/发版前集成验证开关；
   - 在 `github-release` 作业中将 6 个标准版 + 6 个 `lite` 专版共 12 个归档统一写入 `checksums.txt` 并发布至 GitHub Releases `dotrack-plugin-mirror-v<ver>`（依然严禁附带 `.nupkg` 或中继二进制）；
   - 同步更新 `README.md`、`AGENTS.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`（清晰说明标准版 `~32.8 MiB` 与 `lite` 专版 `~10.1–10.4 MiB` 的选择建议与兼容边界）并运行 `python scripts/agent.py sync && check`。

## Implementation steps / 实施步骤

1. 在 `scripts/build-bundle.sh`（及配套 Python 辅助）新增 `--variant standard|lite` 与 `CustomAfterMicrosoftCommonTargets` 联合裁剪发布路径（含参数校验与单测）。
2. 更新 `tests/Dotrack.Plugin.Mirror.E2E.Tests/MirrorE2EFixture.cs` 支持 `DOTRACK_E2E_PORTABLE_BIN` 模式，确保未设置时 100% 兼容既有测试。
3. 实产 `win-x64` 与 `linux-x64` `lite` 便携包，验证 `win-x64` 跑通 **18/18 全量跨进程 E2E**、验证 `linux-x64` 在 Debian 12 容器通过全套冒烟与 Ed25519 校验、确认 `../dotrack` 零改动。
4. 更新 `.github/workflows/release-mirror-plugin.yml`、文档与 `dotrack-mirror` skill（验证 `SKILL.md` ≤ `24,000` B、`scripts/agent.py check` 零漂移）。
5. 产出 `docs/verification/20261221-bundle-tier-b-lite.md` 并完成步骤 2 阶段性提交。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-1`，权威根 `<workspace>/dotrack-plugins`，主责 `产品`，执行成员 `开发`（`<internal-id>`）。
- 前置依赖：`20261221-bundle-tier-a-slim` 验证通过并完成阶段性提交后启动。

## Checks and review / 检查与审查记录

- **检查入口**：
  - `bash -n scripts/build-bundle.sh`
  - `bash scripts/build-bundle.sh --variant lite --plugin dotrack-plugin-mirror --rid win-x64,linux-x64 --skip-tests --output ./artifacts/verify-tier-b`（核对体积 ≤ 11 MiB 与 `checksums.txt`）
  - `DOTRACK_E2E_PORTABLE_BIN="<unpacked-win-x64-lite>/dotrack.exe" dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -f net10.0 -c Release`（**18/18 PASS**）
  - `dotnet test Dotrack.Plugins.sln -c Release`（默认非便携模式回归全通过）
  - Debian 12 容器 `linux-x64` `lite` 实测冒烟（`--version`/`plugin list`/`doctor`/`mirror status`/`mirror device init`）
  - `python scripts/agent.py sync && python scripts/agent.py check` & `uv run --with pytest python -m pytest scripts/test_agent.py scripts/test_slim_bundled_plugin.py -q`
- **当前状态**：`Accepted`，验收报告见 [docs/verification/20261221-bundle-tier-b-lite.md](../verification/20261221-bundle-tier-b-lite.md)。
