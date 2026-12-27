# Task / 子任务 T01：workspace-resolver-and-policy-guards

最后修改时间: 2026-12-27 08:15:30

## Review status / 审查状态

Accepted

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 意图：[20261226-dotrack-workspace.md](../../intent/20261226-dotrack-workspace.md)（`Accepted`）
  - 总计划：[20261226-dotrack-workspace.md](../../plan/20261226-dotrack-workspace.md)（修订 `r2`，`Accepted`）
  - 对应频道任务：**`T2`**（父任务 `T1`）
- **交付目标与验收**：交付 `MirrorWorkspaceResolver`、`mirror:restrictToWorkspace` 配置扩展、被控端 `~` 路径展开与工作区沙箱策略合成及纯内存单测，覆盖 **`A01`**（核心解析与告警）、**`A02`**（沙箱边界与策略引擎）、**`A03`**（远端 `~` 展开与防逃逸校验）。
- **可写范围与前置依赖**：
  - 直接前置依赖：无（基线 `develop` @ `d68937d`）。
  - 可写文件边界：
    - `plugins/Dotrack.Plugin.Mirror/Workspace/MirrorWorkspaceResolver.cs`（新建）
    - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorConfigurationKeys.cs`（仅追加 `RestrictToWorkspace = "mirror:restrictToWorkspace"`）
    - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorProfileSettingsStore.cs`（仅追加 `bool? RestrictToWorkspace`）
    - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorSettings.cs`（仅追加 `bool RestrictToWorkspace` 及优先级合并）
    - `plugins/Dotrack.Plugin.Mirror/Agent/RemoteProcessExecutor.cs`（`EXEC_OPEN.Cwd` 在策略校验前展开被控端 `~` / `~/` / `~\`）
    - `plugins/Dotrack.Plugin.Mirror/Policy/AgentPolicyEvaluator.cs`（`EvaluateFileTransfer` 在规范化与符号链接检查前展开被控端 `~` / `~/` / `~\`，且支持通过可注入主目录测试）
    - `tests/Dotrack.Plugin.Mirror.Tests/MirrorWorkspaceResolverTests.cs`（新建，纯内存单测）
  - 严禁触碰 `Commands/`、`Service/`、`Shortcuts/`、`MirrorPlugin.cs`、`docs/`（归 `T02`）及 `docs/verification/`（归独立验收）。
- **实施步骤与检查入口**：
  1. **配置键扩展**：在 `MirrorConfigurationKeys`、`MirrorProfileSettings`、`MirrorSettings` 增加 `mirror:restrictToWorkspace`，严格遵循 `DOTRACK_MIRROR__RESTRICTTOWORKSPACE` > `profile.RestrictToWorkspace` > `IConfiguration` > `false` 优先级；不涉及任何密钥落盘。
  2. **实现 `MirrorWorkspaceResolver`**：
     - 构造函数接收 `IServicePlatformProvider`（确保单元测试完全隔离，绝不读写宿主真实 `~`）；
     - `GetDefaultWorkspacePath()` 返回 `Path.GetFullPath(Path.Combine(platformProvider.UserHomeDirectory, ".dotrack", "workspace"))`；
     - `ExpandUserHome(string rawPath, string userHomeDirectory)`：仅当输入为 `"~"` 或以 `"~/"` / `"~\\"` 开头时替换为当前用户主目录；不展开 `~otheruser/...`；
     - `Resolve(...)`：按 `CLI (--workdir)` > `Env (DOTRACK_MIRROR__WORKDIR)` > `Profile (profile.WorkDir)` > `Config (mirror:workDir)` > `Default (~/.dotrack/workspace)` 返回 `ResolvedWorkspaceInfo(Path, Source, IsDefault)`（含原始 `~` 展开）；须同时提供基于 `ICommandContext`（先查 `MirrorSettings.TryGetEnvironmentOverride`，再查 `profile.WorkDir`，再查 `IConfiguration["mirror:workDir"]`，避免环境变量被 `IConfiguration` 误归类为 `"config"`）与纯分层参数重载，便于命令调用与单测隔离；
     - `EnsureReady(ResolvedWorkspaceInfo resolved, string commandName)`：若 `resolved.IsDefault` 且目录不存在则调用 `Directory.CreateDirectory(resolved.Path)`；若由显式 `--workdir` 指定且目录不存在，抛出 `CommandUsageException`（退出码 `2`）；若来自 Env/Profile/Config 且目录不存在，同样抛出含来源说明的 `CommandUsageException`（退出码 `2`）；
     - `DetectHostDirectoryOverlapWarnings(string workspacePath, string? configDirectory, string? dataDirectory)`：规范化后若工作区与 `ConfigDirectory` 或 `DataDirectory` 相同或互为父子目录，返回明确安全告警消息供调用方写 `stderr`；
     - `ApplyWorkspaceSandbox(AgentPolicyConfig basePolicy, string workspacePath, bool restrictToWorkspace, string commandName)`：当 `restrictToWorkspace == true` 时：
       - 若 `basePolicy.AllowedCwds` 为空，则收敛为 `[workspacePath]`；若非空，规范化（含 `~` 展开与符号链接解析）并验证每一项必须位于 `workspacePath` 内（否则抛 `CommandUsageException`，拒绝配置冲突导致的意外放宽）；
       - 若 `basePolicy.AllowedTransferRoots` 非空，同样规范化并校验不得越出 `workspacePath`（为空时由 `EffectiveAllowedTransferRoots` 自动继承收敛后的 `AllowedCwds`）；
       - 若 `basePolicy.DevicePolicies` 中存在自定义覆盖：若 `AllowedCwds` / `AllowedTransferRoots` 为非空数组则校验所有条目均位于 `workspacePath` 内（越界抛 `CommandUsageException`）；若为**空数组（`Count == 0`）须归一化为 `null`**，防止 `ResolveForDevice` 用空列表覆盖基线并静默绕过沙箱；
     - `InspectCleanupCandidates(string workspacePath)` / `CleanStaleUpdateDirectories(string workspacePath, bool dryRun)`：仅扫描并清理 `workspacePath` 一级子目录中名称以 `.dotrack-mirror-update-` 开头且非符号链接的目录（严格 Containment 校验，绝不删除工作区外路径或用户业务文件）。
  3. **远端 `~` 展开与防逃逸**：
     - `AgentExecutionOptions` 增加可选 `UserHomeDirectoryOverride`（便于纯内存单测）；`RemoteProcessExecutor` 在确定 `effectiveWorkDir` 时，若 `open.Cwd` 非空则先经 `MirrorWorkspaceResolver.ExpandUserHome` 展开，再执行 `_options.PolicyEvaluator.Evaluate(...)` 与 `Directory.Exists`；
     - `AgentPolicyEvaluator` 构造函数新增可选 `string? userHomeDirectoryOverride = null`（保持既有双参调用源级兼容）；`IsWithinAllowedCwds` 接入 `ResolvePathWithSymlinks`（与 `IsWithinAllowedTransferRoots` 一致）阻断 `EXEC_OPEN.Cwd` 符号链接逃逸；`EvaluateFileTransfer` 在判断 `Path.IsPathRooted(trimmed)` 前先展开 `~` / `~/` / `~\`（并对 `rawAllowed` 根同步支持 `~` 展开），随后按原有 `Path.GetFullPath` → `ResolvePathWithSymlinks` → `IsWithinAllowedTransferRoots` 严守边界。
  4. **纯内存单测（`MirrorWorkspaceResolverTests.cs`）**：
     - 覆盖默认 `~/.dotrack/workspace` 解析与自动创建、四层优先级、显式 `--workdir` 不存在抛 `CommandUsageException`、`~` / `~/` / `~\` 与 `~otheruser` 边界、与 `ConfigDir`/`DataDir` 重叠告警、`ApplyWorkspaceSandbox`（含 `DevicePolicies` 防绕过与越界冲突拒绝）、`RemoteProcessExecutor` 与 `AgentPolicyEvaluator` 远端 `~` 展开 + 符号链接逃逸拦截，以及 `.dotrack-mirror-update-*` 清理（`dryRun=true/false`、忽略普通目录与符号链接）。
  5. **必跑检查**：
     - `dotnet build Dotrack.Plugins.sln -c Release`（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0`）
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~MirrorWorkspaceResolverTests"`
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`

## Delivery and evidence / 交付与验证证据

- 工作区与基线：`D:/SourceCodes/mywork/dotrack-plugins`，分支 `develop`（基线 `d68937d`）。
- 实际变更与偏差：
  - 新建 `plugins/Dotrack.Plugin.Mirror/Workspace/MirrorWorkspaceResolver.cs`：实现 `~/.dotrack/workspace` 默认路径解析、`cli` > `env`（`DOTRACK_MIRROR__WORKDIR`）> `profile` > `config`（`mirror:workDir`）> `default` 严格优先级链（`ICommandContext` 重载先查 `MirrorSettings.TryGetEnvironmentOverride` 防误归因）、`~`/`~/`/`~\` 展开（拒绝 `~otheruser` 与 `~//` 逃逸）、`EnsureReady` 默认自动建目录与非默认缺失抛 `CommandUsageException`、`DetectHostDirectoryOverlapWarnings` 规范化/符号链接重叠告警、`ApplyWorkspaceSandbox` 越界拒绝与 `DevicePolicies` 空数组/纯空白数组归一化为 `null` 防绕过，以及仅限一级非符号链接 `.dotrack-mirror-update-*` 目录的检查与清理。
  - 更新 `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorConfigurationKeys.cs`：追加 `RestrictToWorkspace = "mirror:restrictToWorkspace"`。
  - 更新 `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorProfileSettingsStore.cs`：追加 `bool? RestrictToWorkspace`。
  - 更新 `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorSettings.cs`：追加 `bool RestrictToWorkspace` 及 `DOTRACK_MIRROR__RESTRICTTOWORKSPACE` > `profile` > `IConfiguration` > `false` 合并。
  - 更新 `plugins/Dotrack.Plugin.Mirror/Agent/RemoteProcessExecutor.cs`：`AgentExecutionOptions` 新增 `internal string? UserHomeDirectoryOverride` 供纯内存单测，在策略校验与 `Directory.Exists` 前对 `open.Cwd` 执行 `MirrorWorkspaceResolver.ExpandUserHome`。
  - 更新 `plugins/Dotrack.Plugin.Mirror/Policy/AgentPolicyEvaluator.cs`：构造函数新增可选 `string? userHomeDirectoryOverride = null`（保持既有双参调用源级兼容）；`EvaluateFileTransfer` 在 `Path.IsPathRooted` 前展开 `~` 并同步支持 `AllowedTransferRoots` 的 `~` 展开；`IsWithinAllowedCwds` 接入 `ResolvePathWithSymlinks` 与 `~` 展开封堵 `EXEC_OPEN.Cwd` 符号链接逃逸。
  - 新建 `tests/Dotrack.Plugin.Mirror.Tests/MirrorWorkspaceResolverTests.cs`：全量纯内存/临时目录隔离单测（13 个用例），覆盖默认解析与自动建目录、四层优先级与 `env` 归因、非默认缺失抛 `CommandUsageException`、`~`/`~otheruser`/`~//` 边界、`RestrictToWorkspace` 配置优先级、宿主目录重叠告警、`ApplyWorkspaceSandbox`（含空数组与纯空白 `DevicePolicies` 归一化防绕过、越界拒绝、符号链接越界拒绝）、`AgentPolicyEvaluator` 远端 `~` 展开与 `AllowedCwds` 符号链接逃逸拦截、`RemoteProcessExecutor` `EXEC_OPEN.Cwd` 远端 `~` 展开时机，以及 `.dotrack-mirror-update-*` 清理（`dryRun=true/false`、忽略用户文件/嵌套目录/符号链接）。
  - 偏差：无；未触碰 `Commands/`、`Service/`、`Shortcuts/`、`MirrorPlugin.cs`、`docs/usage/`、`agent-plugins/`、`docs/verification/`。
- 检查结果：
  1. `dotnet build Dotrack.Plugins.sln -c Release`：`Build succeeded. 0 Warning(s), 0 Error(s)`（`net8.0;net10.0`）。
  2. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~MirrorWorkspaceResolverTests"`：`net8.0` 13/13 通过，`net10.0` 13/13 通过（0 失败，0 跳过）。
  3. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`：`net8.0` 238/238 通过，`net10.0` 238/238 通过（0 失败，0 跳过）。
  4. `git diff --check`：退出码 `0`（无空白/冲突问题）。
- 风险与阻塞：无。
