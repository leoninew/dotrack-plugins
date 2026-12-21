---
name: dotrack-mirror
description: 使用 Dotrack Mirror 插件（dotrack-plugin-mirror，命令 `dotrack mirror` / `dotrack m`）与 Go 中继（dotrack-plugin-mirror-relay）实现跨网段远程操控与被控端上线运维：涵盖被控机上线出码、后台常驻、白名单策略与紧急断开/撤销，以及控制机配对、一控多多机、`dm` 快捷垫片、默认 E2EE 远端命令执行、后台异步作业与大文件/目录分片传输。不用于全交互 PTY/TUI 会话、桌面 GUI 开发或中继镜像发布流水线。
---

# Dotrack Mirror 跨网段远程控制与被控指南

基于 `Dotrack`（基线 `v0.0.3` / `HostApiVersion 0.2`）、`dotrack-plugin-mirror`（`0.2.4`，顶层命令 `dotrack mirror`，短别名 `dotrack m`）与轻量 Go 中继 `dotrack-plugin-mirror-relay`（默认公网入口 `https://relay.example.com`），在不暴露入站端口、不依赖公网 IP 的前提下，以零信任 Ed25519 身份与默认防 MITM 端到端加密（X25519 + AES-256-GCM + Ed25519 握手签名）完成跨网段命令行执行与文件/目录传输。

## 1. 先判角色与检查环境

同一台机器可同时承担两种角色（共享同一套本机 Ed25519 密钥对与可读唯一设备 ID `<hostname-slug>-<6位hex>`，`mirror up` 省略 `-a` 时默认复用该设备 ID），操作流程按角色区分：

| 角色 | 典型意图 | 网络要求 | 核心入口 |
| --- | --- | --- | --- |
| **被控机（Agent / 被控制）** | 让本机上线接受远程命令或文件传输、签发接入码、配置策略/后台服务、观测与踢下控制端 | 仅需主动出站访问中继 443 端口，零入站端口 | `dotrack mirror up`、`mirror service`、`mirror trust`、`mirror status`、`mirror disconnect` |
| **控制机（Client / 发起控制）** | 接入一台或多台远端主机、执行远端命令或异步长任务、上传/下载大文件与目录 | 能出站访问中继 443 端口 | `dotrack mirror join`、`mirror hosts`/`use`、`mirror exec`/`jobs`、`mirror push`/`pull`/`cp`、`dm` |

### 环境预检与安装

先确认本机 `dotrack` 与 `dotrack-plugin-mirror` 是否已就绪（未加入 `PATH` 时，Windows 用 `./dotrack.exe`，Linux/macOS 用 `./dotrack`）：

```bash
dotrack --version
dotrack plugin list
```

预期 `plugin list` 出现 `dotrack-plugin-mirror 0.2.4 [bundled]`（或已启用的用户安装版）。若未安装，**优先下载 0.2.4 绿色便携包**（免 `.NET SDK` 与 `libicu`，已预置默认中继 `https://relay.example.com` 与 Linux 无头 `0600` 密钥兜底，控制机与被控机用同一份包）：

- 全 6 平台 R2 永久公开直链与 SHA-256 清单见 [references/reference.md](references/reference.md#1-024-全平台便携包下载与安装通道)（基址 `https://downloads.example.com/releases/dotrack/bundles/0.2.4/`）。
- 便携包分标准版（`dotrack-plugin-mirror-bundle-*`，约 `30.8–32.8 MiB`，完整 BCL 兼容任意第三方插件）与 Mirror 轻量专版（`dotrack-plugin-mirror-lite-*`，约 `9.5–10.0 MiB`，仅保证内置 `dotrack-plugin-mirror`，适合容器救急与低带宽快速下载）。
- 已有 `dotrack` 宿主的 NuGet 生态用户也可执行 `dotrack plugin install dotrack-plugin-mirror`。
- 若机器残留旧包名 `dotrack-mirror-plugin` 导致冲突或降级，执行 `dotrack plugin uninstall dotrack-mirror-plugin` 清理后即可由 `0.2.4 [bundled]` 接管。

---

## 2. 被控制侧（Agent）：让本机可被远程操控

### 2.1 上线与签发 `dmj1_...` 接入令牌（唯一入口：`mirror up`）

```bash
# 1. 首次上线：默认前台连接中继、自动初始化 Ed25519 身份并打印 15 分钟单次有效的 dmj1_... 令牌
#    支持 stdin 行命令热键：i+Enter 发新码 / s+Enter 查状态 / q+Enter 优雅停机
dotrack mirror up
dotrack mirror up --events-json   # 向 stderr 输出 schemaVersion:1 NDJSON 生命周期事件

# 2. 后台常驻：安装并启动免管理员用户级后台服务；
#    若 Linux 容器缺 systemctl 或 user D-Bus，自动降级为 detached 后台进程并立即退出
dotrack mirror up --background    # 短别名 -b

# 3. 邀请第二台控制机：在已运行的被控机再次执行 `up`，零中断复用现有隧道并签发新令牌
dotrack mirror up
dotrack mirror up --output json

# 4. 常用参数：指定自建中继、自定义节点 ID、默认工作目录与多用/长效口令
dotrack mirror up \
  -r https://relay.example.com \
  -a office-win \
  --workdir D:/work \
  --join-code-ttl 3600 \
  --join-code-uses 5

# 5. 已配对主机重新拉起但不签发新口令
dotrack mirror up --no-join-code

# 6. 查看有效接入码元数据（零明文）或立即清空全部待用码
dotrack mirror up --list-codes
dotrack mirror up --clear-codes
```

**关键约束**：
- `--list-codes`、`--clear-codes`、`-b|--background` 彼此互斥；`--events-json` 仅可用于默认前台模式（与 `--background`/`--list-codes`/`--clear-codes` 同传返回退出码 `2`）。
- 接入码默认有效期 `900s`（范围 `30–3600`），默认次数 `1`（范围 `1–20`），累计输错 `5` 次自动销毁作废。
- 面向自动化/Agent 解析时，优先追加 `--output json` 从 `stdout` 读取结构化 `joinToken`、`joinCommand`、`agentId`、`agentFingerprint`。

### 2.2 收紧被控端安全策略（按需白名单）

`mirror up` 默认处于 `unrestricted` 模式；传入 `--allow` 或 `--policy-file` 中配置非空 `allowedCommands` 即进入严格 `allowlist` 模式（默认禁 `--shell` 并自动拦截高危注入环境变量）：

```bash
dotrack mirror up \
  -a build-linux-01 \
  --workdir /workspace \
  --policy-file /etc/mirror-agent/policy.json \
  --allow git,dotnet \
  --deny rm,shutdown \
  --allow-cwd /workspace \
  --no-shell \
  --allow-env LC_ALL,DOTNET_CLI_TELEMETRY_OPTOUT \
  --tag linux,dotnet \
  --expose git,dotnet \
  --require-e2ee
```

完整策略 JSON（含逐设备 `devicePolicies` 与文件传输白名单 `allowFileUpload`/`allowFileDownload`/`allowedTransferRoots`/`maxFileSizeBytes`）见 [references/reference.md](references/reference.md#3-被控端策略文件与安全规则)。

### 2.3 用户级后台服务运维（免管理员 / 免 `sudo`）

三平台均由用户级服务托管（Windows `schtasks` + `conhost.exe --headless` 无黑窗、Linux `systemd --user`、macOS `launchd`），启动器内部固定运行 `dotrack --profile <profile> mirror up --no-join-code --skip-probe` 并注入 `DOTRACK_MIRROR_HOSTING_MODE=service`；Linux 无 `systemd`/D-Bus 时 `mirror up --background` 自动降级为脱离终端的 `detached` 后台进程：

```bash
dotrack mirror service status [--output json]  # 聚合系统服务状态与 runtime-state.json 实时在线态
dotrack mirror service logs --lines 100        # 查看后台运行日志尾部（1–5000，默认 50）
dotrack mirror service stop                    # 优先经控制面优雅停机并停止系统服务
dotrack mirror service start                   # 启动已安装服务
dotrack mirror service install [--no-start]    # 仅重装/刷新服务定义
dotrack mirror service uninstall               # 优雅停机并卸载用户级服务定义
```

### 2.4 被控端观测、信任治理与紧急断开

```bash
# 查看本机身份、Agent 实时运行态（pid/state/generation/activeSessions[]）与信任统计
dotrack mirror status [--output json]

# 查看本机 Ed25519 公开身份与指纹（绝不输出私钥）；密钥轮换会失效旧配对与中继登记
dotrack mirror device show [--output json]
dotrack mirror device rotate --label "Host-2026"

# 查看已授权控制机与撤销授权（在线即时中止所有关联流与整棵子进程树；离线同样持久化生效）
dotrack mirror trust list [--include-revoked] [--output json]
dotrack mirror trust revoke <deviceId>

# 精准掐断单条流 / 踢下某设备全部活跃会话 / 停机（以下选项互斥；--revoke 仅可配 --device）
dotrack mirror disconnect --stream <streamId>
dotrack mirror disconnect --device <deviceId>
dotrack mirror disconnect --device <deviceId> --revoke
dotrack mirror disconnect --agent
```

---

## 3. 发起控制侧（Client）：接入并操控远端主机

### 3.1 一步配对与公钥钉扎（唯一入口：`mirror join`）

从被控机取得 `dmj1_...` 后在控制机执行一次即可完成 Ed25519 配对、指纹防 MITM 钉扎校验、默认开启 E2EE 与端到端 `PING` 探活：

```bash
# 常规接入并起本地别名（同时设为当前 Profile 默认目标）
dotrack mirror join <dmj1_...> --as win

# 避免口令留在 Shell 历史或进程列表：优先通过 stdin 或环境变量传入
printf '%s\n' "$TOKEN" | dotrack mirror join - --as linux --tag prod
DOTRACK_MIRROR_JOIN_TOKEN="$TOKEN" dotrack mirror join --as linux --no-default

# 被控机轮换密钥或重新授权后，线下核对指纹无误再覆盖旧钉扎公钥
dotrack mirror join <新dmj1_...> --as win --force-pair
```

常用选项：`--as <alias>`、`--tag <tag>`、`--label <label>`、`--no-default`（不改默认目标）、`--no-e2ee`、`--force-pair`、`--skip-probe`、`--timeout <sec>`（默认 `120`）、`--output json`。

### 3.2 一控多多机管理与跨中继自动路由

每台已配对主机独立保存于 `<DataDir>/mirror/paired-targets.json`（含别名、标签、钉扎公钥与各自 `relayUrl`），切换或 `-t <alias>` 时自动路由到该主机所属中继：

```bash
# 查看本地已配对清册（* 为当前默认目标；hosts 别名 ls；加 --probe 并发端到端测活与 RTT）
dotrack mirror hosts
dotrack mirror ls --probe --tag prod --output json

# 切换默认目标、重命名别名、对等解除绑定（在线自动同步撤销远端授权；离线/旧中继 404 直接清本地并提示）
dotrack mirror use win
dotrack mirror hosts rename win win-office
dotrack mirror hosts remove staging [--timeout 10]   # 等价：dotrack mirror disconnect --host staging

# 端到端探活与中继侧在线节点/能力查询（区别于 hosts：targets/caps 查中继实时在线态）
dotrack mirror ping [-t <alias|agentId>]
dotrack mirror targets [--tag <tag>]
dotrack mirror capabilities [agentId]      # 别名：mirror caps [-t <agentId>] [--output json]
```

> **短别名与 `dm` 快捷垫片**：顶层 `mirror` 简写为 `m`，`exec` 简写为 `x`（如 `dotrack m x -- hostname`）。执行 `dotrack mirror shortcut install` 可在 `dotrack` 同目录（或 `--dir`）生成跨平台 `dm` / `dm.cmd`：`dm hostname`、`dm @win whoami`、`dm hosts --probe`、`dm cp ./a win:a`。

### 3.3 远端命令执行（`mirror exec` / `mirror x`）

**必须把远端命令及参数放在 `--` 之后**，避免 `-v`/`--help` 等远端参数被本地 CLI 拦截；默认直接以 `argv[]` 启动进程（无 Shell 注入风险）并继承 Profile `defaultE2ee=true`：

```bash
# 默认目标执行（argv 直启，无 shell 解释）
dotrack mirror exec -- git status --short

# 指定目标主机、工作目录、环境变量与超时秒数
dotrack mirror exec -t win --cwd D:/work -e PYTHONUTF8=1 --timeout 60 -- python -V

# 需要管道、重定向或 Shell 内置命令（Windows ver/dir 等）时显式加 --shell
dotrack mirror exec -t win --shell -- "ver && cd"

# 自动化/Agent 消费：stdout 仅输出单条纯净 JSON，stderr 仅诊断
dotrack mirror exec -t win --output json -- hostname

# 二进制无损透传（即使全局配置为 JSON 仍直出原始字节）
cat input.bin | dotrack mirror exec --raw -- sha256sum
```

**跨平台编码提醒**：流式默认与 `--raw` 为逐字节无损透传；在 Windows 传统代码页与 Linux/macOS UTF-8 互调中文输出时，建议统一 UTF-8（Windows `chcp 65001`、远端传 `-e LC_ALL=C.UTF-8` / `-e PYTHONUTF8=1`）；`--output json` 统一按 UTF-8 解码 `stdout`/`stderr`。

### 3.4 远端后台异步长任务（`--detach` + `mirror jobs`）

适用于编译、测试、长耗时脚本（控制机断开不中断远端任务）：

```bash
# 启动后台任务并立即返回 job_<16hex>（会自动关闭默认 E2EE；严禁与 --e2ee 同传）
dotrack mirror exec -t build --detach --output json -- dotnet test -c Release

# 列表（list/ls）、状态、尾部日志（--tail-bytes 默认 65536，上限 262144）与整树中止
dotrack mirror jobs list -t build
dotrack mirror jobs status <jobId> -t build --output json
dotrack mirror jobs logs <jobId> -t build --tail-bytes 65536
dotrack mirror jobs cancel <jobId> -t build
```

> 若被控机启用了 `--require-e2ee`，会拒绝 `--detach` 请求。

### 3.5 大文件与目录流式传输（`push` / `pull` / `cp`）

支持分片滑动窗口流控（默认 `64k` 分片 / `512k` 窗口，可调至 `512k`/`4m`）、单文件默认 `--resume` 断点续传、默认覆盖保护（需 `--overwrite`）、`-R|--recursive` 纯流式 PAX Tar 目录归档（强防 Tar Slip）、`-z|--compress` 流式 Gzip 及默认 E2EE：

```bash
# 上传 / 下载单文件（支持 -t <alias>；目标已存在默认报 file_exists）
dotrack mirror push ./release.bin /workspace/release.bin
dotrack mirror pull /workspace/release.bin ./downloads/

# 显式覆盖、专线调大窗口或从字节 0 重传
dotrack mirror push ./release.bin /workspace/release.bin --overwrite --chunk-size 256k --window-size 2m
dotrack mirror push ./release.bin /workspace/release.bin --no-resume

# 递归传输目录 + 流式 Gzip + 排除规则（注意递归为大写 -R，小写 -r 为 --relay）
dotrack mirror push -R -z --exclude .git --exclude "node_modules/**" ./dist /workspace/dist
dotrack mirror pull -R -z /workspace/logs ./local-logs

# scp 风格语法糖（支持别名与 AgentId，自动兼容 Windows 盘符 C:\...）
dotrack mirror cp ./release.bin win:release.bin
dotrack mirror cp -R -z win:dist ./dist-copy

# 自动化消费：stdout 单条 JSON + stderr NDJSON 进度（或 --no-progress 静默）
dotrack mirror pull /workspace/release.bin ./release.bin --output json --progress-json
```

> 单文件开启 `-z` 时会自动跳过 `.zip`/`.gz`/`.nupkg`/`.mp4` 等已压缩后缀以保留续传（加 `--compress-force` 可强制）；启用压缩时从字节 0 传输，SHA-256 始终校验原始未压缩内容。

### 3.6 常用远端命令别名与本地垫片（`mirror alias` / `mirror run`）

```bash
dotrack mirror alias set rgit -t build --cwd /workspace --e2ee -- git
dotrack mirror run rgit -- status --short
dotrack mirror alias list [--output json]
dotrack mirror alias show rgit
dotrack mirror alias remove rgit
dotrack mirror alias export-shims --dir ~/.local/bin/mirror-shims --force
```

---

## 4. 操作红线与能力边界

1. **严禁泄露机密**：绝不将私钥、`device-grant-token:*`、`relay-api-token` 写入 `config.json`/Profile JSON 或打印至日志；传递 `dmj1_...` 优先用 stdin（`-`）或 `DOTRACK_MIRROR_JOIN_TOKEN`。
2. **高影响操作先确认**：执行以下写/破坏动作前须取得用户明确意图——远端破坏性命令、`push`/`pull`/`cp --overwrite`、`join --force-pair`、`device rotate`、`trust revoke`、`disconnect --device --revoke`、`service uninstall`。
3. **不越界使用不支持能力**：
   - 不支持全交互 PTY / TUI（如 `vim`、`top`、交互式密码提示），应改用非交互参数或管道；
   - 不存在桌面 GUI / 托盘程序（仅提供 CLI、JSON 控制面与 `runtime-state.json` / `--events-json`）。
4. **互斥参数防误用**：`exec` 中 `--e2ee` 与 `--detach`（或 `--no-e2ee`）互斥；`up` 中 `--list-codes`/`--clear-codes`/`-b` 互斥且 `--events-json` 仅限前台模式；`disconnect` 中 `--stream`/`--device`/`--agent`/`--host` 互斥；`push`/`pull`/`cp` 中 `--resume`/`--no-resume`、`--e2ee`/`--no-e2ee`、`--no-progress`/`--progress-json` 互斥。

---

## 5. 故障速查与深度参考

| 现象 / 错误码 | 根因 | 快速恢复 |
| --- | --- | --- |
| `[mirror:relay_unreachable]` | 公网 443 受阻、旧域名缓存或中继宕机 | 核对报错 URL 是否为 `https://relay.example.com`（可 `dotrack config unset mirror:relayUrl`），测 `curl -i <relay>/healthz` |
| `[mirror:join_code_invalid]` / `pairing_expired` | 口令已耗尽、超 15 分钟、错 5 次销毁或时钟偏差 >5 分钟 | 校准双端时间，在被控机再跑一次 `dotrack mirror up` 取新口令 |
| `[mirror:agent_identity_mismatch]` / `e2ee_handshake_failed` | 被控机轮换密钥或公钥与钉扎不符 | 线下核对被控机 `dotrack mirror device show` 指纹，确认可信后 `mirror join <新dmj1_...> --force-pair` |
| `[mirror:device_not_trusted]` / `device_revoked` | 未配对或任一端已解除绑定 | 被控端或控制端已解绑时先 `mirror hosts remove <alias>` 清理，再在被控机 `mirror up` 出新码、控制机 `mirror join <dmj1_...> --force-pair` |
| `[mirror:service_install_failed]` / `service_start_failed` | 后台服务安装/启动失败（非 Linux 无 systemd 自动降级场景） | 直接使用默认前台运行：`dotrack mirror up`，或查看日志尾部诊断 |
| `[mirror:file_exists]` / `is_directory` / `path_denied` / `checksum_mismatch` | 目标已存在、目录漏 `-R`、越出策略根或续传源文件已变 | 按需加 `--overwrite` / `-R` / `--no-resume`，或核对 `allowedTransferRoots` |
| `[mirror:secret_store_error]` | 无 keyring 的 Linux 非便携包未开 `0600` 兜底 | 用 `0.2.4` 便携包，或传 `--allow-cleartext-fallback` / `dotrack config set mirror:allowCleartextSecretFallback true` |

完整退出码表、策略 JSON 规范、6 级配置优先级、本地目录与文件清册、6 平台 `0.2.4` 下载直链与自建 Go 中继运维见 [references/reference.md](references/reference.md)。
