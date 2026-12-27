[English](dotrack-plugin-mirror-v0.2.9.md) | 简体中文

# `dotrack-plugin-mirror` v0.2.9 发布说明

发布日期：`2026-12-27` · 配套 Dotrack 宿主 `v0.0.4`（`HostApiVersion 0.2`，双目标 `net8.0` 与 `net10.0`）。

## 核心更新

### 1. 默认隔离工作区与可选沙箱护栏（`~/.dotrack/workspace`）
- **默认独立工作区**：`dotrack mirror up` 与 `dotrack mirror service install` 默认使用 `~/.dotrack/workspace`（默认来源自动创建且不固化写入 `profile.json`），严格按 `cli` > `env`（`DOTRACK_MIRROR__WORKDIR`）> `profile` > `config`（`mirror:workDir`）> `default` 优先级解析；显式配置的非默认目录缺失时以退出码 `2` 快速失败。
- **宿主目录重叠告警**：自动检测工作区与宿主 `ConfigDirectory`/`DataDirectory` 相同或互为父子目录（含符号链接别名），通过 `stderr` 输出 `[mirror:workspace_overlap]` 告警，不污染 `stdout` JSON。
- **可选工作区沙箱（`--workspace-only` / `mirror:restrictToWorkspace`）**：默认关闭保持向后兼容；开启后在写入 Profile 或安装服务前将 `AllowedCwds` 与 `AllowedTransferRoots` 收敛在工作区内（并将 `DevicePolicies` 中空列表归一化为 `null` 防静默绕过），越界根目录或符号链接逃逸以退出码 `2` 拦截。
- **被控端远端 `~` 展开与防逃逸**：对远端 `EXEC_OPEN.Cwd` 与 `FILE_OPEN.RemotePath` 统一在策略校验前展开 `~`/`~/`/`~\`（不展开 `~otheruser`），并对执行目录与传输根目录均启用 `ResolvePathWithSymlinks` 拦截符号链接逃逸。
- **工作区查询与清理 CLI（`dotrack mirror workspace`）**：新增纯只读 `mirror workspace` / `mirror workspace show`、安全一级残留目录清理 `mirror workspace clean [--dry-run]`、`mirror status` 的 `workspace` 块（优先反映活跃运行态 `RuntimeState.WorkDir`）以及 `dm` / `dm.cmd` 快捷方式 `workspace` 路由。

### 2. 自升级与跨平台服务稳定性加固
- **Windows `MAX_PATH` 与回滚复核修复**：缩短便携包暂存目录（`s-<12hex>/x`），`windows-self-update.ps1` 改用支持超长路径的 `robocopy` 并以无 BOM UTF-8 写入 `update-state.json`；`RemoteUpdateOrchestrator` 在重连后强制回读远端 `update-state.json`，避免 `--force` 同版本回滚被误报成功。
- **Route B（`installed_plugin`）全平台脱离进程树重启**：移除 Route B 更新中的内联重启逻辑，改为全平台脱离进程树重启（Windows 新增 `windows-service-restart.ps1`，先等调用方退出、执行 `mirror disconnect --agent` 优雅停机与 PID 等待后再 `schtasks /Run`；macOS/Linux 复用 `macos-launchd-restart.sh` / `linux-systemd-restart.sh`），根治 Windows 独立插件远端升级 `update_verify_timeout`。
- **修复 macOS `service install --no-start` 误卸在线服务**：将 `launchctl unload -w` 收敛至 `StartImmediately` 分支内，确保 `--no-start` 仅更新 `.plist` 而不卸载正在运行的 LaunchAgent。

### 3. 历史兼容层清理
- **移除 `< 0.2.8` 旧版远端升级兼容脚本**：删除 `LegacyRemoteUpdateScriptBuilder` 与 4 份 `legacy-*` 嵌入模板；远端升级统一要求目标主机运行 `dotrack-plugin-mirror 0.2.8+`（`--check` 给出手动升级警告，非 `--check` 以 `update_failed` 快速失败）。
- **移除 `0.2.5` `defaults/config.json` `relayUrl` 自动迁移**：清理探测、自升级器及 CLI 输出中的旧版 `relayUrl` 迁移逻辑与 `relayUrlMigrated` 字段。
- **收紧命令 DI 与消除跨平台 CI 抖动**：工作区相关命令收紧为单一必传 `MirrorWorkspaceResolver` 主构造；修正 macOS `/var` 符号链接测试断言并改为按 `requestId` 匹配异步审计日志。

## 快速升级

```bash
# 仅检查可用更新（零写入、零重启）
dotrack mirror update --check

# 本机自升级（自动识别路线 1 便携包或路线 2 独立插件）
dotrack mirror update --local

# 远程单机或批量升级已配对主机（要求远端运行 0.2.8+）
dotrack mirror update -t prod
dotrack mirror update --all --concurrency 2
```

完整说明请参阅 [自升级与远端批量升级指南](../guides/mirror-update-guide.zh-CN.md) 与 [安装与升级手册](../usage/zh-CN/dotrack-plugin-mirror/安装与升级.md)。

## 发布制品

| 制品文件名 | 适用平台 / 用途 |
| --- | --- |
| `dotrack-plugin-mirror-0.2.9-win-x64.zip` | Windows x64 一步到位压缩包（内置 `dotrack` + `dotrack-plugin-mirror`） |
| `dotrack-plugin-mirror-0.2.9-win-arm64.zip` | Windows ARM64 一步到位压缩包 |
| `dotrack-plugin-mirror-0.2.9-linux-x64.tar.gz` | Linux x64 一步到位压缩包 |
| `dotrack-plugin-mirror-0.2.9-linux-arm64.tar.gz` | Linux ARM64 一步到位压缩包 |
| `dotrack-plugin-mirror-0.2.9-osx-arm64.tar.gz` | macOS Apple Silicon 一步到位压缩包 |
| `dotrack-plugin-mirror-0.2.9-osx-x64.tar.gz` | macOS Intel 一步到位压缩包 |
| `dotrack-plugin-mirror.0.2.9.nupkg` | NuGet 插件包（同步发布至 NuGet.org） |
| `checksums.txt` | 全部 7 个发布制品的统一 SHA-256 校验清单 |

**完整变更对比**：https://github.com/leoninew/dotrack-plugins/compare/dotrack-plugin-mirror-v0.2.8...dotrack-plugin-mirror-v0.2.9
