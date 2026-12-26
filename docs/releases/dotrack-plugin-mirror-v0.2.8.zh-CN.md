[English](dotrack-plugin-mirror-v0.2.8.md) | 简体中文

# `dotrack-plugin-mirror` v0.2.8 发布说明

发布日期：`2026-12-26` · 配套 Dotrack 宿主 `v0.0.4`（`HostApiVersion 0.2`，双目标 `net8.0` 与 `net10.0`）。

## 核心更新

### 1. 本机一键自升级（`dotrack mirror update`）
- **自动识别安装形态**：自动区分路线 1 自包含便携包（`bundled_fixed` 与 Unix `bundled_versioned_symlink`）及路线 2 独立插件（`installed_plugin`）；拦截 `[linked]` 本地开发直连安装，对 `[enabled]`/`[disabled]` 遮蔽态发出 `stderr` 告警，并在替换前自动把仅存于 `defaults/config.json` 的 `mirror:relayUrl` 迁移至用户基础配置。
- **端到端强制校验与安全解压**：强制基于 `checksums.txt`（或离线 `--archive` 搭配 `--sha256`）执行常量时间 SHA-256 校验，拦截 Zip/Tar Slip 与符号链接/硬链接条目，并在停止旧服务前通过隔离 `DOTRACK_HOME` 预检（`--version` + `plugin list`）。
- **三平台脱钩替换与自动回滚**：
  - **Windows**：通过无窗口计划任务（`conhost.exe --headless`）脱钩执行，同时兼容 Windows PowerShell 5.1（`powershell.exe`）与 PowerShell 7.x（`pwsh.exe`），轮询独占文件锁、完整备份/回滚并校验服务重启退出码（`$LASTEXITCODE`）。
  - **macOS**：版本化目录并存（可选 `--prune` 清理旧版）、`xattr -dr com.apple.quarantine`、原子切换软链、`plutil -lint` 校验 LaunchAgent（失败回滚）及脱钩 `launchctl` 重启。
  - **Linux**：备份 + 原子替换、同步更新 `systemd --user` 单元并执行 `daemon-reload`、脱钩重启（兼顾 `detached` 后台模式）及失败自动回滚。
- **灵活更新源**：按 `dotrack-plugin-mirror-v*` 前缀筛选多插件仓 GitHub Releases（含 `403`/`429` 限流重定向降级），并通过 `--source` / `mirror:updateBaseUrl` / `DOTRACK_MIRROR__UPDATEBASEURL` 支持自定义 HTTPS 私有镜像，兼容带标签前缀（`dotrack-plugin-mirror-v<ver>/`）、纯版本号（`<ver>/`）与扁平三种目录布局。

### 2. 远端单机与批量升级编排（`-t` / `--all`）
- **单机与机群批量编排**：通过现有 Mirror 中继隧道升级单台主机（`-t <host>`）或按标签批量升级全量已配对主机（`--all [--tag <tag>]`，支持 `--concurrency 1–8`、`--dry-run`、`--verify-timeout`），复用 Ed25519 公钥钉扎与默认 E2EE（遇 `e2ee_required` 自动加密重试）。
- **直拉优先 + 控制机跨平台推包回退**：远端可直连源时优先直拉；遇内网隔离、离线 `--archive` 或 `< 0.2.8` 旧版节点时自动回退为控制机拉包（跨 RID 跳过本机预检）+ `mirror push`（`.dotrack-mirror-update-<id>/`）推送。
- **完整兼容 `< 0.2.8` 旧版远端节点**：同时覆盖旧版便携包（含 POSIX 软链 `realpath` 解析、同目录防护与 Windows 非 `PATH` 路径兜底）与旧版路线 2 `installed_plugin` 节点（仅委托 `plugin upgrade`/`install` + 脱钩重启，绝不越权覆写独立宿主工具）。
- **闭环健康复核**：自动轮询隧道 `generation` 递增、回读远端 `update-state.json` 识别回滚，并复核 `--version` / `plugin list` / `doctor --skip-network` / `service status` 与清理远端临时目录。

### 3. CLI 体验、嵌入式模板与稳定性修复
- **`mirror up` 输出优化**：在前台、后台、复用隧道及 JSON（`version`）输出中展示当前插件版本号，移除文本输出中与尾部 `dotrack mirror join ...` 重复的 `Join Token :` 行。
- **真实版本号上报与 `dm` 快捷方式**：向中继上报的 `AgentVersion` 修正为插件真实程序集版本；`dm` / `dm.cmd` 快捷方式新增 `update` 子命令。
- **脚本与配置模板内嵌进 DLL**：全插件 18 份升级脚本、Task Scheduler XML、systemd/launchd 服务定义与快捷方式/别名垫片迁移为 `<EmbeddedResource>` 内嵌资源，由零依赖单趟 `EmbeddedTemplateRenderer` 渲染并强制归一化 `CRLF`/`LF`。
- **跨平台与并发竞态修复**：
  - 修复非 Windows 宿主渲染 Windows 服务启动脚本时反斜杠路径解析问题。
  - 修复 `mirror exec` 本地取消宽限到期时控制帧排空竞态，通过只排空控制队列严格保证 `EXEC_SIGNAL(SIGINT)` 先于 `STREAM_RESET` 落线。

## 快速升级

```bash
# 仅检查可用更新（零写入、零重启）
dotrack mirror update --check

# 本机自升级（自动识别路线 1 便携包或路线 2 独立插件）
dotrack mirror update --local

# 远程单机或批量升级已配对主机
dotrack mirror update -t prod
dotrack mirror update --all --concurrency 2
```

完整说明请参阅 [自升级与远端批量升级指南](../guides/mirror-update-guide.zh-CN.md) 与 [安装与升级手册](../usage/zh-CN/dotrack-plugin-mirror/安装与升级.md)。

## 发布制品

| 制品文件名 | 适用平台 / 用途 |
| --- | --- |
| `dotrack-plugin-mirror-0.2.8-win-x64.zip` | Windows x64 一步到位压缩包（内置 `dotrack` + `dotrack-plugin-mirror`） |
| `dotrack-plugin-mirror-0.2.8-win-arm64.zip` | Windows ARM64 一步到位压缩包 |
| `dotrack-plugin-mirror-0.2.8-linux-x64.tar.gz` | Linux x64 一步到位压缩包 |
| `dotrack-plugin-mirror-0.2.8-linux-arm64.tar.gz` | Linux ARM64 一步到位压缩包 |
| `dotrack-plugin-mirror-0.2.8-osx-arm64.tar.gz` | macOS Apple Silicon 一步到位压缩包 |
| `dotrack-plugin-mirror-0.2.8-osx-x64.tar.gz` | macOS Intel 一步到位压缩包 |
| `dotrack-plugin-mirror.0.2.8.nupkg` | NuGet 插件包（同步发布至 NuGet.org） |
| `checksums.txt` | 全部 7 个发布制品的统一 SHA-256 校验清单 |

**完整变更对比**：https://github.com/leoninew/dotrack-plugins/compare/dotrack-plugin-mirror-v0.2.7...dotrack-plugin-mirror-v0.2.8
