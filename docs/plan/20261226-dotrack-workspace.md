# Plan / 计划：20261226-dotrack-workspace

最后修改时间: 2026-12-27 08:12:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[20261226-dotrack-workspace.md](../intent/20261226-dotrack-workspace.md)（`Accepted`）
- 裁定路线：**路径 C（分阶段平滑演进）**——本计划聚焦**阶段 1（`dotrack-plugins` 单仓零破坏落地 `~/.dotrack/workspace`）**，并在架构设计中完整预留**阶段 2（联动 `../dotrack` 宿主仓收敛 `~/.dotrack/{config,data,cache,bin}`）**的平滑衔接接口。
- 覆盖验收标准：**`A01`、`A02`、`A03`、`A04`、`A05`**。

## Technical decisions / 技术设计与决策

### 1. 目录拓扑与安全隔离红线

面向终态的 `~/.dotrack` 单根拓扑（阶段 1 仅创建和使用 `workspace/`，其余目录保留给阶段 2 宿主收敛，互不冲突）：

```text
~/.dotrack/
  ├── workspace/   # [阶段 1 立即启用] Mirror 跨平台默认业务工作区（自动创建）
  ├── bin/         # [阶段 2 预留] dotrack(.exe)、dm(.cmd)、alias shims
  ├── config/      # [阶段 2 预留] config.json、profiles/、secrets/
  ├── data/        # [阶段 2 预留] plugins/、mirror/{logs,service,update,jobs,...}
  └── cache/       # [阶段 2 预留] 下载与包缓存
```

- **安全红线**：业务工作区（`~/.dotrack/workspace`）与宿主配置/密钥/运行态物理分层隔离。若用户显式将工作区配置为与 `context.Paths.ConfigDirectory` 或 `context.Paths.DataDirectory` 重叠（相同或互为父子目录），`MirrorWorkspaceResolver` 必须产生明确安全告警并通过 `stderr` 输出。

### 2. 核心组件与契约设计

1. **`MirrorWorkspaceResolver`（`plugins/Dotrack.Plugin.Mirror/Workspace/MirrorWorkspaceResolver.cs`）**：
   - 依赖注入 `IServicePlatformProvider`（单例注册，不调用 `BuildServiceProvider()`，支持纯内存单测注入假 `UserHomeDirectory`）。
   - **默认工作区**：`Path.GetFullPath(Path.Combine(platformProvider.UserHomeDirectory, ".dotrack", "workspace"))`。
   - **四层解析优先级**：
     1. CLI 显式 `--workdir`（来源 `"cli"`）；
     2. 环境变量 `DOTRACK_MIRROR__WORKDIR`（来源 `"env"`）；
     3. 当前 Profile 持久化 `profile.WorkDir`（来源 `"profile"`）；
     4. 宿主分层配置 `IConfiguration["mirror:workDir"]`（来源 `"config"`）；
     5. 默认工作区 `~/.dotrack/workspace`（来源 `"default"`，`IsDefault = true`）。
   - **路径展开与目录初始化**：
     - 仅展开 `"~"`、`"~/..."`、`"~\..."` 至当前用户主目录；绝不展开 `~otheruser/...`。
     - 当 `IsDefault == true` 且目录不存在时自动 `Directory.CreateDirectory`；当由用户显式 `--workdir` 指定且目录不存在时仍抛 `CommandUsageException`（退出码 `2`）。
   - **工作区沙箱合成（`--workspace-only` / `mirror:restrictToWorkspace`）**：
     - 默认 `false`（向后兼容，开放显式绝对路径）；
     - 开启后，将工作区收敛进 `AgentPolicyConfig.AllowedCwds`（并经 `EffectiveAllowedTransferRoots` 自动约束文件传输）；
     - 若策略文件或命令行同时指定了位于工作区之外的 `--allow-cwd` / `AllowedTransferRoots` / `DevicePolicies` 路径，立即以 `CommandUsageException` 拒绝配置冲突，防止单设备或策略覆盖静默逃逸沙箱。
   - **遗留更新中转目录清理**：
     - 仅识别并清理工作区一级子目录中名称以 `.dotrack-mirror-update-` 开头且非符号链接的目录，执行严格父目录前缀 containment 校验，绝不误删用户文件或跨目录删除。

2. **配置模型扩展**：
   - `MirrorConfigurationKeys.cs`：新增 `RestrictToWorkspace = "mirror:restrictToWorkspace"`；
   - `MirrorProfileSettingsStore.cs`：`MirrorProfileSettings` 新增 `bool? RestrictToWorkspace`；
   - `MirrorSettings.cs`：新增 `bool RestrictToWorkspace`（按 `DOTRACK_MIRROR__RESTRICTTOWORKSPACE` > profile > `IConfiguration` > `false` 合并）；
   - 同步修补 `MirrorUpCommand.cs` 此前未读取 `settings.WorkDir` 的缺口。

3. **被控端远端 `~` 路径展开**：
   - `RemoteProcessExecutor.cs`：当 `EXEC_OPEN.Cwd` 非空时先经 `MirrorWorkspaceResolver.ExpandUserHome` 按被控机当前用户主目录展开，再交由 `AgentPolicyEvaluator.Evaluate` 校验与 `Directory.Exists` 检查；
   - `AgentPolicyEvaluator.cs`：`EvaluateFileTransfer` 对 `open.RemotePath` 在 `Path.IsPathRooted` / `Path.GetFullPath` / `ResolvePathWithSymlinks` 与 `IsWithinAllowedTransferRoots` 之前执行 `ExpandUserHome`，保证任何 `~/...` 路径都接受同等符号链接与根边界审查。

4. **命令、后台服务与快捷方式装配**：
   - **`mirror up` / `mirror up -b`**（`MirrorUpCommand.cs`）：接入 `MirrorWorkspaceResolver`；新增 `--workspace-only`（合并 `settings.RestrictToWorkspace`，持久化至 profile 并在 `-b` 时透传给后台服务）；在文本与 JSON 输出中补充 `workDir` 与 `restrictToWorkspace`；仅在显式传 `--workdir` 时覆盖 profile 持久化（避免无参运行把默认路径锁死或覆盖用户已有 profile 习惯——注：若 profile 原本为空，不强制固化默认路径，保持未来可平滑响应配置变更）。
   - **`mirror service install`**（`MirrorServiceCommands.cs` + `AgentServiceManager.cs` + `AgentServiceModels.cs`）：接入 `MirrorWorkspaceResolver`，默认将 `~/.dotrack/workspace` 写入服务启动参数 `--workdir`（彻底消除 Windows `System32` / macOS `/` 问题）；新增 `--workspace-only` 并经 `AgentServiceInstallOptions.RestrictToWorkspace` 透传 `--workspace-only` 至生成的服务定义。
   - **`mirror status`**（`MirrorStatusAndDisconnectCommands.cs` + `ControlPlaneModels.cs`）：文本与 JSON 输出增加 `Workspace` 块（`path`、`source`、`exists`、`isDefault`、`restrictToWorkspace`），并在活跃 Agent 状态下优先反映运行中的 `WorkDir`。
   - **`mirror workspace`**（新建 `Commands/MirrorWorkspaceCommand.cs`）：
     - `dotrack mirror workspace` / `dotrack mirror workspace show`：输出当前解析工作区路径、来源、是否存在、所在盘可用字节数、沙箱开关、与宿主配置/数据目录是否重叠及工作区内遗留 `.dotrack-mirror-update-*` 目录清单；
     - `dotrack mirror workspace clean [--dry-run]`：清理工作区内遗留 `.dotrack-mirror-update-*` 目录并汇报删除数量与释放字节数；
     - 完整支持 `--output text|json`，警告仅走 `stderr`。
   - **快捷方式与 DI**（`MirrorPlugin.cs`、`MirrorShortcutManager.cs`）：`MirrorPlugin.Configure` 以工厂 lambda 注册 `MirrorWorkspaceResolver`、`MirrorWorkspaceCommand`、`MirrorWorkspaceShowCommand`、`MirrorWorkspaceCleanCommand`；`MirrorShortcutManager.KnownSubcommands` 追加 `"workspace"`。
   - **构造函数兼容**：在既有命令构造函数（`MirrorUpCommand`、`MirrorServiceInstallCommand`、`MirrorStatusCommand`）中新增可选参数 `MirrorWorkspaceResolver? workspaceResolver = null`（DI 通过工厂显式传入，未传时默认回退），保障既有全部单测源码零破坏。

5. **阶段 2 跨仓演进预留（仅备忘，不在阶段 1 实施）**：
   - 后续联动 `../dotrack`（宿主 `0.0.5+`）：
     - `HostPathsResolver.cs`：优先级 `Explicit` > `DOTRACK_HOME` > 旧 OS 目录存在性探测兼容（保留或提示迁移） > 默认 `~/.dotrack/{config,data,cache}`；
     - `CrossPlatformSecretStore.cs`：保留旧 `ConfigDir` 哈希 Keyring 回读兼容，防止升级后 macOS/Linux Keychain 密钥丢失；
     - `install.sh` / `install.ps1` 与 `MirrorShortcutManager`：统一二进制与 `dm` 至 `~/.dotrack/bin`；
     - `RemoteUpdateOrchestrator.cs`：远端回读 `update-state.json` 候选路径追加 `~/.dotrack/data/mirror/update-state.json`。

## Implementation steps / 实施步骤

1. **前置门禁（已满足）**：`0.2.8` Release 已完成（`develop` 基线 `d68937d`），用户于频道 `0SNCT0Y9R07JJ` `messageSeq: 2` 授权进入阶段 1 实施；本计划与 `T01`/`T02` 状态已转为 `Accepted`。
2. **执行 `T01`（核心底座与策略护栏）**：实现 `MirrorWorkspaceResolver`、配置键扩展、`RemoteProcessExecutor` & `AgentPolicyEvaluator` 远端 `~` 展开与符号链接/沙箱护栏、纯内存单测 `MirrorWorkspaceResolverTests.cs`，并通过编译与单测门禁。
3. **执行 `T02`（CLI/服务/快捷方式与文档同步）**：完成 `up`/`service`/`status`/`workspace` 命令装配、`MirrorPlugin` DI 注册、`dm` 快捷方式更新、命令单测 `MirrorWorkspaceCommandTests.cs` 与双语使用手册及 `dotrack-mirror` Skill 同步，并通过编译、单测、`agent.py check` 与链接检查。
4. **独立验收与沉淀**：按需拉起 `@验收`（AGY + Gemini Neon / high）执行真实 diff 审查与全量 7 项质量门禁实跑，沉淀 `docs/verification/20261226-dotrack-workspace.md`。

## Tasks and dependencies / 任务拆解与依赖

- **方案修订与授权依据**：修订 `r2`，工作目录 `D:/SourceCodes/mywork/dotrack-plugins`（分支 `develop`，基线 `d68937d`），授权来源 Conflua 频道 `0SNCT0Y9R07JJ` 消息 `messageSeq: 2`（用户确认方向并授权推进阶段 1 兑现，拉起 AGY + Gemini Helium 开发与 AGY + Gemini Neon 验收）。

| ID | 频道任务 | 任务文档 | 直接前置依赖 | 预期交付与验收归属 |
| --- | --- | --- | --- | --- |
| T01 | `T2` | [T01-workspace-resolver-and-policy-guards.md](../task/20261226-dotrack-workspace/T01-workspace-resolver-and-policy-guards.md) | 无 | `MirrorWorkspaceResolver`、`mirror:restrictToWorkspace`、远端 `~` 展开、沙箱合成与核心单测（`A01`、`A02`、`A03`） |
| T02 | `T3` | [T02-up-service-workspace-cli-and-docs.md](../task/20261226-dotrack-workspace/T02-up-service-workspace-cli-and-docs.md) | `T01`（`T2`） | `up`/`service`/`status`/`workspace` 命令、DI、`dm` 快捷方式、单测与双语文档/Skill（`A01`、`A02`、`A04`、`A05`） |
| Verify | `T4` | 待验收沉淀 `docs/verification/20261226-dotrack-workspace.md` | `T02`（`T3`） | 独立 Diff 审查与全量 7 项质量门禁验收（`A01`–`A05`） |

- **集成顺序与责任**：`T1`（父任务，主责 `@产品`）协调串行推进 `T2`（`T01`，`@开发`） → 主责审查 diff → `T3`（`T02`，`@开发`） → 主责审查 diff → `T4`（独立验收 `@验收`）。`T01` 与 `T02` 可写文件边界零重叠。

## Checks and review / 检查与审查记录

- **全量必跑质量门禁**：
  1. `dotnet build Dotrack.Plugins.sln -c Release`（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0`）
  2. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`
  3. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"`
  4. `scripts/pack-plugins.sh --output ./artifacts/packages`（Git Bash 执行，验证后清理临时产物）
  5. `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)`
  6. `python scripts/agent.py check`（退出码 `0`，零漂移）
  7. 变更文档相对 Markdown 链接校验（0 断链）+ `git diff --check`（退出码 `0`）
- **风险与回退**：
  - 所有变更局限于 `dotrack-plugins` 单仓，不改变协议与既有宿主目录；如遇异常可安全 `git revert`，不影响现有已上线节点的配置与密钥。
- **审查记录**：`2026-12-26` 方案初版完成建档；`2026-12-27` 获用户授权（频道 `0SNCT0Y9R07JJ` `messageSeq: 2`）转为 `Accepted` 并进入阶段 1 实施。
