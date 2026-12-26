# Task / 子任务 T03：remote-update-orchestrator

最后修改时间: 2026-12-26 19:33:00

## Review status / 审查状态

Accepted

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 总意图：`docs/intent/20261225-mirror-update.md`（`Accepted`）
  - 总计划：`docs/plan/20261225-mirror-update.md`（`Accepted`，修订 `r3`）
  - 对应阶段：第二阶段（远端单机与批量升级编排 + 远端 CLI/文档/Skill 完整收口）
- **交付目标与验收**：
  - 实现控制机远端单机（`-t <alias|agentId>`）与批量主机（`--all [--tag] [--dry-run] [--concurrency]`）升级编排器 `RemoteUpdateOrchestrator`、静默传输层 `RemoteUpdateTransport`、旧版远端脱钩脚本生成器 `LegacyRemoteUpdateScriptBuilder`，并完成 `MirrorUpdateCommand` 远端参数装配、双语文档与 `dotrack-mirror` Skill 同步，对应验收标准 **`A05`**、**`A06`（全量）**、**`A07`**。
- **可写范围与前置依赖**：
  - 直接前置依赖：第一阶段（已于 `b9a6cf5` 验收提交：`T01`、`T02`、`T04-P1`）。
  - 可写生产文件边界：
    - `plugins/Dotrack.Plugin.Mirror/Update/MirrorUpdateModels.cs`（追加远端编排请求/结果/探测/汇总模型，保持第一阶段契约向后兼容）
    - `plugins/Dotrack.Plugin.Mirror/Protocol/MirrorErrorCodes.cs`（按需追加 `update_verify_timeout` 等远端编排错误码常量，不改动既有常量）
    - `plugins/Dotrack.Plugin.Mirror/Update/RemoteUpdateTransport.cs`（新建：`IRemoteUpdateTransport` 及基于 `BufferedCommandContext` 静默包装 `MirrorPingService`/`MirrorExecRunner`/`MirrorFileTransferRunner` 的默认实现，含 `e2ee_required` 自动加密重试）
    - `plugins/Dotrack.Plugin.Mirror/Update/LegacyRemoteUpdateScriptBuilder.cs`（新建：面向无 `mirror update` 子命令的旧版远端 Agent，生成与 `MirrorSelfUpdater` 同等级防线的 Windows/macOS/Linux 外部脱钩自升级脚本与 XML）
    - `plugins/Dotrack.Plugin.Mirror/Update/RemoteUpdateOrchestrator.cs`（新建：`IRemoteUpdateOrchestrator` 与默认实现：目标解析与并发限流、远端零 `--shell` 轻量探测、同版本跳过/`--dry-run`/`--check`、远端直拉与控制机跨 RID `SkipPrecheck=true` 下载 + 相对路径 `mirror push --overwrite` 回退、新旧远端调度、升级后 `generation` 递增轮询与 `doctor` 复核及临时目录清理）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpdateCommand.cs`（补齐 `-t|--target`、`--all`、`--tag`、`--dry-run`、`--concurrency`、`-r|--relay`、`--verify-timeout` 及完整互斥校验与多机 `text`/`json` 输出）
    - `plugins/Dotrack.Plugin.Mirror/MirrorPlugin.cs`（注册 `IRemoteUpdateTransport`、`IRemoteUpdateOrchestrator`）
  - 可写测试与文档文件边界：
    - `tests/Dotrack.Plugin.Mirror.Tests/RemoteUpdateOrchestratorTests.cs`（新建：纯内存单元测试，零真实网络端口与子进程）
    - `tests/Dotrack.Plugin.Mirror.Tests/MirrorUpdateCommandTests.cs`（补充远端参数互斥、`-t`/`--all`/`--dry-run`/`--check` 远端模式 JSON 契约与退出码单测）
    - `docs/guides/mirror-update-guide.md` 与 `docs/guides/mirror-update-guide.zh-CN.md`
    - `docs/usage/en/dotrack-plugin-mirror/install-and-upgrade.md` 与 `docs/usage/zh-CN/dotrack-plugin-mirror/安装与升级.md`
    - `docs/usage/en/dotrack-plugin-mirror/command-reference.md` 与 `docs/usage/zh-CN/dotrack-plugin-mirror/命令速查.md`
    - `agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md` 及 `references/reference.{md,zh-CN.md}`
    - `docs/verification/20261225-mirror-update.md`（验收阶段更新补充第二阶段 `A05` 与全量门禁证据）
  - 共享约束：不得阻塞于单个离线主机导致整批失败（`--all` 下离线记 `skipped_offline`，`-t` 显式单机离线记 `failed`）；中继分发并发度默认 `2`（范围 `1–8`）；控制机跨 RID 下载必须传 `SkipPrecheck = true`；远端推送使用相对工作目录临时路径 `.dotrack-mirror-update-<updateId>/<file>` 以兼容 `allowedTransferRoots`；对 `policy_denied` / `path_denied` 给出清晰可操作诊断；严禁硬编码私服地址或泄露密钥。
- **实施步骤与检查入口**：
  1. 实现目标解析与预检：
     - `-t <selector>` 解析单机，`--all` 结合可选 `--tag` 从 `IClientControlPlane.ListHosts` 读取清册并先并发 `ProbeHostsAsync` 筛选在线目标（离线主机在结果中明确标为 `skipped_offline` 或按策略报告，不阻塞在线主机）。
     - 在每台在线主机上单次远程探测：OS/Arch（映射 RID）、当前宿主版本、当前插件版本、安装形态（`[bundled]` / `[enabled]`）、服务托管态、升级前 `generation` 与是否已支持 `mirror update` 子命令。
     - 目标版本已一致且未传 `--force` 时标记 `skipped_up_to_date`；`--dry-run` 时返回完整计划而不做写操作。
  2. 实现双路分发：
     - 当传入 `--source`（或远端可直连 GitHub Releases）且未传本地 `--archive` 时，优先指示远端直接从源站下载并校验 `checksums.txt` SHA-256；
     - 远端直拉失败或用户显式传本地 `--archive` 时，自动在控制机准备对应 RID 归档并经 `mirror push --overwrite` 推送至远端临时目录。
  3. 实现执行与旧版远端兼容：
     - 远端已内置 `mirror update`：直接执行 `dotrack mirror update --local --archive <remote-path> --output json`；
     - 远端尚未内置 `mirror update`（旧版 `< 0.2.8`）：由 `LegacyRemoteUpdateScriptBuilder` 生成 Windows（`schtasks /Create /XML` + 备份回滚）或 macOS/Linux（`setsid` + `launchctl` / `systemctl --user`）脱钩脚本并经 `mirror push` 上传触发。
  4. 实现闭环验收与清理：
     - 触发后按间隔轮询 `mirror ping`（默认上限 45s），等待目标恢复在线且 `generation > generationBefore`；
     - 恢复后复核 `dotrack --version`、`dotrack plugin list`、`dotrack doctor --skip-network --output json` 与 `dotrack mirror service status`；
     - 读取 `update-state.json`（若存在）并在全部通过后清理远端临时目录与旧备份。
  5. 编写纯内存单元测试覆盖：单机成功、批量并发限流、`--dry-run`、同版本跳过、`--force` 强制重装、直拉失败自动回退 `mirror push`、旧版 Agent 兼容分支、重启后 `generation` 未递增超时告警、部分失败不影响其他主机汇总。
  6. 检查入口：
     - `dotnet build Dotrack.Plugins.sln -c Release`
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`

## Delivery and evidence / 交付与验证证据

- 工作区与基线：工作区 `D:/SourceCodes/mywork/dotrack-plugins`，分支 `develop`，起始基线 commit `b9a6cf5`（第一阶段提交，未推送）。
- 实际变更与偏差：
  - 生产代码：
    - `plugins/Dotrack.Plugin.Mirror/Protocol/MirrorErrorCodes.cs`：追加 `update_verify_timeout`（不改动既有常量）。
    - `plugins/Dotrack.Plugin.Mirror/Update/MirrorUpdateModels.cs`：向后兼容追加 `RemoteTargetDescriptor`、`RemoteProbeInfo`、`RemoteUpdateRequest`、`RemoteHostUpdateResult`、`RemoteUpdateSummary`、`RemoteUpdateBatchResult`。
    - `plugins/Dotrack.Plugin.Mirror/Update/RemoteUpdateTransport.cs`（新建）：基于 `BufferedCommandContext` 静默包装 `MirrorPingService`/`MirrorExecRunner`/`MirrorFileTransferRunner`，输出 `RemoteFilePushOutcome.RemotePath` 规范绝对路径，并支持 `e2ee_required` 自动加密单次重试。
    - `plugins/Dotrack.Plugin.Mirror/Update/LegacyRemoteUpdateScriptBuilder.cs`（新建）：为无 `mirror update` 旧版远端 Agent 生成 Windows（Task Scheduler UTF-16 XML + `<WorkingDirectory>` + PowerShell `ServiceDefinitionPath`/`run-agent-*.cmd` 二进制路径兜底/隔离预检/自动迁移 `defaults/config.json` `relayUrl`/独占锁轮询/备份回滚/`$LASTEXITCODE` 检查/自清理）与 macOS/Linux（纯 LF POSIX `sh`、三层软链真实路径解析 `python3`/`readlink -f`/`perl` 与同目录重装保护、四级脱离启动器 `setsid`→`python3`→`perl`→`nohup`、`xattr`/`plutil -lint` 回滚、`launchctl bootout→bootstrap→kickstart -k` 回退 `unload/load`、Linux `systemd --user daemon-reload`/`restart` 与 `--prune`）脱钩自升级脚本，以及旧版 Route B 专用的 Windows/POSIX 脱钩重启脚本。
    - `plugins/Dotrack.Plugin.Mirror/Update/RemoteUpdateOrchestrator.cs`（新建）：实现单机 `-t` 与批量 `--all [--tag]` 并发编排（默认并发 `2`、范围 `1–8`）、离线区分（`-t` 失败、`--all` `skipped_offline`）、零 `--shell` 探测与跨 OS 远端父路径解析、同版本跳过/`--check`/`--dry-run`/`--force`、旧版 Route B（`installed_plugin`）严格仅委托插件层升级（在线 `dotrack plugin upgrade`、离线 `.nupkg` 推送 `dotrack plugin install`、拒绝非 `.nupkg` 便携包并脱钩重启 + 输出 `HostUpgradeHint`）、远端直拉与失败/离线/旧版自动回退控制机跨 RID `SkipPrecheck=true` + 相对路径 `mirror push --overwrite`、非等待模式 `deferRemoteStageCleanup` 防竞态、`generation` 递增轮询与 `DOTRACK_HOME/data` + macOS/Linux `update-state.json` `rolledBack` 诊断回读、`--version`/`plugin list`/`doctor --skip-network`/`service status` 复核。
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpdateCommand.cs`：注入 `IRemoteUpdateOrchestrator`，补齐 `-t|--target`、`--all`、`--tag`、`--dry-run`、`--concurrency`、`-r|--relay`、`--verify-timeout` 及完整互斥校验、多机 `text`/`json` 输出与 `stderr` 告警隔离。
    - `plugins/Dotrack.Plugin.Mirror/MirrorPlugin.cs`：通过工厂 lambda 注册 `IRemoteUpdateTransport` 与 `IRemoteUpdateOrchestrator`（零 `BuildServiceProvider()`）。
  - 单元测试：
    - `tests/Dotrack.Plugin.Mirror.Tests/RemoteUpdateOrchestratorTests.cs`（新建，10 组纯内存用例，覆盖旧版 Route B 在线/离线 `.nupkg`/便携包拒绝、POSIX 软链解析与同目录防护及 Windows `.cmd` 路径兜底）
    - `tests/Dotrack.Plugin.Mirror.Tests/MirrorUpdateCommandTests.cs`（扩展 22 组互斥校验及远端单机/批量/check/dry-run 与文本/JSON 契约用例）
  - 双语文档与 Skill：同步更新 `docs/guides/mirror-update-guide.{zh-CN.md,md}`、`docs/usage/{zh-CN,en}/dotrack-plugin-mirror/{安装与升级,install-and-upgrade,命令速查,command-reference}.md` 及 `agent-plugins/dotrack-mirror/skills/dotrack-mirror/{SKILL.md,references/reference.{zh-CN.md,md}}`。
  - 偏差说明：无契约偏离；无硬编码私服地址或密钥落盘。
- 检查结果：
  - `dotnet build Dotrack.Plugins.sln -c Release`：通过（`0 Warning(s), 0 Error(s)`，`net8.0` / `net10.0`）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`：通过（`net8.0`: 219/219，`net10.0`: 219/219）
  - `python scripts/agent.py check`：通过（退出码 `0`，零漂移）
  - 变更文档相对 Markdown 链接校验：通过（0 断链）
- 风险与阻塞：待独立验收（`T9`）完成全量 Diff 审查、7 项质量门禁实跑（含 `Category=Integration`、`pack-plugins.sh` 与 Go relay 门禁）并更新 `docs/verification/20261225-mirror-update.md`。
