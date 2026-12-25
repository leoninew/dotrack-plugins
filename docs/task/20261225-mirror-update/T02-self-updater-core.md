# Task / 子任务 T02：self-updater-core

最后修改时间: 2026-12-25 14:16:00

## Review status / 审查状态

Draft

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 总意图：`docs/intent/20261225-mirror-update.md`（`Draft`）
  - 总计划：`docs/plan/20261225-mirror-update.md`（`Draft`，修订 `r1`）
  - 对应频道任务：`T3`（父任务 `T1`）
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
     - 检查 `AppContext.BaseDirectory/bundled-plugins/dotrack-plugin-mirror/dotrack-plugin.json` 判断是否为路线 A 便携包；
     - 在 Unix 上检查 `PATH` 中 `dotrack` 是否为指向版本目录的软链，区分 `bundled_fixed` 与 `bundled_versioned_symlink`；
     - 检查 `defaults/config.json` 与用户基础 `config.json` 是否各自含 `mirror:relayUrl`，识别需要前置迁移的场景。
  2. 实现 `UpdateStateStore`：原子持久化 `schemaVersion`、`updateId`、起止版本、`installKind`、`stage`、`rolledBack`、`errorCode`、`logFilePath`。
  3. 实现 `MirrorSelfUpdater`：
     - **前台保护**：检测到 `hostingMode=foreground` 且未传 `--allow-foreground-stop` 时返回 `[mirror:foreground_agent_running]`；
     - **配置保底**：生效 `relayUrl` 仅来自 `defaults/config.json` 时，先落盘至用户 `--base` 配置；
     - **Windows**：渲染脱钩 PowerShell 升级脚本 + `schtasks /Create /XML`（`conhost.exe --headless` 无黑窗，彻底规避 `/TR` 261 字符限制），脚本内部执行延迟返回 → 停 `DotrackMirrorAgent-<profile>` → 轮询独占锁释放 → 备份 → 替换 → 失败回滚 → 拉起服务 → 写 `update-state.json` → 自删临时计划任务；
     - **macOS**：保留新版本目录 → `ln -sfn` 切换软链 → 更新并 `plutil -lint` 校验 LaunchAgent `.plist` → `setsid`（独立会话）延迟执行 `launchctl bootout → bootstrap → kickstart -k`；
     - **Linux**：原子 `rename` 替换 ELF 与 `bundled-plugins/` → 独立会话触发 `systemctl --user restart`（无 systemd 容器时停旧 detached PID 并用新二进制 `mirror up -b`）；
     - **路线 B（`installed_plugin`）**：执行 `dotrack plugin upgrade` 或本地 `.nupkg` 安装，按需重启后台服务；若宿主版本落后，输出明确宿主升级提示（按 Q1 决议决定是否提供 `--include-host`）。
  4. 编写跨平台纯内存单元测试覆盖：三种安装形态探测、`relayUrl` 迁移保底、前台进程阻断与 `--allow-foreground-stop` 放行、Windows XML 任务与回滚逻辑渲染、macOS 软链与 plist 更新、Linux systemd 与 detached 分支、路线 B 委托。
  5. 检查入口：
     - `dotnet build Dotrack.Plugins.sln -c Release`
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`

## Delivery and evidence / 交付与验证证据

- 工作区与基线：待总计划获 `Accepted` 授权后启动实施并记录起始 commit。
- 实际变更与偏差：待实施。
- 检查结果：待实施。
- 风险与阻塞：依赖总意图未决问题 Q1（路线 B 宿主升级边界）与 Q2（macOS 历史版本目录保留数量）在进入 Implementation 前确认。
