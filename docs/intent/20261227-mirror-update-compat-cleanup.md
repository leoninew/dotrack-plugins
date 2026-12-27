# Intent / 意图：20261227-mirror-update-compat-cleanup

最后修改时间: 2026-12-27 11:51:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **背景**：
  - `dotrack-plugin-mirror v0.2.8` 已正式发布且全部在线主机均已升级至内置 `dotrack mirror update` 的 `0.2.8` 版本；
  - `0.2.6+` 便携压缩包已不再向 `defaults/config.json` 写入默认 `mirror:relayUrl`；
  - 阶段 1 工作区（`20261226-dotrack-workspace`）为保持过渡期测试兼容，临时为 `MirrorUpCommand`、`MirrorServiceInstallCommand`、`MirrorStatusCommand` 引入了可选构造参数 `MirrorWorkspaceResolver? workspaceResolver = null` 与静态回退助手 `ResolveEffectiveResolver`。
- **目标**：一次性移除上述三类过渡兼容层（**范围 A + B + C**），降低维护复杂度、消除 ~22 KB 历史嵌入式升级脚本与冗余回退逻辑，回归单一、清晰的契约模型。

## Scope / 范围

- **纳入范围（A + B + C）**：
  - **A（移除 `< 0.2.8` 旧版远端升级兼容层）**：
    - 删除 `plugins/Dotrack.Plugin.Mirror/Update/LegacyRemoteUpdateScriptBuilder.cs` 及 4 份嵌入模板（`legacy-windows-update.ps1`、`legacy-posix-update.sh`、`legacy-windows-restart.ps1`、`legacy-posix-restart.sh`）；
    - 精简 `RemoteUpdateOrchestrator.cs`：移除 `Path 0`（旧版 `installed_plugin` 委托）、`TriggerLegacyRemoteUpdateAsync`、`TriggerLegacyDetachedRestartAsync`、`LegacyTriggerResult`、`deferRemoteStageCleanup` 及 `legacy_push` 分发模式；
    - 保留远端 `dotrack mirror update --help` 能力探测（`SupportsMirrorUpdate`）：`--check` 模式下给出明确警告，`--dry-run` 或实际升级遇到不支持 `mirror update` 的远端主机时以 `MirrorErrorCodes.UpdateFailed` 快速失败并提示手动升级至 `0.2.8+`。
  - **B（移除 `0.2.5` 旧便携包 `defaults/config.json` `mirror:relayUrl` 自动迁移逻辑）**：
    - 移除 `MirrorInstallInspector` 中的 `DefaultsConfigPath`、`DefaultsRelayUrl`、`RelayUrlNeedsMigration` 探测、告警及 `ReadRelayUrlFromConfigJson`；
    - 移除 `MirrorSelfUpdater` 中的 `MigrateRelayUrlIfNeededAsync` 及全链路 `relayUrlMigrated` 透传；
    - 移除 `MirrorUpdateModels.cs` 与 `MirrorUpdateCommand.cs` 中的 `RelayUrlNeedsMigration` / `RelayUrlMigrated` 字段及 JSON/文本输出项。
  - **C（收紧阶段 1 命令构造函数至单一必传主构造）**：
    - `MirrorUpCommand`、`MirrorServiceInstallCommand`、`MirrorStatusCommand` 的 `MirrorWorkspaceResolver` 改为非空必传构造参数（空值抛 `ArgumentNullException`）；
    - 删除 `MirrorWorkspaceCommandHelpers.ResolveEffectiveResolver` 回退助手；
    - 同步更新全部测试调用点注入隔离的假 `MirrorWorkspaceResolver`（绝不触碰真实 `~/.dotrack`）。
  - **测试与文档同步**：更新相关单测（含新增不支持 `mirror update` 远端快速失败用例）及双语文档与 `dotrack-mirror` Skill。
- **明确保留（不纳入移除）**：
  - `protocol/mirror-v1` 线缆协议字段与 Go 中继代码；
  - Linux 无 systemd 自动降级 `detached` 后台模式、无头 Unix `0600` 密钥兜底；
  - 历史 SpecFlow 档案（`docs/intent|plan|task|verification/20261225-*`、`20261226-*`）保持原样。

## Acceptance criteria / 验收标准

- **A01（旧版远端升级兼容层彻底清除）**：`LegacyRemoteUpdateScriptBuilder.cs` 与 4 份 `legacy-*` 模板已删除；`plugins/` 与 `tests/` 中 `LegacyRemoteUpdateScript`、`isLegacyInstalledPlugin`、`TriggerLegacy`、`legacy_push` 均为 **0 命中**；遇到不支持 `mirror update` 的远端主机时 `--check` 提示升级且升级/`--dry-run` 以 `update_failed` 明确报错。
- **A02（`defaults/config.json` `relayUrl` 迁移兼容彻底清除）**：`plugins/` 与 `tests/` 中 `RelayUrlNeedsMigration`、`RelayUrlMigrated`、`MigrateRelayUrl`、`ReadRelayUrlFromConfigJson`、`DefaultsRelayUrl` 均为 **0 命中**；`MirrorUpdateCommand` JSON/文本输出及双语文档同步移除对应字段说明。
- **A03（命令单一主构造收紧）**：`MirrorUpCommand`、`MirrorServiceInstallCommand`、`MirrorStatusCommand` 均仅保留必传 `MirrorWorkspaceResolver` 的单一主构造，`ResolveEffectiveResolver` 已删除，`MirrorPluginRegistrationTests` 全量 DI 激活通过，且全部测试零污染真实 `~/.dotrack/workspace`。
- **A04（文档同步与全量质量门禁）**：双语更新指南、用户手册与 `dotrack-mirror` Skill 1:1 同步；双 TFM（`net8.0;net10.0`）Release 编译 `0 Warning(s), 0 Error(s)`，全量非集成/集成测试、`pack-plugins.sh`、Go 中继测试、`agent.py` 仓内零漂移校验、Markdown 相对链接与 `git diff --check` 全绿。

## Decisions and authorization / 决策与授权

- **授权来源**：Conflua 频道 `0SNCT0Y9R07JJ`，用户消息 `messageSeq: 22`（发起移除兼容层任务）→ `messageSeq: 23`（产品清点 A/B/C 现存兼容层）→ `messageSeq: 25`（用户拍板确认 **A + B + C** 全部清理）。
