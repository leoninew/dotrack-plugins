# Verification / 验收报告：20261220-mirror-compat-cleanup

最后修改时间: 2026-12-20 13:57:00

## 验收结论

**PASS** — 本批次（`20261220-mirror-compat-cleanup`）验收标准 `A01`–`A04` 全部达成：已完成 `Dotrack.Plugin.Mirror` 全量兼容层清理、`mirror up` 默认后台常驻与 `-f|--foreground`/`--list-codes`/`--clear-codes` 收口、单一 `dmj1_...` + Ed25519 极简鉴权配对模型、历史旧引导脚本删除与文档同步、双目标（`net8.0` & `net10.0`）单测与跨进程 E2E 全绿，以及最新 `win-x64`/`linux-x64` 绿色便携包双端实测与 Cloudflare R2 公开直链验证。

## 逐项验收证据

### `A01` 命令树与源码彻底清理

- **删除冗余命令与兼容类型**：
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorInviteCommand.cs`
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorSetupCommands.cs`（`MirrorConfigShadowDetector` 独立抽离至 `Configuration/MirrorConfigShadowDetector.cs`）
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorAgentCommand.cs`
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorPairCommand.cs`
  - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorAuthMode.cs`
- **边界 1 收口**：
  - `dotrack mirror up` 默认安装/启动用户级后台服务（或智能复用运行中本地隧道）并输出 15 分钟 `dmj1_...` 后立即返回 `0`（失败附加 `Tip: run 'dotrack mirror up --foreground' (or '-f') ...` 指引）；
  - 移除 `-d|--background` 与 `--auth-mode`，新增 `-f|--foreground`、`--list-codes`、`--clear-codes`，保留 `--no-join-code`、`--join-code-ttl`、`--join-code-uses`、`--events-json`（仅允许配合 `--foreground`）；
  - `AgentServiceManager.BuildAgentArguments` 切为 `--profile <profile> mirror up --foreground --no-join-code --skip-probe ...`；`MirrorShortcutManager.KnownSubcommands` 已移除 `invite`/`setup`/`init`/`agent`/`pair`。
- **边界 2 极简鉴权与配对**：
  - 移除 6 位人工确认码配对链路（`trust pending|approve|reject`、`PendingPairingRecord`、`PairDecisionRecord`、`pending-pairings.json`、`pair-decisions.json`、`DrainPendingDecisions`、`PendingPairingCount`）；`DeviceAuthService.HandlePairRequest` 严格校验 `JoinProof`，缺失或无效立即返回 `join_code_invalid`；
  - 移除 Stage 1 `callerToken`、`--auth-mode`、`--allow-no-caller-token` 与全部 `Compatibility constructor` / `Convenience constructor` / `MirrorSettings.FromConfiguration(IConfiguration)`；`mirror auth` 仅管理可选的 `relay-api-token`。
- **静态红线扫描**：
  - 扫描 `plugins/Dotrack.Plugin.Mirror/**/*.cs`（`Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)|DotRack|Compatibility constructor|Convenience constructor|MirrorAuthMode|PendingPairingRecord|PairDecisionRecord|AllowNoCallerToken`）：**0 命中**。
- **边界保护**：
  - `git diff --stat relays protocol scripts/build-bundle.sh scripts/build-relay.sh scripts/pack-plugins.sh`：**0 变更**（线上 `v0.1.0` Go 中继与全部 8 份共享协议夹具 100% 保持兼容）。

### `A02` 线缆协议契约、构建与双目标全量单测

- **Go 中继回归**：
  ```bash
  (cd relays/dotrack-plugin-mirror-relay && go test -count=1 ./...)
  ```
  结果：**6/6 包 PASS**（`cmd/dotrack-plugin-mirror-relay`、`internal/config`、`internal/pairing`、`internal/registry`、`internal/server`、`protocol/v1`）。
- **.NET 双目标解决方案构建**：
  ```bash
  dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"
  ```
  结果：**`Build succeeded. 0 Warning(s), 0 Error(s)`**（`net8.0` & `net10.0` 全 3 工程）。
- **双目标单元测试（含 `ProtocolFixtureContractTests` 全部 8 份共享协议夹具）**：
  - `Dotrack.Plugin.Mirror.Tests (net8.0)`：**`129/129 PASS`**（0 Failed, 0 Skipped）
  - `Dotrack.Plugin.Mirror.Tests (net10.0)`：**`129/129 PASS`**（0 Failed, 0 Skipped）
- **插件 NuGet 打包**：
  - `scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` 零警告产出 `dotrack-plugin-mirror.0.1.0.nupkg`（SHA-256 `47cfd81a1073774928f89359cf02cc7dd0efe2d0fb9e592bef2e27c97b742f0c`），解包核验 `dotrack-plugin.json` 中 `mirror` 保留 `"aliases": ["m"]`。

### `A03` 历史脚本删除与文档一致

- **已删除 4 份历史旧引导脚本**：
  - `scripts/dotrack-plugin-mirror-agent.bat`
  - `scripts/dotrack-plugin-mirror-agent.sh`
  - `scripts/dotrack-plugin-mirror-client.bat`
  - `scripts/dotrack-plugin-mirror-client.sh`
- **文档扫描（`README.md`、`plugins/Dotrack.Plugin.Mirror/README.md`、`docs/guides/mirror-usage.md`、`AGENTS.md`）**：
  - 旧命令/旧选项/旧脚本/旧命名扫描：**0 命中**；
  - 代码块围栏全部平衡，`README.md` 相对 Markdown 链接全部有效。

### `A04` 双目标跨进程 E2E 与绿色便携包双端终验

- **跨进程 E2E 全量迁移与实测**：
  - 删除仅覆盖旧 `setup` 命令的 `MirrorOneLineOnboardingE2ETests.cs`；其余 8 份 E2E 测试全部迁至 `mirror up --foreground` / `mirror join <dmj1_...>` / 纯 Ed25519 设备鉴权；
  - `dotnet test Dotrack.Plugins.sln -c Release --no-build`：
    - `Dotrack.Plugin.Mirror.E2E.Tests (net8.0)`：**`17/17 PASS`**（0 Failed, 0 Skipped，1m 17s）
    - `Dotrack.Plugin.Mirror.E2E.Tests (net10.0)`：**`17/17 PASS`**（0 Failed, 0 Skipped，1m 24s）
- **绿色便携包重打与本地临时 `python -m http.server` 双端裸机实测**：
  - `scripts/build-bundle.sh --rid win-x64,linux-x64 --skip-tests` 产出并自检通过：
    - `dotrack-plugin-mirror-bundle-0.1.0-win-x64.zip`（SHA-256 `cbb0f62b034823941553c9dd5ffd0c487c2e73e90253ea6d4c8d74f360df2dff`，40,158,967 B）
    - `dotrack-plugin-mirror-bundle-0.1.0-linux-x64.tar.gz`（SHA-256 `d4a2f5d067766cc5d8c561e6fae5a79d79fa43a5cc2c1a59f17b758650ef563e`，40,122,455 B）
  - **Windows 裸目录（隔离 `DOTRACK_HOME`，清空 `DOTNET_ROOT`）**与 **Docker 裸 Linux（`golang:1.25`，无 `.NET SDK`，无 `libicu`）**均完成 HTTP 下载 → SHA-256 校验 → 解压运行：
    - `dotrack plugin list` 显示 `dotrack-plugin-mirror 0.1.0 [bundled]`；
    - `dotrack m --help` 无 `setup`/`invite`/`agent`/`pair`，保留 `up`/`join`/`hosts`/`use`/`exec`/`cp`/`service`/`shortcut`/`status`/`disconnect`/`trust`/`auth`；
    - `dotrack m up --help` 含 `--foreground`、`--no-join-code`、`--list-codes`、`--clear-codes`，无 `--background`/`--auth-mode`；
    - `dotrack m trust --help` 仅含 `list`/`revoke`；
    - `dotrack m auth set caller-token --value x` 返回退出码 `2` 并报错 `Unsupported credential kind 'caller-token'. Expected: relay-api-token.`；
    - `dotrack m shortcut install` 生成 `dm.cmd` / `dm` 且 `--help` 执行成功、`dotrack doctor --output json` 健康通过；
    - 测后已关闭临时 HTTP 服务并清理临时目录。
- **Cloudflare R2 测试分发验证（依用户 `seq: 45` 授权）**：
  - 已通过 `cloudflare-cli`（`HOUSEKEEPER_ENV=dev`，桶 `default`）上传至 `releases/dotrack/bundles/0.1.0/` 并校验公开自定义域直链全部返回 `HTTP 200`：
    - `https://downloads.example.com/releases/dotrack/bundles/0.1.0/dotrack-plugin-mirror-bundle-0.1.0-win-x64.zip`
    - `https://downloads.example.com/releases/dotrack/bundles/0.1.0/dotrack-plugin-mirror-bundle-0.1.0-linux-x64.tar.gz`
    - `https://downloads.example.com/releases/dotrack/bundles/0.1.0/checksums.txt`
