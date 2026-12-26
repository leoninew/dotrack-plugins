[English](README.md) | 简体中文

# dotrack-plugin-mirror

[![CI](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml/badge.svg?branch=develop)](https://github.com/leoninew/dotrack-plugins/actions/workflows/ci.yml)
[![Mirror 制品构建与发布](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml/badge.svg)](https://github.com/leoninew/dotrack-plugins/actions/workflows/release-mirror-plugin.yml)

面向 [Dotrack](https://github.com/leoninew/dotrack)（`HostApiVersion 0.2`，双目标 `net8.0` / `net10.0`）的跨网段命令行镜像插件。

配合自建轻量 Go 中继（`dotrack-plugin-mirror-relay`），在不暴露公网 IP 与入站端口的前提下实现跨 NAT / 防火墙远程命令执行与文件/目录流式传输；内置统一 Ed25519 设备身份、自包含一次性 `dmj1_...` 配对口令、即时撤销、命令白名单策略、防 MITM 端到端加密（`--e2ee`，`join` 后默认开启）、一控多多机管理（`hosts`/`use`）、用户级后台服务（`service`）、跨平台 `dm` 快捷垫片（`shortcut`）及后台异步作业（`--detach` / `jobs`）。

## 安装

```bash
dotrack plugin install dotrack-plugin-mirror
dotrack plugin info dotrack-plugin-mirror
```

也可以从 [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases) 下载已内置 `dotrack` 的平台压缩包（免 `.NET SDK`）或离线 `.nupkg`。

## 快速上手

`dotrack-plugin-mirror` 不内置公共中继，请先按 [`relays/dotrack-plugin-mirror-relay/README.zh-CN.md`](../../relays/dotrack-plugin-mirror-relay/README.zh-CN.md) 部署自建中继或准备已有中继地址。

1. **配置中继并在被控机上线（环境 A）**：

```bash
# 方式 A：一次性写入全局基础配置（对所有 Profile 生效）
dotrack config set mirror:relayUrl https://relay.example.com --base
dotrack m up

# 方式 B：首次运行时通过 --relay 传入（会自动持久化到当前 Profile）
# 默认前台运行（交互热键 i / s / q）并签发 15 分钟有效 dmj1_... 口令
dotrack m up --relay https://relay.example.com

# 后台常驻模式：安装并启动用户级服务（无 systemd/D-Bus 的 Linux 自动降级脱离终端后台进程）
dotrack m up --background --relay https://relay.example.com

# 仅重连不出码，或查看/清空待用接入码
dotrack m up --no-join-code
dotrack m up --list-codes
dotrack m up --clear-codes
```

2. **在控制机接入配对（环境 B）**：

```bash
# 中继地址已内嵌于 dmj1_... 口令中，控制机无需单独配置中继
dotrack m join <dmj1_...> --as prod
```

3. **执行命令、传输文件/目录与管理多机**：

```bash
dotrack m hosts --probe
dotrack m use prod
dotrack m x -- uname -a
dotrack m cp ./dist prod:./dist -R -z
dotrack m status
dotrack m shortcut install   # 安装 dm / dm.cmd -> dm uname -a | dm @prod hostname
```

## 命令分组（`dotrack mirror` / `dotrack m`）

- **核心**：`up`（`-r|--relay`、`-b|--background`、`--no-join-code`、`--list-codes`、`--clear-codes`、`--events-json`）/ `join` / `hosts`（`ls`、`rename`、`remove`/`rm`）/ `use` / `exec`（`x`）/ `cp` / `push` / `pull` / `ping`
- **控制面与运维**：`status` / `disconnect` / `update`（`--check`、`--local`、`-t|--target`、`--all`、`--source`、`--archive`）/ `service <install|uninstall|start|stop|status|logs>` / `shortcut <install|uninstall|status>`
- **安全与管理**：`trust <list|revoke>` / `device <init|show|rotate>` / `auth <set|show|clear>`（`relay-api-token`）/ `alias <set|list|show|remove|export-shims>` / `run` / `jobs <list|status|logs|cancel>` / `targets` / `capabilities`（`caps`）/ `relay <download|path|start|status>`

## 源码与文档

- 仓库主页：<https://github.com/leoninew/dotrack-plugins>
- 日常使用手册：[docs/usage/zh-CN/dotrack-plugin-mirror/README.md](../../docs/usage/zh-CN/dotrack-plugin-mirror/README.md)
- 自建中继部署指南：[relays/dotrack-plugin-mirror-relay/README.zh-CN.md](../../relays/dotrack-plugin-mirror-relay/README.zh-CN.md)
