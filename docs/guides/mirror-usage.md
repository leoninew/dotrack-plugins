# Dotrack Mirror 使用与运维指南

本指南涵盖 **`dotrack-plugin-mirror`**（工程 `Dotrack.Plugin.Mirror`，顶层命令 `dotrack mirror`，短别名 `dotrack m`）与轻量 Go 中继 `dotrack-plugin-mirror-relay` 的双渠道安装（绿色便携包与 NuGet）、三步极简配对（`up`/`join`）、一控多多机管理（`hosts`/`use`/`cp <alias>:`）、用户级后台常驻托管（`service`）、`dm` 快捷垫片（`shortcut`）、UI-Ready 控制面观测与双向断开（`status`/`disconnect`/`--events-json`/`runtime-state.json`）、统一双端 Ed25519 设备身份、零信任设备配对与撤销、策略白名单与能力发现、防中继 MITM 的端到端加密（E2EE）、后台异步任务、生产部署以及构建测试流程。

## 1. 双渠道安装与极简三步上手

### 1.1 双渠道安装

#### 渠道 A：绿色便携包（开箱即用，推荐快速落地）

通过 `scripts/build-bundle.sh` 构建的便携包（`.zip` / `.tar.gz`）内置自包含单文件 `dotrack`（Linux 构建开启 `-p:InvariantGlobalization=true`，无 `.NET SDK`、无 `libicu` 也可直接运行）、`defaults/config.json`（只读 `BundledDefault` 默认配置层，默认中继 `https://relay.example.com`）与 `bundled-plugins/dotrack-plugin-mirror/`（扁平单版本只读 `[bundled]` 插件，永不写入 `<DataDir>/plugins.json`）。

```bash
# 从源码打包便携包（支持 --plugin 可重复、--bundle-name、--default-relay、--rid、--output）
bash scripts/build-bundle.sh --rid win-x64,linux-x64 --output ./artifacts/bundle-dist

# 校验并解压后直接运行（无需运行 plugin install）
sha256sum -c ./artifacts/bundle-dist/checksums.txt
tar -xzf ./artifacts/bundle-dist/dotrack-plugin-mirror-bundle-0.1.0-linux-x64.tar.gz
./dotrack-plugin-mirror-bundle-0.1.0-linux-x64/dotrack plugin list
# 输出中内置插件标记为 [bundled]（JSON 中为 "installKind": "bundled"）

# 进阶：通过 NuGet 安装新版插件会自动覆盖内置版，卸载用户版后自动回退内置版
./dotrack-plugin-mirror-bundle-0.1.0-linux-x64/dotrack plugin install dotrack-plugin-mirror
./dotrack-plugin-mirror-bundle-0.1.0-linux-x64/dotrack plugin uninstall dotrack-plugin-mirror
# 注意：仅以内置形式存在时，plugin uninstall/enable/disable/unlink 会保护只读目录并拒绝执行（exit 1）
```

> Windows 可解压 `dotrack-plugin-mirror-bundle-<ver>-win-x64.zip` 后直接调用 `./dotrack.exe`（路径支持正斜线）。

#### 渠道 B：NuGet 插件生态（推荐多插件 / 开发者 / 进阶用户）

`leoninew/dotrack` 通过 GitHub Releases 分发 6 平台自包含单文件 `dotrack` 二进制，内置完整运行时与 `NuGet.Protocol` 客户端：

```bash
# Linux / macOS 一行安装 dotrack（强制校验 checksums.txt SHA-256；
# 同版本自动跳过下载，加 --force 强制重下；可追加 --with dotrack-plugin-mirror 一步装完且跳过已就绪插件）
curl -fsSL https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.sh | sh

# Windows PowerShell 一行安装（支持 -Force 与 -With dotrack-plugin-mirror）：
# irm https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.ps1 | iex

# 从 nuget.org 安装并隔离加载 mirror 插件
dotrack plugin install dotrack-plugin-mirror
```

也可以直接使用仓库提供的一键引导脚本 `scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}` 自动完成安装、配置与接入。

### 1.2 三步极简配对（`up` → `join` → `exec` / `cp`）

#### 第 1 步（被控机 A）：`dotrack mirror up`

`mirror up` 自动完成 Ed25519 身份初始化、持久化 active Profile（`<DataDir>/mirror/profiles/<profile>.json`）、探测中继 `/healthz`（可 `--skip-probe`）、签发默认 **15 分钟**（`--join-code-ttl` `30`–`3600`，`--join-code-uses` `1`–`20`，传 `--no-join-code` 跳过）的自包含 `dmj1_...` 接入令牌（内含中继地址、`agentId`、一次性接入码与可选指纹 `f` 钉扎），并打印控制机一键复制命令：

```bash
# 前台运行（默认；控制台支持按行输入 i+Enter 热签发新令牌、s+Enter 查看状态、q+Enter 优雅停止）
dotrack mirror up -r https://relay.example.com --workdir /workspace

# 后台常驻运行（-d / --background）：安装并启动用户级后台服务、签发 dmj1_... 后立即返回释放终端
dotrack mirror up -r https://relay.example.com --background

# 智能复用：本机同一 agentId 已在运行时再次执行 `up`，会复用现有隧道（alreadyRunning: true）并仅签发新令牌
dotrack mirror up --output json

# 面向 GUI / 上层编排：向 stderr 输出 schemaVersion: 1 的 NDJSON 生命周期事件流
dotrack mirror up -r https://relay.example.com --events-json
```

常用策略与身份选项与 `mirror agent` 对齐：`-a|--agent-id`、`--label`、`--auth-mode auto|device|token`、`--tag`、`--expose`、`--require-e2ee`、`--policy-file`、`--allow`、`--deny`、`--allow-cwd`、`--no-shell`、`--allow-env`、`--allow-cleartext-fallback`、`--timeout`。

#### 第 2 步（控制机 B）：`dotrack mirror join <dmj1_...> --as <alias>`

```bash
# 粘贴令牌并指定本地唯一别名（一步完成指纹钉扎校验、零审批配对、默认开启 E2EE 与端到端 PING）
dotrack mirror join dmj1_... --as win

# 也支持从标准输入读取（-）或环境变量 DOTRACK_MIRROR_JOIN_TOKEN 传入（避免令牌出现在 shell 历史或进程列表）
printf '%s\n' "$TOKEN" | dotrack mirror join - --as linux --tag prod
```

- 令牌带指纹 `f` 时，若配对返回的 Agent 公钥指纹不匹配，强制 fail-closed 返回 `[mirror:agent_identity_mismatch]`（退出码 `255`）且不写入 `paired-targets.json`；
- 常用选项：`--as <alias>`、`--tag <tag>`、`--label <label>`、`--no-default`（不切换默认目标）、`--no-e2ee`、`--force-pair`、`--skip-probe`、`--allow-cleartext-fallback`、`--timeout`、`--output json`。

#### 第 3 步（控制机 B）：执行命令与传文件

```bash
# 使用默认目标执行命令与传文件
dotrack mirror exec -- whoami
dotrack mirror cp ./file.txt win:file.txt

# 短别名（mirror -> m，exec -> x）
dotrack m x -- hostname
```

### 1.3 一控多多机管理与跨中继自动路由

每台通过 `join` 或 `pair` 接入的主机都会将其 `agentId`、中继地址 `relayUrl`、钉扎公钥与可选本地别名/标签持久化在 `<DataDir>/mirror/paired-targets.json` 中，支持**单个控制机同时跨多个不同中继管理多台主机**：

```bash
# 查看已配对主机清单（hosts 支持别名 ls；带 * 为默认目标；--probe 并发端到端 PING 探测在线态与 RTT）
dotrack mirror hosts
dotrack mirror ls --probe --tag prod --output json

# 切换 active Profile 的默认目标与对应中继
dotrack mirror use win

# 重命名或移除本地主机（remove 支持别名 rm，会自动清理缓存的 device-grant-token 与匹配的默认目标）
dotrack mirror hosts rename win win-prod
dotrack mirror hosts remove linux

# 临时指定其他主机（自动路由至该主机所属中继）
dotrack mirror exec -t win-prod -- hostname
dotrack mirror cp -R -z ./dist win-prod:/workspace/dist
```

**非机密配置解析优先级（高 → 低）**：
1. 显式 CLI 选项（如 `-r`、`-t`）
2. 环境变量（`DOTRACK_MIRROR__*`，如 `DOTRACK_MIRROR__RELAYURL`）
3. 已配对目标主机记录（`<DataDir>/mirror/paired-targets.json`，`-t <alias>` 或默认目标的 `relayUrl` 自动生效）
4. 插件级 Profile 设置（`<DataDir>/mirror/profiles/<profile>.json`）
5. 宿主 `IConfiguration`（含绿色便携包 `defaults/config.json` 的 `BundledDefault` 层与用户 `config.json`）
6. 内置默认值

### 1.4 用户级后台服务托管（`mirror service`，免管理员/免 `sudo`）

`dotrack mirror service` 自动按当前平台生成用户级开机自启配置（全程无需管理员或 `sudo` 权限），日志统一落盘 `<DataDir>/mirror/logs/agent-<profile>.log`（零机密）：

| 平台 | 用户级托管机制 | 定义 / 启动器路径 |
| --- | --- | --- |
| Windows | 用户级计划任务 `schtasks /SC ONLOGON`（任务名 `DotrackMirrorAgent-<profile>`） | `<DataDir>/mirror/service/run-agent-<profile>.cmd` |
| Linux | `systemd --user` 单元（`systemctl --user`） | `$XDG_CONFIG_HOME/systemd/user/dotrack-mirror-agent-<profile>.service`（回退 `~/.config/systemd/user/`） |
| macOS | `launchd` 用户代理（`launchctl`） | `~/Library/LaunchAgents/io.dotrack.mirror.agent.<profile>.plist` |

```bash
# 安装、启停、查看状态与尾部日志（全部支持 --output json，含 "schemaVersion": 1）
dotrack mirror service install
dotrack mirror service start
dotrack mirror service status --output json
dotrack mirror service logs
dotrack mirror service stop       # 优先经控制面 IAgentControlPlane.StopAgent 优雅停机
dotrack mirror service uninstall  # 优雅停机后卸载用户级服务定义
```

### 1.5 短别名与跨平台 `dm` 快捷垫片（`mirror shortcut`）

- 顶层命令 `mirror` 提供短别名 **`m`**，`exec` 提供短别名 **`x`**（例如 `dotrack m hosts`、`dotrack m x -- hostname`）。
- `dotrack mirror shortcut` 在指定目录（默认当前 `dotrack` 同目录或用户 bin 目录）生成零依赖的跨平台垫片：Windows 生成 `dm.cmd`，Linux/macOS 生成 `dm`（POSIX `sh`、`0755`）：

```bash
# 安装、查看与卸载快捷垫片（支持 --dir <dir>、--name <name> 默认 dm、--force、--output json）
dotrack mirror shortcut install
dotrack mirror shortcut status --output json
dotrack mirror shortcut uninstall

# 将垫片所在目录加入 PATH 后的高频调用方式：
dm                         # 等价于 dotrack mirror --help
dm hostname                # 等价于 dotrack mirror exec -- hostname
dm @win hostname           # 剥离 @ 并转发为 dotrack mirror exec -t win -- hostname
dm hosts                   # 已知子命令直接透传：dotrack mirror hosts
dm cp ./a win:a            # 透传：dotrack mirror cp ./a win:a
dm use win                 # 透传：dotrack mirror use win
dm up                      # 透传：dotrack mirror up
dm join dmj1_...           # 透传：dotrack mirror join dmj1_...
```

### 1.6 运行态观测与双向断开（UI-Ready 控制面契约）

为未来桌面托盘/GUI 提供稳定无耦合的控制面契约（全部 JSON 输出均带 `"schemaVersion": 1`，且**零机密**）：

- **`<DataDir>/mirror/runtime-state.json`**：运行中的 Agent 原子更新 `pid`、`agentId`、`relayUrl`、`state`（`starting`/`connecting`/`connected`/`reconnecting`/`stopped`）、`generation`、`startedAt`/`connectedAt`/`updatedAt` 与 `activeSessions`（含 `streamId`、`kind`、`clientDeviceId`、`grantId`、`e2ee`、`summary`）；
- **`<DataDir>/mirror/control-commands.json`**：排队下发给运行中 Agent 的本地控制命令（`disconnect_session`/`disconnect_device`/`stop_agent`）；
- **`--events-json`**：`mirror up` / `mirror agent` 向 `stderr` 输出单行 NDJSON 生命周期事件（如 `tunnel_connected`）。

```bash
# 聚合查看本机设备身份、Agent 实时运行态/活跃会话、信任统计与客户端主机清单
dotrack mirror status
dotrack mirror status --output json

# 双向断开（四个选项互斥；--revoke 仅可与 --device 组合使用）
dotrack mirror disconnect --stream 3                    # 精准中断单条活跃流（保留设备信任）
dotrack mirror disconnect --device dev-laptop-01        # 中断某客户端全部活跃流
dotrack mirror disconnect --device dev-laptop-01 --revoke  # 中断并同时永久撤销信任
dotrack mirror disconnect --agent                       # 优雅停止本机运行中的 Agent
dotrack mirror disconnect --host linux                  # 控制机侧：移除已配对主机并清缓存令牌
```

### 1.7 高级配置与兼容命令（`setup` / `invite`）

除推荐的 `up`/`join` 流程外，仍完整保留原有的 `setup`（别名 `init`）与 `invite`（一次性短接入码 `XXXX-XXXX`）高级配置命令：

```bash
# 被控机（环境 A）：一行写入中继、目录、标签、强制 E2EE，默认签发 5 分钟一次性接入码并可选 --start
dotrack mirror setup agent \
  -r https://your-relay.example.com \
  --workdir /workspace \
  --tag linux,dotnet \
  --expose git,dotnet \
  --require-e2ee \
  --start
# 不需要自动生成接入码可加 --no-join-code；自定义有效期用 --join-code-ttl <30..3600>。

# 控制机（环境 B）：使用一次性接入码配对并默认开启 E2EE（无 --join-code 时走 6 位确认码人工审批）
dotrack mirror setup client \
  -r https://your-relay.example.com \
  -t <被控机hostname> \
  --join-code K7M9-P2XQ
```

随时签发、查看与清理一次性短接入码（默认 5 分钟有效期、单次消费即删、累计 5 次失败自动锁定销毁；中继仅透传基于 `HMAC-SHA256` 绑定客户端公钥的 `joinProof`，全程看不到明文码）：

```bash
dotrack mirror invite                                  # 签发默认 5 分钟单次接入码
dotrack mirror invite --ttl 600 --uses 2 --label "team-laptop"
dotrack mirror invite --list                           # 查看元数据（不打印明文码）
dotrack mirror invite --clear                          # 清空活跃接入码（可加 -a <agentId>）
```

控制机除 `--join-code <XXXX-XXXX>` 外，也支持 `--join-code -` 从 stdin 读取或通过 `DOTRACK_MIRROR_JOIN_CODE` 传入（CLI 优先）；无效、已用完或过期接入码返回 `[mirror:join_code_invalid]`（退出码 `255`）。

### 1.8 网络与标识符约束

- 目标机器（环境 A）可主动出站访问中继的 HTTPS/WSS（或局域网 HTTP/WS）端口，无需开放入站端口。
- 标识符格式约束：
  - `agentId`：`^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`（2–64 位，字母或数字开头，允许 `.`、`_`、`-`）；
  - `clientDeviceId`：`^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$`（4–64 位，默认自动生成 `dev-<16位小写hex>`）；
  - `alias` / 主机别名：`^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`（1–64 位，字母或数字开头）。

## 2. 快速上手（局域网明文模式，5 分钟跑通）

明文模式仅适用于本机或受信任局域网测试，必须显式传入 `--allow-insecure-http`。以下示例使用**零信任设备配对（默认推荐）**在局域网内跑通完整链路。

### 步骤 1：启动本地中继

```bash
# 首次运行如未缓存对应平台二进制，会自动从 GitHub Releases 下载并校验 SHA-256；
# 离线或本地开发可通过 --binary 指定已编译的 dotrack-plugin-mirror-relay 可执行文件。
dotrack mirror relay start \
  --listen 127.0.0.1:8080 \
  --allow-insecure-http \
  --api-token "relay_api_token_local_demo_01"
```

另开终端验证中继健康状态：

```bash
dotrack mirror relay status -r http://127.0.0.1:8080
```

### 步骤 2：环境 A 零配置启动 Agent（统一 Ed25519 身份）

无需预共享 `agent-secret`：`dotrack mirror agent` 会自动复用或生成本机统一 Ed25519 设备身份（公开元数据落盘 `<DataDir>/mirror/device.json`，私钥种子存入 `ISecretStore` 键 `device-private-key`），并通过 `/tunnel/v1` 完成三步挑战-签名握手（首次连接在 `--auto-register=true` 下自动 TOFU 绑定公钥，阻止后续异钥顶号）。

- `-a|--agent-id` 可选，省略时自动使用规范化后的本机 `hostname`。
- 无桌面密钥环的 Headless Linux 主机追加 `--allow-cleartext-fallback`（允许 `0600` 文件回退）。

```bash
# 环境 A：直接启动 Agent（零 agent-secret；省略 -a 时默认取本机 hostname）
dotrack mirror agent \
  -r http://127.0.0.1:8080 \
  -a dev-box-01 \
  --workdir /workspace
```

### 步骤 3：环境 B 首次配对并在环境 A 确认

```bash
# 环境 B：发起配对（未初始化设备身份时自动生成 Ed25519 密钥对，并输出 6 位确认码与指纹）
dotrack mirror pair -r http://127.0.0.1:8080 -t dev-box-01 --label laptop-leon
```

```bash
# 环境 A（另开终端）：查看待审批请求并按 6 位确认码（或 pair_<hex>）批准
dotrack mirror trust pending
dotrack mirror trust approve <6位确认码>
```

批准后，环境 B 会核验中继透传的 Agent 公钥与指纹并将其钉扎写入 `<DataDir>/mirror/paired-targets.json`，后续 `--e2ee` 握手自动防中继 MITM。

### 步骤 4：环境 B 查询、探测并免确认执行远端命令

```bash
# 方式 1：配置中继管理令牌查询在线节点（--api-token / DOTRACK_MIRROR_RELAY_API_TOKEN / ISecretStore）
printf '%s' 'relay_api_token_local_demo_01' | \
  dotrack mirror auth set relay-api-token --token-stdin

# 方式 2：若当前机器本身已注册为活跃 Agent，省略 relay-api-token 时 targets/caps 会自动使用本机 Ed25519 签名头鉴权
dotrack mirror targets -r http://127.0.0.1:8080
dotrack mirror ping dev-box-01 -r http://127.0.0.1:8080

# 透明执行远端命令（自动静默走 Ed25519 challenge-exchange 获取短期令牌并缓存复用）
dotrack mirror exec -r http://127.0.0.1:8080 -t dev-box-01 --e2ee -- git status --short
```

也可通过 `dotrack mirror join <dmj1_...> --as <alias>` 或 `dotrack mirror use <alias>` 将目标主机设为当前 Profile 默认目标，从而省略 `-r` 与 `-t`（详见 §1.2 与 §1.3）。

## 3. 统一双端 Ed25519 设备身份与零信任配对（阶段 2 & 阶段 4）

基于 RFC 8032 Ed25519 统一身份模型，每台主机仅需维护**一套**持久化 Ed25519 密钥对，同时用于：
1. 作为受控端（环境 A）连接中继 `/tunnel/v1` 的三步挑战-签名认证（`AUTH_HELLO(1)` → `AUTH_CHALLENGE(6)` → `AUTH_RESPONSE(7)` → `AUTH_OK(2)`）；
2. 作为已注册节点通过 4 个签名头调用中继只读 HTTP API（`GET /v1/agents`、`GET /v1/agents/{agentId}`）；
3. 作为调用端（环境 B）发起配对、完成静默 `challenge-exchange` 鉴权；
4. 在配对批准与 `--e2ee` 握手中进行 Agent 公钥钉扎与签名验证，彻底杜绝中继中间人（MITM）攻击。

中继仅负责限流、公钥登记与协议透传，不持有任何节点或设备私钥，也不持久化短期会话令牌。

### 3.1 本地设备身份管理（`mirror device`）

- 私钥种子（32 字节 raw base64url）**仅**保存在 `ISecretStore`（作用域 `dotrack.mirror`，键名 `device-private-key`），绝不写入普通 JSON 文件或输出到终端。
- 公开元数据（`deviceId`、`label`、`keyAlgorithm: "ed25519"`、`publicKey`、16 位小写十六进制 `fingerprint`）以原子方式持久化在 `<DataDir>/mirror/device.json`。
- `dotrack mirror agent` 与 `dotrack mirror pair` 在本地尚未初始化身份时都会自动调用 `EnsureInitialized` 创建设备身份。

```bash
# 显式初始化本地设备身份（可选自定义 --id / --label；--force 强制重新生成 ID 与密钥对）
dotrack mirror device init --id dev-laptop-01 --label "Leon Laptop"

# Headless Linux 无桌面密钥环时显式允许 0600 文件回退
dotrack mirror device init --allow-cleartext-fallback

# 查看公开设备信息（deviceId / publicKey / fingerprint，供生产预注册 dotrack-plugin-mirror-relay agent add 使用）
dotrack mirror device show
dotrack mirror device show --output json

# 轮换密钥对（保留原 deviceId，自动清理 ISecretStore 中全部 device-grant-token:* 缓存）
dotrack mirror device rotate --label "Leon Laptop (2026)"
```

> 注意：执行 `mirror device rotate` 或 `mirror device init --force` 后，本地已缓存的短期设备授权令牌会自动清除；作为调用端需使用 `dotrack mirror pair` 重新配对，作为受控端需在中继执行 `dotrack-plugin-mirror-relay agent rotate` 更新登记公钥并让已配对客户端重新配对更新钉扎公钥。

### 3.2 首次 6 位确认码配对与 Agent 公钥钉扎（`mirror pair` 与 `mirror trust`）

1. 环境 A 启动 `dotrack mirror agent -r <relay> [-a <agentId>]`（默认 `--auth-mode auto` 无需预共享 `callerToken`，未授权请求仍按 fail-closed 拒绝）。
2. 环境 B 执行配对请求（确认码、设备 ID、指纹及操作提示写入 `stderr`，`--output json` 时 `stdout` 保持纯净 JSON）：

```bash
dotrack mirror pair \
  -r https://relay.example.com \
  -t build-linux-01 \
  --label "Leon Laptop" \
  --timeout 120
```

3. 环境 A 核对 6 位确认码与 16 位公钥指纹后批准或拒绝：

```bash
# 查看待审批队列（可选 --include-expired）
dotrack mirror trust pending

# 按 6 位确认码或 pair_<32hex> 请求 ID 批准
dotrack mirror trust approve 482913

# 或拒绝并附带原因
dotrack mirror trust reject 482913 --reason "unexpected device"
```

4. 批准后，环境 A 将该客户端设备的信任记录持久化至 `<DataDir>/mirror/trusted-devices.json`（含 `grantId`），并在 `PAIR_DECISION` 中附带自身的 `agentDeviceId`、`agentPublicKey`、`agentFingerprint`；中继核对与已认证隧道会话一致后随 `GET /v1/pairings/{requestId}` 返回；环境 B 校验 `SHA-256(agentPublicKey)` 与 `agentFingerprint` 一致后，将配对记录连同 Agent 公钥三元组钉扎持久化至 `<DataDir>/mirror/paired-targets.json`。

### 3.3 后续免确认静默执行与令牌自动刷新

配对完成后，环境 B 每次执行 `dotrack mirror exec -t <agentId> -- <cmd...>`（及 `dotrack mirror run` / `dotrack mirror jobs`）无需再次人工确认：

1. 插件优先从 `ISecretStore` 键 `device-grant-token:<agentId>` 读取缓存的短期绑定令牌（`mdt_...`，默认 TTL 10 分钟）；
2. 若本地无缓存、令牌已过期或目标 Agent 重启导致旧令牌失效，插件自动静默调用中继 `POST /v1/auth/challenge` 获取一次性 `nonce`（30 秒 TTL）→ 本地使用 Ed25519 私钥签名 → 调用 `POST /v1/auth/exchange` 换取新短期令牌，写入 `ISecretStore` 并自动重试一次；
3. 若目标节点已撤销该设备（`device_revoked`）或未信任（`device_not_trusted`），插件立即清理本地缓存令牌并以退出码 `255` 失败返回。

### 3.4 在线与离线撤销（`mirror trust list` / `revoke`）

```bash
# 查看已信任设备（默认仅活跃设备；加 --include-revoked 显示已撤销记录）
dotrack mirror trust list
dotrack mirror trust list --include-revoked --output json

# 按 clientDeviceId 或 grantId (grt_...) 撤销授权
dotrack mirror trust revoke dev-laptop-01
# 或
dotrack mirror trust revoke grt_0123456789abcdef
```

- **在线即时生效**：Agent 运行中持续感知 `<DataDir>/mirror/revocations.json` 撤销事件，立刻本地终止所有关联该 `grantId` 的活跃子进程树，同时通过高优先级控制帧向中继发送 `GRANT_REVOKED`；中继立即中止所有绑定该 `grantId` 的在途 `/exec/v1` 执行流（向调用端发送 `STREAM_RESET("device_revoked")`）并回发 `GRANT_REVOKED_ACK { grantId, closedStreams }`，不影响同一隧道上其他受信任设备的活跃流。
- **离线持久化生效**：即使撤销时 Agent 未运行，撤销状态已原子落盘至 `<DataDir>/mirror/trusted-devices.json`；Agent 后续启动或收到新挑战/执行请求时即刻拒绝（`device_revoked`）。

### 3.5 `--auth-mode` 认证模式与阶段 1 向后兼容

`mirror agent`、`mirror exec`、`mirror run`、`mirror jobs` 均支持 `--auth-mode auto|device|token`（默认 `auto`），精确行为差异如下：

| `--auth-mode` | `dotrack mirror agent`（受控端 A） | `dotrack mirror exec` / `run` / `jobs`（调用端 B） |
| --- | --- | --- |
| `auto`（默认） | 同时支持阶段 2 设备鉴权与阶段 1 `callerToken`（若已配置）；未配 `callerToken` 时仍可启动但 fail-closed（仅放行受信任设备；传 `--allow-no-caller-token` 才允许匿名） | 本地存在设备身份且目标已配对（或未配置 `callerToken`）时自动使用设备鉴权；否则回退使用 `callerToken` |
| `device` | 严格仅允许阶段 2 Ed25519 设备鉴权，忽略 `callerToken`；**禁止**与 `--allow-no-caller-token` 组合（退出码 `2`） | 强制使用阶段 2 设备鉴权；未初始化设备身份直接返回 `device_not_trusted`（退出码 `255`） |
| `token` | 仅使用阶段 1 `callerToken`（未配置且未传 `--allow-no-caller-token` 时拒绝启动，退出码 `2`） | 强制使用阶段 1 `callerToken` |

## 4. 策略白名单、能力发现、命令映射、E2EE 与后台任务（阶段 3）

### 4.1 远端执行策略与受限白名单

`dotrack mirror agent` 默认运行在 `unrestricted` 模式以保持阶段 1/2 向后兼容；传入 `--allow` 或在 `--policy-file` 中配置非空 `allowedCommands` 即自动进入严格 `allowlist` 模式。

`mirror agent` 策略与能力相关选项（可重复传参或逗号分隔，CLI 选项会合并覆盖策略文件）：
- `--policy-file <path>`：加载 JSON 策略文件；
- `--allow <cmd>`：允许执行的可执行文件名白名单（启用 `allowlist` 模式）；
- `--deny <cmd>`：显式拒绝的可执行文件名黑名单（优先级高于 `--allow`）；
- `--allow-cwd <dir>`：限定允许的远端工作目录根路径（防目录穿越）；
- `--no-shell`：无条件禁止远端 `--shell` 执行；
- `--allow-env <key>`：显式限定调用端可注入的环境变量键名；
- `--require-e2ee`：强制要求所有交互式执行启用 `--e2ee`；
- `--tag <tag>`：向中继声明的节点路由标签；
- `--expose <tool>`：探测 `PATH` 并向中继声明的可用工具清单。

策略文件示例（`/etc/mirror-agent/policy.json`）：

```json
{
  "allowShell": false,
  "allowedCommands": ["git", "dotnet", "docker"],
  "deniedCommands": ["rm", "shutdown"],
  "allowedCwds": ["/workspace", "/srv/builds"],
  "allowedEnvKeys": ["LC_ALL", "DOTNET_CLI_TELEMETRY_OPTOUT"],
  "exposeTools": ["git", "dotnet", "docker"],
  "requireE2ee": false,
  "devicePolicies": {
    "dev-ci-readonly-01": {
      "allowShell": false,
      "allowedCommands": ["git"],
      "allowedCwds": ["/workspace"],
      "requireE2ee": true
    }
  }
}
```

启动受限白名单 Agent 示例：

```bash
dotrack mirror agent \
  -r https://relay.example.com \
  -a build-linux-01 \
  --workdir /workspace \
  --policy-file /etc/mirror-agent/policy.json \
  --tag linux,gpu,dotnet \
  --expose git,dotnet \
  --require-e2ee
```

安全规则说明：
- **`allowlist` 默认禁 shell**：当策略文件未显式指定 `allowShell` 时，`unrestricted` 模式默认 `allowShell = true`，`allowlist` 模式默认 `allowShell = false`。
- **危险环境变量自动拦截**：在 `allowlist` 模式下，除非显式列入 `allowedEnvKeys`，系统会自动拦截 `PATH`、`PATHEXT`、`LD_PRELOAD`、`LD_LIBRARY_PATH`、`LD_AUDIT`、`DYLD_INSERT_LIBRARIES`、`DYLD_LIBRARY_PATH`、`DYLD_FRAMEWORK_PATH`、`NODE_OPTIONS`、`PYTHONSTARTUP`、`PYTHONPATH`、`PYTHONHOME`、`DOTNET_STARTUP_HOOKS`、`COMPLUS_StartupHooks`、`CORECLR_PROFILER`、`CORECLR_PROFILER_PATH`、`BASH_ENV`、`ENV`、`IFS`、`GIT_SSH_COMMAND`、`GIT_EXEC_PATH`、`PERL5OPT`、`RUBYOPT`、`JAVA_TOOL_OPTIONS` 等高危注入变量。
- **拒绝反馈与审计**：触发策略拦截时 Agent 立即回发 `STREAM_RESET("policy_denied")`（B 端退出码 `255`），并在 `<DataDir>/mirror/audit.jsonl` 记录 `policyReason` 详细拒绝原因。

### 4.2 节点能力声明与发现（`mirror targets --tag` / `mirror capabilities`）

Agent 在 `AUTH_HELLO` 中上报 `tags` 与 `capabilities`（`policyMode`、`allowShell`、`allowedCommands`、`exposedTools`、`supportsE2EE`、`requireE2EE`、`supportsDetach`），中继将其与已认证的 `deviceId`/`publicKey`/`fingerprint` 一并保存在在线会话快照中，通过 `GET /v1/agents?tag=<tag>`（大小写不敏感精确匹配）和 `GET /v1/agents/{agentId}` 提供查询：

- **双模鉴权**：支持 `Authorization: Bearer <MIRROR_RELAY_API_TOKEN>`，或当未配置管理令牌时自动使用已注册节点的本机 Ed25519 设备身份签发 4 个请求头（`X-Mirror-Agent-Id`、`X-Mirror-Device-Id`、`X-Mirror-Timestamp` ±300s 窗口、`X-Mirror-Signature`；可传 `-a|--agent-id` 指定签名所用的 `agentId`，缺省为规范化本机 `hostname`）。

```bash
# 按标签筛选在线节点（同时展示 deviceId 与 fingerprint）
dotrack mirror targets -r https://relay.example.com --tag gpu

# 使用已注册节点身份自签名查询（无需 relay-api-token）
dotrack mirror targets -r https://relay.example.com -a build-linux-01

# 查询所有在线节点的策略与工具能力（别名 caps）
dotrack mirror capabilities -r https://relay.example.com --tag linux

# 直接查询单个在线节点详情（支持位置参数或 -t/--target，支持 --output json）
dotrack mirror caps build-linux-01 -r https://relay.example.com --output json
dotrack mirror capabilities -t build-linux-01 -r https://relay.example.com
```

### 4.3 本地命令映射与可执行垫片（`mirror alias` / `mirror run`）

本地别名持久化在 `<DataDir>/mirror/aliases.json`（绝不存储机密令牌或私钥），可将高频远端命令封装为短命令或导出为本地可执行垫片脚本：

```bash
# 定义本地别名（基础远端命令置于 -- 之后，可绑定默认 --e2ee / --auth-mode / --cwd / --shell / -e）
dotrack mirror alias set rgit \
  -t build-linux-01 \
  -r https://relay.example.com \
  --cwd /workspace \
  --e2ee \
  --auth-mode device \
  -- git

# 列出、查看与删除别名（remove 支持别名 rm）
dotrack mirror alias list
dotrack mirror alias list -t build-linux-01 --output json
dotrack mirror alias show rgit
dotrack mirror alias remove rgit

# 执行已保存别名，并通过 -- 追加额外参数（可临时覆盖 -r / --cwd / --timeout / --auth-mode）
dotrack mirror run rgit -- status --short
dotrack mirror run rgit -- log -n 5 --oneline

# 批量导出跨平台可执行垫片（同时生成 Unix 0755 POSIX sh 脚本与 Windows .cmd 脚本）
dotrack mirror alias export-shims --dir "$HOME/.local/bin/mirror-shims" --force
```

将导出目录加入本地 `PATH` 后，即可像本地命令一样直接运行 `rgit status --short`（底层自动委托给 `dotrack mirror run rgit -- "$@"`）。

### 4.4 可选端到端载荷加密与防中继 MITM（E2EE）

提供基于 **RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM**（算法标识 `x25519-aes256gcm`）+ **Ed25519 握手签名** 的 0 额外 RTT 端到端加密：

- **防中继 MITM 握手**：`EXEC_OPEN.e2ee` 携带调用端临时 X25519 公钥；Agent A 在 `EXEC_STARTED.e2ee` 中返回自身临时 X25519 公钥，并强制附带 `agentDeviceId`、`agentPublicKey` 以及使用本机 Ed25519 私钥对规范原文（`dotrack-mirror-v1:e2ee-handshake\n<requestId>\n<agentId>\n<agentDeviceId>\n<clientEphemeralPublicKey>\n<agentEphemeralPublicKey>`）生成的 `signature`；
- **强制验签与钉扎校验**：调用端 B 必检 Ed25519 握手签名有效，且当 `<DataDir>/mirror/paired-targets.json` 中存在该 `agentId` 的钉扎公钥时，强制校验 `agentPublicKey` 与 `agentDeviceId` 完全一致（阻断恶意中继替换临时公钥）；任何缺失、篡改或公钥不匹配均立即以 `STREAM_RESET("e2ee_handshake_failed")` 拒绝（退出码 `255`）；
- **数据帧保护**：上下行通道（`STDIN_DATA`、`STDOUT_DATA`、`STDERR_DATA`）使用独立单调递增 `uint64` 序列号、防重放 Nonce 与不含 `StreamID` 的 35 字节 AAD，置位 `FlagEncrypted (0x0004)`；中继仅盲透传密文载荷与标志位，无法窥探或篡改任何标准输入/输出字节。

```bash
# 调用端按需开启端到端加密（自动核验 Agent Ed25519 签名及配对钉扎公钥）
dotrack mirror exec -t build-linux-01 --e2ee -- git diff

# 节点端强制要求 E2EE（未带 --e2ee 的请求立即返回 e2ee_required，退出码 255）
dotrack mirror agent -r https://relay.example.com -a build-linux-01 --require-e2ee
```

> 约束：`--e2ee` 与 `--detach` 互斥；同时传入会直接报本地用法错误（退出码 `2`）。

### 4.5 后台异步任务（`--detach` 与 `mirror jobs`）

适用于编译、测试、批量脚本等长耗时任务：调用端触发后立即拿回 `job_<16hex>` 并断开，任务在 Agent 端后台持续运行，且在网络抖动或调用端退出后不中断。

- 持久化路径：Agent 将任务元数据与 `stdout.log`/`stderr.log` 持久化在 `<DataDir>/mirror/jobs/<jobId>/`（Unix 权限 `0600`）；
- 中继代理端点：`POST /v1/jobs`（受 IP 限流保护，透传 `JOB_CONTROL` / `JOB_CONTROL_RESULT` 控制帧，绝不记录或落盘凭据）；
- `mirror jobs` 全系列子命令支持 `--auth-mode auto|device|token`（自动复用与静默刷新 `device-grant-token:<agentId>`）、`--timeout`、`--allow-cleartext-fallback` 与 `--output json`。

```bash
# 1. 启动后台异步任务（立即返回 jobId，例如 job_a1b2c3d4e5f60708）
dotrack mirror exec -t build-linux-01 --detach -- dotnet test -c Release
dotrack mirror exec -t build-linux-01 --detach --output json -- dotnet build

# 2. 列出目标节点上的后台任务（list 支持别名 ls）
dotrack mirror jobs list -t build-linux-01
dotrack mirror jobs ls -t build-linux-01 --output json

# 3. 查询单个任务状态
dotrack mirror jobs status job_a1b2c3d4e5f60708 -t build-linux-01

# 4. 拉取任务尾部日志（--tail-bytes 默认 65536 = 64 KiB，上限 262144 = 256 KiB）
dotrack mirror jobs logs job_a1b2c3d4e5f60708 -t build-linux-01 --tail-bytes 65536

# 5. 中止运行中的后台任务（清理整棵子进程树）
dotrack mirror jobs cancel job_a1b2c3d4e5f60708 -t build-linux-01
```

## 5. 生产部署三模式与节点管理

`dotrack-plugin-mirror-relay serve` 强制在以下三种部署模式中**互斥三选一**；未指定任何模式或同时启用多种模式会直接拒绝启动。

| 模式 | `GET /healthz` `mode` | 适用场景 | 必需参数 |
| --- | --- | --- | --- |
| 直连 TLS | `direct_tls` | 公网裸机直连终止 TLS | `--tls-cert <pem>` + `--tls-key <pem>` |
| 可信反代 | `trusted_proxy` | Nginx / Caddy / Traefik 终止 TLS | `--trusted-proxy` + `--public-origin https://...`（推荐配 `--trusted-proxy-cidrs`） |
| 显式明文 | `http` | 本机联调或受信任局域网 | `--allow-insecure-http` |

### 模式 A：直连 TLS

```bash
dotrack-plugin-mirror-relay serve \
  --listen :8443 \
  --tls-cert /etc/mirror-relay/fullchain.pem \
  --tls-key /etc/mirror-relay/privkey.pem \
  --agents-file /var/lib/mirror-relay/agents.json \
  --auto-register=false \
  --api-token "$MIRROR_RELAY_API_TOKEN"
```

### 模式 B：反向代理终止 TLS（`--trusted-proxy`）

配置 `--trusted-proxy-cidrs` 后，中继仅放行来自白名单代理且携带 `X-Forwarded-Proto: https`（或 `wss`）的流量（`/healthz` 例外，方便本机探活），并从 `X-Real-IP`/`X-Forwarded-For` 提取真实客户端 IP 用于配对、设备认证与任务控制限流。

```bash
dotrack-plugin-mirror-relay serve \
  --listen 127.0.0.1:8443 \
  --trusted-proxy \
  --public-origin https://relay.example.com \
  --trusted-proxy-cidrs 127.0.0.1,10.0.0.0/8 \
  --agents-file /var/lib/mirror-relay/agents.json \
  --auto-register=false \
  --pairing-ttl 120s \
  --claim-memory-ttl 60s \
  --pair-rate-limit 10 \
  --pair-max-pending 5
```

Nginx 关键反代配置（必须透传 WebSocket 升级头并关闭响应缓冲）：

```nginx
location / {
    proxy_pass http://127.0.0.1:8443;
    proxy_http_version 1.1;
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto https;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_buffering off;
    proxy_read_timeout 3600s;
    proxy_send_timeout 3600s;
}
```

Caddy 等价配置：

```caddy
relay.example.com {
    reverse_proxy 127.0.0.1:8443 {
        header_up X-Forwarded-Proto https
        flush_interval -1
    }
}
```

### 模式 C：多架构 Docker 部署

`relays/dotrack-plugin-mirror-relay/Dockerfile` 基于 `alpine:3.21` 无根用户 `relay`（UID `10001`）运行，默认工作目录 `/var/lib/dotrack-plugin-mirror-relay`，暴露端口 `8443`。

```bash
# 构建多架构镜像（构建上下文为 relays/dotrack-plugin-mirror-relay）
docker buildx build \
  --platform linux/amd64,linux/arm64 \
  --build-arg VERSION=0.1.0 \
  -f relays/dotrack-plugin-mirror-relay/Dockerfile \
  -t ghcr.io/leoninew/dotrack-plugin-mirror-relay:0.1.0 \
  relays/dotrack-plugin-mirror-relay

# 在反代后以持久化卷运行
docker run -d \
  --name dotrack-plugin-mirror-relay \
  --restart unless-stopped \
  -p 127.0.0.1:8443:8443 \
  -v /srv/dotrack-plugin-mirror-relay:/var/lib/dotrack-plugin-mirror-relay \
  -e MIRROR_RELAY_TRUSTED_PROXY=true \
  -e MIRROR_RELAY_PUBLIC_ORIGIN=https://relay.example.com \
  -e MIRROR_RELAY_TRUSTED_PROXY_CIDRS=172.16.0.0/12,10.0.0.0/8 \
  -e MIRROR_RELAY_AUTO_REGISTER=false \
  -e MIRROR_RELAY_API_TOKEN="replace_with_strong_token" \
  ghcr.io/leoninew/dotrack-plugin-mirror-relay:0.1.0
```

### 中继配置项、环境变量与 HTTP 端点清单

`dotrack-plugin-mirror-relay serve` 配置优先级：命令行 flag > 环境变量 > `--config` JSON 文件。

| 命令行 flag | 环境变量 | 默认值 / 约束 | 说明 |
| --- | --- | --- | --- |
| `--listen` | `MIRROR_RELAY_LISTEN` | `:8443` | 监听地址（支持 `127.0.0.1:0` 随机端口，实际地址输出到启动 `slog` 日志） |
| `--public-origin` | `MIRROR_RELAY_PUBLIC_ORIGIN` | 空 | `--trusted-proxy` 模式下必填 `https://...` 裸 origin |
| `--agents-file` | `MIRROR_RELAY_AGENTS_FILE` | `./agents.json` | 节点公钥库路径（Schema v2，仅存 Ed25519 公钥与指纹，拒绝旧版 v1 文件） |
| `--api-token` | `MIRROR_RELAY_API_TOKEN` | 空 | 保护 `GET /v1/agents` 与 `GET /v1/agents/{agentId}` 的可选管理 Bearer 令牌（未传时也可使用已注册节点 Ed25519 签名头鉴权） |
| `--tls-cert` / `--tls-key` | `MIRROR_RELAY_TLS_CERT` / `MIRROR_RELAY_TLS_KEY` | 空 | 直连 TLS 证书与私钥路径 |
| `--trusted-proxy` / `--trusted-proxy-cidrs` | `MIRROR_RELAY_TRUSTED_PROXY` / `MIRROR_RELAY_TRUSTED_PROXY_CIDRS` | `false` / 空 | 可信反向代理模式与代理 CIDR 白名单 |
| `--allow-insecure-http` | `MIRROR_RELAY_ALLOW_INSECURE_HTTP` | `false` | 局域网/本地测试显式允许明文 HTTP |
| `--auto-register` / `--max-agents` | `MIRROR_RELAY_AUTO_REGISTER` / `MIRROR_RELAY_MAX_AGENTS` | `true` / `128` | TOFU 自动注册开关与活跃节点上限 |
| `--max-concurrent-streams` | `MIRROR_RELAY_MAX_CONCURRENT_STREAMS` | `64` | 单条隧道最大并发执行流数 |
| `--pairing-ttl` | `MIRROR_RELAY_PAIRING_TTL` | `120s`（上限 `180s`） | 配对票据有效期（超过 `180s` 拒绝启动） |
| `--claim-memory-ttl` | `MIRROR_RELAY_CLAIM_MEMORY_TTL` | `60s` | 已审批/已拒绝票据在内存中的保留期（到期自动擦除） |
| `--pair-rate-limit` | `MIRROR_RELAY_PAIR_RATE_LIMIT_PER_MINUTE` | `10` | 单客户端 IP 每分钟最大配对/挑战/交换/任务控制请求次数（超限 `429` + `Retry-After: 30`） |
| `--pair-max-pending` | `MIRROR_RELAY_PAIR_MAX_PENDING_PER_AGENT` | `5` | 单个目标 Agent 最大待审配对数（全局上限 `256`） |

中继暴露的 HTTP / WebSocket 端点：
- `GET /healthz`：健康检查（无需鉴权）。
- `GET /v1/agents`：在线节点查询，返回 `deviceId`/`publicKey`/`fingerprint`/`tags`/`capabilities`，支持 `?tag=<tag>` 大小写不敏感精确过滤（双模鉴权：`Authorization: Bearer <MIRROR_RELAY_API_TOKEN>` 或已注册未撤销节点的 4 个 `X-Mirror-*` Ed25519 签名头，规范 `PATH` 不含查询串）。
- `GET /v1/agents/{agentId}`：单节点详情与能力查询（同上双模鉴权；在线返回 `200 {"agent": ...}`，离线返回 `404 agent_offline`）。
- `GET /tunnel/v1`（WSS）：Agent A 主动出站隧道，强制执行三步 Ed25519 挑战-签名握手：`AUTH_HELLO(1)` → `AUTH_CHALLENGE(6)` → `AUTH_RESPONSE(7)` → `AUTH_OK(2)`（失败发 `AUTH_ERROR(3)` 并关闭 WS `4401`；单调 `generation` 原子替换旧连 `4001`）。
- `GET /exec/v1`（WSS）：命令流式执行（盲透传 `FlagEncrypted` 加密帧与 `EXEC_STARTED.e2ee` 签名）与端到端 `PING` 探针。
- `POST /v1/pairings`：创建配对票据并下发 `PAIR_REQUEST` 至目标在线 Agent。
- `GET /v1/pairings/{requestId}`：轮询配对状态（须带请求头 `X-Mirror-Claim-Secret` 常量时间鉴权；批准后返回经中继核验的 `agentDeviceId`/`agentPublicKey`/`agentFingerprint`）。
- `POST /v1/auth/challenge`：向目标在线 Agent 透传设备认证挑战 RPC。
- `POST /v1/auth/exchange`：向目标在线 Agent 透传 Ed25519 签名校验并换取短期设备令牌（中继严禁记录或落盘 `deviceToken`）。
- `POST /v1/jobs`：向目标在线 Agent 透传 `JOB_CONTROL`（`list`/`status`/`logs`/`cancel`）控制 RPC（受 IP 限流保护，严禁记录或落盘凭据）。

### 节点公钥管理（`dotrack-plugin-mirror-relay agent`，Schema v2）

`agents.json` 采用 **Schema v2**（`"version": 2`），仅存储 `agentId`、`deviceId`、`keyAlgorithm: "ed25519"`、`publicKey`（32 字节 raw base64url）、`fingerprint` 与状态时间戳，采用同目录临时文件 + `fsync` + 原子重命名写入（Unix 权限 `0600`）。中继启动加载到旧版 v1 文件时会直接报错拒绝（不做向前兼容；请删除或重建为 Schema v2）。

```bash
# 1. 在环境 A 获取本机 Ed25519 deviceId 与 publicKey
dotrack mirror device init   # 若尚未初始化
dotrack mirror device show --output json

# 2. 在中继侧预注册节点公钥（--secret 已彻底移除）
dotrack-plugin-mirror-relay agent add \
  --agents-file /var/lib/mirror-relay/agents.json \
  --id build-linux-01 \
  --device-id dev-agent0123456789ab \
  --public-key PUAXw-hDiVqStwqnTRt-vJyYLM8uxJaMwM1V8Sr0Zgw

# 3. 查看全部节点及指纹、状态（支持 --json）
dotrack-plugin-mirror-relay agent list --agents-file /var/lib/mirror-relay/agents.json --json

# 4. 轮换未撤销节点公钥（旧私钥与旧 API 签名立即失效）
dotrack-plugin-mirror-relay agent rotate \
  --agents-file /var/lib/mirror-relay/agents.json \
  --id build-linux-01 \
  --device-id dev-agent0123456789ab \
  --public-key <new-ed25519-public-key-base64url>

# 5. 撤销节点（立即失效其隧道接入与 Ed25519 API 签名；即使开启 --auto-register=true 也绝不复活）
dotrack-plugin-mirror-relay agent revoke \
  --agents-file /var/lib/mirror-relay/agents.json \
  --id build-linux-01
```

默认开启 `--auto-register=true`（TOFU 首次连接在通过 `AUTH_RESPONSE` 验签后原子绑定公钥，受 `--max-agents` 默认 `128` 上限限制，且阻止后续其他密钥顶号）；公网生产环境建议关闭 `--auto-register=false` 并使用 `dotrack-plugin-mirror-relay agent add` 显式登记可信节点公钥。

## 6. 中继二进制按需下载与离线/镜像源兜底

插件内置多平台中继管理器，按 `<DataDir>/mirror/relay/<version>/<assetName>` 缓存对应平台的单文件二进制：

- 默认仓库：`leoninew/dotrack-plugins`（可通过 `mirror:relayRepo` 或 `--repo` 覆盖）
- 默认版本：`0.1.0`（可通过 `mirror:relayVersion` 或 `--version` 覆盖）
- 默认基址：`https://github.com/<repo>/releases/download/dotrack-plugin-mirror-relay-v<version>`
- 支持平台资产名：
  - `dotrack-plugin-mirror-relay-<version>-linux-amd64`
  - `dotrack-plugin-mirror-relay-<version>-linux-arm64`
  - `dotrack-plugin-mirror-relay-<version>-windows-amd64.exe`
  - `dotrack-plugin-mirror-relay-<version>-darwin-arm64`
  - `dotrack-plugin-mirror-relay-<version>-darwin-amd64`
- 强校验流程：先下载同目录下的 `checksums.txt`（标准 `sha256sum` 格式），再将二进制下载到临时文件并执行常量时间 SHA-256 校验；校验不通过会立即删除临时文件并返回 `checksum_mismatch` 错误，通过后才赋可执行权限（Unix `0755`）并原子重命名落盘。

```bash
# 仅下载并校验，不启动
dotrack mirror relay download --version 0.1.0

# 查看本地解析路径与缓存是否存在
dotrack mirror relay path --version 0.1.0 --output json

# 镜像源 / 内网制品库兜底（该 URL 下需同时提供 checksums.txt 与目标平台二进制）
dotrack mirror relay download \
  --version 0.1.0 \
  --base-url https://artifacts.internal.example.com/dotrack-plugin-mirror-relay/0.1.0

# 完全离线兜底：直接指定本地已部署好的可执行文件，跳过下载与缓存
dotrack mirror relay start \
  --binary /opt/dotrack-plugin-mirror-relay/dotrack-plugin-mirror-relay \
  --allow-insecure-http \
  --listen 127.0.0.1:8080

# 禁止自动下载（未命中缓存则直接报错退出）
dotrack mirror relay start --no-download --allow-insecure-http --listen 127.0.0.1:8080
```

## 7. 凭据安全、解析优先级与审计日志

### 7.1 `ISecretStore` 键清单与解析优先级

所有插件机密均通过 `ISecretStore` 作用域 `dotrack.mirror` 或环境变量管理，**绝不写入 `config.json`**。`mirror auth` 仅管理 `caller-token` 与 `relay-api-token`（对称 `agent-secret` 及 `DOTRACK_MIRROR_AGENT_SECRET` 已在阶段 4 彻底移除）。

| 凭据 / 作用域 Key | 对应环境变量 | 用途 |
| --- | --- | --- |
| `device-private-key` | 无（仅存 `ISecretStore`） | 统一本机 Ed25519 32 字节私钥种子（用于 `/tunnel/v1` 隧道认证、中继只读 API 签名、设备配对/挑战交换及 E2EE 握手签名） |
| `device-grant-token:<agentId>` | 无（自动缓存管理） | 针对目标节点的短期设备授权令牌缓存 |
| `caller-token:<agentId>` 或 `caller-token` | `DOTRACK_MIRROR_CALLER_TOKEN` | 阶段 1 兼容模式：B 端在 `EXEC_OPEN`/`JOB_CONTROL` 中透传给 A 端校验 |
| `relay-api-token`（全局，不支持 `-a`） | `DOTRACK_MIRROR_RELAY_API_TOKEN` | 查询 `GET /v1/agents*` 的可选管理 Bearer 令牌 |

`caller-token` 与 `relay-api-token` 统一解析优先级（高 → 低）：
1. 显式命令行选项（仅 `dotrack mirror targets --api-token` 与 `dotrack mirror capabilities --api-token` 支持）
2. 环境变量（`DOTRACK_MIRROR_CALLER_TOKEN` / `DOTRACK_MIRROR_RELAY_API_TOKEN`）
3. `ISecretStore` 节点级 Key（`caller-token:<agentId>`）
4. `ISecretStore` 默认 Key（`caller-token` / `relay-api-token`）

说明：`dotrack mirror targets` 与 `dotrack mirror capabilities` 优先使用解析到的 `relay-api-token`（`Authorization: Bearer`）；当未配置 `relay-api-token` 且本地已初始化 Ed25519 设备身份时，自动改用 4 个 `X-Mirror-*` Ed25519 签名头向中继鉴权。

查看当前生效来源（绝不打印明文）与清理凭据：

```bash
dotrack mirror auth show -a dev-box-01
dotrack mirror auth clear caller-token -a dev-box-01
dotrack mirror auth clear --all
```

### 7.2 中继盲透传与本地审计日志（`audit.jsonl`）

- `dotrack-plugin-mirror-relay` **严禁**校验、打印日志或落盘 `callerToken`、`deviceToken`、`deviceAuthToken` 与 `claimSecret`，对 `FlagEncrypted` 数据帧仅盲透传字节载荷与标志位。
- A 端在 `<DataDir>/mirror/audit.jsonl`（Unix 权限 `0600`）以追加 JSON Lines 格式记录每次执行请求，包含字段：
  - 基础字段：`timestamp`、`requestId`、`agentId`、`generation`、`outcome`、`argv`、`shell`、`cwd`、`envKeys`（仅记录追加环境变量的**键名**，不记录值）、`exitCode`、`durationMs`、`timedOut`、`cancelled`、`errorCode`；
  - 阶段 2 鉴权字段：`clientDeviceId`、`grantId`、`authMethod`（`device`、`token` 或 `none`）；
  - 阶段 3 策略字段：`policyReason`（当执行被策略拦截时记录拒绝原因）。
- 审计日志绝不记录私钥、`callerToken`、`deviceAuthToken` 或任何环境变量值。

## 8. `mirror exec` 用法细节

### 8.1 `--` 透传契约与常用选项

`mirror exec` 开启 `AllowUnmatchedTokens = true`，本地选项写在 `--` 之前，远端可执行文件及全部参数写在 `--` 之后，避免远端标志（如 `-v`、`--help`、`-h`）被本地 CLI 解析拦截。

```bash
# 默认 argv[] 直接拉起子进程（不经 shell 解释，避免命令注入）
dotrack mirror exec -t dev-box-01 -- git log -n 5 --oneline

# 显式强制走阶段 2 设备鉴权或阶段 1 共享令牌模式
dotrack mirror exec -t dev-box-01 --auth-mode device -- uname -a
dotrack mirror exec -t dev-box-01 --auth-mode token -- uname -a

# 开启阶段 3 端到端加密（--e2ee 与 --detach 互斥）
dotrack mirror exec -t dev-box-01 --e2ee -- git status --short

# 启动后台异步任务并立即返回 jobId
dotrack mirror exec -t dev-box-01 --detach -- dotnet test -c Release

# 通过远端平台 shell 执行管道/重定向（Windows: cmd.exe /d /s /c；Unix: /bin/sh -c）
dotrack mirror exec -t dev-box-01 --shell -- 'ls -la | head -n 5'

# 指定远端工作目录、超时（秒）并注入多个环境变量
dotrack mirror exec -t dev-box-01 \
  --cwd /workspace/app \
  --timeout 120 \
  -e LC_ALL=C.UTF-8 \
  -e BUILD_ENV=ci \
  -- dotnet test -c Release

# 流式透传本地标准输入（仅在 stdin 被重定向时自动转发；传 --no-stdin 强制关闭）
cat payload.bin | dotrack mirror exec -t dev-box-01 -- sha256sum
dotrack mirror exec -t dev-box-01 --no-stdin -- my-tool

# 纯净 JSON 结构化输出（供脚本或 Agent 消费，stdout 仅包含一个 JSON 对象）
dotrack mirror exec -t dev-box-01 --output json -- uname -a

# 即使全局配置为 JSON 输出，传 --raw 仍强制直接输出原始二进制字节流
dotrack mirror exec -t dev-box-01 --raw -- cat archive.tar.gz > local.tar.gz
```

`--output json` 返回字段：`transportOk`、`agentId`、`requestId`、`remoteExitCode`、`durationMs`、`timedOut`、`cancelled`、`stdout`、`stderr`、`errorCode`、`errorMessage`（以及 `--detach` 时的 `jobId`）。

### 8.2 退出码与典型错误码契约

| 退出码 | 含义 | 说明 |
| --- | --- | --- |
| `0–255` | 远端进程退出码 | 传输正常完成收到 `EXEC_EXIT` 后原样透传（钳位在 `0–255`） |
| `2` | 本地用法/参数错误 | 缺少 `--target`、缺少 `--` 后命令、`--e2ee` 与 `--detach` 同时使用、冲突参数（如 `--resume --no-resume`、`--e2ee --no-e2ee`）、非法 `--env`/`--auth-mode`/`--timeout`/`--chunk-size`/`--window-size` |
| `124` | 远端执行超时 | 超过 `min(--timeout, agent --max-timeout)`，A 端终止整棵进程树并返回 `timedOut: true` |
| `127` | 远端命令未找到 | 远端可执行文件不存在，A 端输出 `stderr` 诊断并返回 `exitCode: 127` |
| `130` | 本地 `Ctrl+C` 中断 | `exec` 本地发送 `EXEC_SIGNAL(SIGINT)`（3 秒宽限）；`push`/`pull` 保留已落盘 `.part` 便于下次续传并以 `130` 退出 |
| `255` | 传输/鉴权/策略/加密/文件/任务错误 | 中继不可达、节点离线、`device_not_trusted`、`device_revoked`、`caller_auth_failed`、`policy_denied`、`e2ee_required`、`e2ee_handshake_failed`、`job_not_found`、`join_code_invalid`、`file_not_found`、`file_exists`、`is_directory`、`path_denied`、`file_too_large`、`insufficient_space`、`checksum_mismatch`、`transfer_aborted`、`transfer_timeout`、隧道断开或并发超限；`stderr` 打印 `[mirror:<errorCode>] <message>`，`--output json` 中 `transportOk: false` |

### 8.3 Windows / Unix 控制台编码差异说明

- 默认流式模式（及 `--raw` 模式）经 `ICommandStreams` **逐字节无损透传** `stdin`、`stdout`、`stderr`，不做字符集转码，确保二进制文件与含 NUL (`0x00`) 字节流完全保真。
- 跨平台文本互调（例如在 Windows 传统代码页控制台调用 Linux/macOS UTF-8 远端，或在 Linux 调用输出 GBK/CP936 的 Windows `cmd.exe`）可能因两端默认控制台编码不同导致中文等非 ASCII 字符显示乱码：
  - 在 Windows 终端作为调用端或受控端时，建议统一启用 UTF-8（例如执行 `chcp 65001` 或在 PowerShell 设置 `[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new()`）；
  - 可按需通过 `-e LC_ALL=C.UTF-8`、`-e PYTHONUTF8=1` 约束远端工具输出 UTF-8；
  - `--output json` 模式始终将捕获的 `stdout`/`stderr` 按 UTF-8 解码为 JSON 字符串。

### 8.4 原生文件与目录分片传输（`mirror push` / `mirror pull` / `mirror cp`）

基于 `mirror-v1` 文件流帧（`FILE_OPEN(30)` / `FILE_READY(31)` / `FILE_CHUNK(32)` / `FILE_DONE(33)`），复用既有 `/exec/v1` 隧道与 E2EE/零信任设备鉴权底座，中继全程盲透传且零落盘（通过 `--max-transfer-streams` 默认限制 8 条并发文件流防小内存容器 OOM）。

```bash
# 上传本地大文件到远端默认工作目录（默认开启续传、不静默覆盖、继承 Profile defaultE2ee）
dotrack mirror push ./release.bin

# 指定远端路径、分片/窗口大小、允许覆盖已有目标文件
dotrack mirror push ./release.bin /workspace/artifacts/release.bin \
  --chunk-size 256k \
  --window-size 2m \
  --overwrite

# 从远端下载文件到本地目录（自动拼接文件名）
dotrack mirror pull /workspace/artifacts/release.bin ./downloads/

# 递归传输目录并开启流式 Gzip 压缩、排除构建/版本目录（内置 System.Formats.Tar，零外部 tar 依赖）
dotrack mirror push -R -z --exclude .git --exclude "node_modules/**" ./dist /workspace/dist
dotrack mirror pull -R -z /workspace/logs ./local-logs

# 使用 scp 风格的 mirror cp 语法糖（自动兼容 Windows 盘符 C:\... 与 <agentId>:<remotePath>）
dotrack mirror cp ./release.bin dev-box-01:/workspace/release.bin
dotrack mirror cp -R -z dev-box-01:/workspace/dist ./dist-copy

# 强制关闭续传从 0 重传，或关闭 E2EE 明文传输；对已压缩后缀可用 --compress-force 强制压缩
dotrack mirror push ./release.bin /workspace/release.bin --no-resume --no-e2ee
dotrack mirror push -z --compress-force ./data.zip /workspace/data.zip

# 面向脚本与上层 UI：stdout 输出单条纯净 JSON，stderr 输出 NDJSON 进度事件（或 --no-progress 静默）
dotrack mirror pull /workspace/release.bin ./release.bin --output json --progress-json
```

关键行为与策略说明：
- **大文件分片与流控**：默认单片 `256 KiB`（范围 `64k`–`512k`），默认滑动窗口 `2 MiB`（范围 `512k`–`4m`，每消费一半自动回发 `STREAM_WINDOW`），无进展空闲超时默认 `60s`（`--idle-timeout`）；
- **默认断点续传与防错拼（单文件）**：接收方在目标同目录写入隐藏 `.mirror-<sha256[..12]>.part`（Unix `0600`）；再次传输默认开启 `--resume` 并校验已有 `.part` 前缀 `SHA-256`，匹配则直接从断点续传，上传若检测到本地源文件已修改则以 `checksum_mismatch` 拒绝错拼（可传 `--no-resume` 重传）；全部传输完成且完整流式 `SHA-256` 一致后原子替换为目标文件；
- **目录递归传输（`-R|--recursive`）与 Tar Slip 防护**：短选项为大写 `-R`（保留 `-r|--relay`）；发送端使用 `.NET` 内置 PAX Tar 流式打包（不产生全量临时 tar 文件），支持 `--exclude` glob 过滤（最多 64 条）与空目录保留；接收端强防 Tar Slip（拒绝绝对路径、Windows 盘符、NUL、`..`、`SymbolicLink`/`HardLink` 及父目录符号链接逃逸，强制条目数与 `maxFileSizeBytes` 上限）并以未压缩 Tar 流 `SHA-256` 端到端校验；
- **流式压缩（`-z|--compress`）**：压缩在 E2EE 加密之前执行；单文件自动跳过 `.zip`/`.gz`/`.tgz`/`.bz2`/`.xz`/`.zst`/`.7z`/`.nupkg`/`.jpg`/`.png`/`.mp4` 等已压缩后缀（`--compress-force` 可强制），启用 Gzip 时自动置 `resumeOffset = 0`，校验 `SHA-256` 始终对应未压缩原始内容；
- **默认覆盖保护**：无论单文件还是目录传输，目标文件已存在时默认返回 `file_exists`（退出码 `255`），须显式传 `--overwrite` 才允许替换；单文件模式传入目录未加 `-R` 时返回 `is_directory`；
- **进度展示**：TTY 终端向 `stderr` 节流刷新单行进度条（进度条、百分比、已传/总大小、速率、ETA、文件数及 `(gzip, E2EE)` 标识）；非 TTY 自动降级为无 ANSI 里程碑行；`--output json` 保持 `stdout` 单条纯净 JSON（含 `entryType`/`compression`/`filesTransferred`/`wireBytesTransferred`）；
- **Agent 策略与撤销**：`--policy-file` 与 `devicePolicies` 支持配置 `allowFileUpload`（默认 `true`）、`allowFileDownload`（默认 `true`）、`allowedTransferRoots`（未配置回退 `allowedCwds`，逐级解析符号链接防 `..`/symlink 逃逸）与 `maxFileSizeBytes`；在线执行 `dotrack mirror trust revoke` 会立即中断关联 `grantId` 的在途文件传输并记录至 `<DataDir>/mirror/audit.jsonl`。

## 9. 本地构建、双目标打包与跨语言测试

### 9.1 Go 中继测试与 5 平台构建

```bash
# 协议夹具（frames + device_auth + stage3 + unified_identity + join_code + file_transfer + file_transfer_ext + join_token）、Ed25519 握手与 API 签名、配对限流、并发/背压/重连/撤销/任务/文件流全量测试
cd relays/dotrack-plugin-mirror-relay
go vet ./...
go test -race -count=1 ./...

# 返回仓库根，构建 5 平台裸二进制 + checksums.txt（含自动校验）
cd ../..
bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
```

> 说明：在未安装 C 编译器（`gcc`）的 Windows 环境上，`-race` 可通过 Docker 运行：`docker run --rm -v "$(pwd):/src" -w /src/relays/dotrack-plugin-mirror-relay golang:1.25 go test -race -count=1 ./...`。

### 9.2 .NET 插件双目标构建、测试与打包（`net8.0` & `net10.0`）

若 `Dotrack.Sdk 0.0.2` 尚未推送至公有 NuGet.org，先从同级 `../dotrack` 仓库生成本地 feed：

```bash
bash ../dotrack/scripts/pack-release.sh --skip-tests --output ./artifacts/dotrack-feed
```

执行双目标构建、全量测试（含跨语言夹具、单元测试与真实跨进程 E2E）：

```bash
dotnet build Dotrack.Plugins.sln -c Release \
  -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"

dotnet test Dotrack.Plugins.sln -c Release --no-build
```

打包全部（或指定 `--plugin dotrack-plugin-mirror`）插件 `.nupkg`（自动识别 `./artifacts/dotrack-feed`，默认先跑单元测试并输出 SHA-256）：

```bash
bash scripts/pack-plugins.sh --output ./artifacts/packages

# 打包包含自包含 dotrack + defaults/config.json + bundled-plugins/ 的绿色便携包
bash scripts/build-bundle.sh --rid win-x64,linux-x64 --output ./artifacts/bundle-dist
```

使用 `--skip-tests` 可跳过测试直接打包，使用 `--plugin <name>` 可按项目名或 PackageId 过滤，使用 `--version <semver>` 可覆盖包版本号。
