# Task / 子任务 T01：service-hosting-and-shortcuts

最后修改时间: 2026-12-20 12:35:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261220-mirror-service-and-shortcuts.md`、`docs/plan/20261220-mirror-service-and-shortcuts.md`（`rev1`）
- 交付与验收：在 `plugins/Dotrack.Plugin.Mirror/**` 实现用户级跨平台后台服务托管（`mirror service install|uninstall|start|stop|status|logs` + `mirror up --background`）、短别名（`dotrack m`、`dotrack m x`）与跨平台 `dm` 快捷垫片（`mirror shortcut install|uninstall|status`），并在 `tests/Dotrack.Plugin.Mirror.Tests/**` 补齐双目标单元测试，满足 `A01`、`A02`
- 工作范围与直接依赖：仅写 `plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**` 与本任务文档；**严禁修改 `README.md`、`docs/guides/**`、`relays/**`、`tests/Dotrack.Plugin.Mirror.E2E.Tests/**` 与 `../dotrack/**`**；严禁静态 `Console.`、`BuildServiceProvider()` 与新第三方 NuGet 包
- 技术方案与检查：
  1. **用户级跨平台后台服务托管（`Service/` + `Commands/MirrorServiceCommands.cs` + `Commands/MirrorUpCommand.cs`）**：
     - 抽象 `IServiceProcessRunner`（默认调用 `System.Diagnostics.Process`）、`ServicePlatformKind`（`Windows`/`Linux`/`MacOS`）与 `AgentServiceManager` 注册进 DI；
     - Windows（`schtasks` 用户级 `/SC ONLOGON` + 原子写 `<DataDir>/mirror/service/run-agent-<profile>.cmd`，日志写入 `<DataDir>/mirror/logs/agent-<profile>.log`）；
     - Linux（`systemd --user` 单元写入 `$XDG_CONFIG_HOME/systemd/user/dotrack-mirror-agent-<profile>.service` 或 `~/.config/systemd/user/`，调用 `systemctl --user`）；
     - macOS（`launchd` LaunchAgent 写入 `~/Library/LaunchAgents/io.dotrack.mirror.agent.<profile>.plist`，调用 `launchctl`）；
     - 实现 `dotrack mirror service install|uninstall|start|stop|status|logs`（`logs` 支持 `-n|--lines`，默认 `50`；`stop`/`uninstall` 联动 `IAgentControlPlane.StopAgent`；`status` 聚合系统服务与 `IAgentControlPlane.GetStatus`；全部 JSON 携带 `"schemaVersion": 1`）；
     - `dotrack mirror up` 增加 `-d|--background`：复用活跃实例或安装/启动用户级后台服务并签发 15 分钟 `dmj1_...` 令牌后立即退出 `0`（JSON 含 `schemaVersion: 1, background: true`）。
  2. **短别名与跨平台 `dm` 快捷垫片（`MirrorPlugin.cs`、`Commands/MirrorExecCommand.cs`、`Shortcuts/MirrorShortcutManager.cs`、`Commands/MirrorShortcutCommands.cs`）**：
     - `MirrorRootCommand`：`[Command("mirror", Aliases = ["m"], ...)]`；
     - `MirrorExecCommand`：`[Command("exec", Aliases = ["x"], ...)]`；
     - `MirrorShortcutManager` 生成 Windows `dm.cmd`（CRLF）与 Unix `dm`（LF + `0755`），精准路由：无参/`-h`/`--help` → `dotrack mirror --help`；已知子命令（`up`/`join`/`hosts`/`ls`/`use`/`status`/`disconnect`/`cp`/`push`/`pull`/`exec`/`x`/`ping`/`invite`/`trust`/`device`/`relay`/`auth`/`alias`/`run`/`targets`/`capabilities`/`jobs`/`setup`/`init`/`service`/`shortcut`/`agent`/`pair`）→ `dotrack mirror <args...>`；`@<alias>` → `dotrack mirror exec -t <alias> -- <rest...>`；其余 → `dotrack mirror exec -- <args...>`；
     - 实现 `dotrack mirror shortcut install|uninstall|status`（支持 `--dir`、`--name` 默认 `dm` 防路径穿越、`--force`、`--output json` 含 `"schemaVersion": 1`）。
  3. **必跑验证**：
     - `dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`（0 Warning / 0 Error）；
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build` 双目标（`net8.0` + `net10.0`）全部 PASS（覆盖 Windows/Linux/macOS 三平台服务定义与命令、日志读取、`up --background`、`m`/`x` 注册、`dm`/`dm.cmd` 生成与卸载及防路径穿越）；
     - `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` 零警告打包，核验 `dotrack-plugin.json` 中 `mirror` 含 `"aliases": ["m"]`；
     - 静态红线扫描 `plugins/Dotrack.Plugin.Mirror/**/*.cs`（`Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)`）0 命中。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `P3-T01-1`，执行者 `插件开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 258`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（`develop` @ `717846e`）
- 回报位置与渠道：本任务文档「进展与交付」节及 Conflua 频道 `<internal-id>`（`message_publish` @ `产品`）
- 接收记录：2026-12-20 `插件开发`（`<internal-id>`）已认领 `P3-T01-1`（频道任务 `T57`），已核对意图/计划/任务文档，严格在可写边界内实施。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部编码、双目标构建、双目标单测、插件打包与静态红线自查（无阻塞）
- 交付：
  1. **用户级跨平台后台服务托管（`Service/` + `Commands/MirrorServiceCommands.cs` + `Commands/MirrorUpCommand.cs`）**：
     - 新增 `Service/IServiceProcessRunner.cs`（`ServicePlatformKind`、`IServiceProcessRunner`/`SystemServiceProcessRunner`、`IServicePlatformProvider`/`SystemServicePlatformProvider`）、`Service/AgentServiceModels.cs` 与 `Service/AgentServiceManager.cs`；
     - 免管理员三平台托管实现：Windows 用户级 `schtasks /Create /F /SC ONLOGON` + 原子写 `<DataDir>/mirror/service/run-agent-<profile>.cmd`（CRLF，透传 `DOTRACK_HOME`，日志重定向至 `<DataDir>/mirror/logs/agent-<profile>.log`）；Linux `systemd --user`（纯 LF 单元写入 `$XDG_CONFIG_HOME/systemd/user/` 或 `~/.config/systemd/user/`，调用 `systemctl --user`）；macOS `launchd` LaunchAgent（纯 LF XML plist 写入 `~/Library/LaunchAgents/`，调用 `launchctl`）；
     - 新增 `dotrack mirror service install|uninstall|start|stop|status|logs`（`stop`/`uninstall` 联动 `IAgentControlPlane.StopAgent` 优雅停机；`status` 聚合系统服务状态与 `IAgentControlPlane.GetStatus`；`logs` 通过 `FileShare.ReadWrite` 尾部读取日志，全部 JSON 输出携带 `"schemaVersion": 1`）；
     - `dotrack mirror up` 新增 `-d|--background` 与 `--dotrack-path`：复用活跃实例或安装/启动用户级后台服务并签发 15 分钟 `dmj1_...` 令牌后立即退出 `0`（JSON 含 `schemaVersion: 1, background: true`）。
  2. **短别名与跨平台 `dm` 快捷垫片（`MirrorPlugin.cs`、`Commands/MirrorExecCommand.cs`、`Shortcuts/MirrorShortcutManager.cs`、`Commands/MirrorShortcutCommands.cs`）**：
     - `MirrorRootCommand` 增加短别名 `m`（`[Command("mirror", Aliases = ["m"], ...)]`），`MirrorExecCommand` 增加短别名 `x`（`[Command("exec", Aliases = ["x"], ...)]`）；
     - 新增 `Shortcuts/MirrorShortcutManager.cs` 与 `Commands/MirrorShortcutCommands.cs`（`dotrack mirror shortcut install|uninstall|status`），支持 `--dir`、`--name`（默认 `dm`，安全字符与目录边界校验防路径穿越）、`--dotrack-path`、`--force`、托管标记防误覆盖/误删及 `"schemaVersion": 1` JSON；生成 Windows `dm.cmd`（CRLF）与 Unix `dm`（纯 LF、POSIX `sh`、`0755`），精准路由无参/`-h`/`--help`、全部已知子命令、`@<alias>` 目标简写与默认 `exec`；
     - 在 `MirrorPlugin.cs` 注册全部新服务与命令（零 `BuildServiceProvider()`）。
  3. **双目标单元测试**：更新 `tests/Dotrack.Plugin.Mirror.Tests/MirrorPluginRegistrationTests.cs`，新增 `tests/Dotrack.Plugin.Mirror.Tests/ServiceAndShortcutsTests.cs`（确定性覆盖 Windows/Linux/macOS 三平台服务定义与命令、日志共享读、`up --background`、`dm` 路径穿越拦截、`dm`/`dm.cmd` 生成与 Windows 真实 `cmd.exe` 路由执行）。
- 版本和证据：
  - 工作区基线：`develop @ 717846e`（未提交，严格隔离在 `plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**` 与本任务文档）
  - `dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`：`0 Warning(s), 0 Error(s)`（`net8.0` & `net10.0`）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build`：`net8.0` **135/135 PASS**、`net10.0` **135/135 PASS**（0 Failed, 0 Skipped，含 Windows 真实 `cmd.exe` 路由测试）
  - `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed`：`0 Warning(s), 0 Error(s)`，产出 `artifacts/packages/dotrack-plugin-mirror.0.1.0.nupkg`（SHA-256：`2341b779dc85e74d3210c0c2f1656007ef4c45ad5bb2550391c8306e205d95e7`）；解包核验 `dotrack-plugin.json` 中 `mirror` 节点含 `"aliases": ["m"]`
  - 生成的 Unix POSIX `sh` 垫片通过 `sh -n` 语法校验（EXIT 0，纯 LF）
  - 静态红线扫描 `plugins/Dotrack.Plugin.Mirror/**/*.cs`（`Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)`）：**0 命中**
- 检查和验收：待 `@产品` 审查验收
- 风险与未完成项：无
