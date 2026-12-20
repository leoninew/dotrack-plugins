# Intent / 意图：20261220-mirror-service-and-shortcuts

最后修改时间: 2026-12-20 12:35:00

## Review status / 审查状态

Accepted

## Goal / 目标

在第 1 期绿色便携包底座与第 2 期极简 `up`/`join`/一控多多机/可视化控制面的基础上，补齐日常高频使用的最后一公里体验：

1. **非管理员用户级后台常驻托管（被控机零弹窗开机自启）**：
   - 新增 `dotrack mirror service <install|uninstall|start|stop|status|logs>`，自动识别 Windows（用户级计划任务 `schtasks /SC ONLOGON` + 独立启动器脚本）、Linux（`systemd --user` 单元）、macOS（`launchd` `~/Library/LaunchAgents/*.plist`），全程免管理员/免 `sudo` 权限；
   - `dotrack mirror up --background`（别名 `-d`）：一键完成身份与 Profile 初始化、安装/启动用户级后台服务、签发 15 分钟 `dmj1_...` 接入令牌并立即返回，释放终端窗口；
   - `service stop` / `service uninstall` 优先联动第 2 期控制面 `IAgentControlPlane.StopAgent` 实现优雅停机；`service status` 聚合系统服务状态与 `runtime-state.json` 运行态；`service logs` 支持查看尾部日志。
2. **短别名与跨平台 `dm` 快捷垫片（控制机高频命令极简输入）**：
   - 顶层插件命令 `mirror` 增加短别名 `m`，`exec` 增加短别名 `x`（如 `dotrack m x -- hostname`、`dotrack m hosts`）；
   - 新增 `dotrack mirror shortcut <install|uninstall|status>`，在指定目录（默认当前 `dotrack` 同目录或用户 bin 目录）生成轻量无依赖的 `dm.cmd`（Windows）或 `dm`（Linux/macOS POSIX `sh` `0755`）垫片，支持：
     - `dm hostname` → `dotrack mirror exec -- hostname`
     - `dm @win hostname` → `dotrack mirror exec -t win -- hostname`
     - `dm hosts` / `dm cp ./a win:a` / `dm use win` / `dm up` / `dm join <dmj1_...>` → 透传为 `dotrack mirror <subcommand> ...`
3. **文档与完整绿色便携包合流验收**：
   - 更新仓库 `README.md` 与 `docs/guides/mirror-usage.md`，清晰呈现绿色便携包（开箱即用）与 NuGet 生态（多插件开发者/进阶用户）双通道，补齐 `up`/`join`/`hosts`/`use`/`service`/`shortcut`/`status`/`disconnect` 的完整工作流示例；
   - 使用 `scripts/build-bundle.sh` 重新构建包含全部三期能力的 `win-x64` 与 `linux-x64` 绿色便携包，并通过本地临时 `python -m http.server` 完成双端最终验证（不上传 OBS、不推送远端）。

## Acceptance criteria / 验收标准

- **`A01`（用户级后台服务跨平台契约）**：`dotrack mirror service install|uninstall|start|stop|status|logs` 与 `dotrack mirror up --background` 完整实现，通过可注入 `IServiceProcessRunner`/`IServicePlatformProvider` 在双目标单测中验证 Windows（`schtasks` + `.cmd`）、Linux（`systemd --user`）、macOS（`launchd` plist）全部生成内容、命令参数、优雅停机、日志读取与 `"schemaVersion": 1` JSON 输出，零静态 `Console.`、零新增第三方 NuGet 依赖。
- **`A02`（短别名 `m`/`x` 与 `dm` 跨平台垫片）**：`dotrack m`、`dotrack m x -- <cmd>` 在宿主 Stage 1/2 路由正常生效；`dotrack mirror shortcut install|uninstall|status` 生成的 `dm.cmd` 与 `dm`（纯 LF、`sh -n` 通过）精准路由默认命令、`@<alias>` 目标简写与全部已知子命令，并在 Windows 真实进程下验证 `dm.cmd` 执行结果。
- **`A03`（文档同步）**：`README.md` 与 `docs/guides/mirror-usage.md` 准确反映绿色便携包、NuGet 双渠道、`up`/`join`/`hosts`/`use`/`service`/`dm`/`status`/`disconnect` 完整实操路径，所有命令与已实现代码 100% 对齐。
- **`A04`（最终完整便携包双端验收）**：基于三期合流代码重新打包 `win-x64` 与 `linux-x64` 绿色便携包，通过本地临时 `python -m http.server` 在 Windows 与无 `.NET SDK`/无 `libicu` 的 Docker Linux 验证解压即用、`dotrack m --help`、`dotrack m service status --output json`、`dotrack m shortcut install` 与生成的 `dm`/`dm.cmd` 垫片可用，测后关闭临时 `http.server` 并清理临时目录。

## Non-goals / 非目标

- 不申请管理员/root 权限安装系统级 Windows Service 或 `/etc/systemd/system` 单元。
- 不在本期构建桌面 GUI/托盘程序（控制面契约已于第 2 期预留完毕）。
- 不在本期上传 OBS、推送远端 Git 仓库或发布 NuGet/GitHub Release（等待用户最终确认）。

## References / 相关背景

- 频道授权：`<internal-id>` `messageSeq: 258`
- 前置提交：第 1 期 `dotrack @ b97b038`、`dotrack-plugins @ 149c15e`；第 2 期 `dotrack-plugins @ 717846e`
