[English](README.md) | 简体中文

# Dotrack Plugins

[![CI](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml/badge.svg?branch=develop)](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml)
[![Mirror 制品构建与发布](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml/badge.svg)](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

[Dotrack](https://github.com/leoninew/dotrack)（`v0.0.4` / `HostApiVersion 0.2`，双目标 `net8.0` 与 `net10.0`）官方多插件仓库。各插件平级维护、独立发版、按需安装。

## 插件一览

| 插件包 | 当前版本 | 命令入口 | 说明 |
| --- | --- | --- | --- |
| [`dotrack-plugin-mirror`](docs/usage/zh-CN/dotrack-plugin-mirror/快速开始.md) | `0.2.9` | `dotrack mirror` / `dotrack m` | 基于自建轻量 Go 中继的跨网段命令行远程执行与大文件/目录流式传输 |

配套组件：
- **Go 中继**（`relays/dotrack-plugin-mirror-relay/`）：单二进制 WebSocket 中继（唯一外部依赖：`github.com/coder/websocket`），部署见 [自建 Go 中继指南](docs/usage/zh-CN/dotrack-plugin-mirror/中继部署.md)。
- **线协议规范**：[`protocol/mirror-v1/`](protocol/mirror-v1/SPEC.zh-CN.md) — 跨语言二进制帧协议规范与双向测试夹具。

## 核心特性（`dotrack-plugin-mirror`）

- **零入站端口、无需公网 IP**：被控机主动出站连接自建 Go 中继即可跨 NAT / 防火墙互控（不硬编码公共中继）。
- **零信任与默认端到端加密**：统一 Ed25519 设备身份、一次性 `dmj1_...` 指纹钉扎配对口令、默认 X25519 + AES-256-GCM 防 MITM 加密。
- **贴合日常工作流**：跨中继一控多多机、大文件与目录断点续传/流式压缩、断网不中断的后台长任务与可选 `dm` 快捷方式。
- **生产级运维与安全控制**：免管理员用户级后台服务、工作区沙箱、命令/路径白名单策略、在线即时撤销，以及本机与远端批量脱钩自升级。
- **轻量分发**：提供约 `9.5–10 MiB` 六平台免 `.NET SDK` 压缩包（内置 `dotrack`），也支持通过 NuGet 插件安装，覆盖 Windows、macOS 与 Linux。

## 安装

两种方式统一使用 `dotrack` 入口：

- **一步到位压缩包（`.zip` / `.tar.gz`，免 `.NET SDK`）**：从 [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases) 下载对应平台归档（`win`/`osx`/`linux`、`x64`/`arm64`），解压后直接运行 `./dotrack.exe`（Windows）或 `./dotrack`（macOS/Linux），也可将解压目录加入 `PATH`。
- **已有 `dotrack` 宿主**：执行 `dotrack plugin install dotrack-plugin-mirror`（或使用下载的 `.nupkg` 离线安装）。

下一步：按 **[端到端快速开始](docs/usage/zh-CN/dotrack-plugin-mirror/快速开始.md)** 完成中继准备、压缩包或插件安装、双机配对、远端命令执行与文件传输。

## 文档导航

| 文档 | 内容范围 |
| --- | --- |
| **[快速开始（端到端）](docs/usage/zh-CN/dotrack-plugin-mirror/快速开始.md)** | 从 0 到 1 五步跑通：中继准备、安装、配对、首次远端执行与传文件 |
| **[日常使用](docs/usage/zh-CN/dotrack-plugin-mirror/日常使用.md)** | 跨中继多机管理、`dm` 快捷方式与别名、远端命令与 `--detach` 后台任务、文件与目录传输 |
| **[进阶与运维](docs/usage/zh-CN/dotrack-plugin-mirror/进阶与运维.md)** | 用户级后台服务、工作区沙箱、Ed25519/E2EE 与白名单策略、撤销断连、本机与远端批量升级（`mirror update`）、配置与卸载 |
| **[自建 Go 中继](docs/usage/zh-CN/dotrack-plugin-mirror/中继部署.md)** | 源码/Docker 构建、直连 TLS 与 Nginx/Caddy 反代部署、`agents.json` Schema v2 管理与完整参数/端点 |
| **[命令速查与排障](docs/usage/zh-CN/dotrack-plugin-mirror/命令速查与排障.md)** | 全量子命令与参数默认值、退出码与 `[mirror:...]` 错误码、常见问题排查 |
| **[线协议规范（`mirror-v1`）](protocol/mirror-v1/SPEC.zh-CN.md)** | 二进制帧格式、认证握手、E2EE 协议与跨语言夹具 |
| **[最新发布说明（`v0.2.9`）](docs/releases/dotrack-plugin-mirror-v0.2.9.zh-CN.md)** | 版本变更与升级要点 |

## 源码构建与测试

```bash
# Go 中继检查与竞态测试
(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)

# .NET 双目标构建与测试
dotnet build Dotrack.Plugins.sln -c Release
dotnet test Dotrack.Plugins.sln -c Release --no-build
```

打包脚本、本地 SDK 源联调与架构约束见 [CONTRIBUTING.zh-CN.md](CONTRIBUTING.zh-CN.md) 与 [AGENTS.zh-CN.md](AGENTS.zh-CN.md)。

## 社区与许可

[贡献指南](CONTRIBUTING.zh-CN.md) · [安全策略](SECURITY.zh-CN.md) · [行为准则](CODE_OF_CONDUCT.md) · [MIT 许可证](LICENSE)
