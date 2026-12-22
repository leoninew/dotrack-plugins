# Dotrack Mirror 使用手册

Dotrack Mirror 是 Dotrack 的远程控制与文件传输插件（命令 `dotrack mirror`，简写 `dotrack m`）。

只要两台电脑都能联网，**无需公网 IP，也不用配置路由器转发或防火墙放行**，就能直接跨网段互连。你可以在本机远程执行命令、挂后台长任务、收发大文件或整个目录，支持 Windows、macOS 与 Linux 互控，默认全程端到端加密。

> 一台电脑可以同时既是被控机又是控制机；多台控制机也可以同时连接同一台被控机。

## 三分钟跑通

下面用「机器 A（被控机）」和「机器 B（控制机）」演示最快上手流程。

### 1. 两台机器下载便携包

在机器 A 和机器 B 上，按各自系统下载对应的轻量版便携包并解压（全平台直链见 [安装与升级](安装与升级.md)）。

> **运行命令前提示**：如果还没有把解压目录加入系统 `PATH`，进入解压目录后，Windows 请用 `./dotrack.exe`，macOS / Linux 请用 `./dotrack`；下文统一简写为 `dotrack`。

### 2. 在机器 A 上线并拿到配对口令

```bash
dotrack mirror up
```

终端会连上默认公网中继并打印一段 15 分钟有效的 `dmj1_...` 口令，以及一行可直接复制到控制机执行的 `dotrack mirror join ...` 命令。

> 如果想让机器 A 在后台一直挂着、立刻释放当前终端，改用 `dotrack mirror up --background`（简写 `-b`）。

### 3. 在机器 B 接入并给机器 A 起个好记的名字

把机器 A 打印的口令粘贴到机器 B，顺手用 `--as` 起个本地别名（例如 `win`）：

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
| [安装与升级](安装与升级.md) | 下载各平台便携包、在已有 `dotrack` 中安装插件、升级、清理旧版本与彻底卸载 |
| [连接与多机管理](连接与多机管理.md) | 首次配对、邀请多台控制机、同时管理多台远端电脑、安装 `dm` 快捷方式 |
| [命令执行与文件传输](命令执行与文件传输.md) | 远端跑命令、挂后台长任务、上传下载大文件与目录、配置常用命令别名 |
| [后台运行与权限管理](后台运行与权限管理.md) | 设置开机自启与后台常驻、查看连接状态、随时断开或解绑、限制可执行命令与目录 |
| [常见问题](常见问题.md) | 连不上、隐私边界、口令失效、传文件被拒、覆盖升级失败等常见问题的直接解决办法 |
