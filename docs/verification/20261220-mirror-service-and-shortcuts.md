# Verification / 验收：20261220-mirror-service-and-shortcuts

最后修改时间: 2026-12-20 12:42:00

## Scope and baseline / 验收范围与基线

- **总意图**：[docs/intent/20261220-mirror-service-and-shortcuts.md](../intent/20261220-mirror-service-and-shortcuts.md)（`Accepted`）
- **总计划**：[docs/plan/20261220-mirror-service-and-shortcuts.md](../plan/20261220-mirror-service-and-shortcuts.md)（`rev1`）
- **基线版本**：`<workspace>/dotrack-plugins` `develop` @ `717846e`（第 2 期完成后），`<workspace>/dotrack` `develop` @ `b97b038`
- **阶段交付任务**：
  - `T01`（频道 `T57` / `P3-T01-1`，`插件开发`）：用户级跨平台后台服务托管（`mirror service <install|uninstall|start|stop|status|logs>` + `up --background|-d`）、短别名 `m`/`x` 与跨平台 `dm` 快捷垫片（`mirror shortcut <install|uninstall|status>`）及双目标单测
  - `T02`（频道 `T58` / `P3-T02-1`，`底座开发`）：同步更新 `README.md` 与 `docs/guides/mirror-usage.md`，覆盖便携包 + NuGet 双渠道及三期全量工作流
  - `T03`（频道 `T59` / `P3-T03-1`，`产品` Lead）：Diff 与静态红线审查、全量双目标单测与跨进程一控二回归、重建三期完整绿色便携包并通过本地临时 `python -m http.server` 完成 Windows + 无 SDK/无 `libicu` 裸 Linux 最终验收

## Acceptance matrix / 验收标准核对（A01–A04）

| 编号 | 验收标准 | 结果 | 真实核验证据 |
| --- | --- | --- | --- |
| `A01` | 免管理员用户级后台服务 `mirror service <install\|uninstall\|start\|stop\|status\|logs>` 与 `up --background`（`-d`）覆盖 Windows（`schtasks` + 启动器 `.cmd`）、Linux（`systemd --user`）、macOS（`launchd`），`stop`/`uninstall` 联动 `IAgentControlPlane.StopAgent`，全 JSON 含 `"schemaVersion": 1` | **PASS** | `dotnet build Dotrack.Plugins.sln -c Release` **0 Warning / 0 Error**；`Dotrack.Plugin.Mirror.Tests` **`net8.0` 135/135 PASS、`net10.0` 135/135 PASS**（`ServiceAndShortcutsTests` 通过可注入 `IServiceProcessRunner`/`IServicePlatformProvider` 完整覆盖三平台定义渲染、命令序列、优雅停机、日志尾部读取与 `up --background`）；静态红线扫描 `Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)` **0 命中**，零新增第三方 NuGet 包 |
| `A02` | 短别名 `dotrack m`、`dotrack m x -- <cmd>` 在宿主 Stage 1/2 路由生效；`mirror shortcut <install\|uninstall\|status>` 生成受管 `dm.cmd`（Windows CRLF）与 `dm`（Unix 纯 LF、POSIX `sh`、`0755`），精准路由默认 `exec`、`@<alias>` 与全部已知子命令 | **PASS** | `pack-plugins.sh` 零警告产出 `dotrack-plugin-mirror.0.1.0.nupkg`，解包核验 `dotrack-plugin.json` 中 `mirror` 含 `"aliases": ["m"]`；单测验证 Windows 真实 `cmd.exe` 执行 `dm.cmd` 5 类路由、Unix `dm` 通过 `sh -n` 与防路径穿越；裸机便携包实测 Windows `dotrack.exe m` + 真实 `dm.cmd`、Docker 裸 Linux `./dotrack m` + 真实 `/tmp/dm-bin/dm` 全通 |
| `A03` | `README.md` 与 `docs/guides/mirror-usage.md` 准确同步绿色便携包与 NuGet 双渠道及三期全量工作流，无旧命名残留，链接与围栏完整 | **PASS** | `README.md` 与 `docs/guides/mirror-usage.md` 已同步三期全部命令与双渠道说明，`DotRack`/`dotrack-mirror-plugin` 0 命中，代码块围栏配对无误，所有相对 Markdown 链接有效 |
| `A04` | 重建包含全部三期能力的 `win-x64` 与 `linux-x64` 绿色便携包，经本地临时 `python -m http.server` 在 Windows 与无 `.NET SDK`/无 `libicu` 的 Docker Linux 裸机验通，测后关闭临时服务且未上传 OBS | **PASS** | `scripts/build-bundle.sh --rid win-x64,linux-x64 --skip-tests` 产出 `dotrack-plugin-mirror-bundle-0.1.0-win-x64.zip`（SHA-256 `d58f3139a552f18fbf8813b45577681e536a8d896911f1b8e6a45ff4a8a8b739`）与 `dotrack-plugin-mirror-bundle-0.1.0-linux-x64.tar.gz`（SHA-256 `8191ed18a64bf8825a533d3ee03ef1ef443c1f6d2d6a296d908b2c832bff4360`），`checksums.txt` 2/2 OK；跨进程一控二回归 `MirrorMultihostAndJoinTokenE2ETests` 双目标全过；<br>**Windows 裸机**（`DOTNET_ROOT=""`）：HTTP 下载校验解压后 `dotrack.exe m --help`、`m status --output json`、`m service status --output json`、`m shortcut install`、真实 `dm.cmd --help`/`hosts`/`status`、`m shortcut uninstall`、`doctor --skip-network`（`15/15 PASS`, `healthy: true`）全通过；<br>**Docker 裸 Linux**（`golang:1.25` Debian 13，无 `.NET SDK`、无 `libicu`、无额外环境变量）：HTTP 下载校验解压后 `./dotrack m --help`、`m status`、`m service status`、`m shortcut install`、`test -x /tmp/dm-bin/dm`、`sh -n /tmp/dm-bin/dm`、真实 `/tmp/dm-bin/dm --help`/`hosts`/`status`、`m shortcut uninstall`、`doctor --skip-network`（`healthy: true`）全通过。测后已关闭临时 `http.server` 并清理全部临时目录 |

## Verdict / 结论

- **验收结论**：**通过（Accepted）**，`A01`–`A04` 全部满足，批准按第 3 期独立批次提交 `<workspace>/dotrack-plugins`，至此三期演进全部验收收口。
