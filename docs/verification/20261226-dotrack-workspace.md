# Verification / 验证：20261226-dotrack-workspace

最后修改时间: 2026-12-27 08:33:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- **意图与计划基线**：
  - 意图文档：[docs/intent/20261226-dotrack-workspace.md](../intent/20261226-dotrack-workspace.md)（`Accepted`）
  - 实施计划：[docs/plan/20261226-dotrack-workspace.md](../plan/20261226-dotrack-workspace.md)（修订 `r2`，`Accepted`）
  - 工作目录与基线：`D:/SourceCodes/mywork/dotrack-plugins`（分支 `develop`，基线 commit `d68937d` 之上全部未提交变更）
- **子任务交付与集成审查**：
  - **[T01: `workspace-resolver-and-policy-guards`](../task/20261226-dotrack-workspace/T01-workspace-resolver-and-policy-guards.md)**（频道任务 `T2`）：
    - `plugins/Dotrack.Plugin.Mirror/Workspace/MirrorWorkspaceResolver.cs`（新建）：实现默认工作区 `~/.dotrack/workspace` 解析与自动创建、严格分层优先级（`cli` > `env` > `profile` > `config` > `default`；`ICommandContext` 重载先查 `MirrorSettings.TryGetEnvironmentOverride` 防误归因 `config`）、非默认目录缺失抛 `CommandUsageException`（退出码 `2`）、`~`/`~/`/`~\` 展开（拒绝 `~otheruser` 与 `~//` 逃逸）、宿主 `ConfigDirectory`/`DataDirectory` 规范化及符号链接重叠告警、`ApplyWorkspaceSandbox`（收敛 `AllowedCwds` 及回退 `EffectiveAllowedTransferRoots`，越界基线或 `DevicePolicies` 及符号链接逃逸均以退出码 `2` 拒绝，空数组/纯空白 `DevicePolicies` 根列表归一化为 `null` 防静默绕过）以及仅限工作区一级非符号链接 `.dotrack-mirror-update-*` 目录的扫描与清理。
    - `plugins/Dotrack.Plugin.Mirror/Configuration/{MirrorConfigurationKeys,MirrorProfileSettingsStore,MirrorSettings}.cs`：追加 `mirror:restrictToWorkspace` 配置键、Profile 字段与 `DOTRACK_MIRROR__RESTRICTTOWORKSPACE` > `profile` > `IConfiguration` > `false` 合并优先级。
    - `plugins/Dotrack.Plugin.Mirror/Agent/RemoteProcessExecutor.cs` 与 `plugins/Dotrack.Plugin.Mirror/Policy/AgentPolicyEvaluator.cs`：`EXEC_OPEN.Cwd` 与 `FILE_OPEN.RemotePath` 均在规范化、符号链接解析与策略边界校验前执行被控端 `~` 展开；`IsWithinAllowedCwds` 接入 `ResolvePathWithSymlinks` 与 `~` 展开封堵符号链接逃逸；保持既有两参构造源级兼容并提供单测主目录注入钩子。
  - **[T02: `up-service-workspace-cli-and-docs`](../task/20261226-dotrack-workspace/T02-up-service-workspace-cli-and-docs.md)**（频道任务 `T3`）：
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpCommand.cs`：新增 `--workspace-only` 与可选 `MirrorWorkspaceResolver?` 构造参数；在写 Profile 与进入 `if (Background)` 分支**之前**完成 `Resolve` → `EnsureReady` → `MergeCliOverrides` → `ApplyWorkspaceSandbox`（越界冲突立即以退出码 `2` 失败且零副作用）；仅显式传 `--workdir` / `--workspace-only` 时持久化对应 Profile 字段；输出 `[mirror:workspace_overlap]` 告警至 `stderr`；在复用、前台与后台文本/JSON 输出补齐 `workDir` 与 `restrictToWorkspace` 并透传至后台服务选项。
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorServiceCommands.cs`、`Service/AgentServiceModels.cs`、`Service/AgentServiceManager.cs`：`mirror service install` 接入 `MirrorWorkspaceResolver` 与 `--workspace-only`，默认写入 `--workdir ~/.dotrack/workspace` 并透传 `--workspace-only`（消除 Windows `System32` / macOS `/` 落位）。
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorStatusAndDisconnectCommands.cs`：`mirror status` 文本与 JSON 新增 `workspace` 块（`path`、`source`、`exists`、`isDefault`、`restrictToWorkspace`），本机 Agent 存活且运行目录与配置不同时优先反映活跃 `RuntimeState.WorkDir`（`source="runtime"`、`isDefault=false`）。
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorWorkspaceCommand.cs`（新建）：实现 `mirror workspace`（默认等同只读 `show`，零目录创建）、`mirror workspace show` 与 `mirror workspace clean [--dry-run]`，支持 `--output text|json`，重叠告警走 `stderr`（`[mirror:workspace_overlap]`）与单一结构化 JSON `stdout` 严格分离。
    - `plugins/Dotrack.Plugin.Mirror/MirrorPlugin.cs` 与 `Shortcuts/MirrorShortcutManager.cs`：工厂 lambda 单例注册 `MirrorWorkspaceResolver` 及 3 个 `workspace` 命令；`KnownSubcommands` 追加 `"workspace"`。
    - 双语文档与 Agent Skill：同步更新 6 份中英用户手册（命令速查、后台运行与权限管理、命令执行与文件传输）及 3 份 `agent-plugins/dotrack-mirror` Skill 文件。
  - **测试与宿主隔离核对**：
    - 新增 `tests/Dotrack.Plugin.Mirror.Tests/MirrorWorkspaceResolverTests.cs`（13 用例）与 `tests/Dotrack.Plugin.Mirror.Tests/MirrorWorkspaceCommandTests.cs`（7 用例），全部基于临时目录与 fake `IServicePlatformProvider`。
    - 既有测试仅修改 `MultihostJoinTokenControlPlaneTests.cs` 与 `ServiceAndShortcutsTests.cs` 补充 `WorkDir` 或注入隔离 `MirrorWorkspaceResolver`，零断言被删除或弱化。
    - 全量单测、集成测试与 E2E 测试实跑前后，`Test-Path "$HOME/.dotrack/workspace"` 均为 `False`（零污染真实用户主目录）。
- **硬约束核验**：双目标 `net8.0;net10.0`、`<VersionPrefix>` 保持 `0.2.8`、零新增第三方依赖、零宿主内部依赖、全量变更文件经 `git grep` 核实零 `BuildServiceProvider()` 与零静态 `Console.` 调用、零明文私钥/令牌落盘、零私有中继硬编码；`protocol/` 与 `relays/` 零改动。

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | 核验 `MirrorWorkspaceResolver.cs`、`MirrorUpCommand.cs`、`MirrorServiceCommands.cs` 与 `MirrorWorkspaceResolverTests` / `MirrorWorkspaceCommandTests`：缺省自动解析并创建 `~/.dotrack/workspace`（不捕获随机 `Environment.CurrentDirectory`，且默认路径不固化写入 `profile.json`）；严格实现 `cli` > `env`（先查 `MirrorSettings.TryGetEnvironmentOverride` 防被 `IConfiguration` 误归类 `config`）> `profile` > `config` > `default` 及 `~`/`~/`/`~\` 展开；非默认来源目录缺失抛 `CommandUsageException`（退出码 `2`）；与 `ConfigDirectory`/`DataDirectory` 相同、包含或嵌套（含符号链接别名）均向 `stderr` 输出 `[mirror:workspace_overlap]` 告警。 |
| A02 | 通过 | 默认 `restrictToWorkspace=false` 保持 `AgentPolicyConfig` 原样返回（兼容既有显式绝对路径运维）；启用 `--workspace-only` 或 `mirror:restrictToWorkspace=true` / `DOTRACK_MIRROR__RESTRICTTOWORKSPACE=true` 后，`ApplyWorkspaceSandbox` 锁定 `AllowedCwds`（并经 `EffectiveAllowedTransferRoots` 锁定文件传输），越界 `AllowedCwds`/`AllowedTransferRoots`/`DevicePolicies` 与符号链接逃逸均在写 Profile 和安装后台服务前以退出码 `2` 拒绝，空数组/纯空白 `DevicePolicies` 根列表归一化为 `null` 防 `ResolveForDevice` 静默绕过；`mirror up -b` 与 `mirror service install` 经 `AgentServiceManager.BuildAgentArguments` 正确透传 `--workdir` 与 `--workspace-only`。 |
| A03 | 通过 | 核验 `RemoteProcessExecutor.cs`（L430–L435）与 `AgentPolicyEvaluator.cs`（L287–L293、L456–L457、L594–L595、L614–L615）：`EXEC_OPEN.Cwd` 与 `FILE_OPEN.RemotePath` 均在 `Path.IsPathRooted`/`Path.GetFullPath`/`ResolvePathWithSymlinks` 与策略边界检查前展开被控端 `~`/`~/`/`~\`（`~//` 剥离前导分隔符防根重置，`~otheruser` 不展开）；`IsWithinAllowedCwds` 与 `IsWithinAllowedTransferRoots` 均执行 `ResolvePathWithSymlinks` 阻断符号链接逃逸，并经单测实证。 |
| A04 | 通过 | 核验 `MirrorWorkspaceCommand.cs`、`MirrorStatusAndDisconnectCommands.cs`、`MirrorPlugin.cs`、`MirrorShortcutManager.cs` 与 `MirrorWorkspaceCommandTests`：`mirror workspace` 与 `mirror workspace show` 纯只读零写入，支持 `--output text|json` 输出路径、来源、存在性、可用空间、沙箱开关、重叠告警（同步写 `stderr`）与遗留更新目录；`mirror workspace clean [--dry-run]` 仅扫描清理工作区一级非符号链接 `.dotrack-mirror-update-*` 目录并双次校验 containment；`mirror status` 增补 `workspace` 块并优先反映运行中 `RuntimeState.WorkDir`；`KnownSubcommands` 与双平台 `dm` 垫片均含 `"workspace"`；`MirrorPluginRegistrationTests` 验证 DI 全量激活通过。 |
| A05 | 通过 | 6 份中英用户手册与 3 份 `dotrack-mirror` Skill 文档 1:1 对齐实现选项、配置键、JSON 字段与 Bash/正斜杠规范；7 项质量门禁独立实跑全部达标（详见下表；宿主全局 Codex 过期 `conflua-local` marketplace 异常已如实记录，仓内 5 份派生清单含 Codex 均验证零漂移）。 |

## Check results / 检查结果

| 门禁 | 命令或检查 | 实际结果 |
| --- | --- | --- |
| 1 | `dotnet build Dotrack.Plugins.sln -c Release` | **PASS**（`0 Warning(s), 0 Error(s)`，双目标 `net8.0;net10.0`，耗时 `1.84s`） |
| 2 | `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"` | **PASS**（`net8.0` `245/245`、`net10.0` `245/245`，`0 Failed / 0 Skipped`，各耗时 `1s`） |
| 3a | `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"` | **PASS**（`net8.0` `14/14`、`net10.0` `14/14`，`0 Failed / 0 Skipped`，各耗时 `4s`） |
| 3b | `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -c Release --no-build`（配合本机匹配版本的 `Dotrack.Host 0.0.4` 与新打包 `dotrack-plugin-mirror.0.2.8.nupkg`） | **PASS**（`net8.0` `18/18` 耗时 `2m 24s`，`net10.0` `18/18` 耗时 `2m 15s`，`0 Failed / 0 Skipped`；注：无环境变量直跑时 `MirrorE2EFixture` 默认命中旁侧 `../dotrack/src/Dotrack.Host/bin/Release/*/Dotrack.Host.dll` 残留的旧 `0.0.3` 产物导致 `0.0.4` 插件加载降级，指定 `DOTRACK_HOST_DLL` 指向本机全局工具 `0.0.4` 的对应 TFM `Dotrack.Host.dll` 后双 TFM 18/18 全绿） |
| 4 | `scripts/pack-plugins.sh --output ./artifacts/packages`（Git Bash 执行） | **PASS**（退出码 `0`；生成 `dotrack-plugin-mirror.0.2.8.nupkg`，大小 `6,654,540` 字节，SHA-256 `6862c21aca3216628fa55ab8b8746023e5213fab0c3963cd385c62df9a26e52e`；验证后已清理 `./artifacts/packages`；注：Windows 默认 PATH 中的 `bash` 指向 WSL 无 `dotnet`，需由 Git Bash 执行） |
| 5 | `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)` | **PASS**（`go vet` 退出码 `0`，`go test` 退出码 `0`，全部 6 个包 `ok`） |
| 6 | `python scripts/agent.py check` + `python scripts/agent.py check --claude --grok --agy` + 仓内 Codex 派生清单零漂移核验 | **仓内零漂移 / PASS**（默认 `python scripts/agent.py check` 退出码 `1`，仅因宿主全局 Codex 配置残留指向已删临时目录的无关过期 marketplace `conflua-local`，严守纪律未触碰宿主全局配置；`python scripts/agent.py check --claude --grok --agy` 退出码 `0`；实跑 `scripts/agent.py` `check_derived_drift(manifest)` 校验全部 5 份仓内派生清单——含 Codex `.agents/plugins/marketplace.json` 与 `agent-plugins/dotrack-mirror/.codex-plugin/plugin.json`——**0 漂移**） |
| 7 | 变更与新建文档相对 Markdown 链接校验 + `git diff --check` + 真实 `~/.dotrack/workspace` 隔离检查 | **PASS**（全部 14 份变更/新建 SpecFlow、双语手册与 Skill 文档相对链接 **0 断链**；`git diff --check` 退出码 `0`；`Test-Path "$HOME/.dotrack/workspace"` 在全量测试前后均为 `False`） |

## Risks and conclusion / 风险与结论

- **验收结论**：`20261226-dotrack-workspace`（阶段 1：`T01` + `T02`）经真实 `git diff` 逐行审查与全量 7 项质量门禁独立实跑，全面达成 **`A01`–`A05`** 且严格遵守全部 `AGENTS.md` 硬性架构红线，**正式验收通过**。当前工作区保持未提交状态（未执行 `git commit` / `git tag` / `git push`），可按流程收口并等待用户确认提交。
- **环境说明（非代码缺陷）**：
  1. **宿主全局 Codex 过期 marketplace**：本机全局 Codex 存在与本仓无关的过期 `conflua-local` 记录，导致无参 `python scripts/agent.py check` 在调用 `codex plugin marketplace list --json` 时退出码 `1`；仓内 `agent.json` 与四端派生清单已验证 0 漂移，如需本机默认全四端命令返回 `0`，可由宿主环境或人工清理 `codex plugin marketplace remove 'conflua-local' --json`。
  2. **旁侧 `../dotrack` Release 缓存版本**：本机 `../dotrack/src/Dotrack.Host/bin/Release/*/Dotrack.Host.dll` 仍为旧 `0.0.3` 构建产物，本地无参跑 E2E 时会优先命中该旧产物；通过 `DOTRACK_HOST_DLL` 指向匹配版本 `0.0.4`（或重编 `../dotrack` Release）后双 TFM 18/18 全量通过。
  3. **Go 中继 `-race`**：本机 Windows 默认 `CGO_ENABLED=0` 仅实跑 `go vet` 与 `go test -count=1 ./...`（本轮未修改任何 Go 代码），CI Linux 作业将覆盖 `-race`。
