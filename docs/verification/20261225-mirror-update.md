# Verification / 验证：20261225-mirror-update（第一阶段：本机自升级闭环）

最后修改时间: 2026-12-26 18:58:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- **意图与计划基线**：
  - 意图文档：[docs/intent/20261225-mirror-update.md](../intent/20261225-mirror-update.md)（`Accepted`，修订 `r2`）
  - 实施计划：[docs/plan/20261225-mirror-update.md](../plan/20261225-mirror-update.md)（`Accepted`，修订 `r2`）
  - 工作目录与基线：`D:/SourceCodes/mywork/dotrack-plugins`（分支 `develop`，基线提交 `452158a`）
  - 验收阶段范围：第一阶段（本机自升级闭环：`T01`、`T02`、`T04-P1`，覆盖 `A01`–`A04`、`A06` 本机部分、`A07`）；第二阶段（`T03` 远端 `-t` / `--all` 编排，覆盖 `A05` 与远端 `A06` 扩展）留待后续推进。
- **子任务交付与集成审查**：
  - **[T01: `bundle-update-manager`](../task/20261225-mirror-update/T01-bundle-update-manager.md)**：新建 `plugins/Dotrack.Plugin.Mirror/Update/MirrorUpdateModels.cs`、`MirrorBundleUpdateManager.cs`、在 `Protocol/MirrorErrorCodes.cs` 追加 12 个更新错误码常量，并新增 `tests/Dotrack.Plugin.Mirror.Tests/MirrorBundleUpdateManagerTests.cs`（45 项纯内存单测）。
  - **[T02: `self-updater-core`](../task/20261225-mirror-update/T02-self-updater-core.md)**：新建 `plugins/Dotrack.Plugin.Mirror/Update/UpdateStateStore.cs`、`MirrorInstallInspector.cs`、`MirrorSelfUpdater.cs`，并新增 `tests/Dotrack.Plugin.Mirror.Tests/MirrorSelfUpdaterTests.cs`（12 项跨平台纯内存单测）。
  - **[T04-P1: `cli-wiring-and-docs`](../task/20261225-mirror-update/T04-cli-wiring-and-docs.md)**：新建 `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpdateCommand.cs` 与 `tests/Dotrack.Plugin.Mirror.Tests/MirrorUpdateCommandTests.cs`（4 项纯内存单测）；更新 `Configuration/MirrorConfigurationKeys.cs`、`MirrorProfileSettingsStore.cs`、`MirrorSettings.cs`（新增 `mirror:updateBaseUrl` / `DOTRACK_MIRROR__UPDATEBASEURL`）、`MirrorPlugin.cs`（DI 工厂装配，零 `BuildServiceProvider()` 调用）、`Shortcuts/MirrorShortcutManager.cs`（`KnownSubcommands` 补充 `"update"`）、`Commands/MirrorUpCommand.cs`（修正 `AgentVersion` 上报真实插件版本）；同步双语指南（`docs/guides/mirror-update-guide*.md`）、双语手册（`docs/usage/*/dotrack-plugin-mirror/*`）及 `agent-plugins/dotrack-mirror/` Skill。
- **独立审查发现与复验闭环**：
  - 首轮独立 Diff 审查发现 2 项 `A03` 阻塞级缺陷与 3 项非阻塞观察项，均已在二轮修复并补充单测复验通过：
    1. **阻塞 1 修复**：`MirrorSelfUpdater.cs` 显式跟踪 `inPlaceRollbackTargetDir`、`symlinkModified`、`plistModified`/`unitModified`，`TryRollbackMacOsAsync` 与 `TryRollbackLinuxBundleAsync` 独立按需恢复备份目录、软链与服务定义文件，消除版本目录就地替换（如 `--force`）失败时漏回滚却写 `rolledBack: true` 的问题；macOS 回滚失败不再吞异常，对齐写入 `errorCode: "update_rollback_failed"`。
    2. **阻塞 2 修复**：`RenderWindowsUpdaterScript` 中正常重启与回滚拉起服务均捕获 `schtasks /Run` 输出并显式检查 `if ($LASTEXITCODE -ne 0)` 抛错，杜绝重启失败静默落盘 `completed`。
    3. **观察 1–3 修复**：macOS/Linux 及路线 B 离线 `.nupkg` 路径统一在 `finally` 中清理 `StagingDirectory`（保留用户原始离线包）；Linux `bundled_versioned_symlink` 同步刷新 `systemd --user` 单元路径与 `daemon-reload`（失败自动回滚）及受管 `dm` 快捷方式；双语指引第 3 节措辞明确界定为“第二阶段远端 `-t / --all` 落地前”。
- **硬约束核验**：未修改 `mirror-v1` 协议与 Go 中继代码；未修改 `<VersionPrefix>`（保持 `0.2.7`）；双目标 `net8.0;net10.0`、零宿主内部依赖（仅提示文案提及 `dotnet tool update -g Dotrack.Host`）、零 `BuildServiceProvider()`、零静态 `Console`、零硬编码私服/私有中继地址、零明文密钥落盘；3 份新增测试全部符合 `testing-policy` 五不做红线。

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | `MirrorBundleUpdateManager.cs` 与 `MirrorBundleUpdateManagerTests.cs`（45 项双目标全绿）：验证多插件仓 GitHub Releases API（`per_page=30`）按 `dotrack-plugin-mirror-v*` 筛选最高非草稿非预发布 SemVer 及 `403`/`429` 限流回退 `/releases/latest` 重定向前缀校验；验证自定义 `--source` 分版本目录 / `latest.json` / 扁平 `checksums.txt` 回退与不可解析报错；验证强制 `https://`（仅 `--allow-insecure-http` 放行 `http://`）、常量时间 `checksums.txt` SHA-256 强制校验与失配/缺项中止清理；验证 Zip/Tar Slip（`..`、绝对路径、盘符、逃逸）及符号链接/硬链接拦截；验证隔离临时 `DOTRACK_HOME` 下新二进制 `--version` 与 `plugin list --output json` 预检及失败自动清理。 |
| A02 | 通过 | `MirrorInstallInspector.cs` 与 `MirrorSelfUpdaterTests.cs`：准确识别 `bundled_fixed`、`bundled_versioned_symlink`、`installed_plugin` 三种形态；拦截 `[linked]` 本地开发插件（`linked_plugin_blocked`），并对同/更高版本 `[enabled]` 与 `[disabled]` 遮蔽给出明确告警；检测到生效 `mirror:relayUrl` 仅来自 `defaults/config.json` 时，替换前通过 `IServiceProcessRunner` 调用 `dotrack config set mirror:relayUrl <url> --base` 持久化；`--check` 仅只读探测，零文件写入、零服务重启。 |
| A03 | 通过（单测与脚本契约） | `MirrorSelfUpdater.cs` 与 `MirrorSelfUpdaterTests.cs`（12 项双目标全绿）：验证 Windows 生成 UTF-16 `schtasks /Create /XML`（`conhost.exe --headless`、`ExecutionTimeLimit=PT10M`）与脱钩 PowerShell 脚本（有服务与纯客户端双路径、等待调用 PID 与 `dotrack.exe`/`*.dll` 独占写锁、`stopping` 状态与停服后预替换失败恢复服务、`schtasks /Run` `$LASTEXITCODE -ne 0` 校验、失败回滚与自删临时任务）；验证 macOS 版本目录并存、`xattr -dr com.apple.quarantine`、`ln -sfn`、受管 `dm` 刷新、LaunchAgent `.plist` 更新与 `plutil -lint` 校验、保留 2 版本与 `--prune`、真独立会话（`setsid`/`python3 start_new_session`/`perl POSIX::setsid`）执行 `bootout || true` + `sleep 1` + `bootstrap` + `kickstart -k` 及失败回滚（含同目录 `--force` 就地覆写回滚与 `update_rollback_failed`）；验证 Linux 原子 `rename` 替换、`systemd --user` 单元路径更新/`daemon-reload`/重启、无 systemd `detached` 停旧 PID 重拉、版本目录与固定目录失败回滚及暂存目录清理。真机 OS 调度切换见下方剩余风险说明。 |
| A04 | 通过 | `MirrorSelfUpdater.cs` 与 `MirrorSelfUpdaterTests.cs`：检测到 `hostingMode=foreground` 且未传 `--allow-foreground-stop` 时拒绝静默停机并返回 `[mirror:foreground_agent_running]`（退出码 `255`）；传 `--allow-foreground-stop` 时优雅停止前台进程且不自动拉起后台服务；路线 B（`installed_plugin`）委托执行 `dotrack plugin upgrade dotrack-plugin-mirror [--version <ver>]` 或离线 `dotrack plugin install <nupkg>`，拒绝离线 `.zip`，按需重启服务并输出明确宿主升级提示（`dotnet tool update -g Dotrack.Host`），不越权自动修改全局工具。 |
| A05 | 留待第二阶段（T03） | 按已接受计划（`r2`）划归第二阶段 `T03`（`RemoteUpdateOrchestrator` / `LegacyRemoteUpdateScriptBuilder` / `-t` 与 `--all` 编排），不在本阶段交付范围内；文档与 Skill 均已明确标注阶段边界。 |
| A06（本机部分） | 通过 | `MirrorUpdateCommand.cs`、`MirrorUpdateCommandTests.cs`、双语文档与 Skill 核验：`--check` 与修改类参数、`--sha256` 独立使用、`--archive` 与 `--source` 互斥校验均抛 `CommandUsageException`（退出码 `2`）；`--output json` 仅在 `stdout` 输出单条结构化 JSON（含 `schemaVersion: 1`、`ok`、`mode`、`targetVersion`、`installKind`、`results[]`），警告与错误仅写 `stderr`；退出码准确映射 `0`/`2`/`130`/`255`；`MirrorShortcutManager.KnownSubcommands` 已补 `"update"`，`MirrorUpCommand` 已修正 `AgentVersion` 上报真实插件版本；`docs/guides/mirror-update-guide*.md`、`docs/usage/*/dotrack-plugin-mirror/*` 与 `agent-plugins/dotrack-mirror/` 与真实实现 1:1 对齐且无私服硬编码。 |
| A07 | 通过 | 全量 7 项质量门禁实跑全绿：双目标 `net8.0;net10.0` 构建 `0 Warning(s), 0 Error(s)`，纯单测 `208/208 × 2` 与集成测试 `14/14 × 2` 全通过，`pack-plugins.sh` 打包通过，Go 中继 `vet`+`test` 6 包全绿，`python scripts/agent.py check` 零漂移，16 份文档相对 Markdown 链接 0 断链，`git diff --check` 零异常。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `dotnet build Dotrack.Plugins.sln -c Release` | **PASS**（`0 Warning(s), 0 Error(s)`，双目标 `net8.0;net10.0`，耗时 `2.02s`） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"` | **PASS**（`net8.0` `208/208`、`net10.0` `208/208`，`0 Failed / 0 Skipped`） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"` | **PASS**（`net8.0` `14/14`、`net10.0` `14/14`，`0 Failed / 0 Skipped`） |
| `scripts/pack-plugins.sh --output ./artifacts/packages`（Git Bash `C:/Program Files/Git/bin/bash.exe` 执行） | **PASS**（生成 `dotrack-plugin-mirror.0.2.7.nupkg`，SHA-256 `a126225654eb4e5229a0d37e8bea4a2585aa227f7dab06b0d616066c89149ccb`；注：本机 Windows 默认 `bash` 指向未安装 `dotnet` 的 WSL；验证完成后已删除 `./artifacts/packages` 保持工作区干净） |
| `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)` | **PASS**（6 个包全部 `ok`：`cmd/dotrack-plugin-mirror-relay`、`internal/config`、`internal/pairing`、`internal/registry`、`internal/server`、`protocol/v1`） |
| `python scripts/agent.py check` | **PASS**（退出码 `0`，派生清单零漂移） |
| 变更与验证文档相对 Markdown 链接校验 + `git diff --check` | **PASS**（16 份文档全部相对链接 0 断链；`git diff --check` 退出码 `0`） |

## Risks and conclusion / 风险与结论

- **验收结论**：第一阶段（本机自升级闭环：`T01`、`T02`、`T04-P1`）在独立审查修复复验后全面达成 `A01`–`A04`、`A06`（本机部分）与 `A07`，**予以通过**；当前工作区保持未提交状态，等待用户确认是否提交（`/conflua:commit`）及启动第二阶段 `T03`。
- **本机无法实测的真机平台项（剩余风险）**：
  1. **macOS `launchd` 真机切换**：本机环境为 Windows，macOS `xattr -dr com.apple.quarantine`、`ln -sfn`、`plutil -lint`、`setsid`/`python3 start_new_session` 独立会话及 `launchctl bootout → bootstrap → kickstart -k` 已通过纯内存与脚本契约单测验证，建议发版或合入前在真实 macOS 被控机做一次端到端实机验证。
  2. **Linux `systemd --user` / 无 systemd `detached` 真机切换**：`systemctl --user daemon-reload` / `restart` 与无 systemd `detached` 重拉及 ELF 原子 `rename` 已通过纯内存与脚本契约单测验证，建议在真实 Linux 主机/容器做一次实机验证。
  3. **Windows `schtasks /Create /XML` + `conhost.exe --headless` 真机替换**：已验证 XML 与 PowerShell 脚本生成、`Wait-FileUnlocked`、`$LASTEXITCODE` 检查与回滚路径，尚未在当前开发机上运行真实的 `dotrack.exe` 计划任务原地自替换演练，建议打包预览版后在测试目录做一次真机冒烟。
  4. **Go 中继 `-race`**：本机 Windows 默认 `CGO_ENABLED=0` 仅运行了 `go test -count=1 ./...`（且本阶段未改动任何 Go 代码），推送后由 CI Linux 作业覆盖 `-race`。
- **第二阶段留待项**：
  - **`T03`（`docs/task/20261225-mirror-update/T03-remote-update-orchestrator.md`）**：远端 `-t <alias|agentId>` 与 `--all [--tag] [--dry-run] [--concurrency]` 编排、远端直拉与 `mirror push` 回退、旧版远端 Agent 兼容脚本、`generation` 单调递增与 `doctor --skip-network` 验收及对应 CLI/文档补齐（对应 `A05` 与远端 `A06` 扩展）。
