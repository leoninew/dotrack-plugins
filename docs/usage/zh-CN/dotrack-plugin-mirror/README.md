[English](../../en/dotrack-plugin-mirror/README.md) | 简体中文

# Dotrack Mirror 使用手册

Dotrack Mirror 是 Dotrack 的远程控制与文件传输插件（命令 `dotrack mirror`，简写 `dotrack m`）。

配合一台自建的轻量 Go 中继，只要两台电脑都能访问该中继，**无需公网 IP，也不用配置路由器端口转发或防火墙入站放行**，就能直接跨网段互连。你可以在本机远程执行命令、挂后台长任务、收发大文件或整个目录，支持 Windows、macOS 与 Linux 互控，默认全程端到端加密。

> 一台电脑可以同时既是被控机又是控制机；多台控制机也可以同时连接同一台被控机。

## 四步跑通

下面用「机器 A（被控机）」和「机器 B（控制机）」演示最快上手流程。开始前请先准备好自建中继地址（如 `https://relay.example.com`；部署方法见 [自建 Go 中继指南](../../../../relays/dotrack-plugin-mirror-relay/README.zh-CN.md)）。

### 1. 两台机器完成安装

在机器 A 和机器 B 上按需二选一即可（完整两条安装路线与下载说明见 [安装与升级](安装与升级.md)）：

- **还没装过 `dotrack`**：从 [GitHub Releases](https://github.com/leoninew/dotrack-plugins/releases) 下载对应平台的 Mirror 压缩包并解压（已内置 `dotrack`，免装 `.NET SDK`）。
- **本机已有 `dotrack`**：运行 `dotrack plugin install dotrack-plugin-mirror`（或从 GitHub Releases / NuGet.org 下载 `.nupkg` 离线安装）。

> **运行命令前提示**：无论哪种安装方式，主入口都是 `dotrack`。如果使用压缩包且尚未把解压目录加入系统 `PATH`，进入解压目录后 Windows 请用 `./dotrack.exe`，macOS / Linux 请用 `./dotrack`；下文统一简写为 `dotrack`。

### 2. 在机器 A 配置中继并上线拿配对口令

`dotrack-plugin-mirror` 不内置公共中继。首次在被控机上配置一次中继地址（`--base` 对所有 Profile 生效），然后上线：

```bash
# 仅需配置一次（也可直接在 mirror up 时传 -r https://relay.example.com 自动记住）
dotrack config set mirror:relayUrl https://relay.example.com --base

# 上线并打印 15 分钟单次有效的 dmj1_... 配对口令
dotrack mirror up
```

终端会连接你的中继并打印一段 `dmj1_...` 口令，以及一行可直接复制到控制机执行的 `dotrack mirror join ...` 命令。

> 如果想让机器 A 以当前用户级后台服务长期常驻并立刻释放终端，改用 `dotrack mirror up --background`（简写 `-b`）。

### 3. 在机器 B 接入并给机器 A 起个好记的名字

把机器 A 打印的口令粘贴到机器 B，顺手用 `--as` 起个本地别名（例如 `win`）。中继地址已内嵌在口令中，控制机无需再单独配置中继：

```bash
dotrack mirror join dmj1_eyJ2Ijox... --as win
```

### 4. 开始远端执行命令和传文件

配对完成后默认会把刚连上的机器设为当前目标，直接运行：

```bash
# 在机器 A 上执行命令（远端命令放在 -- 后面）
dotrack mirror exec -- hostname
dotrack mirror exec -- whoami

# 上传和下载文件（相对路径默认对应机器 A 的启动工作目录）
dotrack mirror cp ./notes.txt win:notes.txt
dotrack mirror cp win:notes.txt ./notes-back.txt
```

想少敲几个字？将 `dotrack` 所在目录加入 `PATH` 并执行一次 `dotrack mirror shortcut install` 后，就可以直接用 `dm hostname`、`dm @win whoami`、`dm cp ./notes.txt win:notes.txt`。

## 手册导航

| 手册 | 什么时候看 |
| --- | --- |
| [安装与升级](安装与升级.md) | 按场景选择安装路线（压缩包一步到位 / 宿主+插件两步安装）、中继配置、验证、升级与卸载 |
| [连接与多机管理](连接与多机管理.md) | 首次配对、邀请多台控制机、同时管理多台远端电脑、安装 `dm` 快捷方式 |
| [命令执行与文件传输](命令执行与文件传输.md) | 远端跑命令、挂后台长任务、上传下载大文件与目录、配置常用命令别名 |
| [后台运行与权限管理](后台运行与权限管理.md) | 设置开机自启与后台常驻、查看连接状态、随时断开或解绑、限制可执行命令与目录 |
| [命令速查](命令速查.md) | 全部子命令总览、`mirror up` 与常用命令完整选项、默认值与退出码参考 |
| [常见问题](常见问题.md) | 连不上、隐私边界、口令失效、传文件被拒、覆盖升级失败等常见问题的直接解决办法 |
