# Plan / 计划：mirror-update

最后修改时间: 2026-12-26 19:10:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：`docs/intent/20261225-mirror-update.md`（状态：`Accepted`，修订 `r2`）
- 配套原理与实现指引：`docs/guides/mirror-update-guide.zh-CN.md`（[English](../guides/mirror-update-guide.md)）
- 第一阶段（已于 `b9a6cf5` 验收提交）覆盖：`A01`、`A02`、`A03`、`A04`、`A06`（本机部分）、`A07`；第二阶段（当前实施）覆盖：`A05` 与远端 `A06`/`A07` 闭环

## Technical decisions / 技术设计与决策

### 1. 分层架构：本机自升级原语 + 控制机远端编排
为避免把跨网段升级写死为脆弱的一次性脚本，也避免修改 `mirror-v1` 线缆协议或 `Dotrack` 宿主内核，整个功能按四层解耦设计：

1. **下载源与预检层（`Update/MirrorBundleUpdateManager.cs`）**：
   - 沿用现有 `Relay/RelayBinaryManager.cs` 的 `HttpClient` 注入模式与 `RelayChecksumParser` 校验规则，支持纯内存 `InMemoryHttpMessageHandler` 单测；
   - 默认基址为 GitHub Releases（`leoninew/dotrack-plugins`）：`--version latest` 通过 GitHub Releases API（`GET https://api.github.com/repos/<owner>/<repo>/releases?per_page=30`）筛选非草稿/非预发布且标签前缀为 `dotrack-plugin-mirror-v` 的最高 SemVer（避免多插件仓中 `/releases/latest` 误命中其他插件或中继标签），API 限流时才降级检查 `/releases/latest` 重定向并校验标签前缀；
   - 自定义 `--source <baseUrl>` / `DOTRACK_MIRROR__UPDATEBASEURL` / `mirror:updateBaseUrl`（零硬编码私服地址）契约：
     - 显式 `--version <ver>`：优先探测 `<baseUrl>/dotrack-plugin-mirror-v<ver>/checksums.txt`，404 时回退扁平 `<baseUrl>/checksums.txt`（核对清单含目标版本资产）；
     - `--version latest`：优先探测 `<baseUrl>/latest.json`（`{"version":"..."}`），404 时回退解析扁平 `<baseUrl>/checksums.txt` 中 `dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}` 的最高 SemVer；两者均不可解析时返回 `[mirror:update_source_invalid]` 提示显式传入 `--version`；
   - 本地离线 `--archive <path>` 支持 `.zip` / `.tar.gz` / `.nupkg` 与可选 `--sha256 <hex>`；
   - 在线下载仅允许 `https://`（显式 `--allow-insecure-http` 除外），强制校验 `checksums.txt` SHA-256；解压阶段严格防 Zip Slip / Tar Slip（拒绝 `..`、绝对路径、盘符、硬链/符号链接逃逸）；替换前强制在**隔离临时 `DOTRACK_HOME`** 下执行暂存二进制 `--version` 与 `plugin list --output json` 预检，验证目标版本号与 `[bundled]` 载荷健康。
2. **安装形态识别与配置保底层（`Update/MirrorInstallInspector.cs` + `UpdateStateStore.cs`）**：
   - 结合 `AppContext.BaseDirectory`（`bundled-plugins/dotrack-plugin-mirror/dotrack-plugin.json`）、`typeof(MirrorPlugin).Assembly.Location` 与 `<DataDir>/plugins.json`，准确区分并校验三类形态：
     - `bundled_fixed`：固定无版本目录的 `[bundled]` 便携包；
     - `bundled_versioned_symlink`：带版本号子目录（或 `PATH`/`~/.local/bin/dotrack` 软链指向）的 `[bundled]` 便携包；
     - `installed_plugin`：独立 `dotrack` 宿主 + `[enabled]` 用户安装插件（路线 B）；
     - 额外检测 `plugins.json` 中 `dotrack-plugin-mirror` 是否处于 `[linked]`（默认拒绝静默覆写并返回明确提示）或存在同版本/更高版本 `[enabled]`/`[disabled]` 遮蔽（告警提示）。
   - 替换前检查 `<AppDir>/defaults/config.json` 是否含 `mirror:relayUrl` 且 `<ConfigDir>/config.json`（及当前 profile / env）未持久化该值；若是则通过 `IServiceProcessRunner` 调用当前 `dotrack config set mirror:relayUrl <url> --base` 落盘，零宿主内部类型耦合。
   - 使用既有 `AtomicJsonFileStore` 在 `<DataDir>/mirror/update-state.json` 原子记录状态机阶段（`staged` → `prechecked` → `stopping` → `swapping` → `restarting` → `completed` | `rolled_back` | `failed`），零密钥落盘。
3. **三平台脱钩自升级执行器（`Update/MirrorSelfUpdater.cs`）**：
   - 统一覆盖 **托管后台服务（`service` / `detached`）** 与 **纯控制机（无运行中 Agent 服务）** 两类现场：
     - **Windows**：无论是否安装后台服务，运行中的 `dotrack.exe` 都会锁文件，统一生成独立 PowerShell 升级脚本并通过 `schtasks /Create /XML`（`conhost.exe --headless`，`ExecutionTimeLimit=PT10M`，规避 `/TR` 261 字符上限）外部触发；脚本延迟 2–3s 等当前命令返回 → 若有后台服务则先优雅停服并 `schtasks /End` → 轮询等待当前更新器 PID 及 `dotrack.exe` / 插件 DLL 独占写锁释放 → 完整备份旧目录 → 替换 `dotrack.exe`、`bundled-plugins/`、`defaults/` → 任意失败从备份自动还原并按原状态拉起旧服务 → 成功时按原状态（且未传 `--no-restart`）拉起新服务并写入 `update-state.json` → 自删临时计划任务与临时脚本。
     - **macOS**：新版本解压至并存版本目录（零文件锁冲突）→ 清理 `com.apple.quarantine` → `ln -sfn` 原子切换软链（若有受管 `dm` 快捷方式指向旧版本目录路径则一并刷新）→ 若存在 LaunchAgent `.plist` 则更新程序路径并执行 `plutil -lint` 校验 → 默认保留最近 2 个版本目录（`--prune` 清理更早旧目录）→ 无运行中服务时同步完成；有运行中服务且未传 `--no-restart` 时通过独立会话（`setsid` / detached shell）延迟执行 `launchctl bootout` → `bootstrap` → `kickstart -k`（兼容回退 `unload -w` / `load -w`）。
     - **Linux**：利用 POSIX 运行中 ELF 可原子 `rename()` 替换的特性，备份并原子替换二进制与 `bundled-plugins/`、`defaults/`（任意异常还原备份）→ 无运行中服务时同步完成；有 `systemd --user` 服务且未传 `--no-restart` 时通过独立会话触发 `systemctl --user restart dotrack-mirror-agent-<profile>.service`；无 systemd 的 `detached` 模式则停旧 PID 并以新二进制运行 `--profile <profile> mirror up -b --no-join-code --skip-probe`。
   - 前台非托管进程保护：`hostingMode=foreground` 时默认拒绝静默终止，返回 `[mirror:foreground_agent_running]`（退出码 `255`），仅在用户显式传 `--allow-foreground-stop` 时继续（优雅停前台进程，不自动启动后台服务）。
   - 路线 B（`installed_plugin`）：调用 `dotrack plugin upgrade dotrack-plugin-mirror`（或离线 `dotrack plugin install <nupkg>`）更新插件层，按需重启后台服务；宿主落后时仅提示宿主升级命令（Q1 决议），不越权调用 `dotnet tool update`。
4. **控制机远端编排与旧版兼容层（第二阶段 `T03`：`Update/RemoteUpdateOrchestrator.cs` + `LegacyRemoteUpdateScriptBuilder.cs` + `RemoteUpdateTransport.cs`）**：
   - 新增薄传输抽象 `IRemoteUpdateTransport` 与默认实现 `MirrorRemoteUpdateTransport`（基于内部 `BufferedCommandContext` 静默包装 `MirrorExecRunner` / `MirrorFileTransferRunner` 并复用 `MirrorPingService`，确保内部探测/传输绝不污染外层 `--output json` 的 `stdout`）；支持 `DefaultE2ee` 及遇 `e2ee_required` 自动基于已钉扎公钥重试加密；
   - 支持 `-t <alias|agentId>` 与 `--all [--tag <tag>] [--dry-run] [--concurrency <n>] [--verify-timeout <sec>]`（以及 `--check` 与 `-t`/`--all` 组合只读探测）：并发默认 `2`（范围 `1–8`）；`--all` 下离线主机记为 `skipped_offline` 不阻塞在线主机，`-t` 显式单机离线返回 `failed`（`agent_offline`）；
   - 远端轻量探测（优先零 `--shell` 直接 `argv`：`dotrack --version`、`dotrack plugin list --output json`、`dotrack mirror service status --output json`、`dotrack mirror update --help`、以及 `uname -m` / PowerShell `OSArchitecture`），同时记录升级前 `generationBefore`；拦截远端 `[linked]` 插件，同版本跳过（`--force` 覆盖），`--dry-run` 返回完整执行计划零写入；
   - 双路分发：未传 `--archive` 且远端支持 `mirror update` 时优先让远端直拉源站；远端直拉因网络隔离失败、用户显式传 `--archive` 或远端为旧版（无 `mirror update`）时，自动回退控制机准备对应 RID 归档（跨 RID 本地下载时强制 `SkipPrecheck = true`，避免跨平台执行远端二进制）并经 `mirror push --overwrite` 传至远端工作目录内相对暂存路径 `.dotrack-mirror-update-<updateId>/<assetName>`（天然兼容 `allowedTransferRoots`）；
   - 旧版远端 Agent 走 `LegacyRemoteUpdateScriptBuilder` 生成 Windows（UTF-16 Task Scheduler XML + PowerShell 脱钩回滚脚本）与 macOS/Linux（独立会话脱钩 + `launchctl`/`systemctl --user`/`detached` + 备份回滚脚本）上传触发；
   - 触发后轮询 `mirror ping` 验证 `generation > generationBefore`（默认 45s 超时，遇超时回读远端 `update-state.json` 报告是否回滚），上线后复核 `--version`、`plugin list --output json`、`doctor --skip-network --output json`（`healthy=true`）与 `mirror service status`，并清理远端与控制机临时目录；遇到 `policy_denied` / `path_denied` 时返回明确的可操作策略受限诊断。

### 2. CLI 与 JSON / 退出码契约
- 命令入口：`dotrack mirror update`（`MirrorUpdateCommand : CommandBase<MirrorRootCommand>`），并同步在 `MirrorShortcutManager.KnownSubcommands` 增加 `"update"`（确保 `dm update` 正确转发）。
- 第一阶段本机参数：`--check`、`--version <semver|latest>`、`--source <baseUrl|github>`、`--archive <path>`、`--sha256 <hex>`、`--no-restart`、`--allow-foreground-stop`、`--allow-insecure-http`、`--prune`、`--force`、`--local`（显式声明本机模式，默认即本机）；第二阶段扩展 `-t`/`--target`、`--all`、`--tag`、`--dry-run`、`--concurrency`。
- 互斥选项在执行前统一校验并抛 `CommandUsageException`（退出码 `2`）：
  - `--check` 与 `--archive`、`--sha256`、`--no-restart`、`--allow-foreground-stop`、`--prune` 互斥；
  - `--sha256` 仅允许配合 `--archive` 使用；
  - `--archive` 与 `--source` 互斥。
- 输出契约：`--output json` 仅在 `stdout` 输出单条 JSON（含 `schemaVersion`、`mode`、`targetVersion`、`results[]`），过程日志与诊断信息仅写 `stderr`。
- 退出码：`0`（成功或已是最新/`--check` 完成）、`2`（参数用法错误）、`130`（用户 Ctrl+C 取消）、`255`（下载/校验/预检/前台阻断/替换失败）。

### 3. 回退策略
- 本机替换失败时由脱钩执行器自动从备份目录还原并重启原服务，同时记录 `update-state.json`（`rolledBack: true`）。
- 全部代码变更仅新增 `Update/` 子目录、`MirrorUpdateCommand` 与新增配置键，不修改既有命令、协议帧或存储 schema，若出现回归可按子任务提交粒度干净回退。

## Implementation steps / 实施步骤

### 第一阶段：本机自升级闭环（当前实施）
1. **T01（`bundle-update-manager`）**：实现 `MirrorUpdateModels.cs`、`MirrorBundleUpdateManager.cs`、新增错误码及纯内存单测，验证 A01 与 `--check` 解析逻辑（含多插件仓标签前缀筛选、自定义 `--source` 布局与隔离 `DOTRACK_HOME` 预检）。
2. **T02（`self-updater-core`）**：基于 T01 实现 `MirrorInstallInspector.cs`、`UpdateStateStore.cs`、`MirrorSelfUpdater.cs` 及三平台脱钩逻辑（含纯客户端无服务路径、遮蔽检测与 `--prune`）纯内存单测，验证 A02–A04。
3. **T04-Phase1（`cli-wiring-and-docs` 第一阶段）**：基于 T01–T02 完成 `MirrorConfigurationKeys`/`MirrorSettings`、`MirrorUpdateCommand.cs`（本机完整能力）、`MirrorPlugin.cs` DI 装配、`MirrorShortcutManager.KnownSubcommands` 补 `"update"`、`MirrorUpCommand` `AgentVersion` 修正、双语文档与 `dotrack-mirror` Skill 同步，由验收成员独立审查并运行全量门禁，沉淀 `docs/verification/20261225-mirror-update.md`。

### 第二阶段：远端单机与批量编排（后续推进）
4. **T03（`remote-update-orchestrator`）**：基于第一阶段本机自升级闭环，实现 `RemoteUpdateOrchestrator.cs`、`LegacyRemoteUpdateScriptBuilder.cs`、`MirrorUpdateCommand` 远端参数（`-t` / `--all` / `--tag` / `--dry-run` / `--concurrency`）与对应单测/文档验收，验证 A05。

## Tasks and dependencies / 任务拆解与依赖

- 方案修订与授权依据：修订 `r2`，工作目录 `D:/SourceCodes/mywork/dotrack-plugins`，当前协作频道 `0SN6XTRKC07TZ`（`messageSeq: 1–2`）。

| 阶段 | ID | 任务文档 | 直接前置依赖 | 预期交付与验收归属 |
| --- | --- | --- | --- | --- |
| 第一阶段 | T01 | `docs/task/20261225-mirror-update/T01-bundle-update-manager.md` | 无 | `MirrorUpdateModels`、`MirrorBundleUpdateManager`、新增错误码与纯内存单测（A01、A02） |
| 第一阶段 | T02 | `docs/task/20261225-mirror-update/T02-self-updater-core.md` | T01 | `MirrorInstallInspector`、`UpdateStateStore`、`MirrorSelfUpdater` 三平台脱钩与回滚单测（A02–A04） |
| 第一阶段 | T04-P1 | `docs/task/20261225-mirror-update/T04-cli-wiring-and-docs.md` | T01, T02 | 本机 `MirrorUpdateCommand`、配置键与 DI 装配、`dm` 快捷方式同步、`AgentVersion` 修正、双语文档/Skill 与全量门禁验收（A06–A07） |
| 第二阶段 | T03 | `docs/task/20261225-mirror-update/T03-remote-update-orchestrator.md` | 第一阶段完成 | `RemoteUpdateOrchestrator`、`LegacyRemoteUpdateScriptBuilder`、远端 CLI 参数与编排单测（A05） |

## Checks and review / 检查与审查记录

- **检查入口**（实施与验收阶段必跑）：
  - `dotnet build Dotrack.Plugins.sln -c Release`（`net8.0;net10.0` 零警告）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"`
  - `bash scripts/pack-plugins.sh --output ./artifacts/packages`
  - `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)`
  - `python scripts/agent.py check`
  - 仓内相对 Markdown 链接校验（0 断链）
- **当前审查结论**：第一阶段已于 `b9a6cf5` 验收提交；`2026-12-26` 用户于频道 `0SN6XTRKC07TZ`（`messageSeq: 15`）授权推进第二阶段（`T03` 远端单机与批量升级编排 + CLI/文档/Skill 同步 + 独立验收），现已置为 `Accepted`（修订 `r3`）并正式启动实施。
