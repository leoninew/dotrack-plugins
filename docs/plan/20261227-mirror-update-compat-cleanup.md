# Plan / 计划：20261227-mirror-update-compat-cleanup

最后修改时间: 2026-12-27 11:51:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[20261227-mirror-update-compat-cleanup.md](../intent/20261227-mirror-update-compat-cleanup.md)（`Accepted`）
- 裁定范围：**A + B + C**（全部 3 项兼容层清理），覆盖验收标准 **`A01`–`A04`**。
- 工作目录与基线：`D:/SourceCodes/mywork/dotrack-plugins`，分支 `develop`（基线 `13adaa8`）。

## Technical decisions and file scope / 技术方案与文件范围

1. **Scope A — 删除 `< 0.2.8` 旧版远端升级兼容层**：
   - 删除文件：
     - `plugins/Dotrack.Plugin.Mirror/Update/LegacyRemoteUpdateScriptBuilder.cs`
     - `plugins/Dotrack.Plugin.Mirror/Update/Templates/legacy-windows-update.ps1`
     - `plugins/Dotrack.Plugin.Mirror/Update/Templates/legacy-posix-update.sh`
     - `plugins/Dotrack.Plugin.Mirror/Update/Templates/legacy-windows-restart.ps1`
     - `plugins/Dotrack.Plugin.Mirror/Update/Templates/legacy-posix-restart.sh`
   - 精简 `plugins/Dotrack.Plugin.Mirror/Update/RemoteUpdateOrchestrator.cs`：
     - 保留 `dotrack mirror update --help` 能力探测（`SupportsMirrorUpdate`）；
     - 若 `!probe.SupportsMirrorUpdate`：
       - `--check` 模式补充告警提示该主机版本过旧需手动升级至 `0.2.8+`；
       - 非 `--check`（含 `--dry-run` 与真实更新）直接返回 `FailedResult(target, MirrorErrorCodes.UpdateFailed, $"Remote host '{display}' ({probe.PluginVersion ?? "unknown"}) does not support 'dotrack mirror update'. Upgrade it manually to dotrack-plugin-mirror 0.2.8+ first.", probe, warnings)`；
     - 删除 `isLegacyInstalledPlugin`、`Path 0`、`TriggerLegacyDetachedRestartAsync`、`TriggerLegacyRemoteUpdateAsync`、`LegacyTriggerResult`、`deferRemoteStageCleanup`、`"legacy_push"` 及仅服务旧版脚本的探测辅助字段/逻辑（保留 `ExecWindowsPowerShellAsync` 供现代架构探测、`update-state.json` 读取与临时目录清理）；
   - 更新 `plugins/Dotrack.Plugin.Mirror/Update/MirrorUpdateModels.cs` 注释与模型字段。

2. **Scope B — 移除 `0.2.5` `defaults/config.json` `relayUrl` 自动迁移**：
   - `plugins/Dotrack.Plugin.Mirror/Update/MirrorInstallInspector.cs`：移除 `defaultsConfigPath`/`defaultsRelayUrl`/`userConfigPath`/`userRelayUrl`/`relayUrlNeedsMigration` 逻辑与 `ReadRelayUrlFromConfigJson`；
   - `plugins/Dotrack.Plugin.Mirror/Update/MirrorSelfUpdater.cs`：移除 `MigrateRelayUrlIfNeededAsync` 与全链路 `relayUrlMigrated` 参数及返回值字段；
   - `plugins/Dotrack.Plugin.Mirror/Update/MirrorUpdateModels.cs` & `Commands/MirrorUpdateCommand.cs`：移除 `DefaultsConfigPath`、`DefaultsRelayUrl`、`RelayUrlNeedsMigration`、`RelayUrlMigrated` 字段及 JSON/文本输出项。

3. **Scope C — 收紧阶段 1 命令单一主构造**：
   - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpCommand.cs`、`MirrorServiceCommands.cs`、`MirrorStatusAndDisconnectCommands.cs`：将 `MirrorWorkspaceResolver? workspaceResolver = null` 改为必传 `MirrorWorkspaceResolver workspaceResolver` 并非空校验；
   - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorWorkspaceCommand.cs`：移除 `MirrorWorkspaceCommandHelpers.ResolveEffectiveResolver`，直接复用注入的 `_workspaceResolver`。

4. **测试、文档与 Skill 同步**：
   - 测试更新：
     - `tests/Dotrack.Plugin.Mirror.Tests/EmbeddedTemplateRendererTests.cs`（更新嵌入模板列表，保留 6 份现代模板并验证零未解析占位符）
     - `tests/Dotrack.Plugin.Mirror.Tests/RemoteUpdateOrchestratorTests.cs`（删除旧版脚本与 `legacy_push` 测试，新增不支持 `mirror update` 远端主机的 `--check` 警告与更新/`--dry-run` `update_failed` 报错单测）
     - `tests/Dotrack.Plugin.Mirror.Tests/MirrorSelfUpdaterTests.cs` & `MirrorUpdateCommandTests.cs`（移除 `RelayUrlNeedsMigration`/`RelayUrlMigrated` 用例与断言）
     - `tests/Dotrack.Plugin.Mirror.Tests/SetupAndProfileSettingsTests.cs`、`Stage4UnifiedIdentityTests.cs`、`MultihostJoinTokenControlPlaneTests.cs`（补齐必传隔离 `MirrorWorkspaceResolver`）
   - 文档与 Skill 更新（不动历史 `docs/intent|plan|task|verification/20261225-*`、`20261226-*`）：
     - `docs/guides/mirror-update-guide.md` & `docs/guides/mirror-update-guide.zh-CN.md`
     - `docs/usage/zh-CN/dotrack-plugin-mirror/命令速查.md` & `docs/usage/en/dotrack-plugin-mirror/command-reference.md`
     - 按需检查并更新 `docs/usage/*/install-and-upgrade*` 与 `agent-plugins/dotrack-mirror/` 中所有对旧版远端兼容或 `relayUrl` 迁移的引用。

## Execution and verification tasks / 任务拆解与门禁

- **频道任务**：`T5`（父任务，主责 `@产品`）→ `T6`（实施 A+B+C + 单测 + 文档同步，指派 `@开发`）→ 主责 diff 审查 → `T7`（独立验收 + 7 项门禁 + 沉淀 `docs/verification/20261227-mirror-update-compat-cleanup.md`，指派 `@验收`）。
- **必跑质量门禁**：
  1. `dotnet build Dotrack.Plugins.sln -c Release`（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0`）
  2. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`
  3. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"`
  4. `scripts/pack-plugins.sh --output ./artifacts/packages`（验证后清理临时产物）
  5. `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)`
  6. `python scripts/agent.py check --claude --grok --agy` + 仓内派生清单零漂移核验
  7. 变更文档相对 Markdown 链接校验 + `git diff --check` + 真实 `~/.dotrack/workspace` 零污染校验
