# Task / 子任务 T04：cli-wiring-and-docs

最后修改时间: 2026-12-26 18:28:00

## Review status / 审查状态

Accepted

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 总意图：`docs/intent/20261225-mirror-update.md`（`Accepted`）
  - 总计划：`docs/plan/20261225-mirror-update.md`（`Accepted`，修订 `r2`）
  - 对应阶段：第一阶段（本机自升级闭环 CLI、文档与 Skill 同步；远端 `-t`/`--all` 参数留待第二阶段 T03 补齐）
- **交付目标与验收**：
  - 完成第一阶段 `dotrack mirror update` 本机 CLI 命令、配置键 `mirror:updateBaseUrl`、DI 注册、`MirrorShortcutManager.KnownSubcommands` 补 `"update"`、`MirrorUpCommand` `AgentVersion` 上报真实插件版本、`text`/`json` 输出与退出码契约，并同步更新中英双语文档与 `dotrack-mirror` Agent Skill，执行全量构建、测试、文档链接与 `scripts/agent.py check` 验收，对应验收标准 **`A06`（本机部分）**、**`A07`**。
- **可写范围与前置依赖**：
  - 直接前置依赖：`T01`、`T02`（不依赖第二阶段 `T03`）。
  - 可写生产文件边界：
    - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorConfigurationKeys.cs`（追加 `UpdateBaseUrl = "mirror:updateBaseUrl"`）
    - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorSettings.cs`（读取 `UpdateBaseUrl`）
    - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorProfileSettingsStore.cs`（`MirrorProfileSettings` 追加 `UpdateBaseUrl`）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpdateCommand.cs`（新建：本机与 `--check` 参数校验、互斥规则、`text`/`json` 渲染与退出码 `0`/`2`/`130`/`255` 映射）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpCommand.cs`（修正 `AgentVersion` 从当前插件程序集信息版本读取而非 `DefaultRelayVersion`）
    - `plugins/Dotrack.Plugin.Mirror/Shortcuts/MirrorShortcutManager.cs`（`KnownSubcommands` 增加 `"update"`）
    - `plugins/Dotrack.Plugin.Mirror/MirrorPlugin.cs`（注册 `IMirrorBundleUpdateManager`、`MirrorInstallInspector`、`UpdateStateStore`、`MirrorSelfUpdater` 与 `MirrorUpdateCommand`）
  - 可写测试与文档文件边界：
    - `tests/Dotrack.Plugin.Mirror.Tests/MirrorUpdateCommandTests.cs`（新建：命令参数互斥校验、`--check`、`--output json` 契约、退出码 `0`/`2`/`130`/`255`、DI 装配解析验证）
    - `docs/guides/mirror-update-guide.md` 与 `docs/guides/mirror-update-guide.zh-CN.md`（区分第一阶段已实现的本机 `dotrack mirror update` 与第二阶段计划中的远端 `-t`/`--all` 编排）
    - `docs/usage/en/dotrack-plugin-mirror/install-and-upgrade.md` 与 `docs/usage/zh-CN/dotrack-plugin-mirror/安装与升级.md`
    - `docs/usage/en/dotrack-plugin-mirror/command-reference.md` 与 `docs/usage/zh-CN/dotrack-plugin-mirror/命令速查.md`
    - `agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md` 及 `references/reference.{md,zh-CN.md}`
    - `docs/verification/20261225-mirror-update.md`（验收阶段由验收成员核验并沉淀全量命令与证据）
  - 共享约束：严格遵守 `AGENTS.md`（零硬编码私服地址、不调用 `BuildServiceProvider()`、中英双语同步、Bash 代码块与正斜线 Windows 路径）。
- **实施步骤与检查入口**：
  1. 在 `MirrorConfigurationKeys.cs`、`MirrorProfileSettingsStore.cs` 与 `MirrorSettings.cs` 添加 `mirror:updateBaseUrl`（对应 `DOTRACK_MIRROR__UPDATEBASEURL`）；在 `MirrorShortcutManager.KnownSubcommands` 补充 `"update"`；修正 `MirrorUpCommand` `AgentVersion`。
  2. 实现 `MirrorUpdateCommand.cs` 并在 `MirrorPlugin.cs` 完成 DI 注册：
     - 校验互斥参数：`--check` 与 `--archive`/`--sha256`/`--no-restart`/`--allow-foreground-stop`/`--prune` 互斥；`--sha256` 必须搭配 `--archive`；`--archive` 与 `--source` 互斥；违反统一抛 `CommandUsageException`（退出码 `2`）。
     - 确保 `--output json` 下 `stdout` 仅输出单条结构化 JSON，诊断与进度输出至 `stderr`；退出码严格遵守 `0`/`2`/`130`/`255`。
  3. 编写 `MirrorUpdateCommandTests.cs`，并确认既有 `MirrorPluginRegistrationTests` 与 `MirrorShortcutManagerTests` 全部通过。
  4. 同步更新双语手册、指引文档与 `dotrack-mirror` Skill；核对仓内 Markdown 相对链接 0 断链。
  5. 运行全量质量门禁并写入 `docs/verification/20261225-mirror-update.md`：
     - `dotnet build Dotrack.Plugins.sln -c Release`
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"`
     - `bash scripts/pack-plugins.sh --output ./artifacts/packages`
     - `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)`
     - `python scripts/agent.py check`

## Delivery and evidence / 交付与验证证据

- 工作区与基线：`D:/SourceCodes/mywork/dotrack-plugins`（分支 `develop`，基于 T01/T02 验收态）。
- 实际变更与偏差：
  - 修改 `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorConfigurationKeys.cs`、`MirrorProfileSettingsStore.cs`、`MirrorSettings.cs`（新增 `mirror:updateBaseUrl` / `DOTRACK_MIRROR__UPDATEBASEURL`）
  - 新建 `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpdateCommand.cs`（第一阶段本机 `dotrack mirror update` 与 `--check`、互斥参数校验、`text`/`json` 契约与退出码 `0`/`2`/`130`/`255`）
  - 修改 `plugins/Dotrack.Plugin.Mirror/MirrorPlugin.cs`（DI 工厂装配，零 `BuildServiceProvider()` 调用）
  - 修改 `plugins/Dotrack.Plugin.Mirror/Shortcuts/MirrorShortcutManager.cs`（`KnownSubcommands` 增加 `"update"`）
  - 修改 `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpCommand.cs`（修正 `AgentVersion` 上报真实插件版本）
  - 新建 `tests/Dotrack.Plugin.Mirror.Tests/MirrorUpdateCommandTests.cs`
  - 同步双语指南、安装与升级手册、命令速查与 `agent-plugins/dotrack-mirror/` Skill
- 检查结果：
  - `dotnet build Dotrack.Plugins.sln -c Release`：通过（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0`）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`：通过（`net8.0` 206/206、`net10.0` 206/206）
  - `python scripts/agent.py check`：通过（零漂移）
  - 变更文档相对 Markdown 链接校验：0 断链
- 风险与阻塞：已转交 `@验收` 执行第一阶段独立审查与全量质量门禁验收。
