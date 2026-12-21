# Dotrack Plugins

[Dotrack](https://github.com/leoninew/dotrack)（`v0.0.3` / `HostApiVersion 0.2`，支持 `net8.0` 与 `net10.0`）官方多插件仓库，支持在同一仓库平级扩展与逐插件独立发版。

## 插件列表

| 插件包 | 当前版本 | 命令 | 说明 |
| --- | --- | --- | --- |
| [`dotrack-plugin-mirror`](plugins/Dotrack.Plugin.Mirror/README.md) | `0.2.4` | `dotrack mirror` / `dotrack m` | 跨网段命令行镜像与大文件/目录流式传输（无需公网 IP 与入站端口，默认 E2EE） |

配套轻量 Go 中继服务位于 `relays/dotrack-plugin-mirror-relay/`（仅依赖 `github.com/coder/websocket`），跨语言二进制帧协议规范位于 `protocol/mirror-v1/SPEC.md`。

## 安装

### 方式一：绿色便携包（推荐，解压即用）

免装 `.NET SDK` 与 `libicu`，控制机与被控机下载同一份压缩包即可。提供两种形态：

- **Lite 轻量专版（`dotrack-plugin-mirror-lite-*`，约 `9.5–10.0 MiB`）**：专供 Mirror 极速下载与容器上线（仅保证内置 Mirror 插件及其升级）；
- **标准通用版（`dotrack-plugin-mirror-bundle-*`，约 `30.8–32.8 MiB`）**：完整 .NET 10 运行库，兼容通过 `dotrack plugin install` 安装任意其他第三方插件。

下载地址：
- GitHub Releases：[dotrack-plugin-mirror-v0.2.4](https://github.com/leoninew/dotrack-plugins/releases/tag/dotrack-plugin-mirror-v0.2.4)
- 公开镜像直链与统一 `checksums.txt`：`https://downloads.example.com/releases/dotrack/bundles/0.2.4/`

### 方式二：NuGet 插件通道

已有 `dotrack` 宿主时直接安装插件：

```bash
dotrack plugin install dotrack-plugin-mirror
```

## 快速上手（`dotrack-plugin-mirror`）

每台机器自动生成可读且唯一的设备 ID（`<hostname-slug>-<6hex>`），同一台机器作被控端或控制端默认共用该 ID。

```bash
# 1. 被控机：上线并输出 15 分钟单次有效 dmj1_... 口令（默认前台，后台常驻加 -b）
dotrack mirror up

# 2. 控制机：粘贴口令完成 Ed25519 配对与公钥钉扎（按需可显式加 --as <alias> 起本地别名）
dotrack mirror join <dmj1_...>

# 3. 控制机：执行远端命令与传输文件/目录（默认开启防 MITM 端到端加密）
dotrack mirror exec -- hostname
dotrack mirror cp ./file.txt <host>:file.txt
dotrack mirror cp -R -z ./dist <host>:./dist
```

可选安装跨平台快捷垫片 `dm` / `dm.cmd`：

```bash
dotrack mirror shortcut install
dm hostname
dm @<host> whoami
```

## 常用命令

| 分组 | 命令 |
| --- | --- |
| 上线与配对 | `mirror up [-b] [--no-join-code] [--list-codes\|--clear-codes]`、`mirror join <dmj1_...>` |
| 多机管理 | `mirror hosts [--probe]`（别名 `ls`）、`mirror hosts rename/remove`、`mirror use <host>` |
| 执行与作业 | `mirror exec`（别名 `x`，支持 `--shell` / `--detach` / `--raw`）、`mirror jobs <list\|status\|logs\|cancel>` |
| 文件传输 | `mirror push` / `pull` / `cp [-R] [-z] [--overwrite] [--exclude]` |
| 服务与安全 | `mirror service <install\|start\|stop\|status\|logs\|uninstall>`、`mirror status`、`mirror disconnect`、`mirror trust <list\|revoke>`、`mirror device <init\|show\|rotate>` |

## 能力边界

- **暂不支持**：全交互终端 PTY / TUI（如 `vim`、`top`、交互式密码输入）；桌面 GUI / 托盘客户端（底层控制面接口已预留）。
- **互斥约束**：`exec` 中 `--e2ee` 与 `--detach` 互斥；`up` 中 `-b`、`--list-codes`、`--clear-codes` 彼此互斥且 `--events-json` 仅限前台模式。

## 源码构建与测试

```bash
# Go 中继测试
(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)

# .NET 插件双目标构建与全量测试（若 Dotrack.Sdk 尚未推公有源，先从 ../dotrack 生成本地 feed）
dotnet build Dotrack.Plugins.sln -c Release
dotnet test Dotrack.Plugins.sln -c Release --no-build

# 打包 NuGet 插件与绿色便携包（--variant standard|lite）
bash scripts/pack-plugins.sh --output ./artifacts/packages
bash scripts/build-bundle.sh --variant lite --rid win-x64,linux-x64 --output ./artifacts/bundle-dist
```

## 更多文档

- [完整使用、多机管理、安全策略与中继运维指南](docs/guides/mirror-usage.md)
- [Mirror 插件包说明](plugins/Dotrack.Plugin.Mirror/README.md)
- [跨语言二进制帧协议规范（`mirror-v1`）](protocol/mirror-v1/SPEC.md)
- [仓库结构、构建脚本与架构约束](AGENTS.md)
