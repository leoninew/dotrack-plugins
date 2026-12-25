# Task / 子任务 T04：cli-wiring-and-docs

最后修改时间: 2026-12-25 14:16:00

## Review status / 审查状态

Draft

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 总意图：`docs/intent/20261225-mirror-update.md`（`Draft`）
  - 总计划：`docs/plan/20261225-mirror-update.md`（`Draft`，修订 `r1`）
  - 对应频道任务：`T5`（父任务 `T1`）
- **交付目标与验收**：
  - 完成 `dotrack mirror update` CLI 命令、配置键 `mirror:updateBaseUrl`、DI 注册、`text`/`json` 输出与退出码契约，并同步更新中英双语文档与 `dotrack-mirror` Agent Skill，执行全量构建、测试、文档链接与 `scripts/agent.py check` 验收，对应验收标准 **`A06`**、**`A07`**。
- **可写范围与前置依赖**：
  - 直接前置依赖：`T01`（`T2`）、`T02`（`T3`）、`T03`（`T4`）。
  - 可写生产文件边界：
    - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorConfigurationKeys.cs`（追加 `UpdateBaseUrl = "mirror:updateBaseUrl"`）
    - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorSettings.cs`（读取 `UpdateBaseUrl`）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpdateCommand.cs`（新建：参数校验与互斥规则、本地与远端模式分派、`text`/`json` 渲染与退出码映射）
    - `plugins/Dotrack.Plugin.Mirror/MirrorPlugin.cs`（注册 `IMirrorBundleUpdateManager`、`MirrorInstallInspector`、`UpdateStateStore`、`MirrorSelfUpdater`、`RemoteUpdateOrchestrator` 与 `MirrorUpdateCommand`）
  - 可写测试与文档文件边界：
    - `tests/Dotrack.Plugin.Mirror.Tests/MirrorUpdateCommandTests.cs`（新建：命令参数互斥校验、`--check`、`--output json` 契约、退出码 `0`/`2`/`255`、DI 装配解析验证）
    - `docs/guides/mirror-update-guide.md` 与 `docs/guides/mirror-update-guide.zh-CN.md`（将第 4–5 节状态从「计划中」更新为「已实现」并核对真实参数与输出）
    - `docs/usage/en/dotrack-plugin-mirror/install-and-upgrade.md` 与 `docs/usage/zh-CN/dotrack-plugin-mirror/安装与升级.md`
    - `docs/usage/en/dotrack-plugin-mirror/command-reference.md` 与 `docs/usage/zh-CN/dotrack-plugin-mirror/命令速查.md`
    - `agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md` 及 `references/reference.{md,zh-CN.md}`
    - `docs/verification/20261225-mirror-update.md`（验收阶段生成并填实全量命令与证据）
  - 共享约束：严格遵守 `AGENTS.md`（零硬编码私服地址、不调用 `BuildServiceProvider()`、中英双语同步、Bash 代码块与正斜线 Windows 路径）。
- **实施步骤与检查入口**：
  1. 在 `MirrorConfigurationKeys.cs` 与 `MirrorSettings.cs` 添加 `mirror:updateBaseUrl`（对应 `DOTRACK_MIRROR__UPDATEBASEURL`）。
  2. 实现 `MirrorUpdateCommand.cs` 并在 `MirrorPlugin.cs` 完成 DI 注册：
     - 校验互斥参数：`-t` 与 `--all` 互斥；`--local` 与 `-t`/`--all` 互斥；`--check` 与 `--archive`/`--no-restart`/`--allow-foreground-stop` 互斥；`--concurrency` 须在 `1–8`；`--tag` 仅允许与 `--all` 同传；违反统一抛 `CommandUsageException`（退出码 `2`）。
     - 确保 `--output json` 下 `stdout` 仅输出单条结构化 JSON，诊断与进度输出至 `stderr`；任一目标升级失败返回退出码 `255` 并在 JSON 中保留逐机成功/失败明细。
  3. 编写 `MirrorUpdateCommandTests.cs`，并确认既有 `MirrorPluginRegistrationTests` 的行为级 DI 装配解析全部通过。
  4. 同步更新双语手册、指引文档与 `dotrack-mirror` Skill；核对仓内 Markdown 相对链接 0 断链。
  5. 运行全量质量门禁并写入 `docs/verification/20261225-mirror-update.md`：
     - `dotnet build Dotrack.Plugins.sln -c Release`
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"`
     - `bash scripts/pack-plugins.sh --output ./artifacts/packages`
     - `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)`
     - `python scripts/agent.py check`

## Delivery and evidence / 交付与验证证据

- 工作区与基线：待总计划获 `Accepted` 授权后启动实施并记录起始 commit。
- 实际变更与偏差：待实施。
- 检查结果：待实施。
- 风险与阻塞：无。
