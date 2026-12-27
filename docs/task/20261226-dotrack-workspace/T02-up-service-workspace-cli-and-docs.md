# Task / 子任务 T02：up-service-workspace-cli-and-docs

最后修改时间: 2026-12-27 08:22:00

## Review status / 审查状态

Accepted

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 意图：[20261226-dotrack-workspace.md](../../intent/20261226-dotrack-workspace.md)（`Accepted`）
  - 总计划：[20261226-dotrack-workspace.md](../../plan/20261226-dotrack-workspace.md)（修订 `r2`，`Accepted`）
  - 对应频道任务：**`T3`**（父任务 `T1`）
- **交付目标与验收**：将 `MirrorWorkspaceResolver` 与 `--workspace-only` 完整装配进 `up`/`service`/`status`/`workspace` 命令、DI 容器、`dm` 快捷方式及双语文档与 Skill，覆盖 **`A01`**、**`A02`**、**`A04`**、**`A05`**。
- **可写范围与前置依赖**：
  - 直接前置依赖：**`T01`**（频道任务 `T2` 完成后启动）。
  - 可写文件边界：
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpCommand.cs`
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorServiceCommands.cs`
    - `plugins/Dotrack.Plugin.Mirror/Service/AgentServiceModels.cs`
    - `plugins/Dotrack.Plugin.Mirror/Service/AgentServiceManager.cs`
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorStatusAndDisconnectCommands.cs`
    - `plugins/Dotrack.Plugin.Mirror/ControlPlane/ControlPlaneModels.cs`（如需扩展工作区状态字段）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorWorkspaceCommand.cs`（新建）
    - `plugins/Dotrack.Plugin.Mirror/MirrorPlugin.cs`
    - `plugins/Dotrack.Plugin.Mirror/Shortcuts/MirrorShortcutManager.cs`
    - `tests/Dotrack.Plugin.Mirror.Tests/MirrorWorkspaceCommandTests.cs`（新建，纯内存单测）
    - 双语文档与 Agent Skill：
      - `docs/usage/zh-CN/dotrack-plugin-mirror/命令速查.md`
      - `docs/usage/en/dotrack-plugin-mirror/command-reference.md`
      - `docs/usage/zh-CN/dotrack-plugin-mirror/后台运行与权限管理.md`
      - `docs/usage/en/dotrack-plugin-mirror/background-and-security.md`
      - `docs/usage/zh-CN/dotrack-plugin-mirror/命令执行与文件传输.md`
      - `docs/usage/en/dotrack-plugin-mirror/exec-and-transfer.md`
      - `agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`
      - `agent-plugins/dotrack-mirror/skills/dotrack-mirror/references/reference.zh-CN.md`
      - `agent-plugins/dotrack-mirror/skills/dotrack-mirror/references/reference.md`
  - 严禁修改 `T01` 边界内文件（除非经主责确认契约修订）及 `docs/verification/`（归独立验收）。
- **实施步骤与检查入口**：
  1. **接入 `MirrorUpCommand`**：
     - 注入 `MirrorWorkspaceResolver`（可选参数兼顾既有测试构造兼容）；
     - 新增 `[Option("--workspace-only", Description = "Restrict remote command execution and file transfers to the active workspace directory.")]`；
     - 统一经 `MirrorWorkspaceResolver.Resolve` + `EnsureReady` 解析有效 `WorkDir`（修复遗漏 `settings.WorkDir` / `DOTRACK_MIRROR__WORKDIR` 的缺口；缺省自动创建 `~/.dotrack/workspace`）；
     - 仅在显式传 `--workdir` 时更新 `profile.WorkDir`；若显式传 `--workspace-only` 则更新 `profile.RestrictToWorkspace = true`；
     - 通过 `MirrorWorkspaceResolver.DetectHostDirectoryOverlapWarnings` 将重叠告警写至 `stderr`；
     - 在进入 `if (Background)` 分支**之前**通过 `MirrorWorkspaceResolver.ApplyWorkspaceSandbox` 合成并校验最终 `AgentPolicyConfig`（确保 `-b --workspace-only` 搭配越界 `--allow-cwd` / `--policy-file` 时立即以退出码 `2` 快速失败，不安装坏服务）；
     - 前台、`--background` 与复用的文本/JSON 输出补充 `WorkDir` 与 `RestrictToWorkspace`。
  2. **接入 `MirrorServiceInstallCommand` 与 `AgentServiceManager`**：
     - `AgentServiceInstallOptions` 追加 `bool RestrictToWorkspace`；`AgentServiceManager.BuildAgentArguments` 在启用时追加 `--workspace-only`；
     - `MirrorServiceInstallCommand` 新增 `--workspace-only`，接入 `MirrorWorkspaceResolver.Resolve` + `EnsureReady` + `DetectHostDirectoryOverlapWarnings`（告警写 `stderr`），保证 Windows 计划任务 / macOS LaunchAgent / Linux `systemd --user` 始终具备有效工作目录（默认 `~/.dotrack/workspace`）并透传 `--workdir` 与 `--workspace-only`。
  3. **扩充 `MirrorStatusCommand`**：
     - 注入 `MirrorWorkspaceResolver`，在文本和 JSON 输出增加工作区信息（`path`、`source`、`exists`、`isDefault`、`restrictToWorkspace`），并在本机 Agent 存活时优先反映活跃运行态 `WorkDir`。
  4. **新建 `MirrorWorkspaceCommand`（`dotrack mirror workspace [show|clean]`）**：
     - 根命令 `mirror workspace` 直接执行与 `mirror workspace show` 相同的只读检视逻辑（零写入）；
     - 展示内容：解析路径、来源、是否存在、是否默认路径、所在驱动器可用字节数、沙箱开关、与宿主配置/数据目录重叠告警及遗留 `.dotrack-mirror-update-*` 目录列表（名称、大小、修改时间）；
     - `mirror workspace clean [--dry-run]`：清理工作区内遗留 `.dotrack-mirror-update-*` 目录，支持 `--dry-run` 预演；
     - 严格遵守 `stdout`（单一结构化 JSON 或人类可读文本）与 `stderr`（警告/错误）分离，零静态 `Console`。
  5. **DI 注册与快捷方式**：
     - `MirrorPlugin.Configure` 通过工厂 lambda 注册 `MirrorWorkspaceResolver`、`MirrorWorkspaceCommand`、`MirrorWorkspaceShowCommand`、`MirrorWorkspaceCleanCommand`（严禁调用 `BuildServiceProvider()`）；
     - `MirrorShortcutManager.KnownSubcommands` 追加 `"workspace"`。
  6. **命令级纯内存单测（`MirrorWorkspaceCommandTests.cs`）**：
     - 覆盖 `mirror up` 默认 `~/.dotrack/workspace` 建目录与 `DOTRACK_MIRROR__WORKDIR` / `mirror:workDir` 优先级、`--workspace-only` 生效与后台参数透传、`mirror service install` 默认工作区透传、`mirror status` JSON/文本工作区块、`mirror workspace` / `show` / `clean --dry-run` / `clean` 契约与 `stderr` 告警分离、`MirrorShortcutManager.KnownSubcommands` 含 `"workspace"` 及 `MirrorPluginRegistrationTests` 无回归。
  7. **双语用户手册与 Agent Skill 同步**：
     - 更新上述 6 份双语使用手册及 3 份 Skill 文档，统一 Bash 示例与正斜杠路径规范，确保与实现选项、配置键、JSON 字段 1:1 对齐。
  8. **必跑检查**：
     - `dotnet build Dotrack.Plugins.sln -c Release`（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0`）
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`
     - `python scripts/agent.py check`（退出码 `0`，零漂移）
     - 变更文档相对 Markdown 链接校验（0 断链）

## Delivery and evidence / 交付与验证证据

- 工作区与基线：`D:/SourceCodes/mywork/dotrack-plugins`，分支 `develop`（基线 `d68937d`，基于已通过的 `T01` / `T2` 工作区继续）。
- 实际变更与偏差：
  - 更新 `plugins/Dotrack.Plugin.Mirror/Service/AgentServiceModels.cs` 与 `AgentServiceManager.cs`：`AgentServiceInstallOptions` 增补 `bool RestrictToWorkspace`，`BuildAgentArguments` 启用时追加 `--workspace-only`。
  - 更新 `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpCommand.cs`：新增可选构造参数 `MirrorWorkspaceResolver? workspaceResolver = null`（兼顾既有测试兼容并优先从 `context.Services` 解析）与 `--workspace-only` 选项；在写 `profile.json` 与进入 `if (Background)` **之前**完成 `Resolve` → `EnsureReady` → `MergeCliOverrides` → `ApplyWorkspaceSandbox`（越界冲突立即以退出码 `2` 失败，不污染 profile 或安装坏服务）；仅在显式传 `--workdir` / `--workspace-only` 时持久化对应 profile 字段；输出 `[mirror:workspace_overlap]` 告警至 `stderr`；在 `AlreadyRunning` 复用、前台启动日志与后台成功/失败输出中补齐 `workDir` / `restrictToWorkspace`，并经 `AgentServiceInstallOptions.RestrictToWorkspace` 透传后台参数。
  - 更新 `plugins/Dotrack.Plugin.Mirror/Commands/MirrorServiceCommands.cs`：`MirrorServiceInstallCommand` 新增可选 `MirrorWorkspaceResolver?` 与 `--workspace-only`，统一走 `Resolve` + `EnsureReady` + `EmitOverlapWarnings`，确保三平台服务定义始终写入有效 `--workdir`（默认 `~/.dotrack/workspace`）并透传 `--workspace-only`。
  - 更新 `plugins/Dotrack.Plugin.Mirror/Commands/MirrorStatusAndDisconnectCommands.cs`：`MirrorStatusCommand` 注入可选 `MirrorWorkspaceResolver?`，在文本与 JSON 输出新增 `Workspace` 块（`path`、`source`、`exists`、`isDefault`、`restrictToWorkspace`；本机 Agent 存活且 `RuntimeState.WorkDir` 不同时优先反映活跃运行态路径并标记 `source="runtime"`、`isDefault=false`）。
  - 新建 `plugins/Dotrack.Plugin.Mirror/Commands/MirrorWorkspaceCommand.cs`：实现 `MirrorWorkspaceCommand`（根命令默认等同只读 `show`，零写入）、`MirrorWorkspaceShowCommand` 与 `MirrorWorkspaceCleanCommand`（`--dry-run`），支持 `--output text|json`，完整输出路径、来源、是否存在、是否默认、可用字节数、沙箱开关、宿主目录重叠告警（同时写 `stderr`）与遗留 `.dotrack-mirror-update-*` 清单/清理结果，零静态 `Console`。
  - 更新 `plugins/Dotrack.Plugin.Mirror/MirrorPlugin.cs` 与 `Shortcuts/MirrorShortcutManager.cs`：以工厂 lambda 注册 `MirrorWorkspaceResolver`（不调用 `BuildServiceProvider()`），注册 `MirrorWorkspaceCommand`、`MirrorWorkspaceShowCommand`、`MirrorWorkspaceCleanCommand`；`KnownSubcommands` 追加 `"workspace"`。
  - 新建 `tests/Dotrack.Plugin.Mirror.Tests/MirrorWorkspaceCommandTests.cs`（7 个用例），并顺手为 `ServiceAndShortcutsTests.cs` 与 `MultihostJoinTokenControlPlaneTests.cs` 中的既有命令单测补齐隔离的 `MirrorWorkspaceResolver` / `WorkDir`，实证真实 `~/.dotrack/workspace` 未被创建（`exists: False`）。
  - 同步更新 6 份双语用户手册与 3 份 Agent Skill 文件（Bash 示例 + 正斜杠路径，无硬编码私有中继地址）：
    - `docs/usage/zh-CN/dotrack-plugin-mirror/命令速查.md` / `docs/usage/en/dotrack-plugin-mirror/command-reference.md`
    - `docs/usage/zh-CN/dotrack-plugin-mirror/后台运行与权限管理.md` / `docs/usage/en/dotrack-plugin-mirror/background-and-security.md`
    - `docs/usage/zh-CN/dotrack-plugin-mirror/命令执行与文件传输.md` / `docs/usage/en/dotrack-plugin-mirror/exec-and-transfer.md`
    - `agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`
    - `agent-plugins/dotrack-mirror/skills/dotrack-mirror/references/reference.zh-CN.md` / `references/reference.md`
  - 偏差：未修改 `T01` 边界内文件、`ControlPlaneModels.cs`（无需扩展）及 `docs/verification/`。
- 检查结果：
  1. `dotnet build Dotrack.Plugins.sln -c Release`：`Build succeeded. 0 Warning(s), 0 Error(s)`（`net8.0;net10.0`）。
  2. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`：`net8.0` **245/245 通过**，`net10.0` **245/245 通过**（0 失败，0 跳过；注：前一次并行运行中 `net10.0` 曾出现既有 `Stage3IntegrationTests.RemoteProcessExecutor_PolicyDeniedAndRequireE2ee_SendStreamResetAndWriteAuditWithoutSecrets` 帧顺序竞态偶发失败，立即复跑双 TFM 均 245/245 全绿）。
  3. `python scripts/agent.py check`：退出码 `1`，仅因宿主全局 Codex 配置残留无关过期 marketplace `conflua-local`（指向已删除的 pytest 临时目录 `C:\Users\leon\AppData\Local\Temp\pytest-of-leon\pytest-1768\test_desktop_host_subprocess_h0\home\.conflua\plugin-stage\0.239.2-4e2f428a2f0400a82f52e310-v6`）；未触碰宿主全局配置。改跑 `python scripts/agent.py check --claude --grok --agy` 退出码 `0`（仓库 `agent.json` 与派生清单零漂移）。
  4. 变更文档相对 Markdown 链接检查：`9 files, 0 broken`；`git diff --check`：退出码 `0`；真实用户目录隔离检查：`~/.dotrack/workspace` `exists: False`。
- 风险与阻塞：无代码阻塞；宿主全局 Codex 过期 `conflua-local` marketplace 记录需由宿主环境或人工执行 `codex plugin marketplace remove 'conflua-local' --json` 清理后，默认全四端 `python scripts/agent.py check` 方可返回 `0`。
