# Plan / 计划：20261220-mirror-service-and-shortcuts

最后修改时间: 2026-12-20 12:35:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261220-mirror-service-and-shortcuts.md](../intent/20261220-mirror-service-and-shortcuts.md)（`Accepted`）
- 覆盖验收编号：`A01`–`A04`
- 基线版本：`dotrack` @ `b97b038`、`dotrack-plugins` @ `717846e`

## Technical decisions / 技术设计与决策

1. **用户级后台服务抽象（`Service/AgentServiceManager.cs`、`Service/IServiceProcessRunner.cs`、`Commands/MirrorServiceCommands.cs`）**：
   - 抽象平台检测（`Windows`/`Linux`/`MacOS`）与外部命令执行（`IServiceProcessRunner`），使全部 3 平台逻辑在双目标单元测试中 100% 确定性覆盖且不污染开发者本机任务计划；
   - 解析 `dotrack` 可执行路径：优先使用 `Environment.ProcessPath`（非 `dotnet`/`dotnet.exe` 时直接指向单文件或 global tool 垫片；若是 `dotnet` 宿主启动则支持环境变量/参数覆盖或回退 `dotrack`）；
   - 服务日志统一落盘 `<DataDir>/mirror/logs/agent-<profile>.log`（零机密）；
   - 三平台用户级定义：
     - Windows：生成 `<DataDir>/mirror/service/run-agent-<profile>.cmd`（设置 `DOTRACK_HOME` 透传若当前已设，调用 `"<dotrackExe>" --profile <profile> mirror agent ... >> "<logFile>" 2>&1`），经 `schtasks /Create /F /SC ONLOGON /TN DotrackMirrorAgent-<profile> /TR "\"<cmdPath>\""` 注册；
     - Linux：生成 `$XDG_CONFIG_HOME/systemd/user/dotrack-mirror-agent-<profile>.service`（回退 `~/.config/systemd/user/`），调用 `systemctl --user daemon-reload` 与 `enable`/`start`/`stop`/`disable`；
     - macOS：生成 `~/Library/LaunchAgents/io.dotrack.mirror.agent.<profile>.plist`，调用 `launchctl load -w`/`unload -w`/`start`/`stop`。
   - `dotrack mirror service <install|uninstall|start|stop|status|logs>` 全部支持 `--output json`（含 `"schemaVersion": 1`）；`stop`/`uninstall` 联动 `IAgentControlPlane.StopAgent(dataDir)`；`status` 聚合系统服务状态与 `IAgentControlPlane.GetStatus(dataDir)`；
   - `dotrack mirror up` 新增 `-d|--background` 选项：若已有活跃同 `agentId` 实例则智能复用签发新 `dmj1_...`；否则持久化 Profile、初始化身份、探活（可 `--skip-probe`）、安装并启动用户级后台服务、签发 15 分钟 `dmj1_...` 令牌后立即退出 `0`（JSON 含 `schemaVersion: 1, background: true`）。
2. **短别名与跨平台 `dm` 垫片（`MirrorPlugin.cs`、`MirrorExecCommand.cs`、`Shortcuts/MirrorShortcutManager.cs`、`Commands/MirrorShortcutCommands.cs`）**：
   - `MirrorRootCommand`：`[Command("mirror", Aliases = ["m"], ...)]`；
   - `MirrorExecCommand`：`[Command("exec", Aliases = ["x"], ...)]`；
   - `MirrorShortcutManager` 生成跨平台垫片（Windows `dm.cmd` CRLF / Unix `dm` LF + `0755`）：
     - 无参或 `-h`/`--help` → `dotrack mirror --help`；
     - 首个参数匹配全部已知 mirror 子命令（含别名 `ls`/`rm`/`init`/`x`）→ `dotrack mirror <args...>`；
     - 首个参数以 `@` 开头且长度 > 1（如 `@win`）→ 剥离 `@` 转发 `dotrack mirror exec -t <alias> -- <rest...>`；
     - 其余任意参数 → 转发 `dotrack mirror exec -- <args...>`。
   - `dotrack mirror shortcut <install|uninstall|status>` 支持 `--dir <dir>`、`--name <name>`（默认 `dm`，安全字符校验防路径穿越）、`--force` 与 `--output json`（`schemaVersion: 1`）。
3. **文档与便携包收口**：
   - 同步更新 `README.md` 与 `docs/guides/mirror-usage.md`，以绿色便携包与 NuGet 双通道组织，突出 `up` / `join` / `hosts` / `use` / `service` / `dm` / `status` / `disconnect` 的端到端操作流；
   - `T03` 重建 `win-x64` 与 `linux-x64` 完整绿色便携包并通过本地临时 `python -m http.server` 在 Windows 与无 `.NET SDK`/无 `libicu` 的 Docker Linux 实测。

## Implementation steps / 实施步骤

1. **`T01`（`插件开发`）∥ `T02`（`底座开发`）并行实施**（严格文件隔离，零重叠）：
   - `T01` 负责 `plugins/Dotrack.Plugin.Mirror/**` 与 `tests/Dotrack.Plugin.Mirror.Tests/**`；
   - `T02` 负责 `README.md` 与 `docs/guides/mirror-usage.md`。
2. **`T03`（`产品` Lead，依赖 `T01`、`T02`）**：
   - 审查 `T01`/`T02` 真实 diff 与静态红线；
   - 运行 `Dotrack.Plugin.Mirror.Tests`、跨进程 E2E（含 `dotrack m`、`dm.cmd` 真实执行与 `service`/`shortcut`）并重建 `win-x64`/`linux-x64` 完整绿色便携包；
   - 启动本地临时 `python -m http.server` 完成 Windows + 裸 Linux 最终便携包验证，关停临时服务，出具 `docs/verification/20261220-mirror-service-and-shortcuts.md` 并独立提交第 3 期。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev1`、`<workspace>/dotrack-plugins`（基线 `717846e`）、主责 `产品`（`<internal-id>`）
- 阶段授权：`<internal-id>` `messageSeq: 258`

| ID | 任务文档 | 写入范围与直接前置 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261220-mirror-service-and-shortcuts/T01-service-hosting-and-shortcuts.md` | `plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**`、本任务文档；无前置 | `mirror service` 三平台用户级托管、`up --background`、`m`/`x` 短别名、`mirror shortcut`（`dm`/`dm.cmd`）与双目标单测（`A01`、`A02`） |
| T02 | `docs/task/20261220-mirror-service-and-shortcuts/T02-docs-refresh.md` | `README.md`、`docs/guides/mirror-usage.md`、本任务文档；无前置 | 更新便携包/NuGet 双通道文档与三期完整命令操作手册（`A03`） |
| T03 | `docs/task/20261220-mirror-service-and-shortcuts/T03-final-bundle-e2e-and-verify.md` | `tests/Dotrack.Plugin.Mirror.E2E.Tests/**`、`docs/**`；前置 `T01`、`T02` | Diff 审查、重建完整便携包、`python -m http.server` 双端终验、验收报告与第 3 期独立提交（`A01`–`A04`） |

## Checks and review / 检查与审查记录

- .NET 构建与双目标单测：`Dotrack.Plugins.sln` `0 Warning / 0 Error`，`Dotrack.Plugin.Mirror.Tests` 双目标全绿；
- 静态红线扫描：`Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)` 0 命中；
- 最终便携包：`scripts/build-bundle.sh --rid win-x64,linux-x64` + 本地临时 `python -m http.server` Windows + Docker `golang:1.25` 裸 Linux 实测。
