# Dotrack Mirror 深度参考手册

本文件作为 `dotrack-mirror` skill 的深度查阅资料，覆盖 `0.2.4` 全平台标准版与 Lite 专版下载直链、完整退出码与错误码、被控端策略 JSON、配置与凭据边界，以及自建 Go 中继运维。

## 1. `0.2.4` 全平台便携包下载与安装通道

控制机与被控机使用同一份绿色便携包（内置 `Dotrack 0.0.3` 单文件宿主、`dotrack-plugin-mirror 0.2.4 [bundled]` 及 `defaults/config.json`，免 `.NET SDK` 与 `libicu`）。

- 公开直链基址（Cloudflare R2，永久有效）：`https://downloads.example.com/releases/dotrack/bundles/0.2.4/`
- GitHub Release 镜像：`https://github.com/leoninew/dotrack-plugins/releases/tag/dotrack-plugin-mirror-v0.2.4`

### 轻量专版（`lite`，`9.5–10.0 MiB`，仅保证内置 Mirror 插件）

| 平台 RID | 适用机器 | 文件名 | SHA-256 |
| --- | --- | --- | --- |
| `win-x64` | Windows 10/11、Server 2019+ x64 | `dotrack-plugin-mirror-lite-0.2.4-win-x64.zip` | `f040e640ba4d380ff090b8a708a717cd8ca03e553da558e08afdc57746a65940` |
| `win-arm64` | Windows 11 ARM64 | `dotrack-plugin-mirror-lite-0.2.4-win-arm64.zip` | `55626f5c9ba4712ceeec4b6b86b5cb9dcc403c448a9179afdbf846d868ea47ff` |
| `osx-arm64` | macOS Apple Silicon (`uname -m` = `arm64`) | `dotrack-plugin-mirror-lite-0.2.4-osx-arm64.tar.gz` | `c486c5c6c747c509b252782226cf0bbdb30dba233decc888565e27a723e20c34` |
| `osx-x64` | macOS Intel (`uname -m` = `x86_64`) | `dotrack-plugin-mirror-lite-0.2.4-osx-x64.tar.gz` | `96431e247ca2ad2810b082d72816cca9691487d88569faad04c8d7ba0b550a68` |
| `linux-x64` | Linux x86_64（免 `libicu`） | `dotrack-plugin-mirror-lite-0.2.4-linux-x64.tar.gz` | `8ebd4def5c397b8c98c7a2b7a09f11bdf2d2afe1fc057cf8e6522b382952c605` |
| `linux-arm64` | Linux ARM64（免 `libicu`） | `dotrack-plugin-mirror-lite-0.2.4-linux-arm64.tar.gz` | `4dfcea3ad047ab5a591517aa45c4664bfa5f16121a18976ad9e338cd1aed8a48` |

### 标准通用版（`bundle`，`30.8–32.8 MiB`，完整 BCL 兼容任意第三方插件）

| 平台 RID | 适用机器 | 文件名 | SHA-256 |
| --- | --- | --- | --- |
| `win-x64` | Windows 10/11、Server 2019+ x64 | `dotrack-plugin-mirror-bundle-0.2.4-win-x64.zip` | `8b2cb624f0d2a4200715941e8f631425b41b26d5b7aafa8b9178bffa021f2ad9` |
| `win-arm64` | Windows 11 ARM64 | `dotrack-plugin-mirror-bundle-0.2.4-win-arm64.zip` | `6aa56d77ba4ffab06a840cd4576bed5dae388e87252137c746e007ba8b1477b0` |
| `osx-arm64` | macOS Apple Silicon (`uname -m` = `arm64`) | `dotrack-plugin-mirror-bundle-0.2.4-osx-arm64.tar.gz` | `fb7fff421a1ac059e799ea2885b197a55d663294f7aa3f2776a6f487a5d6e832` |
| `osx-x64` | macOS Intel (`uname -m` = `x86_64`) | `dotrack-plugin-mirror-bundle-0.2.4-osx-x64.tar.gz` | `82d1fcdbe0a3cbdf5d8478c6b131f4dbfed2a781cec62eb43c6a2b26cf484bba` |
| `linux-x64` | Linux x86_64（免 `libicu`） | `dotrack-plugin-mirror-bundle-0.2.4-linux-x64.tar.gz` | `d453ee5f4624c903868c9b94a05bf8c317af9c72f87484ea0f6d02ed5946bb5a` |
| `linux-arm64` | Linux ARM64（免 `libicu`） | `dotrack-plugin-mirror-bundle-0.2.4-linux-arm64.tar.gz` | `073f61f0d942f10bb4993aaa428f9a836e4d1f1781294bfbf609e4bc2d07f631` |
| `checksums.txt` | 全 12 归档统一校验清单 | `checksums.txt` | `2c7d95bc9ddd0e2e72050698c00475ab061b77ccaa8e79e90fedc87cbd1723ab` |

> 浏览器下载 macOS 压缩包如遇 Gatekeeper 拦截，在解压目录执行 `xattr -dr com.apple.quarantine .`。
> 同 ID 旧版用户安装被更高版本 `[bundled]` 自动接管；若需清理用户安装版可执行 `dotrack plugin uninstall dotrack-plugin-mirror`。

## 2. 退出码与 `[mirror:<errorCode>]` 契约

### 退出码

| 退出码 | 含义 | 说明 |
| --- | --- | --- |
| `0–255` | 远端进程退出码 | `exec` 收到 `EXEC_EXIT` 后原样透传（钳位 `0–255`） |
| `2` | 本地用法/参数错误 | 缺少 `--target` 或 `--` 后命令、互斥选项冲突、非法 `--env`/`--timeout`/`--chunk-size`/`--window-size` |
| `124` | 远端执行超时 | 超过 `min(--timeout, agent --max-timeout)`，A 端终止整棵子进程树，`timedOut: true` |
| `127` | 远端命令未找到 | 远端可执行文件不存在 |
| `130` | 本地 `Ctrl+C` 中断 | `exec` 发送 `EXEC_SIGNAL(SIGINT)`（3s 宽限）；`push`/`pull` 保留 `.part` 便于续传 |
| `255` | 传输/鉴权/策略/加密/文件/任务错误 | `stderr` 输出 `[mirror:<errorCode>] <message>`，`--output json` 中 `transportOk: false` |

### 常见错误码补充

- 身份与配对：`join_code_invalid`、`pairing_expired`、`agent_identity_mismatch`、`device_not_trusted`、`device_revoked`（任一端已解除绑定，可 `hosts remove` 清理或用新 `dmj1_...` `--force-pair`）、`invalid_device_auth`、`auth_failed`（同名 `AgentId` 已被其他公钥占用，改 `-a <新ID>` 或中继侧 `agent rotate`）。
- 加密与策略：`e2ee_required`（被控端启用 `--require-e2ee`）、`e2ee_handshake_failed`（签名或钉扎公钥不符）、`policy_denied`（详见被控端 `audit.jsonl` 的 `policyReason`）。
- 文件与作业：`file_not_found`、`file_exists`、`is_directory`、`path_denied`、`file_too_large`、`insufficient_space`、`checksum_mismatch`、`transfer_aborted`、`transfer_timeout`、`job_not_found`。
- 基础设施：`relay_unreachable`、`agent_offline`、`service_install_failed`、`service_start_failed`、`secret_store_error`。

## 3. 被控端策略文件与安全规则

通过 `dotrack mirror up --policy-file <path>` 加载 JSON 策略（CLI 选项 `--allow`/`--deny`/`--allow-cwd`/`--no-shell`/`--allow-env`/`--expose`/`--require-e2ee` 会合并覆盖策略文件）：

```json
{
  "allowShell": false,
  "allowedCommands": ["git", "dotnet", "docker"],
  "deniedCommands": ["rm", "shutdown"],
  "allowedCwds": ["/workspace", "/srv/builds"],
  "allowedEnvKeys": ["LC_ALL", "DOTNET_CLI_TELEMETRY_OPTOUT"],
  "exposeTools": ["git", "dotnet", "docker"],
  "requireE2ee": false,
  "allowFileUpload": true,
  "allowFileDownload": true,
  "allowedTransferRoots": ["/workspace"],
  "maxFileSizeBytes": 1073741824,
  "devicePolicies": {
    "ci-readonly-a3f9c2": {
      "allowShell": false,
      "allowedCommands": ["git"],
      "allowedCwds": ["/workspace"],
      "allowFileUpload": false,
      "requireE2ee": true
    }
  }
}
```

- `allowlist` 模式下未显式配置 `allowShell` 时默认 `false`；同时自动拦截高危注入环境变量（`PATH`、`PATHEXT`、`LD_PRELOAD`、`LD_LIBRARY_PATH`、`LD_AUDIT`、`DYLD_INSERT_LIBRARIES`、`DYLD_LIBRARY_PATH`、`DYLD_FRAMEWORK_PATH`、`NODE_OPTIONS`、`PYTHONSTARTUP`、`PYTHONPATH`、`PYTHONHOME`、`DOTNET_STARTUP_HOOKS`、`COMPLUS_StartupHooks`、`CORECLR_PROFILER`、`CORECLR_PROFILER_PATH`、`BASH_ENV`、`ENV`、`IFS`、`GIT_SSH_COMMAND`、`GIT_EXEC_PATH`、`PERL5OPT`、`RUBYOPT`、`JAVA_TOOL_OPTIONS`），除非显式列入 `allowedEnvKeys`。
- `allowedTransferRoots` 未配置时回退至 `allowedCwds`，并逐级解析符号链接防止 `..` 或 symlink 逃逸。

## 4. 配置优先级、凭据与本地文件清册

### 非机密配置优先级（高 → 低）

1. CLI 选项（`-r`、`-t`、`--workdir` 等）
2. 环境变量（`DOTRACK_MIRROR__RELAYURL`、`DOTRACK_MIRROR__DEFAULTTARGET`、`DOTRACK_MIRROR__AGENTID`、`DOTRACK_MIRROR__ALLOWCLEARTEXTSECRETFALLBACK`）
3. 已配对目标清册（`<DataDir>/mirror/paired-targets.json`，逐主机独立 `relayUrl` 与钉扎公钥）
4. 插件 Profile（`<DataDir>/mirror/profiles/<profile>.json`）
5. 宿主 `IConfiguration`（用户 `config.json` > 便携包 `<AppDir>/defaults/config.json`）
6. 代码默认值

### 凭据托管（`ISecretStore`，scope `dotrack.mirror`）

- `device-private-key`：仅存 `ISecretStore`（Windows DPAPI / macOS Keychain 按 `DOTRACK_HOME` 哈希隔离 / Linux 无头 `0600` 文件）。
- `device-grant-token:<agentId>`：10 分钟短期 `mdt_` 令牌缓存，自动静默续期，撤销或移除主机时自动清理。
- `relay-api-token`（环境变量 `DOTRACK_MIRROR_RELAY_API_TOKEN`）：仅用于 `targets`/`capabilities` 的可选中继管理令牌，管理命令为 `dotrack mirror auth <set|show|clear>`（未配置且本机已注册为活跃 Agent 时自动改用 Ed25519 请求头自签名）。

### 默认数据与配置目录（可用 `DOTRACK_HOME` 统一重定向）

| 平台 | `<DataDir>` | `<ConfigDir>` |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%/dotrack/data` | `%APPDATA%/dotrack` |
| Linux | `~/.local/share/dotrack` | `~/.config/dotrack` |
| macOS | `~/Library/Application Support/dotrack` | `~/Library/Application Support/dotrack` |

`<DataDir>/mirror/` 下核心文件：`device.json`（公开身份）、`profiles/<profile>.json`、`paired-targets.json`（控制机多机清册）、`aliases.json`、`trusted-devices.json`（被控机信任表）、`join-codes.json`（`0600` 待用接入码）、`runtime-state.json`（实时状态、`processStartTimeUtc`/`instanceNonce`/`hostingMode` 与活跃流）、`control-commands.json`（控制面指令队列）、`audit.jsonl`（`0600` 审计日志，零机密）、`logs/agent-<profile>.log`。

### 标识符约束

- `deviceId`：`^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$`（默认 `<hostname-slug>-<6hex>`，如 `leon-mbp-a3f9c2`；纯非 ASCII 主机名回退 `host-<6hex>`）
- `agentId`：`^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`（未显式指定 `-a|--agent-id` 时默认复用本机 `deviceId`）
- `alias`：`^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`

## 5. 自建 Go 中继运维速查（`dotrack-plugin-mirror-relay`）

`dotrack-plugin-mirror-relay serve` 强制互斥三选一部署模式（未选或多选拒绝启动）：

| 模式 | 适用场景 | 必需参数 |
| --- | --- | --- |
| `direct_tls` | 公网直连终止 TLS | `--tls-cert <pem> --tls-key <pem>` |
| `trusted_proxy` | Nginx / Caddy / Traefik 反代终止 TLS（推荐） | `--trusted-proxy --public-origin https://...`（推荐配 `--trusted-proxy-cidrs`） |
| `http` | 仅本机/局域网测试 | `--allow-insecure-http` |

```bash
# 本地明文快速起中继（自动按需下载并 SHA-256 校验，离线可加 --binary）
dotrack mirror relay start --listen 127.0.0.1:8080 --allow-insecure-http
dotrack mirror relay status -r http://127.0.0.1:8080

# 生产反代模式示例（关闭 TOFU 自动注册并启用严格白名单）
dotrack-plugin-mirror-relay serve \
  --listen 127.0.0.1:8443 \
  --trusted-proxy \
  --public-origin https://relay.example.com \
  --trusted-proxy-cidrs 127.0.0.1,10.0.0.0/8 \
  --agents-file /var/lib/dotrack-plugin-mirror-relay/agents.json \
  --auto-register=false

# agents.json Schema v2 节点公钥运维（仅存 Ed25519 公钥与指纹）
dotrack-plugin-mirror-relay agent list --agents-file ./agents.json --json
dotrack-plugin-mirror-relay agent add --agents-file ./agents.json --id <agentId> --device-id <devId> --public-key <pubKey>
dotrack-plugin-mirror-relay agent rotate --agents-file ./agents.json --id <agentId> --device-id <devId> --public-key <newPubKey>
dotrack-plugin-mirror-relay agent revoke --agents-file ./agents.json --id <agentId>
```

> 反向代理必须透传 WebSocket 升级头（`Upgrade`/`Connection`）、设置 `X-Forwarded-Proto: https`、关闭响应缓冲（Nginx `proxy_buffering off` / Caddy `flush_interval -1`）并调大读写超时。
