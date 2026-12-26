# Intent / 意图：mirror-update

最后修改时间: 2026-12-26 18:28:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **场景与痛点**：
  - 当前 `dotrack-plugin-mirror` 存在两类主流部署形态：
    1. **路线 A（内置 `[bundled]` 便携压缩包）**：单文件自包含 `dotrack` 宿主 + `bundled-plugins/dotrack-plugin-mirror/` + `defaults/config.json`，广泛部署在 Windows / macOS / Linux 远端被控机上并由用户级后台服务（Windows `schtasks`、macOS `launchd`、Linux `systemd --user`）托管；
    2. **路线 B（独立 `dotrack` 宿主 + `[enabled]` 插件）**：例如 `dotnet tool` 或官方安装脚本安装的宿主，配合 `dotrack plugin install/upgrade` 管理插件层。
  - 在需要同步升级宿主（例如 `Dotrack 0.0.3 → 0.0.4`）与内置插件（例如 `0.2.5/0.2.6 → 0.2.7`）时，仅靠 `dotrack plugin upgrade` 无法升级宿主二进制与 `[bundled]` 整包；若通过 `dotrack mirror exec` 在远端手工覆盖文件，会同时遭遇三类高危问题：
    1. **Windows 运行期文件占用锁**：运行中的 `dotrack.exe` 及 ALC 加载的 DLL 无法原地覆写；
    2. **进程树连坐终止失联**：`RemoteProcessExecutor` 在流结束或 Agent 退出时会执行 `Process.Kill(entireProcessTree: true)`，位于 Agent 子进程树内的升级脚本一旦停止旧 Agent 就会自杀中断，导致旧进程停机而新进程未拉起，远端失联；
    3. **跨版本配置与目录漂移**：旧版便携包（如 `0.2.5`）把 `mirror:relayUrl` 写入 `defaults/config.json`，新版（`0.2.6+`）默认不写中继地址；macOS 常见按版本号分目录部署并经 `~/.local/bin/dotrack` 软链与 LaunchAgent `.plist` 引用旧路径。
- **目标**：
  1. 沉淀《Dotrack Mirror 自升级原理与实现指引》双语文档（`docs/guides/mirror-update-guide.zh-CN.md` / `docs/guides/mirror-update-guide.md`），清晰区分当前已验证的手工脱钩升级方案与计划中的 `dotrack mirror update` 自动化能力；
  2. 为 `dotrack-plugin-mirror` 设计并实现一等命令 `dotrack mirror update`，支持：
     - **本机自升级**：自动识别安装形态（`[bundled]` 便携压缩包 vs `[enabled]` NuGet 插件），完成 SHA-256 强制校验、新二进制预检、配置迁移保底、脱钩进程树替换重启与失败自动回滚；
     - **远端单机与批量升级（`-t <host>` / `--all`）**：复用现有 `mirror hosts`/`push`/`exec`/`ping` 控制面，优先远端直拉源站并支持离线包 `mirror push` 回退，兼容尚未内置 `mirror update` 的旧版远端 Agent，并以 `generation` 递增与 `doctor` 闭环验收。
- **硬约束**：
  - 严禁在代码、测试、脚本或公开文档中硬编码任何私有中继地址、私服域名或个人对象存储直链；私有更新基址仅通过 CLI `--source`、环境变量 `DOTRACK_MIRROR__UPDATEBASEURL` 或用户配置 `mirror:updateBaseUrl` 注入。
  - 严格遵守 `Dotrack` 平台契约（双目标 `net8.0;net10.0`、零编译警告、不引用宿主内部实现、`stdout` 业务输出与 `stderr` 诊断严格分离、不向配置文件明文写入任何密钥）。

## Scope / 范围

- **纳入范围**：
  - **原理与指引文档**：新增双语 `docs/guides/mirror-update-guide.zh-CN.md` 与 `docs/guides/mirror-update-guide.md`。
  - **下载源与校验层（`MirrorBundleUpdateManager`）**：支持默认 GitHub Releases（`leoninew/dotrack-plugins`）、自定义 `--source <baseUrl>` / `mirror:updateBaseUrl`、本地离线 `--archive <path>`；支持 `--version <ver|latest>`、`--check` 仅探测不写入；强制校验 `checksums.txt` SHA-256 与解压后新二进制预检（`--version` + `plugin list`）。
  - **本机脱钩自升级器（`MirrorSelfUpdater`）**：
    - 自动识别路线 A（`[bundled]` 固定目录 / 版本目录 + 软链）与路线 B（`[enabled]` 用户插件）；
    - 自动迁移仅来自 `defaults/config.json` 的 `mirror:relayUrl` 至用户 `--base` 配置；
    - 三平台脱钩执行与失败回滚（Windows `schtasks /Create /XML` + 独占锁轮询、macOS 版本目录并存 + `ln -sfn` + LaunchAgent 刷新 + `setsid` 会话重启、Linux ELF 原子 `rename` + `systemctl --user restart` / detached 重拉）；
    - 持久化 `<DataDir>/mirror/update-state.json` 记录状态与回滚证据；前台非托管模式默认保护不静默终止（除非显式 `--allow-foreground-stop`）。
  - **远端编排层（`RemoteUpdateOrchestrator`）**：支持 `-t <alias|agentId>` 与 `--all [--tag <tag>] [--dry-run] [--concurrency <n>]`；远端探测 OS/Arch/当前版本/安装形态（同版本自动跳过，支持 `--force`）；优先远端从 `--source` 直拉，失败或 `--archive` 走控制机 `mirror push`；兼容无 `mirror update` 子命令的旧版远端 Agent；升级后轮询 `mirror ping` 等待 `generation` 递增并复核 `--version`、`plugin list` 与 `doctor --skip-network`。
  - **CLI 与文档同步**：新增 `dotrack mirror update` 命令组与配置键 `mirror:updateBaseUrl`，完善 `--output text|json` 与退出码契约，并同步更新双语用户手册、指南与 `dotrack-mirror` Agent Skill。
- **明确不纳入范围**：
  - 不修改 `mirror-v1` 线缆协议帧格式与 Go 中继代码；
  - 不在宿主 `Dotrack.Core` / `Dotrack.Host` 仓库新增接口或破坏 `HostApiVersion 0.2` 契约；
  - 不实现后台无人值守自动静默升级（Auto-Update Daemon），所有升级必须由用户显式触发；
  - 不负责升级 Go 中继服务端二进制（中继二进制仍由 `dotrack mirror relay download/start` 独立管理）；
  - 本阶段仅沉淀意图、计划、子任务文档与双语原理指引，不直接改动生产代码或触发发版。

## Acceptance criteria / 验收标准

- **A01（下载源解析与强制校验）**：`MirrorBundleUpdateManager` 正确解析 `--version latest|<semver>`、`--source <baseUrl|github>`、`mirror:updateBaseUrl` 与本地 `--archive`；在线下载强制校验 `checksums.txt` 中对应平台归档的 SHA-256，校验不匹配或归档缺失时以 `[mirror:checksum_mismatch]` / `[mirror:download_failed]` 失败并中止，绝不进入替换阶段；归档解压后必须通过新二进制 `--version` 与 `plugin list` 预检。
- **A02（安装形态识别与配置保底）**：准确区分 `[bundled]` 便携包（固定目录 vs 版本子目录 + 软链）与 `[enabled]` 独立宿主插件；当生效的 `mirror:relayUrl` 仅来源于 `defaults/config.json`（用户 `--base` 未写入）时，替换前自动持久化到用户 `--base` 配置，确保升级后不丢失中继地址；`--check` 仅返回当前版本与目标版本对比结果，零文件写入、零服务重启。
- **A03（三平台脱钩自升级与失败回滚）**：
  - Windows 通过外部一次性计划任务（`schtasks /Create /XML` + `conhost --headless`，规避 `/TR` 261 字符上限）脱离 `dotrack.exe` 进程树，完成停服、独占文件锁等待、备份、替换、重启与自删临时任务；
  - macOS 采用版本目录并存 + `ln -sfn` 原子切换软链 + LaunchAgent `.plist` 刷新校验（`plutil -lint`）+ 独立会话（`setsid`）执行 `bootout → bootstrap → kickstart -k`；
  - Linux 采用 ELF 原子 `rename` + `bundled-plugins/` 替换 + 脱钩触发 `systemctl --user restart`（或无 systemd 时停旧 detached PID 并用新二进制 `mirror up -b`）；
  - 任一替换步骤失败时自动从备份恢复旧文件并重新拉起旧服务，同时在 `<DataDir>/mirror/update-state.json` 记录 `rolledBack: true` 与失败原因。
- **A04（前台进程安全保护与路线 B 委托）**：检测到本机处于 `hostingMode=foreground` 且未传 `--allow-foreground-stop` 时，拒绝静默终止前台进程并返回明确错误码与恢复提示；路线 B（`[enabled]` 非便携包）时正确执行插件层更新（离线 `.nupkg` 或在线 NuGet）并在宿主落后时输出明确的宿主升级命令提示。
- **A05（远端单机与批量编排）**：`dotrack mirror update -t <host>` 与 `--all [--tag <tag>] [--dry-run] [--concurrency <n>]` 能先探测远端 OS/Arch/版本/安装形态（已是目标版本自动跳过，除非 `--force`）；支持远端直拉 `--source` 与 `mirror push` 回退两种分发路径；对尚未支持 `mirror update` 的旧版远端 Agent 自动走兼容回退脚本完成升级；触发后轮询 `mirror ping` 验证 `generation` 单调递增上线，并复核新版本与 `doctor --skip-network`。
- **A06（CLI 契约、双语文档与 Skill 同步）**：`--output json` 仅在 `stdout` 输出单条结构化 JSON（含 `schemaVersion`、`mode`、`results[]`、`fromVersion`、`toVersion`、`generationBefore/After`），诊断日志仅走 `stderr`；错误退出码符合 `0`/`2`/`255` 契约；不硬编码私服地址；中英双语手册、`docs/guides/` 与 `agent-plugins/dotrack-mirror/` 同步对齐。
- **A07（质量门禁）**：所有新增逻辑具备纯内存单元测试（遵循 `testing-policy`，零真实网络端口、零未标记子进程、0 警告），双目标 `net8.0;net10.0` 构建与全量测试通过，`python scripts/agent.py check` 零漂移。

- **验收标准补充（r2 评审加固）**：
  - **多插件仓 Release 解析**：`--version latest` 在 GitHub 源上必须按 `dotrack-plugin-mirror-v*` 前缀筛选非预发布 Release 中的最高 SemVer，不得依赖仓级 `/releases/latest`（避免同仓其他插件或中继发版导致误命中）；自定义 `--source <baseUrl>` 须支持 `<baseUrl>/dotrack-plugin-mirror-v<ver>/checksums.txt`、扁平 `<baseUrl>/checksums.txt` 与可选 `<baseUrl>/latest.json`。
  - **隔离预检**：暂存新二进制预检必须在临时隔离的 `DOTRACK_HOME` 下执行 `--version` 与 `plugin list`，避免被宿主机已有用户插件或历史配置污染。
  - **遮蔽与纯客户端主机处理**：识别安装形态时须核对实际加载插件路径与 `plugins.json`（拦截 `[linked]` 本地调试插件被误覆写，对存在更高/同版本 `[enabled]` 遮蔽给出明确告警）；纯客户端/无后台服务主机在 Windows 上仍须走进程外等待自身 PID 退出后替换，在 Unix 上可直接同步原子替换。
  - **快捷方式与版本上报**：`MirrorShortcutManager.KnownSubcommands` 补充 `"update"`，macOS 版本目录切换时同步刷新指向旧版本路径的受管 `dm` 快捷方式；顺带修正 `MirrorUpCommand` 上报给中继的 `AgentVersion` 为真实插件版本。

## Workload and decomposition / 工作量与拆分

- 按两阶段渐进兑现（降低单次交付风险，确保本机原语稳固后再做远端批量编排）：
  - **第一阶段（本机自升级闭环，当前推进）**：
    - **T01（`bundle-update-manager`）**：下载源解析（GitHub Releases 前缀筛选 / 自定义 `--source` 契约 / 本地 `--archive`）、强制 `checksums.txt` SHA-256 校验、防 Slip 安全解压与隔离 `DOTRACK_HOME` 预检；
    - **T02（`self-updater-core`）**：依赖 T01；安装形态与遮蔽探测、`relayUrl` 迁移保底、前台进程保护、`MirrorSelfUpdater` 三平台脱钩执行器（含无服务纯控制机路径）、`update-state.json` 与自动回滚、路线 B 插件层委托；
    - **T04-Phase1（`cli-wiring-and-docs` 第一阶段）**：依赖 T01、T02；`MirrorUpdateCommand` 本机命令（`--check` / 本机自升级全部参数）与 DI/配置键 `mirror:updateBaseUrl` 装配、`dm` 快捷方式子命令同步、`AgentVersion` 修正、双语文档与 `dotrack-mirror` Skill 同步及全量验收；
  - **第二阶段（远端单机与批量编排，后续推进）**：
    - **T03（`remote-update-orchestrator`）**：远端 `-t` / `--all` 编排、直拉与 `mirror push` 回退、旧版远端兼容脚本、`generation` 递增探活验收、并发控制与策略受限诊断，以及对应 CLI/文档补齐。

## Questions and decisions / 未决问题与决定

- **已确认决定 1（零硬编码私服地址）**：默认源为 GitHub Releases（`leoninew/dotrack-plugins`，按 `dotrack-plugin-mirror-v*` 前缀筛选），私有 R2 或内网制品库必须通过 `--source`、`DOTRACK_MIRROR__UPDATEBASEURL` 或 `dotrack config set mirror:updateBaseUrl <url> --base` 显式配置。
- **已确认决定 2（强制 `checksums.txt` 校验）**：在线下载路径不提供跳过校验的静默降级；离线 `--archive` 允许传 `--sha256 <hex>` 可选校验，并在替换前强制运行隔离环境下的新二进制预检。
- **已确认决定 3（Q1 — 路线 B 宿主升级边界）**：采用默认推荐方案——当本机为路线 B（`installed_plugin`）时，`dotrack mirror update` 仅升级插件层（调用 `dotrack plugin upgrade` 或本地 `.nupkg` 安装），若宿主版本落后于目标或 `minHostVersion`，仅输出明确的宿主升级指令提示（如 `dotnet tool update -g Dotrack.Host`），不越权自动修改全局工具。
- **已确认决定 4（Q2 — macOS 历史版本目录保留策略）**：macOS `bundled_versioned_symlink` 升级后默认保留最近 2 个版本目录（当前 + 上一个回滚兜底），仅在用户显式传入 `--prune` 时清理更早旧版本目录。
- **已确认决定 5（分阶段推进）**：第一阶段先完整兑现本机自升级闭环（T01 + T02 + 本机 CLI/配置/文档验收），第二阶段再推进 T03 远端 `-t`/`--all` 编排。

## Risks and review / 风险与审查记录

- **高风险项（远端失联防线）**：跨网段自升级若在停服后替换或重启失败会导致远端离线。缓解措施：
  1. 强制预检新二进制后再停旧服；
  2. 外部任务必须脱离 Agent 进程树（Windows Task Scheduler XML 任务、macOS `setsid`、Linux 独立进程/systemd）；
  3. 替换前完整备份旧目录，任意异常自动回滚旧文件并重新拉起原服务；
  4. 批量 `--all` 默认低并发（`2`）且支持 `--dry-run`，避免单次失误扩大故障面或打满中继带宽。
- **安全边界**：下载 URL 仅允许 `https://`（本地/测试显式允许 `--allow-insecure-http` 时才放行 `http://`）；解压强制校验 Zip Slip / Tar Slip 路径穿越，拒绝越界路径与符号链接逃逸。
- **授权来源**：
  - `2026-12-25` Conflua 频道 `0SJ8N5QFG024Q`（`messageSeq: 37`）授权按 `/conflua:flow` 沉淀初稿；
  - `2026-12-26` Conflua 频道 `0SN6XTRKC07TZ`（`messageSeq: 1–2`）授权由主责统筹拉起开发与验收成员推进第一阶段（本机自升级闭环）兑现，并将意图/计划置为 `Accepted`。
