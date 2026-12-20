# Intent / 意图：20261220-mirror-compat-cleanup

最后修改时间: 2026-12-20 13:35:00

## Review status / 审查状态

Accepted

## Goal / 目标

趁尚未发布 `1.0`，一次性彻底消除 `Dotrack.Plugin.Mirror` 中所有历史兼容层、过渡引导命令与冗余双轨鉴权/配对路径，让产品心智、CLI 命令树、源码结构与文档收口到单一、极简、无历史包袱的模型：

1. **全面清理兼容与冗余入口（全清）**：
   - 删除 `dotrack mirror invite`：日常签发与续签统一收口至 `dotrack mirror up`（含默认出码、运行中智能复用、前台 `i`+回车热签发），将有效码管理收口为 `dotrack mirror up --list-codes` 与 `dotrack mirror up --clear-codes`；
   - 删除 `dotrack mirror setup`（含别名 `init`、`setup agent`、`setup client`），同时删除依赖旧 `setup` 命令的 4 份历史引导脚本 `scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}`（绿色便携包解压即用与 NuGet 安装通道已全面替代）；
   - 删除全仓所有 `Compatibility constructor` / `Convenience constructor` 与 `MirrorSettings.FromConfiguration(IConfiguration)` 兼容重载，所有命令与服务仅保留单一清晰的主构造函数。
2. **边界 1 收口：合并 `mirror agent` 进入 `mirror up`，且 `mirror up` 默认后台托管并输出配对令牌**：
   - 删除独立的 `dotrack mirror agent` 命令，`dotrack mirror up` 成为被控机唯一启动入口；
   - **`dotrack mirror up` 默认行为改为后台常驻 + 签发 15 分钟 `dmj1_...` 配对令牌**：自动完成 Ed25519 设备身份初始化、Profile 持久化、中继探活、安装并启动用户级后台服务（或检测本地运行中隧道并智能复用）、输出可复制的 `dotrack mirror join <dmj1_...>` 命令后立即退出 `0`；
   - 仅当已配对设备断开重连或无须邀请新控制机时使用 `--no-join-code`；
   - 移除冗余的 `-d|--background` 标志，新增 `-f|--foreground` 用于前台附着运行（保留 `i`/`s`/`q` 热键与 `--events-json`），同时供 `AgentServiceManager` 后台服务启动器内部调用 `dotrack --profile <profile> mirror up --foreground --no-join-code --skip-probe ...`（防止递归注册或重启自动出码）。
3. **边界 2 极简鉴权与配对：唯一 `dmj1_...` 自包含口令配对 + 唯一 Ed25519 设备鉴权**：
   - 删除 6 位人工确认码配对链路：删除 `dotrack mirror pair` 及 `dotrack mirror trust pending|approve|reject`（`trust` 仅保留 `list` 与 `revoke`）；彻底移除 `pending-pairings.json`、`pair-decisions.json`、后台决定轮询与 `AgentStatusSnapshot.PendingPairingCount`；`DeviceAuthService.HandlePairRequest` 严格校验 `JoinProof`（缺失或无效立即返回 `join_code_invalid`）；
   - 删除 Stage 1 共享密钥 `callerToken` 与 `--auth-mode`（`auto|device|token`）/`--allow-no-caller-token`：全链路统一启用 Ed25519 设备鉴权与自动令牌续期，零静态共享执行密码；`dotrack mirror auth set|show|clear` 仅管理可选的 `relay-api-token`；
   - **线缆协议与线上中继 100% 兼容**：保留 `protocol/mirror-v1/fixtures/*.json` 全部 8 份共享夹具、Go 中继（`relays/dotrack-plugin-mirror-relay/**`）及 `MirrorPayloads.cs`/`MirrorErrorCodes.cs` 线缆协议字段，确保与线上已部署的 `v0.1.0` 中继（`https://relay.example.com`）零破坏、100% 互通。
4. **文档、E2E 与绿色便携包同步验证**：
   - 同步更新 `README.md`、`plugins/Dotrack.Plugin.Mirror/README.md`、`docs/guides/mirror-usage.md`、`AGENTS.md` 与 `MirrorShortcutManager.KnownSubcommands`，确保命令树、脚本列表与文档 100% 对齐；
   - 迁移/精简跨进程 E2E 测试并双目标（`net8.0`/`net10.0`）全绿，重打 `win-x64` / `linux-x64` 绿色便携包并经本地临时 `python -m http.server` 在 Windows + 裸 Docker Linux 验收通过后独立提交（不推送远端、不上传 OBS）。

## Acceptance criteria / 验收标准

- **`A01`（命令树与源码彻底清理）**：
  - `dotrack mirror --help`（及 `dotrack m --help`）中彻底移除 `setup`/`init`、`invite`、`agent`、`pair`；`trust --help` 仅保留 `list`、`revoke`；`auth` 仅接受 `relay-api-token`；`up --help` 默认后台运行并包含 `-f|--foreground`、`--no-join-code`、`--list-codes`、`--clear-codes`、`--join-code-ttl`、`--join-code-uses`（无 `--background`/`-d`、无 `--auth-mode`）；`exec`/`push`/`pull`/`cp`/`run`/`capabilities`/`jobs`/`alias set` 均无 `--auth-mode`；
  - `plugins/Dotrack.Plugin.Mirror/` 中 `Compatibility constructor` / `Convenience constructor` / `MirrorAuthMode` / `PendingPairingRecord` / `PairDecisionRecord` / `CallerToken`（运行态与 CLI 层）/ `Console.` / `BuildServiceProvider` / `Dotrack.(Core|Plugins|Host)` 全部为 **0 命中**；
  - `AgentServiceManager` 生成的 Windows `.cmd` / Linux `systemd --user` / macOS `launchd` 启动器统一调用 `mirror up --foreground --no-join-code --skip-probe ...`；`MirrorShortcutManager.KnownSubcommands` 不再含已删子命令。
- **`A02`（线缆协议契约与双目标全量单测）**：
  - `protocol/mirror-v1/fixtures/*.json` 与 Go 中继零破坏，`ProtocolFixtureContractTests` 全部 8 份夹具 100% 通过；
  - `dotnet build Dotrack.Plugins.sln -c Release` 在 `net8.0` 与 `net10.0` 达到 `0 Warning(s), 0 Error(s)`；
  - `Dotrack.Plugin.Mirror.Tests` 双目标全部通过（含 `up` 默认后台 / `-f|--foreground` / `--no-join-code` / `--list-codes` / `--clear-codes` / 纯 `joinProof` 鉴权 / 单一 Ed25519 设备鉴权 / 后台启动器新命令参数单测），`scripts/pack-plugins.sh` 零警告产包。
- **`A03`（脚本与文档一致）**：
  - 4 份旧脚本 `scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}` 已删除；
  - `README.md`、`plugins/Dotrack.Plugin.Mirror/README.md`、`docs/guides/mirror-usage.md`、`AGENTS.md` 零残留引用已删除命令、选项或旧脚本，准确体现 `mirror up` 默认后台出码与极简配对/控制流程。
- **`A04`（跨进程 E2E 与双端绿色便携包终验）**：
  - `tests/Dotrack.Plugin.Mirror.E2E.Tests` 迁移至极简命令流（`up --foreground` / `join <dmj1_...>` / Ed25519 设备鉴权）并在 `net8.0` 与 `net10.0` 全部通过；
  - 重新执行 `scripts/build-bundle.sh --rid win-x64,linux-x64` 并通过本地临时 `python -m http.server` 在 Windows 与无 `.NET SDK`/无 `libicu` 的 Docker Linux 实测清理后的 `dotrack m --help`、`dotrack m up --help`、`dotrack m trust --help`、`dm`/`dm.cmd` 垫片与 `dotrack doctor`，测后关闭服务并清理临时目录。

## Non-goals / 非目标

- 不修改 Go 中继（`relays/dotrack-plugin-mirror-relay/**`）或 `protocol/mirror-v1/fixtures/*.json`，保持与线上 `v0.1.0` 中继 100% 互通。
- 不修改 `<workspace>/dotrack` 底座仓库。
- 不推送远端 Git 仓库、不上传 OBS、不发布 NuGet 或 GitHub Release。

## References / 相关背景

- 频道授权：`<internal-id>` `messageSeq: 38`、`40`（`用户` 拍板“全清 + 边界 1 收口 + `mirror up` 默认后台出码 + 边界 2 极简方案”）
- 前置基线：`dotrack-plugins @ 6d55438`（三期便携包/多机/服务演进完成）
