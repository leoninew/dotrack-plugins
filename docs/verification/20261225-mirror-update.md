# Verification / 验证：20261225-mirror-update（第一阶段 + 第二阶段全量验收）

最后修改时间: 2026-12-26 19:33:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- **意图与计划基线**：
  - 意图文档：[docs/intent/20261225-mirror-update.md](../intent/20261225-mirror-update.md)（`Accepted`，修订 `r2`）
  - 实施计划：[docs/plan/20261225-mirror-update.md](../plan/20261225-mirror-update.md)（`Accepted`，修订 `r3`）
  - 工作目录与分阶段基线：`D:/SourceCodes/mywork/dotrack-plugins`（分支 `develop`；第一阶段基线 `452158a`，已于 `b9a6cf5` 验收提交；第二阶段在 `b9a6cf5` 之上完成全部未提交变更）
  - 全量验收覆盖：`A01`–`A07` 全部验收标准（第一阶段本机自升级闭环 + 第二阶段远端单机 `-t` 与批量 `--all` 编排及全量文档/Skill 对齐）。

### 第一阶段交付与集成审查（本机自升级闭环，已于 `b9a6cf5` 提交）

- **[T01: `bundle-update-manager`](../task/20261225-mirror-update/T01-bundle-update-manager.md)**：新建 `plugins/Dotrack.Plugin.Mirror/Update/MirrorUpdateModels.cs`、`MirrorBundleUpdateManager.cs`、在 `Protocol/MirrorErrorCodes.cs` 追加 12 个更新错误码常量，并新增 `tests/Dotrack.Plugin.Mirror.Tests/MirrorBundleUpdateManagerTests.cs`（45 项纯内存单测）。
- **[T02: `self-updater-core`](../task/20261225-mirror-update/T02-self-updater-core.md)**：新建 `plugins/Dotrack.Plugin.Mirror/Update/UpdateStateStore.cs`、`MirrorInstallInspector.cs`、`MirrorSelfUpdater.cs`，并新增 `tests/Dotrack.Plugin.Mirror.Tests/MirrorSelfUpdaterTests.cs`（12 项跨平台纯内存单测）。
- **[T04-P1: `cli-wiring-and-docs`](../task/20261225-mirror-update/T04-cli-wiring-and-docs.md)**：新建 `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpdateCommand.cs` 与 `tests/Dotrack.Plugin.Mirror.Tests/MirrorUpdateCommandTests.cs`；更新 `Configuration/MirrorConfigurationKeys.cs`、`MirrorProfileSettingsStore.cs`、`MirrorSettings.cs`（新增 `mirror:updateBaseUrl` / `DOTRACK_MIRROR__UPDATEBASEURL`）、`MirrorPlugin.cs`（DI 工厂装配，零 `BuildServiceProvider()` 调用）、`Shortcuts/MirrorShortcutManager.cs`（`KnownSubcommands` 补充 `"update"`）、`Commands/MirrorUpCommand.cs`（修正 `AgentVersion` 上报真实插件版本）；同步双语指南、手册及 `dotrack-mirror` Skill。
- **第一阶段独立审查闭环**：首轮发现的 2 项 `A03` 阻塞缺陷（macOS/Linux 版本目录就地替换漏回滚、Windows `schtasks /Run` 未检查 `$LASTEXITCODE`）及 3 项非阻塞观察项（暂存目录清理、Linux 版本目录 `systemd --user` 单元刷新、指引第 3 节措辞）均在二轮修复补测并通过 7 项门禁后于 `b9a6cf5` 收口。

### 第二阶段交付与集成审查（远端单机与批量编排，基于 `b9a6cf5`）

- **[T03: `remote-update-orchestrator`](../task/20261225-mirror-update/T03-remote-update-orchestrator.md)**：
  - **生产代码**：
    - `plugins/Dotrack.Plugin.Mirror/Protocol/MirrorErrorCodes.cs`：追加 `update_verify_timeout`（总计 13 个自升级错误码，未改动既有常量）。
    - `plugins/Dotrack.Plugin.Mirror/Update/MirrorUpdateModels.cs`：向后兼容追加 `RemoteTargetDescriptor`、`RemoteProbeInfo`、`RemoteUpdateRequest`、`RemoteHostUpdateResult`、`RemoteUpdateSummary`、`RemoteUpdateBatchResult`。
    - `plugins/Dotrack.Plugin.Mirror/Update/RemoteUpdateTransport.cs`（新建）：`IRemoteUpdateTransport` 与 `MirrorRemoteUpdateTransport`，基于 `BufferedCommandContext` 静默包装 `MirrorPingService`/`MirrorExecRunner`/`MirrorFileTransferRunner`（零外层流污染），输出规范 `RemoteFilePushOutcome.RemotePath`，支持 `e2ee_required` 单次自动加密重试。
    - `plugins/Dotrack.Plugin.Mirror/Update/LegacyRemoteUpdateScriptBuilder.cs`（新建）：为无 `mirror update` 旧版远端 Agent 生成 Windows（UTF-16 Task Scheduler XML + `<WorkingDirectory>` + PowerShell 隔离 `DOTRACK_HOME` 预检/`defaults/config.json` `relayUrl` 迁移/`run-agent-<profile>.cmd` 路径兜底/独占锁轮询/`$LASTEXITCODE` 检查/备份回滚/自清理）与 macOS/Linux（纯 LF POSIX `sh`、三层符号链接 `realpath` 解析与同目录防护、四级脱离启动器 `setsid`→`python3`→`perl`→`nohup`、`xattr`/`plutil -lint` 回滚、`launchctl bootout→bootstrap→kickstart -k` 回退 `unload/load`、Linux `systemd --user daemon-reload`/`restart`、`--prune`）脱钩自升级脚本，以及旧版 Route B 专用脱钩重启脚本（`BuildWindowsDetachedRestartScript` / `BuildPosixDetachedRestartScript`）。
    - `plugins/Dotrack.Plugin.Mirror/Update/RemoteUpdateOrchestrator.cs`（新建）：实现单机 `-t` 与批量 `--all [--tag]` 并发编排（`SemaphoreSlim` 默认并发 `2`、范围 `1–8`）、离线策略隔离（`-t` 离线记 `failed`、`--all` 离线记 `skipped_offline` 不阻塞在线主机）、零 `--shell` 远端探测与跨 OS 路径辅助、同版本跳过/`--check`/`--dry-run`/`--force`、`[linked]` 与 `foreground` 保护、旧版 Route B（`installed_plugin`）仅委托插件层 + 脱钩重启（拒绝非 `.nupkg` 离线包）、现代远端直拉优先与失败/离线/旧版自动回退控制机跨 RID `SkipPrecheck=true` + 相对路径 `.dotrack-mirror-update-<id>/<asset>` `mirror push --overwrite`、跨 RID 离线归档校验、非等待模式 `deferRemoteStageCleanup` 防竞态、重启后 `generation > generationBefore` 轮询、`update-state.json`（含 `DOTRACK_HOME/data` 与 macOS/Linux 路径）`rolledBack` 回读，以及 `--version`/`plugin list`/`doctor --skip-network`/`service status` 闭环复核。
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpdateCommand.cs` & `MirrorPlugin.cs`：注入 `IRemoteUpdateOrchestrator`，补齐 `-t|--target`、`--all`、`--tag`、`--dry-run`、`--concurrency`、`-r|--relay`、`--verify-timeout` 及全部互斥校验（退出码 `2`）与远端 `text`/`json` 输出；工厂 lambda 注册 `IRemoteUpdateTransport`、`IRemoteUpdateOrchestrator`（零 `BuildServiceProvider()`）。
  - **测试、文档与 Skill**：
    - 新建 `tests/Dotrack.Plugin.Mirror.Tests/RemoteUpdateOrchestratorTests.cs`（10 组纯内存用例）并扩展 `tests/Dotrack.Plugin.Mirror.Tests/MirrorUpdateCommandTests.cs`（22 组互斥校验 + 远端单机/批量/check/dry-run 与文本/JSON 契约用例）。
    - 同步更新 `docs/guides/mirror-update-guide.{zh-CN.md,md}`、`docs/usage/{zh-CN,en}/dotrack-plugin-mirror/{安装与升级,install-and-upgrade,命令速查,command-reference}.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/{SKILL.md,references/reference.{zh-CN.md,md}}`（零残留“第二阶段规划中”文案）。
- **第二阶段独立审查闭环**：
  - 首轮独立 Diff 审查发现 2 项 `A05` 旧版远端阻塞缺陷与 1 项观察项，均已在二轮修复并补齐单测复验通过：
    1. **阻塞 1 修复**：`LegacyRemoteUpdateScriptBuilder.BuildPosixUpdateScript` 在定位 `OLD_BIN` 后新增三层符号链接真实路径解析（`python3 os.path.realpath` → `readlink -f` → `perl Cwd::abs_path`），保留 `SYMLINK_PATH` 并令 `OLD_BIN`/`OLD_APP_DIR` 指向真实便携包目录，同时在 `IS_VERSIONED="1"` 分支增加 `[ "$NEW_DIR" != "$OLD_APP_DIR" ]` 同目录重装防护。
    2. **阻塞 2 修复**：`RemoteUpdateOrchestrator` 新增 Path 0 分支独立处理旧版远端 Route B（`installed_plugin`），在线仅执行 `dotrack plugin upgrade`、离线仅接受 `.nupkg` 并执行 `dotrack plugin install`（拒绝非 `.nupkg` 归档），不下载也不覆写独立宿主，并经新增的 Windows/POSIX 脱钩重启脚本触发重启与返回 `HostUpgradeHint`。
    3. **观察 1 修复**：`BuildWindowsUpdaterScript` 与 `BuildWindowsDetachedRestartScript` 的 `Resolve-HostBin` 均增加从 `ServiceDefinitionPath`（`run-agent-<profile>.cmd`）提取 `dotrack.exe` 路径的兜底逻辑。
- **硬约束核验**：未修改 `mirror-v1` 协议与 Go 中继代码；未修改 `<VersionPrefix>`（保持 `0.2.7`）；双目标 `net8.0;net10.0` 零警告、零宿主内部依赖（仅提示文案提及 `dotnet tool update -g Dotrack.Host`）、零 `BuildServiceProvider()`、零静态 `Console`、零硬编码私服/私有中继地址、零明文密钥落盘；全部新增与修改单元测试均符合 `testing-policy` 五不做红线。

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | `MirrorBundleUpdateManager.cs` 与 `MirrorBundleUpdateManagerTests.cs`（45 项双目标全绿）：验证多插件仓 GitHub Releases API（`per_page=30`）按 `dotrack-plugin-mirror-v*` 筛选最高非草稿非预发布 SemVer 及 `403`/`429` 限流回退 `/releases/latest` 重定向前缀校验；验证自定义 `--source` 分版本目录 / `latest.json` / 扁平 `checksums.txt` 回退与不可解析报错；验证强制 `https://`（仅 `--allow-insecure-http` 放行 `http://`）、常量时间 `checksums.txt` SHA-256 强制校验与失配/缺项中止清理；验证 Zip/Tar Slip（`..`、绝对路径、盘符、逃逸）及符号链接/硬链接拦截；验证隔离临时 `DOTRACK_HOME` 下新二进制 `--version` 与 `plugin list --output json` 预检及失败自动清理。 |
| A02 | 通过 | `MirrorInstallInspector.cs` 与 `MirrorSelfUpdaterTests.cs`：准确识别 `bundled_fixed`、`bundled_versioned_symlink`、`installed_plugin` 三种形态；拦截 `[linked]` 本地开发插件（`linked_plugin_blocked`），并对同/更高版本 `[enabled]` 与 `[disabled]` 遮蔽给出明确告警；检测到生效 `mirror:relayUrl` 仅来自 `defaults/config.json` 时，替换前通过 `IServiceProcessRunner` 调用 `dotrack config set mirror:relayUrl <url> --base` 持久化；`--check` 仅只读探测，零文件写入、零服务重启。 |
| A03 | 通过（单测与脚本契约） | `MirrorSelfUpdater.cs` 与 `MirrorSelfUpdaterTests.cs`（12 项双目标全绿）：验证 Windows UTF-16 `schtasks /Create /XML`（`conhost.exe --headless`、`ExecutionTimeLimit=PT10M`）与脱钩 PowerShell 脚本（有服务/纯客户端双路径、调用 PID 与 `dotrack.exe`/`*.dll` 独占写锁等待、`stopping` 状态与停服后预替换失败恢复、`schtasks /Run` `$LASTEXITCODE -ne 0` 校验、备份回滚与自删临时任务）；验证 macOS 版本目录并存、`xattr -dr com.apple.quarantine`、`ln -sfn`、受管 `dm` 刷新、LaunchAgent `.plist` 更新与 `plutil -lint` 校验、保留 2 版本与 `--prune`、真独立会话（`setsid`/`python3 start_new_session`/`perl POSIX::setsid`）执行 `bootout || true` + `sleep 1` + `bootstrap` + `kickstart -k` 及失败回滚（含同目录 `--force` 与 `update_rollback_failed`）；验证 Linux 原子 `rename` 替换、`systemd --user` 单元刷新/`daemon-reload`/重启、无 systemd `detached` 重拉、版本与固定目录失败回滚及暂存清理。真机 OS 调度切换见下方剩余风险说明。 |
| A04 | 通过 | `MirrorSelfUpdater.cs`、`MirrorSelfUpdaterTests.cs` 与 `RemoteUpdateOrchestratorTests.cs`：本机与远端检测到 `hostingMode=foreground` 且未传 `--allow-foreground-stop` 时拒绝静默停机并返回 `[mirror:foreground_agent_running]`（退出码 `255`）；传 `--allow-foreground-stop` 时优雅停止前台进程且不自动拉起后台服务；本机及旧版远端路线 B（`installed_plugin`）均仅委托执行 `dotrack plugin upgrade` 或离线 `dotrack plugin install <nupkg>`，拒绝离线便携包，按需脱钩重启服务并输出明确宿主升级提示（`dotnet tool update -g Dotrack.Host`），不越权自动修改全局工具。 |
| A05 | 通过（纯内存编排与脚本契约） | `RemoteUpdateTransport.cs`、`LegacyRemoteUpdateScriptBuilder.cs`、`RemoteUpdateOrchestrator.cs` 与 `RemoteUpdateOrchestratorTests.cs`（10 组双目标全绿）：验证 `-t` 单机（离线返回 `failed`/`agent_offline`）与 `--all [--tag]` 批量（离线记 `skipped_offline` 不阻塞在线主机、`SemaphoreSlim` 并发限流默认 `2` 范围 `1–8`、单机失败隔离）；验证零 `--shell` 远端探测、同版本跳过/`--force`/`--check`/`--dry-run`（零写入零重启）、`[linked]`/`foreground` 拦截与 `policy_denied`/`path_denied` 可操作诊断；验证静默 `BufferedCommandContext` 零流污染与 `e2ee_required` 单次自动加密重试；验证远端直拉优先与失败/离线 `--archive`/旧版自动回退控制机跨 RID `SkipPrecheck=true` + 相对路径 `mirror push --overwrite`、跨 RID 离线归档校验；验证旧版便携包 Windows（XML+`<WorkingDirectory>`+隔离预检+`relayUrl` 迁移+`run-agent-*.cmd` 兜底+`$LASTEXITCODE`+回滚）与 POSIX（纯 LF+三层软链 `realpath` 解析+同目录防护+四级脱离启动器+`xattr`/`plutil`/`systemd`）及旧版 Route B 插件委托+脱钩重启；验证非等待模式 `deferRemoteStageCleanup` 防竞态、重启后 `generation > generationBefore` 轮询、`update-state.json` `rolledBack` 诊断回读及 `--version`/`plugin list`/`doctor --skip-network`/`service status` 闭环复核。真机跨网段实测见下方剩余风险说明。 |
| A06 | 通过 | `MirrorUpdateCommand.cs`、`MirrorPlugin.cs`、`MirrorUpdateCommandTests.cs`、双语文档与 Skill 全量核验：22 组互斥与范围校验（`--local`/`-t`/`--all`、`--tag`、`--dry-run`、`-r`、`--concurrency 1–8`、`--verify-timeout 1–600`、`--check`、`--archive`/`--source`/`--sha256`）均抛 `CommandUsageException`（退出码 `2`）；`--output json` 仅在 `stdout` 输出单条结构化 JSON（本机 `check`/`local` 与远端 `remote`/`check`/`dry_run` + `summary` + `results[]`），警告与错误仅写 `stderr`；退出码准确映射 `0`/`2`/`130`/`255`；`MirrorShortcutManager.KnownSubcommands` 已含 `"update"`，`MirrorUpCommand` 已上报真实插件版本；双语指南、安装与升级手册、命令速查及 `dotrack-mirror` Skill 与真实实现 1:1 对齐，零私服硬编码、零残留“第二阶段规划中”文案。 |
| A07 | 通过 | 全量 7 项质量门禁实跑全绿：双目标 `net8.0;net10.0` 构建 `0 Warning(s), 0 Error(s)`，纯单测 `219/219 × 2` 与集成测试 `14/14 × 2` 全通过，`pack-plugins.sh` 打包通过，Go 中继 `vet`+`test` 6 包全绿，`python scripts/agent.py check` 零漂移，16 份文档相对 Markdown 链接 0 断链，`git diff --check` 零异常。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `dotnet build Dotrack.Plugins.sln -c Release` | **PASS**（`0 Warning(s), 0 Error(s)`，双目标 `net8.0;net10.0`，耗时 `2.84s`） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"` | **PASS**（`net8.0` `219/219`、`net10.0` `219/219`，`0 Failed / 0 Skipped`） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"` | **PASS**（`net8.0` `14/14`、`net10.0` `14/14`，`0 Failed / 0 Skipped`） |
| `scripts/pack-plugins.sh --output ./artifacts/packages`（Git Bash `C:/Program Files/Git/bin/bash.exe` 执行） | **PASS**（生成 `dotrack-plugin-mirror.0.2.7.nupkg`，SHA-256 `f16b3a14ed3e706a0d6f5e92ba2afbcfe2bbd5d09c2dc4afd153a31619a153ff`；注：本机 Windows 默认 `bash` 指向未安装 `dotnet` 的 WSL；验证完成后已清理 `./artifacts/packages` 保持工作区干净） |
| `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)` | **PASS**（6 个包全部 `ok`：`cmd/dotrack-plugin-mirror-relay`、`internal/config`、`internal/pairing`、`internal/registry`、`internal/server`、`protocol/v1`） |
| `python scripts/agent.py check` | **PASS**（退出码 `0`，派生清单零漂移） |
| 变更与验证文档相对 Markdown 链接校验 + `git diff --check` | **PASS**（16 份文档全部相对链接 0 断链；用户文档/Skill 零残留“第二阶段规划中”文案；`git diff --check` 退出码 `0`） |

## Risks and conclusion / 风险与结论

- **验收结论**：`20261225-mirror-update` 第一阶段（本机自升级闭环：`T01`、`T02`、`T04-P1`）与第二阶段（远端单机与批量编排：`T03`）已全部完成独立审查、缺陷闭环与全量 7 项质量门禁实跑，全面达成 `A01`–`A07`，**正式验收通过**；当前第二阶段工作区保持未提交状态，等待用户确认是否提交（`/conflua:commit`）、推送及后续发版规划。
- **本机无法实测的真机平台项（剩余风险）**：
  1. **macOS `launchd` 真机本机/远端切换**：本机环境为 Windows，macOS `xattr -dr com.apple.quarantine`、`ln -sfn`、`plutil -lint`、`setsid`/`python3 start_new_session` 独立会话、`launchctl bootout → bootstrap → kickstart -k` 及旧版软链 `realpath` 解析已通过纯内存与脚本契约单测验证，建议发版前在真实 macOS 被控机（含旧版 `< 0.2.8` 升级至新版）执行一次端到端实机冒烟。
  2. **Linux `systemd --user` / 无 systemd `detached` 真机切换**：`systemctl --user daemon-reload` / `restart`、无 systemd `detached` 重拉、ELF 原子 `rename` 与旧版 Route B 远端脱钩重启已通过纯内存与脚本契约单测验证，建议在真实 Linux 主机/容器做一次实机冒烟。
  3. **Windows `schtasks /Create /XML` + `conhost.exe --headless` 真机替换与跨网段编排**：已验证 XML（含 `<WorkingDirectory>`）、PowerShell 隔离预检/`relayUrl` 迁移/`Wait-FileUnlocked`/`$LASTEXITCODE` 检查与回滚脚本及远端 `generation` 轮询闭环，建议打包预览版后在真实 Windows/Linux/macOS 被控机集群做一次 `-t` 与 `--all --dry-run` / `--all` 真机回归。
  4. **Go 中继 `-race`**：本机 Windows 默认 `CGO_ENABLED=0` 仅运行了 `go test -count=1 ./...`（本特性两阶段均未修改任何 Go 代码），推送后由 CI Linux 作业覆盖 `-race`。
