# Verification / 验证：20261227-mirror-update-compat-cleanup

最后修改时间: 2026-12-27 12:00:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- **意图与计划基线**：
  - 意图文档：[docs/intent/20261227-mirror-update-compat-cleanup.md](../intent/20261227-mirror-update-compat-cleanup.md)（`Accepted`）
  - 实施计划：[docs/plan/20261227-mirror-update-compat-cleanup.md](../plan/20261227-mirror-update-compat-cleanup.md)（`Accepted`）
  - 工作目录与基线：`D:/SourceCodes/mywork/dotrack-plugins`（分支 `develop`，基线 commit `13adaa8` 之上 `T6` 未提交变更，净删减 `1,629` 行：`28 files changed, +201 / -1,830`）
- **变更范围核对（A + B + C）**：
  - **Scope A（移除 `< 0.2.8` 旧版远端升级兼容层）**：
    - 确认已删除 `plugins/Dotrack.Plugin.Mirror/Update/LegacyRemoteUpdateScriptBuilder.cs` 及 4 份嵌入模板（`legacy-windows-update.ps1`、`legacy-posix-update.sh`、`legacy-windows-restart.ps1`、`legacy-posix-restart.sh`），`Update/Templates/` 仅保留 6 份现代模板。
    - 核验 `RemoteUpdateOrchestrator.cs`：保留 `dotrack mirror update --help` 能力探测（`SupportsMirrorUpdate`）；当 `!probe.SupportsMirrorUpdate` 时，`--check` 模式追加明确告警提示手动升级至 `0.2.8+` 且零写入，非 `--check`（覆盖 `--dry-run` 与实际升级）在版本解析与文件推送前立即以 `MirrorErrorCodes.UpdateFailed` 快速失败；彻底删除 `isLegacyInstalledPlugin`、`Path 0`、`TriggerLegacyDetachedRestartAsync`、`TriggerLegacyRemoteUpdateAsync`、`LegacyTriggerResult`、`deferRemoteStageCleanup`、`"legacy_push"` 与 `CombineRemotePath`。
  - **Scope B（移除 `0.2.5` 旧便携包 `defaults/config.json` `mirror:relayUrl` 自动迁移）**：
    - 核验 `MirrorInstallInspector.cs`：已删除 `DefaultsConfigPath`、`DefaultsRelayUrl`、`RelayUrlNeedsMigration` 探测告警与 `ReadRelayUrlFromConfigJson`。
    - 核验 `MirrorSelfUpdater.cs`：已删除 `MigrateRelayUrlIfNeededAsync` 及全链路 `relayUrlMigrated` 参数与返回值字段。
    - 核验 `MirrorUpdateModels.cs` 与 `MirrorUpdateCommand.cs`：同步删除 `DefaultsConfigPath`、`DefaultsRelayUrl`、`RelayUrlNeedsMigration`、`RelayUrlMigrated` 字段及文本/JSON 输出项（含 `RemoteProbeInfo.WindowsPowerShellExecutable`）。
  - **Scope C（收紧阶段 1 命令单一必传主构造）**：
    - 核验 `MirrorUpCommand.cs`、`MirrorServiceCommands.cs`（`MirrorServiceInstallCommand`）、`MirrorStatusAndDisconnectCommands.cs`（`MirrorStatusCommand`）：均仅保留单一 `[ActivatorUtilitiesConstructor]` 主构造，参数 `MirrorWorkspaceResolver workspaceResolver` 为非空必传并带 `ArgumentNullException` 校验。
    - 核验 `MirrorWorkspaceCommand.cs`：已删除 `MirrorWorkspaceCommandHelpers.ResolveEffectiveResolver`，全部命令直接使用 DI 注入的 `_workspaceResolver`。
  - **测试与文档同步核对**：
    - `EmbeddedTemplateRendererTests.cs`：更新为精确核验 14 份嵌入模板（其中 6 份 `Update/Templates/` 现代模板），零未解析占位符。
    - `RemoteUpdateOrchestratorTests.cs`：移除旧版脚本与 `legacy_push` 测试，新增 `Orchestrator_UnsupportedMirrorUpdateHost_WarnsOnCheck_AndFailsFastOnDryRunAndUpdate` 覆盖 `--check` 警告与 `--dry-run`/升级快速失败（零文件推送、零本地 staging）。
    - `MirrorSelfUpdaterTests.cs`、`MirrorUpdateCommandTests.cs`：移除旧迁移测试，并在 `MirrorUpdateCommandTests.cs` 增加 `Assert.False(root.TryGetProperty("relayUrlMigrated", out _))` 回归断言。
    - `JoinCodeAndInviteTests.cs`、`MultihostJoinTokenControlPlaneTests.cs`、`SetupAndProfileSettingsTests.cs`、`Stage4UnifiedIdentityTests.cs`：统一注入基于临时目录的隔离假 `MirrorWorkspaceResolver`，无既有有效断言被误删。
    - 文档同步更新 6 份双语指南与使用手册（`docs/guides/mirror-update-guide{,.zh-CN}.md`、`docs/usage/{en,zh-CN}/dotrack-plugin-mirror/{command-reference,install-and-upgrade,命令速查,安装与升级}.md`），并核对 `agent-plugins/dotrack-mirror/` Skill 无过期兼容表述。
- **硬约束与隔离边界核验**：
  - 全量符号清零校验：`plugins/`、`tests/`、`docs/usage/`、`docs/guides/`、`agent-plugins/` 中对 `LegacyRemoteUpdateScript`、`isLegacyInstalledPlugin`、`TriggerLegacy`、`legacy_push`、`RelayUrlNeedsMigration`、`RelayUrlMigrated`、`MigrateRelayUrl`、`ReadRelayUrlFromConfigJson`、`DefaultsRelayUrl`、`ResolveEffectiveResolver` 区分大小写搜索均 **0 命中**；不区分大小写搜索全仓仅命中 `MirrorUpdateCommandTests.cs:200` 一处反向回归断言（`!TryGetProperty("relayUrlMigrated")`）。
  - `plugins/Dotrack.Plugin.Mirror/` 全量 `git grep` 确认 **0 `BuildServiceProvider()`**、**0 静态 `Console.`**；`protocol/`、`relays/` 及历史 `20261225-*` / `20261226-*` 工程档案均 **0 改动**；`<VersionPrefix>` 保持 `0.2.8`。

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | `LegacyRemoteUpdateScriptBuilder.cs` 及 4 份 `legacy-*` 模板已删除；`.nupkg` 双 TFM DLL 实核不含任何 `legacy-*` 嵌入资源；`plugins/`、`tests/`、`docs/usage/`、`docs/guides/`、`agent-plugins/` 对 `LegacyRemoteUpdateScript`/`isLegacyInstalledPlugin`/`TriggerLegacy`/`legacy_push` 均 **0 命中**；`RemoteUpdateOrchestrator` 对 `!probe.SupportsMirrorUpdate` 在 `--check` 发出升级提示、`--dry-run` 与更新以 `update_failed` 快速失败并经 `RemoteUpdateOrchestratorTests` 双 TFM 实证。 |
| A02 | 通过 | `RelayUrlNeedsMigration`/`RelayUrlMigrated`/`MigrateRelayUrl`/`ReadRelayUrlFromConfigJson`/`DefaultsRelayUrl` 在生产代码与文档中均 **0 命中**；`MirrorUpdateCommand` 文本与 JSON 输出已移除对应字段（`MirrorUpdateCommandTests` 反向断言验证 JSON 无 `relayUrlMigrated`）；双语指南与用户手册同步清理完毕。 |
| A03 | 通过 | `MirrorUpCommand`、`MirrorServiceInstallCommand`、`MirrorStatusCommand` 经核验均仅存单一主构造且 `MirrorWorkspaceResolver` 非空必传；`ResolveEffectiveResolver` **0 命中**；`MirrorPluginRegistrationTests` 全量 DI 激活通过；全量单测与集成测试执行前后 `Test-Path "$HOME/.dotrack/workspace"` 均为 `False`。 |
| A04 | 通过 | 6 份双语更新指南/使用手册与 `dotrack-mirror` Skill 1:1 对齐；7 项质量门禁独立实跑全绿（双 TFM Release `0 Warning(s), 0 Error(s)`、非集成 `243/243 × 2`、集成 `14/14 × 2`、`pack-plugins.sh` 产包与 DLL 校验通过、Go 中继 6 包全绿、`agent.py` 仓内 5 份派生清单 0 漂移、相对 Markdown 链接 0 断链、`git diff --check` 退出码 `0`）。 |

## Check results / 检查结果

| 门禁 | 命令或检查 | 实际结果 |
| --- | --- | --- |
| 1 | `dotnet build Dotrack.Plugins.sln -c Release` | **PASS**（`0 Warning(s), 0 Error(s)`，双目标 `net8.0;net10.0`，耗时 `1.12s`） |
| 2 | `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"` | **PASS**（`net8.0` `243/243`、`net10.0` `243/243`，`0 Failed / 0 Skipped`，各耗时 `1s`） |
| 3 | `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"` | **PASS**（`net8.0` `14/14`、`net10.0` `14/14`，`0 Failed / 0 Skipped`，各耗时 `3s`；本次未改动 `protocol/`、中继或宿主 E2E 路径，未重跑 5 分钟跨进程 E2E 套件） |
| 4 | `scripts/pack-plugins.sh --output ./artifacts/packages`（Git Bash 执行 + `.nupkg` 内容校验） | **PASS**（退出码 `0`；生成 `dotrack-plugin-mirror.0.2.8.nupkg`，大小 `6,624,381` 字节，较清理前减少 ~30 KB，SHA-256 `3844ae16f8379b55a95ccae09683a0673573f8a9ac0036234515201b531b4ce2`；核验包内 `net8.0`/`net10.0` 两份 `Dotrack.Plugin.Mirror.dll` 均 `has_legacy=False, has_modern=True`；验证后已清理 `./artifacts/packages`） |
| 5 | `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)` | **PASS**（`go vet` 退出码 `0`，`go test` 退出码 `0`，全部 6 个包 `ok`） |
| 6 | `python scripts/agent.py check --claude --grok --agy` + `agent.check_derived_drift(manifest)` | **PASS**（`--claude --grok --agy` 退出码 `0`；仓内全部 5 份派生清单——含 Codex `.agents/plugins/marketplace.json` 与 `agent-plugins/dotrack-mirror/.codex-plugin/plugin.json`——**0 漂移**；严守纪律未改动宿主全局 Codex 配置） |
| 7 | 变更与新建文档相对 Markdown 链接校验 + `git diff --check` + 真实 `~/.dotrack/workspace` 隔离检查 | **PASS**（全部 9 份变更/新建文档相对 Markdown 链接 **0 断链**；`git diff --check` 退出码 `0`；`Test-Path "$HOME/.dotrack/workspace"` 为 `False`） |

## Risks and conclusion / 风险与结论

- **验收结论**：`20261227-mirror-update-compat-cleanup`（范围 **A + B + C**，净删减 `1,629` 行）经废弃符号全量清零扫描、真实 `git diff` 逐行审查与全部 7 项质量门禁独立实跑，全面达成 **`A01`–`A04`**，**正式验收通过**。当前工作区保持未提交状态（未修改业务代码、未执行 `git commit`/`tag`/`push`），可由主责收口并交用户确认提交。
- **范围外与环境说明（非代码缺陷）**：
  1. **跨进程 E2E 套件**：本次清理未涉及 `protocol/mirror-v1`、Go 中继或宿主 E2E 交互路径，门禁 3 实跑覆盖 `Dotrack.Plugin.Mirror.Tests` 双 TFM 集成测试（`14/14 × 2`），未重复耗时 5 分钟的 `Dotrack.Plugin.Mirror.E2E.Tests`。
  2. **宿主全局 Codex 配置**：遵循验收纪律未改动宿主全局 Codex 配置，已通过 `--claude --grok --agy` 与 `agent.check_derived_drift(manifest)` 实证仓内四端派生清单 0 漂移。
  3. **Go 中继 `-race`**：本机 Windows 默认 `CGO_ENABLED=0` 仅实跑 `go vet` 与 `go test -count=1 ./...`（本轮未触碰 Go 代码），CI Linux 作业将覆盖 `-race`。
