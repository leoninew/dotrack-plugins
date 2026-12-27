# Intent / 意图：20261226-dotrack-workspace

最后修改时间: 2026-12-26 21:05:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **背景**：
  - 当前 `Dotrack.Plugin.Mirror` 被控端在未显式传入 `--workdir` 时缺少稳定、跨平台一致的默认工作区：
    - `MirrorUpCommand` 仅检查命令行 `--workdir` 与 profile 缓存，**遗漏了 `MirrorSettings.WorkDir`（`mirror:workDir` / `DOTRACK_MIRROR__WORKDIR`）**，并在缺省时直接捕获当前终端目录 `Environment.CurrentDirectory`（如 `C:\Users\Administrator` 或临时解压目录）；一旦原临时目录被删除，后台服务重启将因 `Working directory does not exist` 失败。
    - `MirrorServiceInstallCommand`（`mirror service install`）在未配置 `WorkDir` 时不传递工作目录，导致 Windows 计划任务默认落在 `C:\Windows\System32`、macOS LaunchAgent 落在只读 `/`、Linux `systemd --user` 落在 `~`，使得相对路径 `mirror push/pull/cp`、未传 `--cwd` 的 `mirror exec` 以及远端自动更新中转目录 `.dotrack-mirror-update-<id>` 落位不可控，甚至因无写权限失败。
  - 与此同时，`Dotrack` 宿主数据目录目前按 OS 分散在 `%LOCALAPPDATA%/dotrack`、`~/Library/Application Support/dotrack` 与 `~/.config|~/.local/share|~/.cache/dotrack`，可执行文件与快捷方式也未统一收敛。
- **总目标（路径 C：分阶段平滑演进）**：
  - **阶段 1（本轮聚焦，单仓 `dotrack-plugins`、零破坏）**：将 **`~/.dotrack/workspace`** 确立为 Mirror 跨平台默认业务工作区（天然与未来 `~/.dotrack/{config,data,cache,bin}` 物理隔离，严守安全红线），打通 `mirror:workDir` 配置优先级链、自动建目录、后台服务默认工作目录、远端 `~` 路径展开、可选一键 `--workspace-only` 工作区沙箱护栏，以及 `dotrack mirror workspace` 查看/清理命令与双语文档/Skill 同步。
  - **阶段 2（后续跨仓规划，联动 `../dotrack` 宿主仓 `0.0.5+`）**：将 `Dotrack` 宿主默认根与二进制目录收敛至 `~/.dotrack/{config,data,cache,bin}`，并配套旧 OS 目录自动兼容/迁移及 `CrossPlatformSecretStore` 旧 `ConfigDir` Keyring 哈希回读保护；阶段 1 的 `~/.dotrack/workspace` 布局直接对齐终态，进入阶段 2 无需二次搬迁。

## Scope / 范围

- **阶段 1 纳入范围（`dotrack-plugins` 本仓）**：
  - **统一工作区解析与初始化（`MirrorWorkspaceResolver`）**：
    - 优先级：`--workdir`（CLI） > `DOTRACK_MIRROR__WORKDIR`（环境变量） > `profile.WorkDir` / `mirror:workDir`（用户配置） > **默认 `~/.dotrack/workspace`**；
    - 支持 `~` / `~/` / `~\` 跨平台展开（仅展开当前用户主目录，不展开 `~otheruser`）；
    - 使用默认 `~/.dotrack/workspace` 且目录尚不存在时自动创建；显式传入 `--workdir` 若不存在仍按既有契约报 `CommandUsageException`（退出码 `2`）；
    - 检测工作区路径是否与宿主 `ConfigDirectory` / `DataDirectory` 重叠或互为父子目录，存在重叠时向 `stderr` 输出明确安全告警（绝不静默放任私钥/配置暴露）。
  - **工作区边界与沙箱护栏**：
    - 默认保持向后兼容：**开放显式绝对路径**（工作区作为默认 `cwd` 与相对路径基准，不阻断既有运维命令）；
    - 新增配置键 `mirror:restrictToWorkspace`（支持 `DOTRACK_MIRROR__RESTRICTTOWORKSPACE` 与 profile 持久化）及 CLI 开关 `--workspace-only`（覆盖 `mirror up`、`mirror up -b`、`mirror service install`），开启后自动将有效工作区收敛为 `AllowedCwds` 与 `AllowedTransferRoots`（若同时传入工作区外的 `--allow-cwd` 或策略根则以用法错误明确拒绝，防止静默逃逸）。
  - **远端 `~` 路径展开（被控端侧）**：
    - 在 `RemoteProcessExecutor`（`EXEC_OPEN.Cwd`）与 `AgentPolicyEvaluator.EvaluateFileTransfer`（`FILE_OPEN.RemotePath`）中支持按被控机当前用户主目录展开 `~` / `~/` / `~\`；
    - 展开必须发生在 `Path.GetFullPath` / `ResolvePathWithSymlinks` 与 `AllowedCwds` / `AllowedTransferRoots` 策略校验**之前**，严防路径穿越与符号链接逃逸绕过。
  - **命令、服务与快捷方式联动**：
    - `mirror up`（含 `-b`）与 `mirror service install` 统一接入 `MirrorWorkspaceResolver` 与 `--workspace-only`，输出补充 `workDir` 与 `restrictToWorkspace`；
    - `mirror status`（文本 & JSON）展示解析后的工作区路径、来源（`env`/`profile`/`config`/`default`）、存在状态与沙箱开关；
    - 新增 `dotrack mirror workspace`（默认等同 `show`）与 `dotrack mirror workspace clean [--dry-run]`，支持 `--output text|json`，展示工作区路径、所在盘可用空间、沙箱配置及遗留 `.dotrack-mirror-update-*` 中转目录并支持安全清理；
    - `MirrorShortcutManager.KnownSubcommands` 追加 `"workspace"`。
  - **测试、双语文档与 Agent Skill 同步**：纯内存单测（遵循 `testing-policy` 五不做红线，注入 `IServicePlatformProvider` 绝不污染宿主真实 `~`）、更新中文/英文使用手册与 `agent-plugins/dotrack-mirror` Skill 并通过 `python scripts/agent.py check`。
- **明确不纳入阶段 1 的边界**：
  - 不修改 `../dotrack` 宿主仓的 `HostPathsResolver`、`CrossPlatformSecretStore` 或宿主默认 `config`/`data`/`cache`/`bin` 路径（留待阶段 2 独立规划与跨仓发布）；
  - 不改变 `mirror-v1` 二进制帧协议与 Go 中继代码；
  - 不修改现有 `0.2.8` 版本号（待 `0.2.8` Release 完成后，在实施阶段再按节奏推进）；
  - 未获用户明确指令前不进入实施、不改生产代码、不执行 `git commit` / `git tag` / `git push`。

## Acceptance criteria / 验收标准

- **A01（默认工作区与四层优先级）**：未显式传入 `--workdir` 且未配置 `mirror:workDir` / `DOTRACK_MIRROR__WORKDIR` / profile `WorkDir` 时，`mirror up`、`mirror up -b` 与 `mirror service install` 均自动解析并创建 `~/.dotrack/workspace` 作为有效 `WorkDir`（不再捕获随机 `Environment.CurrentDirectory`，也不再让 Windows/macOS 服务落入 `System32` 或 `/`）；四层优先级（CLI > Env > Profile > Config > Default）及 `~` 展开全部经单测实证；显式 `--workdir` 指向不存在目录仍返回退出码 `2`；工作区与 `ConfigDir`/`DataDir` 重叠时输出 `stderr` 安全告警。
- **A02（可选工作区沙箱护栏）**：默认模式保持向后兼容，显式绝对路径 `exec --cwd` / `push` / `pull` 正常放行；启用 `--workspace-only` 或 `mirror:restrictToWorkspace=true` 后，有效 `AllowedCwds` 与 `AllowedTransferRoots` 自动锁定在工作区目录内，工作区外 `cwd`、文件读写与符号链接逃逸均被 `AgentPolicyEvaluator` 以 `policy_denied` / `path_denied` 拦截；`mirror up -b` 与 `mirror service install` 生成的后台服务定义正确透传 `--workdir` 与 `--workspace-only`。
- **A03（被控端远端 `~` 路径展开与安全校验）**：`EXEC_OPEN.Cwd` 与 `FILE_OPEN.RemotePath` 传入 `~`、`~/sub`、`~\sub` 时按被控端真实用户主目录展开后再进入符号链接解析与策略校验，受 `AllowedCwds` / `AllowedTransferRoots` 与 `--workspace-only` 严格约束；`~otheruser/path` 不做跨用户展开。
- **A04（`mirror workspace`、`mirror status` 与快捷方式契约）**：`dotrack mirror workspace`（`show`）与 `dotrack mirror workspace clean [--dry-run]` 完整支持 `--output text|json`，准确统计并仅清理工作区内以 `.dotrack-mirror-update-` 开头的遗留中转目录（零越界删除、零误删用户文件）；`mirror status` 文本与 JSON 增补工作区信息；`MirrorShortcutManager.KnownSubcommands` 包含 `"workspace"`；`stdout` 业务输出与 `stderr` 告警严格分离。
- **A05（双语文档、Skill 与全量质量门禁）**：双语命令速查、后台运行与权限管理、命令执行与文件传输及 `dotrack-mirror` Skill 1:1 同步；`dotnet build Dotrack.Plugins.sln -c Release`（`net8.0;net10.0`）`0 Warning(s), 0 Error(s)`，全量非集成与集成测试通过，`scripts/pack-plugins.sh` 打包通过，Go 中继测试通过，`python scripts/agent.py check` 零漂移，Markdown 相对链接与 `git diff --check` 全绿。

## Workload and decomposition / 工作量与拆分

- **拆分依据**：阶段 1 覆盖“核心工作区解析/策略引擎”与“CLI 命令/服务/快捷方式/文档装配”两个清晰边界，按串行两阶段子任务拆分并配独立验收，确保职责单一、可写文件零重叠、diff 易审查：
  1. **`T01`（`workspace-resolver-and-policy-guards`）**：核心 `MirrorWorkspaceResolver`、配置键扩展、远端 `~` 展开、沙箱策略合成与核心纯内存单测（对应 `A01`、`A02`、`A03`）。
  2. **`T02`（`up-service-workspace-cli-and-docs`）**：`up`/`service`/`status`/`workspace` 命令与 DI 装配、`dm` 快捷方式、命令级单测及双语用户手册与 Skill 同步（对应 `A01`、`A02`、`A04`、`A05`）。
  3. **独立验收**：全量 diff 审查与 7 项质量门禁实跑，沉淀 `docs/verification/20261226-dotrack-workspace.md`。

## Questions and decisions / 未决问题与决定

| 决策项 | 裁定结果 | 依据与影响 |
| --- | --- | --- |
| Q1：实施范围 | **路径 C（分阶段演进）**：阶段 1 仅在 `dotrack-plugins` 零破坏落地 Mirror 工作区；阶段 2 后续再联动 `../dotrack` 收敛宿主 `config/data/cache/bin` | 避免影响当前 `0.2.8` Release 节奏与老用户密钥/在线服务，同时目录结构直接对齐终态 |
| Q2：工作区路径 | **`~/.dotrack/workspace`**（而非 `~/.dotrack` 根） | 物理隔离远端业务目录与未来 `~/.dotrack/{config,data,cache,bin}`，守住私钥、信任表与二进制安全红线 |
| Q3：默认边界策略 | **默认开放绝对路径 + 提供 `--workspace-only` / `mirror:restrictToWorkspace` 沙箱开关** | 兼顾已有运维命令向后兼容与一键收口工作区沙箱的安全需求 |

- **未决问题**：无（全部 3 项关键决策已获用户拍板）。

## Risks and review / 风险与审查记录

- **授权来源**：Conflua 频道 `0SN6XTRKC07TZ`，用户消息 `messageSeq: 47`（发起评估）→ `messageSeq: 48`（产品评估与三路径对比）→ `messageSeq: 49`（用户确认采纳全部建议，先完成 `0.2.8` Release，以 `/flow` 文档落实并等待实施指令）。
- **主要风险与缓解**：
  - **已运行老主机 profile 仍存有旧 `workDir`**：阶段 1 尊重已持久化的 `profile.WorkDir` 以防意外改动老环境，并在 `mirror status` / `mirror workspace` 明确展示工作区来源与切换方式（`--workdir ~/.dotrack/workspace` 或清除旧配置）。
  - **测试污染真实用户目录**：所有单测必须注入 fake `IServicePlatformProvider` 指向临时目录，严禁读写真实 `~/.dotrack`。
  - **阶段 2 跨仓衔接风险（预备记录）**：未来推进 `../dotrack` 宿主默认 `HOME` 切换至 `~/.dotrack` 时，须在 `HostPathsResolver` 内置旧 OS 目录探测兼容，在 `CrossPlatformSecretStore` 保留旧 `ConfigDir` Keyring 哈希回读，并在 `RemoteUpdateOrchestrator` 补充 `~/.dotrack/data/mirror/update-state.json` 候选路径。
