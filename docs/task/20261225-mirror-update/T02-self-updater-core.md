# Task / 子任务 T02：self-updater-core

最后修改时间: 2026-12-26 18:28:00

## Review status / 审查状态

Accepted

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 总意图：`docs/intent/20261225-mirror-update.md`（`Accepted`）
  - 总计划：`docs/plan/20261225-mirror-update.md`（`Accepted`，修订 `r2`）
  - 对应阶段：第一阶段（本机自升级闭环）
- **交付目标与验收**：
  - 实现本机安装形态探测、配置保底迁移、三平台脱钩自升级执行器 `MirrorSelfUpdater` 与 `<DataDir>/mirror/update-state.json` 持久化状态机，对应验收标准 **`A02`**、**`A03`**、**`A04`**。
- **可写范围与前置依赖**：
  - 直接前置依赖：`T01`（频道任务 `T2`，需消费 `MirrorUpdateModels.cs` 与 `IMirrorBundleUpdateManager`）。
  - 可写生产文件边界：
    - `plugins/Dotrack.Plugin.Mirror/Update/MirrorInstallInspector.cs`（新建：识别 `bundled_fixed`、`bundled_versioned_symlink`、`installed_plugin`；读取当前宿主与插件版本、软链路径与 `defaults/config.json` 中继来源）
    - `plugins/Dotrack.Plugin.Mirror/Update/UpdateStateStore.cs`（新建：基于 `AtomicJsonFileStore` 原子读写 `<DataDir>/mirror/update-state.json`）
    - `plugins/Dotrack.Plugin.Mirror/Update/MirrorSelfUpdater.cs`（新建：配置保底迁移、前台进程保护、三平台脱钩辅助脚本/XML 生成、触发、回滚与路线 B 插件层委托）
  - 可写测试文件边界：
    - `tests/Dotrack.Plugin.Mirror.Tests/MirrorSelfUpdaterTests.cs`（新建：模拟 `IServiceProcessRunner` / `IServicePlatformProvider` / `IAgentControlPlane` 的纯内存跨平台单元测试）
  - 共享约束：复用 `AgentServiceManager` 与 `IServiceProcessRunner` 既有平台抽象，不修改既有 `service install/start/stop` 行为契约；严禁将密钥写入升级脚本或 `update-state.json`。
- **实施步骤与检查入口**：
  1. 实现 `MirrorInstallInspector`：
     - 结合 `AppContext.BaseDirectory/bundled-plugins/dotrack-plugin-mirror/dotrack-plugin.json`、`typeof(MirrorPlugin).Assembly.Location` 与 `<DataDir>/plugins.json`，判断路线 A（`bundled_fixed` / `bundled_versioned_symlink`）与路线 B（`installed_plugin`），并识别 `[linked]` 本地调试插件（默认拒绝静默覆盖）与同版本/更高版本 `[enabled]`/`[disabled]` 遮蔽状态；
     - 在 Unix 上检查 `PATH` / `~/.local/bin/dotrack` 软链指向版本目录特征，区分 `bundled_fixed` 与 `bundled_versioned_symlink`；
     - 检查 `<AppDir>/defaults/config.json` 与 `<ConfigDir>/config.json`（及 profile/env）中的 `mirror:relayUrl`，识别需要前置迁移的场景。
  2. 实现 `UpdateStateStore`：原子持久化 `schemaVersion`、`updateId`、起止版本、`installKind`、`stage`、`rolledBack`、`errorCode`、`logFilePath`。
  3. 实现 `MirrorSelfUpdater`：
     - **前台保护**：检测到 `hostingMode=foreground` 且未传 `--allow-foreground-stop` 时返回 `[mirror:foreground_agent_running]`；传入 `--allow-foreground-stop` 时先优雅停前台进程，不自动启动后台服务；
     - **配置保底**：生效 `relayUrl` 仅来自 `defaults/config.json` 时，通过 `IServiceProcessRunner` 调用当前 `dotrack config set mirror:relayUrl <url> --base` 落盘（不耦合宿主内部实现）；
     - **Windows**：同时支持有后台服务与无服务纯客户端主机——渲染脱钩 PowerShell 升级脚本 + `schtasks /Create /XML`（`conhost.exe --headless`，`ExecutionTimeLimit=PT10M`），脚本延迟返回 → 若有后台服务则优雅停服并 `schtasks /End` → 轮询当前更新器 PID 与 `dotrack.exe`/插件 DLL 独占写锁释放 → 备份 → 替换 → 失败回滚 → 仅在原服务运行且未传 `--no-restart` 时拉起服务 → 写 `update-state.json` → 自删临时计划任务；
     - **macOS**：保留新版本目录 → 清理隔离属性 → `ln -sfn` 切换软链（同步刷新指向旧路径的受管 `dm` 快捷方式）→ 默认保留最近 2 个版本目录（`--prune` 清理更早旧目录）→ 若存在 LaunchAgent `.plist` 则更新并 `plutil -lint` 校验 → 无运行中服务时同步完成，有服务且未传 `--no-restart` 时通过独立会话延迟执行 `launchctl bootout → bootstrap → kickstart -k`（兼容回退 `unload -w` / `load -w`）；
     - **Linux**：备份并原子 `rename` 替换 ELF 与 `bundled-plugins/`、`defaults/`（异常自动还原）→ 无运行中服务时同步完成；有 `systemd --user` 且未传 `--no-restart` 时独立会话触发 `systemctl --user restart`；无 systemd 的 `detached` 模式则停旧 PID 并用新二进制执行 `--profile <profile> mirror up -b --no-join-code --skip-probe`；
     - **路线 B（`installed_plugin`）**：执行 `dotrack plugin upgrade dotrack-plugin-mirror` 或离线 `dotrack plugin install <nupkg>`，按需重启后台服务；若宿主落后仅输出明确宿主升级命令提示（已定稿 Q1）。
  4. 编写跨平台纯内存单元测试覆盖：三种安装形态与遮蔽/`[linked]` 探测、`relayUrl` 迁移保底、前台进程阻断与 `--allow-foreground-stop` 放行、Windows 有服务与纯客户端 XML 任务与回滚渲染、macOS 软链/plist/`--prune`/`dm` 刷新、Linux 同步与 systemd/detached 分支、路线 B 委托。
  5. 检查入口：
     - `dotnet build Dotrack.Plugins.sln -c Release`
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`

## Delivery and evidence / 交付与验证证据

- 工作区与基线：`D:/SourceCodes/mywork/dotrack-plugins`（分支 `develop`，基于 T01 验收态）。
- 实际变更与偏差：
  - 新建 `plugins/Dotrack.Plugin.Mirror/Update/UpdateStateStore.cs`（原子读写 `<DataDir>/mirror/update-state.json`）
  - 新建 `plugins/Dotrack.Plugin.Mirror/Update/MirrorInstallInspector.cs`（三类安装形态探测、`plugins.json` 遮蔽与 `[linked]` 识别、`defaults/config.json` 中继迁移判断，路线 B 优先读取 `plugins.json` 版本）
  - 新建 `plugins/Dotrack.Plugin.Mirror/Update/MirrorSelfUpdater.cs`（前置守卫、`relayUrl` 配置保底、三平台脱钩替换/回滚含纯客户端无服务路径、macOS `setsid`/`python3 start_new_session`/`perl` 真独立会话逃逸与 `bootout || true` + `sleep 1` 回退、Windows `stopping` 状态与预替换阶段停服后异常恢复服务、`DOTRACK_HOME` 透传、Python 3.12+ 无警告原子状态写入、路线 B 委托及 detached 重启支持）
  - 新建 `tests/Dotrack.Plugin.Mirror.Tests/MirrorSelfUpdaterTests.cs`（10 组跨平台纯内存单测）
- 检查结果：
  - `dotnet build Dotrack.Plugins.sln -c Release`：通过（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0`）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~MirrorSelfUpdaterTests"`：通过（`net8.0` 10/10、`net10.0` 10/10）
  - 全量非集成单测：通过（`net8.0` 202/202、`net10.0` 202/202）
- 风险与阻塞：无（`T3` 已由主责审查并完成 5 项边界加固，验收通过）。
