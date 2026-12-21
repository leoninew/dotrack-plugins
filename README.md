# Dotrack Plugins

基于 [Dotrack](https://github.com/leoninew/dotrack)（`v0.0.3` / `HostApiVersion 0.2`，双 LTS 目标 `net8.0` 与 `net10.0`）构建的官方多插件仓库，首批承载**命令行镜像（CLI Mirror）**插件（NuGet 包名 **`dotrack-plugin-mirror`**，当前版本 **`0.2.4`**，顶层命令 `dotrack mirror`，短别名 `dotrack m`）：在被控机通过唯一入口 `dotrack mirror up`（默认前台运行并签发 15 分钟 `dmj1_...` 口令，支持 `i`/`s`/`q` 热键与 `--events-json`；后台常驻传 `-b|--background`，Linux 无 `systemd`/D-Bus 自动降级为脱离终端的 `detached` 进程）主动出站连接中继，控制机通过 `dotrack mirror join <dmj1_...>` 一步完成 Ed25519 设备配对与公钥钉扎，并以本地别名跨中继一控多管理多台主机，内置防中继 MITM 的端到端加密（X25519 + AES-256-GCM + Ed25519 握手签名）、策略白名单、大文件/目录分片断点续传、后台异步任务、跨平台 `dm` 快捷垫片与 UI-Ready 控制面。

本仓库采用多插件平级扩展结构，后续可在 `plugins/` 下继续承接其他 Dotrack 官方插件。

## 仓库目录结构

```text
dotrack-plugins/
├── .github/workflows/                      # CI 与分渠道发布流水线（.nupkg 仅推 nuget.org，绿色便携包发布至 GitHub Releases）
├── agent-plugins/                          # Agent 无关本地技能插件源码与各端派生清单（如 dotrack-mirror）
├── .agents/                                # 派生自 agent.json 的 Codex/Antigravity 插件市场索引与项目技能
├── .claude-plugin/                         # 派生自 agent.json 的 Claude Code 插件市场索引
├── docs/
│   ├── guides/mirror-usage.md              # 完整使用、双渠道部署、一控多、后台服务、快捷垫片、安全与运维指南
│   └── intent|plan|task|verification/      # 分阶段 SpecFlow 文档与验收记录
├── protocol/
│   └── mirror-v1/                          # 跨语言二进制帧协议规范（SPEC.md）与共享夹具（含 join_token.json）
├── relays/
│   └── dotrack-plugin-mirror-relay/        # 轻量 Go 多平台中继服务（仅依赖 github.com/coder/websocket）+ 多架构 Dockerfile
├── plugins/
│   └── Dotrack.Plugin.Mirror/              # 命令行镜像插件（net8.0;net10.0，PackageId: dotrack-plugin-mirror，逐 .csproj 独立 <VersionPrefix>）
├── tests/
│   ├── Dotrack.Plugin.Mirror.Tests/        # 协议夹具、Ed25519、X25519 E2EE、控制面、服务托管、快捷垫片与插件单元测试
│   └── Dotrack.Plugin.Mirror.E2E.Tests/    # Go 中继 + Dotrack.Host 真实跨进程 E2E 测试（含一控二双中继）
├── scripts/
│   ├── agent.py                            # Agent 无关多端资产派生与分发校验引擎（配合根 agent.json）
│   ├── build-bundle.sh                     # 通用绿色便携包打包脚本（支持 --variant standard|lite；单插件自动读取 .csproj <VersionPrefix>）
│   ├── slim-bundled-plugin.py              # 便携包内置插件瘦身器（档位 A 瘦身、filesHash 重算与 lite 联合裁剪 cotrim.targets 生成）
│   ├── build-relay.sh                      # 5 平台中继二进制构建与 checksums.txt 生成
│   └── pack-plugins.sh                     # 多插件双目标构建、测试与 .nupkg 打包（支持 --plugin 过滤）
├── agent.json                              # Agent 无关资产清单（单一事实源，供 scripts/agent.py 派生与校验）
├── Dotrack.Plugins.sln
├── Directory.Build.props
├── Directory.Packages.props
├── global.json
└── NuGet.config
```

## 双渠道安装

### 渠道 A：绿色便携包（开箱即用，推荐快速落地）

基于 `scripts/build-bundle.sh` 构建的平台发行包（`.zip` / `.tar.gz`）内置：
- 自包含单文件 `dotrack`（Linux 构建开启 `-p:InvariantGlobalization=true`，无 `.NET SDK`、无 `libicu` 也可直接运行）；
- `defaults/config.json`（只读 `BundledDefault` 默认配置层，优先级高于内置默认值、低于用户 `config.json`/Profile/环境变量/CLI）；
- **标准版（`dotrack-plugin-mirror-bundle-<ver>-<rid>.{zip,tar.gz}`，约 `~32.8 MiB`）**：完整 BCL，100% 兼容任意第三方 Dotrack 插件；内置插件默认经 `scripts/slim-bundled-plugin.py` 保留单 TFM `net10.0`、去除 `*.pdb`、ILLink 定向裁剪 `BouncyCastle.Cryptography.dll`（`~60.5 KiB`）并重算 `checksum.filesHash`；
- **Mirror 轻量专版（`dotrack-plugin-mirror-lite-<ver>-<rid>.{zip,tar.gz}`，约 `~10.1–10.4 MiB`）**：通过 `--variant lite` 零侵入联合裁剪 `Dotrack.Host` 与 `dotrack-plugin-mirror`，专供 Mirror 快速下载与临时容器上线（**仅保证内置 `dotrack-plugin-mirror` 及其升级，不保证安装任意未知第三方插件**）。
- NuGet `.nupkg` 仍维持双 TFM（`net8.0;net10.0`）与未裁剪官方 `BouncyCastle.Cryptography.dll`。

解压后即可直接运行 `dotrack mirror up` / `dotrack m`；后续若通过 `dotrack plugin install dotrack-plugin-mirror` 安装 NuGet 新版，用户版自动优先覆盖内置版，卸载后自动回退为内置版（仅内置时 `plugin uninstall` 会保护只读目录并拒绝删除）。

```bash
# 从源码构建绿色便携包（默认 --variant standard；传 --variant lite 构建轻量专版，调试可用 --keep-all-tfms / --keep-pdb / --no-trim-deps）
bash scripts/build-bundle.sh --rid win-x64,linux-x64 --output ./artifacts/bundle-dist
bash scripts/build-bundle.sh --variant lite --rid win-x64,linux-x64 --output ./artifacts/lite-dist

# 校验并解压 Linux 便携包后直接可用（无需运行 plugin install）
sha256sum -c ./artifacts/bundle-dist/checksums.txt
tar --overwrite -xzf ./artifacts/bundle-dist/dotrack-plugin-mirror-bundle-0.2.4-linux-x64.tar.gz
./dotrack-plugin-mirror-bundle-0.2.4-linux-x64/dotrack plugin list
```

### 渠道 B：NuGet 插件生态（推荐多插件 / 开发者 / 进阶用户）

```bash
# 第 1 步：一行安装自包含单文件 dotrack（同版本自动跳过重复下载，加 --force / -Force 强制重下；
#         可追加 --with dotrack-plugin-mirror 一步装完，已就绪插件不会重复下载）
curl -fsSL https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.sh | sh
# Windows PowerShell：
# irm https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.ps1 | iex

# 第 2 步：从 nuget.org 安装并隔离加载 mirror 插件
dotrack plugin install dotrack-plugin-mirror
```

## 三步极简上手（`up` → `join` → `exec` / `cp`）

```bash
# 第 1 步（被控机 A）：唯一启动入口，默认前台连接并签发 15 分钟自包含 dmj1_... 接入令牌（支持 i/s/q 热键与 --events-json）
#   - 再次运行 `up` 会智能复用运行中的隧道并签发新令牌（适合新增第二台控制机）
#   - 断开重连且无需新口令时加 --no-join-code
#   - 查看/清空有效接入码：--list-codes / --clear-codes
#   - 后台常驻加 -b|--background（优先用户级系统服务；Linux 无 systemd/D-Bus 自动降级为 detached 进程）
dotrack mirror up -r https://relay.example.com

# 第 2 步（控制机 B）：唯一配对入口，粘贴令牌并指定本地别名，一步完成 Ed25519 配对、指纹钉扎、默认 E2EE 与 PING
dotrack mirror join dmj1_... --as win

# 第 3 步（控制机 B）：零冗余参数执行命令与 scp 风格传输文件/目录
dotrack mirror exec -- whoami
dotrack mirror cp ./file.txt win:file.txt

# 启用短别名与跨平台 dm 快捷垫片（Windows 生成 dm.cmd，Linux/macOS 生成 dm `0755`）
dotrack mirror shortcut install
dm hostname                # 等价于 dotrack mirror exec -- hostname
dm @win hostname           # 等价于 dotrack mirror exec -t win -- hostname
dm cp -R -z ./dist win:/workspace/dist
```

> 一控多多机路由、用户级后台服务（启动器内部执行 `dotrack --profile <profile> mirror up --no-join-code --skip-probe`，并注入 `DOTRACK_MIRROR_HOSTING_MODE=service`）、`status`/`disconnect`/`--events-json` 控制面、策略 JSON、本地垫片导出、生产三模式与退出码表请见 [docs/guides/mirror-usage.md](docs/guides/mirror-usage.md)。

## 命令概览（`dotrack mirror` / `dotrack m`）

- **核心上线与配对**：`mirror up [-b|--background] [--no-join-code] [--list-codes] [--clear-codes] [--events-json]`、`mirror join <dmj1_...|-> [--as <alias>]`
- **一控多多机管理**：`mirror hosts`（别名 `ls`，支持 `--tag`、`--probe`）、`mirror hosts rename <selector> <newAlias>`、`mirror hosts remove <selector>`（别名 `rm`）、`mirror use <alias|agentId>`
- **用户级后台服务（免管理员/免 `sudo`）**：`mirror service <install|uninstall|start|stop|status|logs>`（Windows 计划任务 `schtasks` / Linux `systemd --user` / macOS `launchd`）
- **短别名与快捷垫片**：顶层别名 `dotrack m`、`exec` 短别名 `x`（如 `dotrack m x -- hostname`）、`mirror shortcut <install|uninstall|status>`（生成 `dm` / `dm.cmd`）
- **运行态观测与双向断开**：`mirror status`、`mirror disconnect --stream <id> | --device <id> [--revoke] | --agent | --host <selector>`、`--events-json` NDJSON 事件流与 `<DataDir>/mirror/runtime-state.json`
- **信任、身份与中继管理**：`mirror trust <list|revoke>`、`mirror device <init|show|rotate>`、`mirror auth <set|show|clear>`（仅管理可选的 `relay-api-token`）、`mirror relay <download|path|start|status>`、`mirror targets [--tag]`、`mirror capabilities`（别名 `caps`）、`mirror ping`
- **远端执行、别名与传输**：`mirror exec [--e2ee | --no-e2ee | --detach]`（别名 `x`）、`mirror alias <set|list|show|remove|export-shims>`、`mirror run <name> [-- args...]`、`mirror push` / `pull` / `cp [-R] [-z] [--exclude]`、`mirror jobs <list|status|logs|cancel>`

## 构建与测试

```bash
# Go 中继测试与 5 平台二进制打包
(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist

# 若 Dotrack.Sdk 0.0.3 尚未发布至 NuGet.org，先从同级 ../dotrack 生成本地 feed
bash ../dotrack/scripts/pack-release.sh --skip-tests --output ./artifacts/dotrack-feed

# .NET 双目标（net8.0 + net10.0）构建、全量测试与插件/便携包打包
dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"
dotnet test Dotrack.Plugins.sln -c Release --no-build
bash scripts/pack-plugins.sh --output ./artifacts/packages
bash scripts/build-bundle.sh --rid win-x64,linux-x64 --output ./artifacts/bundle-dist
```

## 发布渠道约定

- **统一触发标签**：推送标签 `dotrack-plugin-mirror-v<semver>` 触发 `.github/workflows/release-mirror-plugin.yml`（同时支持 `workflow_dispatch` 手动演练）。
- **插件 NuGet 包（Actions Artifact / 可选 `nuget.org`）**：始终打包并归档为 Actions Artifact，当配置了 `vars.NUGET_USER`（OIDC Trusted Publishing）或 `secrets.NUGET_API_KEY` 时自动推送至 `nuget.org`；未配置时跳过推送不阻断发布，且**绝不附加到 GitHub Releases**。
- **绿色便携包（GitHub Releases）**：通过只读 Deploy Key（`secrets.DOTRACK_DEPLOY_KEY`）拉取 `leoninew/dotrack` 对应版本源码，并行构建 6 平台（`win/linux/osx` × `x64/arm64`）标准版（`dotrack-plugin-mirror-bundle-*`）与轻量专版（`dotrack-plugin-mirror-lite-*`）共 12 个自包含绿色便携包，在 `linux-x64` 完成标准版裸机冒烟与 `lite` 全量跨进程 E2E 门禁（`DOTRACK_E2E_PORTABLE_BIN`），仅将 12 个便携包与统一 `checksums.txt` 发布至 GitHub Release `dotrack-plugin-mirror-v<semver>`。
- **Go 中继**：流水线不产出中继二进制与容器镜像发布资产；Go 中继源码仍随 `ci.yml` 执行 `go vet` / `go test -race` 并在本地按需通过 `scripts/build-relay.sh` 或 `Dockerfile` 构建。

## 文档导航

- 使用与运维指南：[docs/guides/mirror-usage.md](docs/guides/mirror-usage.md)
- 跨语言线协议规范：[protocol/mirror-v1/SPEC.md](protocol/mirror-v1/SPEC.md)
- 绿色便携包底座（`dotrack-portable-bundle`）：[意图](docs/intent/20261220-dotrack-portable-bundle.md)、[计划](docs/plan/20261220-dotrack-portable-bundle.md)、[验收报告](docs/verification/20261220-dotrack-portable-bundle.md)
- 极简配对、一控多多机与控制面（`mirror-multihost-and-join-token`）：[意图](docs/intent/20261220-mirror-multihost-and-join-token.md)、[计划](docs/plan/20261220-mirror-multihost-and-join-token.md)、[验收报告](docs/verification/20261220-mirror-multihost-and-join-token.md)
- 用户级后台服务与 `dm` 快捷垫片（`mirror-service-and-shortcuts`）：[意图](docs/intent/20261220-mirror-service-and-shortcuts.md)、[计划](docs/plan/20261220-mirror-service-and-shortcuts.md)、[验收报告](docs/verification/20261220-mirror-service-and-shortcuts.md)
- 兼容层全量清理与命令收口（`mirror-compat-cleanup`）：[意图](docs/intent/20261220-mirror-compat-cleanup.md)、[计划](docs/plan/20261220-mirror-compat-cleanup.md)、[验收报告](docs/verification/20261220-mirror-compat-cleanup.md)
- 公网低带宽文件传输与中继心跳加固（`mirror-transfer-resilience`）：[意图](docs/intent/20261220-mirror-transfer-resilience.md)、[计划](docs/plan/20261220-mirror-transfer-resilience.md)、[验收报告](docs/verification/20261220-mirror-transfer-resilience.md)
- 早期演进阶段：
  - 阶段 1（`mirror-mvp`）：[意图](docs/intent/20261217-mirror-mvp.md)、[计划](docs/plan/20261217-mirror-mvp.md)、[验收报告](docs/verification/20261217-mirror-mvp.md)
  - 阶段 2（`mirror-device-auth`）：[意图](docs/intent/20261217-mirror-device-auth.md)、[计划](docs/plan/20261217-mirror-device-auth.md)、[验收报告](docs/verification/20261217-mirror-device-auth.md)
  - 阶段 3（`mirror-stage3`）：[意图](docs/intent/20261217-mirror-stage3.md)、[计划](docs/plan/20261217-mirror-stage3.md)、[验收报告](docs/verification/20261217-mirror-stage3.md)
  - 阶段 4（`mirror-unified-identity`）：[意图](docs/intent/20261217-mirror-unified-identity.md)、[计划](docs/plan/20261217-mirror-unified-identity.md)、[验收报告](docs/verification/20261217-mirror-unified-identity.md)
  - 多插件仓库收敛（`dotrack-plugins-restructure`）：[意图](docs/intent/20261217-dotrack-plugins-restructure.md)、[计划](docs/plan/20261217-dotrack-plugins-restructure.md)、[验收报告](docs/verification/20261217-dotrack-plugins-restructure.md)
  - 三步一行零门槛上手（`one-line-onboarding`）：[意图](docs/intent/20261217-one-line-onboarding.md)、[计划](docs/plan/20261217-one-line-onboarding.md)、[验收报告](docs/verification/20261217-one-line-onboarding.md)
  - 一次性接入码免审批配对（`mirror-join-code`）：[意图](docs/intent/20261218-mirror-join-code.md)、[计划](docs/plan/20261218-mirror-join-code.md)、[验收报告](docs/verification/20261218-mirror-join-code.md)
  - 原生单文件分片传输与断点续传（`mirror-file-transfer`）：[意图](docs/intent/20261218-mirror-file-transfer.md)、[计划](docs/plan/20261218-mirror-file-transfer.md)、[验收报告](docs/verification/20261218-mirror-file-transfer.md)
  - 目录递归传输、流式压缩与 `cp` 语法糖（`mirror-file-transfer-ext`）：[意图](docs/intent/20261218-mirror-file-transfer-ext.md)、[计划](docs/plan/20261218-mirror-file-transfer-ext.md)、[验收报告](docs/verification/20261218-mirror-file-transfer-ext.md)

## 分阶段演进路线

1. **核心能力（`mirror-mvp` → `mirror-file-transfer-ext`，已实现）**：`mirror-v1` 跨语言二进制帧协议、Go 轻量多平台中继、统一 Ed25519 设备身份、零信任配对与即时撤销、受限策略白名单、能力发现、本地别名与垫片、防 MITM E2EE、后台异步任务、一次性接入码及原生大文件/目录分片断点续传。
2. **绿色便携包底座（`20261220-dotrack-portable-bundle`，已实现）**：`Dotrack` 底座新增 `BundledDefault` 默认配置层与 `bundled-plugins/` 扁平只读自动发现（用户 NuGet 安装版优先覆盖、卸载自动回退）；`scripts/build-bundle.sh` 产出零 `.NET SDK` / 零 `libicu` 解压即用便携包；`install.{sh,ps1}` 同版本/已就绪插件自动跳过重复下载。
3. **极简配对、一控多多机与控制面（`20261220-mirror-multihost-and-join-token`，已实现）**：`dmj1_...` 自包含接入令牌（含可选指纹 `f` 钉扎防 MITM）、`up` 智能复用与 `i`/`s`/`q` 热键、`join --as`、`hosts [--probe]/rename/remove`/`use`/`cp <alias>:` 跨中继自动路由、`runtime-state.json`、`--events-json`、`status`/`disconnect` 与 UI-Ready 控制面接口。
4. **用户级后台服务与 `dm` 快捷垫片（`20261220-mirror-service-and-shortcuts`，已实现）**：免管理员/免 `sudo` 三平台用户级 `mirror service` 托管、短别名 `m`/`x` 与跨平台 `dm`/`dm.cmd` 快捷垫片。
5. **兼容层全量清理与极简收口（`20261220-mirror-compat-cleanup`，已实现）**：移除全部历史过渡命令、旧引导脚本与双轨鉴权/配对路径，统一收口为被控机 `mirror up` + 控制机 `mirror join <dmj1_...>` + 纯 Ed25519 设备鉴权（默认 E2EE）。
6. **`mirror up` 默认前台、`--background` 降级与防 PID 复用（`20261221-mirror-up-foreground-default`，已实现）**：将 `mirror up` 切换为默认前台（移除 `-f|--foreground`，新增 `-b|--background`），Linux 无 `systemd`/D-Bus 自动降级为脱离终端的 `detached` 后台进程；`runtime-state.json` 增加 `processStartTimeUtc` / `instanceNonce` / `hostingMode` 防止 PID 复用误判。
7. **控制端 / 被控端对等解除绑定（`20261221-mirror-symmetric-unbind`，已实现）**：新增 `GRANT_SELF_REVOKE (8)` / `GRANT_SELF_REVOKE_RESULT (9)` 控制帧与 `POST /v1/auth/revoke` 无状态盲透传端点；控制端执行 `hosts remove` / `disconnect --host` 在线时经 Ed25519 签名同步撤销远端授权并即时中止在途流，远端离线/不可达/旧中继 `404` 时直接清理本地并返回 `0`（附简明提示）。
8. **标准便携包档位 A 瘦身（`20261221-bundle-tier-a-slim`，已实现）**：零改动 `Dotrack` 宿主、保持 NuGet `.nupkg` 双 TFM 与原版官方依赖；`scripts/build-bundle.sh` 接入 `scripts/slim-bundled-plugin.py` 默认保留单 TFM `net10.0`、移除 `*.pdb`、ILLink 定向裁剪 `BouncyCastle.Cryptography.dll`（`~60.5 KiB`）并重算 `checksum.filesHash`（提供 `--keep-all-tfms` / `--keep-pdb` / `--no-trim-deps` 调试开关）。
9. **Mirror 轻量专版档位 B `lite`（`20261221-bundle-tier-b-lite`，已实现）**：零改动 `Dotrack` 宿主源码，通过 `build-bundle.sh --variant lite` 与 MSBuild `CustomAfterMicrosoftCommonTargets` 联合 `TrimMode=partial` 裁剪产出 `dotrack-plugin-mirror-lite-<ver>-<rid>.{zip,tar.gz}`（约 `~10.1–10.4 MiB`），并扩展 `MirrorE2EFixture`（`DOTRACK_E2E_PORTABLE_BIN`）以全量 18 项跨进程 E2E 作为发布硬门禁。
10. **一机一可读设备 ID 与隐藏内部授权编号（`20261221-readable-device-id-and-hide-grant`，已实现）**：默认设备 ID 升级为可读且唯一的 `<hostname-slug>-<6位小写hex>`（纯非 ASCII 主机名回退 `host-<6位小写hex>`），`mirror up` / `targets` / `capabilities` 未显式指定 `-a|--agent-id` 时默认复用同一设备 ID；人类可读 CLI 输出与用户文档不再暴露内部授权 ID。
