[English](mirror-update-guide.md) | 简体中文

# Dotrack Mirror 自升级原理与 `mirror update` 设计指引

> **文档状态与边界声明**：
> - **第 1–2 节** 记录跨网段无失联升级原理与三阶段脱钩切换机制。
> - **第 3 节** 保留应急/手工回退路径与注意事项。
> - **第 4–6 节** 说明 **`dotrack mirror update`**：**第一阶段（本机 `--check` 与本机脱钩自升级）与第二阶段（远端 `-t` / `--all` 编排、直拉与 `mirror push` 回退、旧版远端兼容脚本、`generation` 探活与 `doctor` 复核）均已实现**。对应工程记录见 [意图文档](../intent/20261225-mirror-update.md) 与 [实施计划](../plan/20261225-mirror-update.md)。

---

## 1. 为什么跨网段升级不能“直接覆盖”

当被控机运行 **路线 A（内置 `[bundled]` 的自包含压缩包）** 且由后台服务托管时，通过 `dotrack mirror exec` 原地覆盖程序目录会触发三类确定性故障：

| 风险点 | 触发原因 | 后果 |
| --- | --- | --- |
| **1. Windows 运行期文件锁** | 正在运行的 `dotrack.exe` 及加载在插件 `AssemblyLoadContext` 中的 DLL 被操作系统锁定，无法覆写 | 覆盖报错，若文件已被半覆盖则下次启动崩溃 |
| **2. 进程树连坐终止（自杀断联）** | `RemoteProcessExecutor` 在流结束、超时或 Agent 退出时执行 `Process.Kill(entireProcessTree: true)` | 若升级脚本处于 Agent 子进程树内，一旦停掉旧 Agent，升级脚本自身也会被一并杀死，导致旧进程已停、新进程未起、远端彻底失联 |
| **3. 跨版本配置与目录漂移** | ① 早期便携包把 `mirror:relayUrl` 写在 `defaults/config.json`，`0.2.6+` 默认包只写 `allowCleartextSecretFallback: true`；② macOS 常见按版本号目录安装（`dotrack-plugin-mirror-<ver>-osx-arm64/`），软链与 LaunchAgent `.plist` 仍指向旧路径 | 升级后交互式 `mirror` 命令丢失默认中继地址，或重启后仍拉起旧版本二进制 |

> **路线 B（独立宿主 + `[enabled]` 插件）差异**：若仅需升级插件层，执行 `dotrack plugin upgrade dotrack-plugin-mirror`（或离线 `dotrack plugin install ./dotrack-plugin-mirror.<ver>.nupkg`）后重启 Agent 服务即可；仅当需要同步升级 `dotrack` 宿主二进制或升级整包 `[bundled]` 目录时，才需要执行下述脱钩自升级流程。

---

## 2. 三阶段脱钩自升级原理（已验证）

为了在**零人工登录远端主机**、**不丢失配对身份与中继连接**的前提下完成升级，整个流程拆成三个严格有序的阶段：

```mermaid
flowchart LR
    S1["阶段 1：无侵入预置与验活<br/>旧 Agent 保持在线"] --> S2["阶段 2：脱离进程树切换<br/>外部调度器停旧 / 替换 / 启新"]
    S2 --> S3["阶段 3：闭环验收与清理<br/>generation 递增 + doctor 核验"]
    S2 -. 任意步骤失败 .-> RB["从备份恢复旧目录<br/>重新拉起原服务"]
```

### 阶段 1：无侵入预置、预检与配置保底（旧 Agent 持续在线）

在停止任何旧进程之前，完成全部可提前验证的工作：

1. **分发与完整性校验**：将目标平台归档（`dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}`）下载或通过 `dotrack mirror push` 推送至临时目录，并严格校验 `checksums.txt` 中的 SHA-256。
2. **解压与新二进制预检**：解压到独立暂存目录（macOS 可直接解压到并行的版本目录），直接运行新二进制验证基础可执行性（macOS 如有浏览器隔离属性先清理 `xattr -dr com.apple.quarantine`）：
   ```bash
   ./<staged-dir>/dotrack --version
   ./<staged-dir>/dotrack plugin list
   ```
   任一命令失败即刻中止，旧 Agent 毫发无损。
3. **中继地址配置保底**：检查当前生效的 `mirror:relayUrl`；若仅来自旧包 `defaults/config.json` 而未落盘在用户基础配置，先执行一次：
   ```bash
   dotrack config set mirror:relayUrl https://relay.example.com --base
   ```
   保证替换为无硬编码中继的新包后，交互命令与后台服务配置都不漂移。

### 阶段 2：逃逸进程树执行切换与自动回滚

关键原则：**真正执行“停旧服 → 替换 → 启新服”的动作必须运行在 Agent 进程树之外**，并先延迟 2–3 秒让触发它的 `mirror exec` 正常返回退出码 `0`。

| 平台 | 进程树逃逸机制 | 替换策略 | 服务切换与回滚 |
| --- | --- | --- | --- |
| **Windows** (`schtasks`) | 注册一次性外部计划任务（归属系统 `Task Scheduler`，完全脱离 `dotrack.exe` 进程树与 Job Object）并触发 `/Run`；完成后自删临时任务 | 停止 `DotrackMirrorAgent-<profile>` → 轮询确认 `dotrack.exe` 独占写锁释放 → 备份旧目录 → 替换 `dotrack.exe`、`bundled-plugins/`、`defaults/` | 任意异常时从备份还原并执行 `schtasks /Run` 恢复旧服务；正常替换后执行 `schtasks /Run` 拉起新服务 |
| **macOS** (`launchd`) | 通过独立会话（`setsid` / Python `start_new_session=True`）拉起后台脚本，脱离 Agent 子进程组 | 版本目录并存（零文件锁冲突）→ `ln -sfn` 原子切换 `~/.local/bin/dotrack` → 更新 LaunchAgent `.plist` 并执行 `plutil -lint` 校验 | 执行 `launchctl bootout` → `bootstrap` → `kickstart -k` 切到新二进制；旧版本目录可保留至新版本在线验活后清理 |
| **Linux** (`systemd --user` / `detached`) | 独立会话进程或 `systemd-run --user` 触发重启 | 利用 POSIX 允许替换正在执行的 ELF inode 特性，先 `rename()` 原子替换 `dotrack` 二进制并替换 `bundled-plugins/` 与 `defaults/` | 执行 `systemctl --user restart dotrack-mirror-agent-<profile>.service`（无 systemd 容器则先停旧 PID 再由新二进制执行 `mirror up -b`） |

> **隧道平滑接管保障**：新进程使用同一份持久化在 `<DataDir>/mirror/device.json` 与 `ISecretStore` 的 Ed25519 身份连接中继。中继按单调递增 `generation` 自动接管新隧道并替换旧会话，所有已配对控制机的公钥钉扎与授权关系保持不变。

### 阶段 3：端到端闭环验收与清理

等待 5–15 秒后，从控制机按序核验：

1. `dotrack mirror ping -t <host>`：确认 `online=true` 且 `generation` 严格大于升级前值；
2. `dotrack mirror exec -t <host> -- dotrack --version` 与 `dotrack plugin list`：确认宿主与插件版本号均已切换至目标版本；
3. `dotrack mirror exec -t <host> -- dotrack doctor --skip-network --output json`：确认 `"healthy": true` 且插件 SHA-256 完整性校验通过；
4. `dotrack mirror exec -t <host> -- dotrack mirror service status`：确认 `serviceState=running`、`agentAlive=true`；
5. 清理临时解压目录、升级脚本与旧目录备份。

---

## 3. 应急/手工回退路径注意事项

正常情况下请直接使用 `dotrack mirror update`。仅在应急排查或必须手工执行跨网段升级时，须遵守以下硬规则：

1. **Windows 计划任务命令长度上限**：`schtasks /Create /TR` 超过 261 字符会直接报错；应先生成短路径封装 `.cmd` 或使用 `schtasks /Create /XML`。
2. **避免 Shell 嵌套引号转义失真**：优先在本地生成独立脚本文件（Unix 确保 LF 换行），经 `dotrack mirror push` 上传后直接执行，避免在 PowerShell / POSIX Shell 多层嵌套单双引号。
3. **避免高并发大包同时打满中继**：一次升级多台主机时，优先让远端从对象存储/Release URL 直拉并校验 SHA-256；必须经中继 `mirror push` 分发时建议将并发度控制在 1–2 台以内，防止触发 60s 发送窗口空闲超时（`transfer_timeout`）。
4. **切勿在未备份且未验活前删除旧目录或卸载服务**：旧目录备份仅在确认新版本 `ping` 与 `doctor` 均通过后再删除。

---

## 4. `dotrack mirror update` 命令契约与模块边界

### 4.1 命令形态

**第一阶段已实现（本机检查与本机自升级）**：

```bash
# 本机仅检查是否有可用更新（零写入、零重启）
dotrack mirror update --check [--version <semver|latest>] [--source <baseUrl|github>] [--allow-insecure-http] [--output json]

# 本机自升级（自动识别 [bundled] 便携包 vs [enabled] 独立插件）
dotrack mirror update \
  [--local] \
  [--version <semver|latest>] \
  [--source <baseUrl|github>] \
  [--archive <local-archive-or-nupkg>] \
  [--sha256 <expected-hex>] \
  [--no-restart] \
  [--allow-foreground-stop] \
  [--allow-insecure-http] \
  [--prune] \
  [--force] \
  [--output json]
```

**互斥校验规则**（违反返回退出码 `2`）：
- `--check` 与 `--archive`、`--sha256`、`--no-restart`、`--allow-foreground-stop`、`--prune` 互斥；
- `--sha256` 仅可搭配 `--archive` 使用；
- `--archive` 与 `--source` 互斥。

**第二阶段已实现（远端单机与批量编排）**：

```bash
# 远端单机升级或仅检查/预演
dotrack mirror update -t <alias|agentId> [--version <semver|latest>] [--source <baseUrl|github>] [-r <relayUrl>] [--verify-timeout 45] [--check|--dry-run] [--output json]
dotrack mirror update -t <alias|agentId> --archive <path> [--sha256 <hex>] [--output json]

# 远端批量升级（按标签筛选、预演与低并发控制，默认并发 2、范围 1–8）
dotrack mirror update --all [--tag <tag>] [--version <semver|latest>] [--source <baseUrl|github>] [-r <relayUrl>] [--concurrency 2] [--verify-timeout 45] [--check|--dry-run] [--output json]
```

**补充远端互斥规则**（违反返回退出码 `2`）：
- `--local` 与 `-t|--target`、`--all` 互斥；`-t|--target` 与 `--all` 互斥；
- `--tag` 仅可搭配 `--all` 使用；
- `--dry-run` 仅用于远端模式（与 `--local`、`--check` 互斥，且须指定 `-t` 或 `--all`）；
- `-r|--relay` 仅用于远端模式（与 `--local` 互斥，且须指定 `-t` 或 `--all`）；
- `--concurrency` 范围 `1–8`（默认 `2`），`--verify-timeout` 范围 `1–600` 秒（默认 `45`）；
- `--check` 可分别搭配 `--local`、`-t` 或 `--all [--tag]`，但不可与修改类选项或 `--dry-run` 同传。

### 4.2 下载源优先级与自定义 `--source` 布局（零硬编码私服）

非机密配置项 `mirror:updateBaseUrl`（对应环境变量 `DOTRACK_MIRROR__UPDATEBASEURL`），解析优先级从高到低为：

1. CLI `--archive <path>`（纯离线本地 `.zip` / `.tar.gz` / `.tgz` / `.nupkg`）
2. CLI `--source <baseUrl|github>`
3. 环境变量 `DOTRACK_MIRROR__UPDATEBASEURL`
4. 插件 Profile（`<DataDir>/mirror/profiles/<profile>.json`）
5. 宿主 `IConfiguration`（`dotrack config set mirror:updateBaseUrl https://releases.example.com/dotrack/bundles --base`）
6. 默认源：GitHub Releases（`leoninew/dotrack-plugins`，按 `dotrack-plugin-mirror-v*` 前缀筛选非草稿、非预发布的最高 SemVer；仅在 API `403`/`429` 限流时降级请求 `/releases/latest` 并核对标签前缀）

自定义 `--source <baseUrl>` 布局契约：
- 显式 `--version <ver>`：依次探测 `<baseUrl>/dotrack-plugin-mirror-v<ver>/checksums.txt` → `<baseUrl>/<ver>/checksums.txt` → 扁平 `<baseUrl>/checksums.txt`（遇 `404` 逐级回退，清单必须包含目标 RID 归档）。
- `--version latest`：优先探测 `<baseUrl>/latest.json`（`{"version":"..."}`），`404` 时回退解析扁平 `<baseUrl>/checksums.txt` 中对应 `<rid>` 的最高非预发布 SemVer；均不可解析时抛 `[mirror:update_source_invalid]` 并提示显式传 `--version`。
- 仅放行 `https://`（仅在测试环境显式传 `--allow-insecure-http` 时允许 `http://`）；在线下载强制校验 `checksums.txt` SHA-256。

### 4.3 模块边界与职责划分

| 模块路径 | 状态 | 核心职责 |
| --- | --- | --- |
| `Update/MirrorUpdateModels.cs` | 已实现 | 共享常量、枚举、严格 SemVer 比较器 `MirrorSemVer`、`MirrorUpdateException` 与请求/结果/状态记录模型 |
| `Update/MirrorBundleUpdateManager.cs` | 已实现 | 版本解析（GitHub 前缀过滤 / 自定义 `--source`）、强制 `checksums.txt` 常量时间 SHA-256 校验、防 Zip/Tar Slip 与符号链接安全解压、隔离临时 `DOTRACK_HOME` 新二进制 `--version` + `plugin list` 预检 |
| `Update/MirrorInstallInspector.cs` | 已实现 | 探测 `bundled_fixed` / `bundled_versioned_symlink` / `installed_plugin`、`[linked]` 与 `[enabled]`/`[disabled]` 遮蔽状态、以及 `defaults/config.json` `relayUrl` 迁移需求 |
| `Update/UpdateStateStore.cs` | 已实现 | 复用 `AtomicJsonFileStore` 原子持久化 `<DataDir>/mirror/update-state.json` |
| `Update/MirrorSelfUpdater.cs` | 已实现 | `relayUrl` 配置保底、前台进程保护、三平台脱钩替换/回滚（含纯客户端无服务路径）、macOS 默认保留 2 版本与 `--prune`、路线 B 插件升级委托与宿主升级提示 |
| `Commands/MirrorUpdateCommand.cs` | 已实现（本机 + 远端） | CLI 参数校验、互斥约束、本机与远端 `text`/`json` 输出、退出码 `0`/`2`/`130`/`255` |
| `Update/RemoteUpdateTransport.cs` | 已实现 | 静默 `BufferedCommandContext` 包装 `MirrorPingService`/`MirrorExecRunner`/`MirrorFileTransferRunner`，支持 `e2ee_required` 自动加密重试 |
| `Update/LegacyRemoteUpdateScriptBuilder.cs` | 已实现 | 面向无 `mirror update` 的旧版远端 Agent 生成三平台脱钩自升级脚本（含隔离 `DOTRACK_HOME` 预检、`relayUrl` 迁移与回滚） |
| `Update/RemoteUpdateOrchestrator.cs` | 已实现 | 远端 `-t` / `--all` 编排、并发限流、零 `--shell` 探测、直拉与跨 RID `SkipPrecheck=true` + 相对路径 `mirror push` 回退、旧版兼容、`generation` 递增轮询与 `doctor` 复核 |

---

## 5. 状态机、安全边界与 JSON 输出契约

### 5.1 `update-state.json` 持久化状态

脱钩自升级过程在 `<DataDir>/mirror/update-state.json` 原子写入以下非机密字段（绝不含密钥或令牌）：

- `schemaVersion`、`updateId`、`startedAtUtc`、`updatedAtUtc`、`completedAtUtc`
- `fromHostVersion`、`fromVersion`、`toHostVersion`、`toVersion`
- `installKind`（`bundled_fixed` / `bundled_versioned_symlink` / `installed_plugin`）
- `stage`（`staged` → `prechecked` → `stopping` → `swapping` → `restarting` → `completed` | `rolled_back` | `failed`）
- `rolledBack`（`bool`）、`errorCode`、`errorMessage`、`logFilePath`、`backupDirectory`

### 5.2 JSON 输出契约（`--output json`）

`stdout` 仅输出单条结构化 JSON 对象，所有警告与诊断仅写 `stderr`：
- `--check`（本机）：`schemaVersion`（`1`）、`ok`、`mode`（`"check"`）、`targetVersion`、`installKind`、`currentVersion`、`updateAvailable`、`rid`、`assetName`、`expectedSha256`、`sourceKind`、`resolvedSourceUrl`、`checksumsUrl`、`releaseTag`、`relayUrlNeedsMigration`、`shadowKind`、`warnings`、`results[]`；
- 本机升级：`schemaVersion`（`1`）、`ok`、`mode`（`"local"`）、`targetVersion`、`installKind`、`updateId`、`status`（`up_to_date` / `updated` / `scheduled` / `delegated`）、`fromVersion`、`toVersion`、`changed`、`scheduledDetached`、`relayUrlMigrated`、`restartTriggered`、`rolledBack`、`hostBinaryPath`、`symlinkPath`、`stateFilePath`、`logFilePath`、`hostUpgradeHint`、`message`、`warnings`、`results[]`；
- 远端单机/批量（`-t` / `--all`）：`schemaVersion`（`1`）、`ok`、`mode`（`"remote"` / `"check"` / `"dry_run"`）、`targetVersion`、`summary`（`total`、`updated`、`skippedOffline`、`skippedUpToDate`、`updateAvailable`、`dryRun`、`failed`）、`results[]`（逐台含 `target`、`agentId`、`alias`、`ok`、`status`、`rid`、`fromVersion`、`toVersion`、`fromHostVersion`、`toHostVersion`、`installKind`、`supportsMirrorUpdate`、`distributionMode`、`changed`、`restartTriggered`、`rolledBack`、`generationBefore`、`generationAfter`、`doctorHealthy`、`hostUpgradeHint`、`errorCode`、`errorMessage`、`message`、`warnings`）；
- 错误：`schemaVersion`（`1`）、`ok: false`、`mode`、`errorCode`、`message`、`results: []`（退出码 `255`）。

### 5.3 显式边界与保护规则

1. **前台非托管进程保护**：当 `runtime-state.json` 显示 `hostingMode=foreground` 且未传 `--allow-foreground-stop` 时，拒绝静默停止前台进程并返回 `[mirror:foreground_agent_running]`（退出码 `255`）；传入 `--allow-foreground-stop` 时优雅停前台进程，不自动启动后台服务。
2. **`[linked]` 本地开发插件保护**：检测到 `plugins.json` 中 `dotrack-plugin-mirror` 处于 `[linked]` 时立即拦截（`[mirror:linked_plugin_blocked]`），防止误覆写本地调试检出。
3. **离线与解压安全**：解压阶段逐条校验归档条目路径（拒绝 `..`、绝对路径、盘符前缀、越界逃逸与符号链接/硬链接条目）；替换失败自动从备份完整还原并按原态恢复服务。
4. **无后台静默自动升级**：`dotrack mirror update` 仅在用户显式调用时执行，Agent 守护进程不主动联网下载或自修改二进制。

---

## 6. 相关工程文档

- 意图文档（`Accepted`）：[20261225-mirror-update.md](../intent/20261225-mirror-update.md)
- 实施计划（`Accepted`）：[20261225-mirror-update.md](../plan/20261225-mirror-update.md)
- 子任务拆解：
  - [T01: MirrorBundleUpdateManager](../task/20261225-mirror-update/T01-bundle-update-manager.md)（第一阶段）
  - [T02: MirrorSelfUpdater 核心与三平台脱钩执行](../task/20261225-mirror-update/T02-self-updater-core.md)（第一阶段）
  - [T03: 远端批量升级编排与旧版兼容](../task/20261225-mirror-update/T03-remote-update-orchestrator.md)（第二阶段）
  - [T04: CLI 装配、双语文档与 Skill 同步](../task/20261225-mirror-update/T04-cli-wiring-and-docs.md)（第一阶段）
