# Plan / 计划：mirror-update

最后修改时间: 2026-12-25 14:16:00

## Review status / 审查状态

Draft

## Intent basis / 意图依据

- 意图文档：`docs/intent/20261225-mirror-update.md`（状态：`Draft`）
- 配套原理与实现指引：`docs/guides/mirror-update-guide.zh-CN.md`（[English](../guides/mirror-update-guide.md)）
- 覆盖验收标准：`A01`、`A02`、`A03`、`A04`、`A05`、`A06`、`A07`

## Technical decisions / 技术设计与决策

### 1. 分层架构：本机自升级原语 + 控制机远端编排
为避免把跨网段升级写死为脆弱的一次性脚本，也避免修改 `mirror-v1` 线缆协议或 `Dotrack` 宿主内核，整个功能按四层解耦设计：

1. **下载源与预检层（`Update/MirrorBundleUpdateManager.cs`）**：
   - 沿用现有 `Relay/RelayBinaryManager.cs` 的 `HttpClient` 注入模式与 `checksums.txt` 解析规则，支持纯内存 `InMemoryHttpMessageHandler` 单测；
   - 默认基址为 GitHub Releases（`leoninew/dotrack-plugins`），通过 `--source`、`DOTRACK_MIRROR__UPDATEBASEURL` 或 `mirror:updateBaseUrl` 支持私有 R2 / 内网制品库（代码与默认配置零硬编码私服地址），通过 `--archive` 支持完全离线包；
   - 在线下载仅允许 `https://`（显式 `--allow-insecure-http` 除外），强制校验 `checksums.txt` SHA-256；解压阶段严格防 Zip Slip / Tar Slip；替换前强制执行暂存二进制 `--version` 与 `plugin list` 预检。
2. **安装形态识别与配置保底层（`Update/MirrorInstallInspector.cs` + `UpdateStateStore.cs`）**：
   - 自动检测 `AppContext.BaseDirectory/bundled-plugins/dotrack-plugin-mirror/dotrack-plugin.json`，区分三类形态：
     - `bundled_fixed`：固定无版本目录的 `[bundled]` 便携包（常见于 Windows）；
     - `bundled_versioned_symlink`：带版本号子目录 + 软链指向的 `[bundled]` 便携包（常见于 macOS）；
     - `installed_plugin`：独立 `dotrack` 宿主 + `[enabled]` 用户安装插件（路线 B）。
   - 替换前检查生效 `mirror:relayUrl` 是否仅来源于 `defaults/config.json`，若是则自动写入用户 `--base` 配置，彻底消除跨版本 `defaults/config.json` 差异导致的断连或交互命令失效。
   - 使用既有 `AtomicJsonFileStore` 在 `<DataDir>/mirror/update-state.json` 原子记录状态机阶段（`staged` → `prechecked` → `stopping` → `swapping` → `restarting` → `completed` | `rolled_back` | `failed`），零密钥落盘。
3. **三平台脱钩自升级执行器（`Update/MirrorSelfUpdater.cs`）**：
   - 解决 `RemoteProcessExecutor` 的 `Process.Kill(entireProcessTree: true)` 进程树连坐终止与 Windows 运行期文件锁：
     - **Windows**：生成独立 PowerShell 升级脚本并通过 `schtasks /Create /XML`（`conhost.exe --headless`，规避 `/TR` 261 字符上限与黑窗）交给系统 `Task Scheduler` 外部触发；脚本延迟 3s 等当前命令返回 → 停 `DotrackMirrorAgent-<profile>` → 轮询确认 `dotrack.exe` 独占写锁释放 → 完整备份旧目录 → 替换 `dotrack.exe`、`bundled-plugins/`、`defaults/` → 任意失败从备份自动还原并拉起旧服务 → 正常拉起新服务并写入 `update-state.json` → 自删临时计划任务。
     - **macOS**：新版本解压至独立版本目录（零文件锁冲突）→ 清理隔离属性 → `ln -sfn` 原子切换软链 → 更新 LaunchAgent `.plist` 并执行 `plutil -lint` 校验 → 通过独立会话（`setsid`）延迟执行 `launchctl bootout → bootstrap → kickstart -k`。
     - **Linux**：利用 POSIX 运行中 ELF 可原子 `rename()` 替换的特性替换二进制与 `bundled-plugins/` → 独立会话执行 `systemctl --user restart dotrack-mirror-agent-<profile>.service`（无 systemd 容器则停旧 detached PID 并以新二进制运行 `mirror up -b`）。
   - 前台非托管进程保护：`hostingMode=foreground` 时默认拒绝静默终止，返回 `[mirror:foreground_agent_running]`（退出码 `255`），仅在用户显式传 `--allow-foreground-stop` 时继续。
4. **控制机远端编排与旧版兼容层（`Update/RemoteUpdateOrchestrator.cs` + `LegacyRemoteUpdateScriptBuilder.cs`）**：
   - 支持 `-t <alias|agentId>` 与 `--all [--tag <tag>] [--dry-run] [--concurrency <n>]`（并发默认 `2`，上限 `8`，防止同时经中继推送多个 10 MiB 大包触发 60s `transfer_timeout`）；
   - 先单次远程探测 OS/Arch（RID）、当前宿主与插件版本、安装形态、升级前 `generation` 与远端是否具备 `mirror update` 子命令；同版本自动跳过（`--force` 覆盖）；
   - 优先让远端从 `--source`/GitHub 直拉并校验 SHA-256；远端直拉不可用或显式传 `--archive` 时，自动由控制机 `mirror push --overwrite` 分发；
   - 远端为旧版本（尚无 `mirror update` 子命令）时，自动下发 `LegacyRemoteUpdateScriptBuilder` 生成的外部脱钩脚本完成首次纳管升级；
   - 触发后轮询 `mirror ping` 验证 `generation` 严格递增上线，并远程复核 `--version`、`plugin list`、`doctor --skip-network` 与 `mirror service status`，随后清理远端临时目录与旧备份。

### 2. CLI 与 JSON / 退出码契约
- 命令入口：`dotrack mirror update`（`MirrorUpdateCommand : CommandBase<MirrorRootCommand>`）。
- 互斥选项在执行前统一校验并抛 `CommandUsageException`（退出码 `2`）：
  - `-t` 与 `--all` 互斥；`--local` 与 `-t`/`--all` 互斥；
  - `--check` 与 `--archive`、`--no-restart`、`--allow-foreground-stop` 互斥；
  - `--tag` 仅允许配合 `--all` 使用；`--concurrency` 须为 `1–8`。
- 输出契约：`--output json` 仅在 `stdout` 输出单条 JSON（含 `schemaVersion`、`mode`、`targetVersion`、`results[]`），过程日志与诊断信息仅写 `stderr`。
- 退出码：`0`（全部成功或均已最新/预演通过）、`2`（参数用法错误）、`255`（下载/校验/预检/远端传输或任一目标升级失败）。

### 3. 回退策略
- 本机替换失败时由脱钩执行器自动从备份目录还原并重启原服务，同时记录 `update-state.json`（`rolledBack: true`）。
- 全部代码变更仅新增 `Update/` 子目录、`MirrorUpdateCommand` 与新增配置键，不修改既有命令、协议帧或存储 schema，若出现回归可按子任务提交粒度干净回退。

## Implementation steps / 实施步骤

1. **T01（`bundle-update-manager`）**：实现 `MirrorUpdateModels.cs`、`MirrorBundleUpdateManager.cs`、新增错误码及纯内存单测，验证 A01 与 `--check` 解析逻辑。
2. **T02（`self-updater-core`）**：基于 T01 实现 `MirrorInstallInspector.cs`、`UpdateStateStore.cs`、`MirrorSelfUpdater.cs` 及三平台脱钩逻辑的纯内存单测，验证 A02–A04。
3. **T03（`remote-update-orchestrator`）**：基于 T01/T02 实现 `RemoteUpdateOrchestrator.cs`、`LegacyRemoteUpdateScriptBuilder.cs` 及单测，验证 A05。
4. **T04（`cli-wiring-and-docs`）**：基于 T01–T03 完成 `MirrorConfigurationKeys`/`MirrorSettings`、`MirrorUpdateCommand.cs`、`MirrorPlugin.cs` DI 装配、双语文档与 `dotrack-mirror` Skill 同步，运行全量质量门禁并沉淀 `docs/verification/20261225-mirror-update.md`，验证 A06–A07。

## Tasks and dependencies / 任务拆解与依赖

- 方案修订与授权依据：修订 `r1`，工作目录 `D:/SourceCodes/mywork/dotrack-plugins`，授权来源 Conflua 频道 `0SJ8N5QFG024Q` 消息 `messageSeq: 37`（父任务 `T1`：`0SMTW3TYC0AKR`）。

| ID | 频道任务 | 任务文档 | 直接前置依赖 | 预期交付与验收归属 |
| --- | --- | --- | --- | --- |
| T01 | `T2` | `docs/task/20261225-mirror-update/T01-bundle-update-manager.md` | 无 | `MirrorUpdateModels`、`MirrorBundleUpdateManager`、新增错误码与纯内存单测（A01、A02） |
| T02 | `T3` | `docs/task/20261225-mirror-update/T02-self-updater-core.md` | T01 (`T2`) | `MirrorInstallInspector`、`UpdateStateStore`、`MirrorSelfUpdater` 三平台脱钩与回滚单测（A02、A03、A04） |
| T03 | `T4` | `docs/task/20261225-mirror-update/T03-remote-update-orchestrator.md` | T01 (`T2`), T02 (`T3`) | `RemoteUpdateOrchestrator`、`LegacyRemoteUpdateScriptBuilder` 与编排单测（A05） |
| T04 | `T5` | `docs/task/20261225-mirror-update/T04-cli-wiring-and-docs.md` | T01 (`T2`), T02 (`T3`), T03 (`T4`) | `MirrorUpdateCommand`、配置键与 DI 装配、双语文档与 Skill 同步、全量门禁与验收报告（A06、A07） |

- 集成顺序与责任：严格按 `T01 → T02 → T03 → T04` 依次集成（文件写边界相互正交）；其中 T01 仅新增模型与下载校验层，T02 独占 `MirrorInstallInspector`/`UpdateStateStore`/`MirrorSelfUpdater`，T03 独占远端编排与旧版脚本生成，T04 负责统一 CLI/DI 入口、双语文档与最终全量门禁回归。

## Checks and review / 检查与审查记录

- **检查入口**（实施与验收阶段必跑）：
  - `dotnet build Dotrack.Plugins.sln -c Release`（`net8.0;net10.0` 零警告）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"`
  - `bash scripts/pack-plugins.sh --output ./artifacts/packages`
  - `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)`
  - `python scripts/agent.py check`
  - 仓内相对 Markdown 链接校验（0 断链）
- **当前审查结论**：文档均处于 `Draft` 状态，已同步创建 Conflua 频道任务 `T1`–`T5`，待用户评审确认意图文档中的未决问题 Q1/Q2 并将状态置为 `Accepted` 后启动 T01 实施。
