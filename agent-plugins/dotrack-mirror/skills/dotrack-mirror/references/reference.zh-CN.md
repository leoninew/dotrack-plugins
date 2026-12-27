[English](reference.md) | 简体中文

# Dotrack Mirror 深度参考手册

本文件作为 `dotrack-mirror` skill 的深度查阅资料，覆盖全平台压缩包与 `.nupkg` 下载通道、完整退出码与错误码、被控端策略 JSON、配置与凭据边界，以及自建 Go 中继运维。

## 1. 全平台下载与安装通道

控制机与被控机使用同一份内置 `dotrack` 的压缩包（约 `9.5–10.0 MiB`，含自包含 `dotrack` 宿主、`dotrack-plugin-mirror [bundled]` 及预置 `allowCleartextSecretFallback: true` 的 `defaults/config.json`，免 `.NET SDK` 与 `libicu`）。各平台归档统一命名为 `dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}`，GitHub Release 同页同步附带 `dotrack-plugin-mirror.<ver>.nupkg`（供已有 `dotrack` 宿主离线安装）与 `checksums.txt`。

- **GitHub Releases**：<https://github.com/leoninew/dotrack-plugins/releases>
- **NuGet.org**：<https://www.nuget.org/packages/dotrack-plugin-mirror>

支持的 6 个平台 RID：
- `win-x64`（`dotrack-plugin-mirror-<ver>-win-x64.zip`）
- `win-arm64`（`dotrack-plugin-mirror-<ver>-win-arm64.zip`）
- `osx-arm64`（`dotrack-plugin-mirror-<ver>-osx-arm64.tar.gz`）
- `osx-x64`（`dotrack-plugin-mirror-<ver>-osx-x64.tar.gz`）
- `linux-x64`（`dotrack-plugin-mirror-<ver>-linux-x64.tar.gz`）
- `linux-arm64`（`dotrack-plugin-mirror-<ver>-linux-arm64.tar.gz`）

> - 浏览器下载 macOS 压缩包如遇 Gatekeeper 拦截，在解压目录执行 `xattr -dr com.apple.quarantine .`。
> - 被控机首次使用前配置中继地址一次：`dotrack config set mirror:relayUrl https://<your-relay> --base`（或在首次 `mirror up` 传 `-r https://<your-relay>`）。

## 2. 退出码与 `[mirror:<errorCode>]` 契约

### 退出码

| 退出码 | 含义 | 说明 |
| --- | --- | --- |
| `0–255` | 远端进程退出码 | `exec` 收到 `EXEC_EXIT` 后原样透传（钳位 `0–255`） |
| `2` | 本地用法/参数错误 | 未配置中继地址、缺少 `--target` 或 `--` 后命令、互斥选项冲突、非法 `--env`/`--timeout`/`--chunk-size`/`--window-size` |
| `124` | 远端执行超时 | 超过 `min(--timeout, agent --max-timeout)`，被控端终止整棵子进程树，`timedOut: true` |
| `127` | 远端命令未找到 | 远端可执行文件不存在 |
| `130` | 本地 `Ctrl+C` 中断 | `exec` 发送 `EXEC_SIGNAL(SIGINT)`（3s 宽限）；`push`/`pull` 保留 `.part` 便于续传 |
| `255` | 传输/鉴权/策略/加密/文件/任务错误 | `stderr` 输出 `[mirror:<errorCode>] <message>`，`--output json` 中 `transportOk: false` |

### 常见错误码补充

- 身份与配对：`join_code_invalid`、`pairing_expired`、`agent_identity_mismatch`、`device_not_trusted`、`device_revoked`、`invalid_device_auth`、`auth_failed`。
- 加密与策略：`e2ee_required`、`e2ee_handshake_failed`、`policy_denied`（详见被控端 `audit.jsonl` 的 `policyReason`）。
- 文件与作业：`file_not_found`、`file_exists`、`is_directory`、`path_denied`、`file_too_large`、`insufficient_space`、`checksum_mismatch`、`transfer_aborted`、`transfer_timeout`、`job_not_found`。
- 基础设施：`relay_unreachable`、`agent_offline`、`service_install_failed`、`service_start_failed`、`secret_store_error`。
- 本机与远端自升级：`update_source_invalid`、`update_version_invalid`、`unsupported_platform`、`download_failed`、`checksum_not_found`、`invalid_checksum_manifest`、`archive_invalid`、`update_precheck_failed`、`foreground_agent_running`、`linked_plugin_blocked`、`update_rollback_failed`、`update_failed`、`update_verify_timeout`。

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
- `EXEC_OPEN.Cwd` 与 `FILE_OPEN.RemotePath` 均在规范化、符号链接解析与策略边界校验之前展开 `~`、`~/`、`~\`（不展开 `~otheruser`）。
- 启用 `--workspace-only` 或 `mirror:restrictToWorkspace=true` 时，自动将 `allowedCwds`（及默认 `allowedTransferRoots`）锁定在工作区内；基线或 `devicePolicies` 含越界路径时抛用法错误（退出码 `2`），空的 per-device 数组会归一化为 `null` 防止覆盖基线绕过沙箱。

## 4. 配置优先级、凭据与本地文件清册

### 非机密配置优先级（高 → 低）

1. CLI 选项（`-r`、`-t`、`--workdir` 等）
2. 环境变量（`DOTRACK_MIRROR__RELAYURL`、`DOTRACK_MIRROR__DEFAULTTARGET`、`DOTRACK_MIRROR__AGENTID`、`DOTRACK_MIRROR__WORKDIR`、`DOTRACK_MIRROR__RESTRICTTOWORKSPACE`、`DOTRACK_MIRROR__ALLOWCLEARTEXTSECRETFALLBACK`、`DOTRACK_MIRROR__UPDATEBASEURL`）
3. 已配对目标清册（`<DataDir>/mirror/paired-targets.json`，逐主机独立 `relayUrl` 与钉扎公钥）
4. 插件 Profile（`<DataDir>/mirror/profiles/<profile>.json`，含 `workDir`、`restrictToWorkspace`）
5. 宿主 `IConfiguration`（用户 `config.json` > 压缩包 `<AppDir>/defaults/config.json`，含 `mirror:workDir`、`mirror:restrictToWorkspace`）
6. 代码默认值（无硬编码默认中继地址；默认工作区 `~/.dotrack/workspace`，默认 `restrictToWorkspace=false`）

### 凭据托管（`ISecretStore`，scope `dotrack.mirror`）

- `device-private-key`：仅存 `ISecretStore`（Windows DPAPI / macOS Keychain 按 `DOTRACK_HOME` 哈希隔离 / Linux 无头 `0600` 文件）。
- `device-grant-token:<agentId>`：10 分钟短期 `mdt_` 令牌缓存，自动静默续期，撤销或移除主机时自动清理。
- `relay-api-token`（环境变量 `DOTRACK_MIRROR_RELAY_API_TOKEN`）：仅用于 `targets`/`capabilities` 的可选中继管理令牌，管理命令为 `dotrack mirror auth <set|show|clear>`。

### 默认数据与配置目录（可用 `DOTRACK_HOME` 统一重定向）

| 平台 | `<DataDir>` | `<ConfigDir>` |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%/dotrack/data` | `%LOCALAPPDATA%/dotrack/config` |
| Linux | `~/.local/share/dotrack` | `~/.config/dotrack` |
| macOS | `~/Library/Application Support/dotrack/data` | `~/Library/Application Support/dotrack/config` |

`<DataDir>/mirror/` 下核心文件：`device.json`、`profiles/<profile>.json`、`paired-targets.json`、`aliases.json`、`trusted-devices.json`、`join-codes.json`（`0600`）、`runtime-state.json`、`control-commands.json`、`update-state.json`、`audit.jsonl`（`0600`）、`logs/agent-<profile>.log`、`logs/update-<updateId>.log`。
默认业务工作区：`~/.dotrack/workspace`（与 `<ConfigDir>` / `<DataDir>` 物理隔离；配置重叠时向 `stderr` 输出 `[mirror:workspace_overlap]` 告警）。

### 标识符约束

- `deviceId`：`^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$`（默认 `<hostname-slug>-<6hex>`；纯非 ASCII 主机名回退 `host-<6hex>`）
- `agentId`：`^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`（省略 `-a` 时默认复用本机 `deviceId`）
- `alias`：`^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`

## 5. 自建 Go 中继运维速查（`dotrack-plugin-mirror-relay`）

`dotrack-plugin-mirror-relay serve` 强制互斥三选一部署模式（未选或多选拒绝启动）：

| 模式 | 适用场景 | 必需参数 |
| --- | --- | --- |
| `direct_tls` | 公网直连终止 TLS | `--tls-cert <pem> --tls-key <pem>` |
| `trusted_proxy` | Nginx / Caddy / Traefik 反代终止 TLS（推荐） | `--trusted-proxy --public-origin https://...`（推荐配 `--trusted-proxy-cidrs`） |
| `http` | 仅本机/局域网测试 | `--allow-insecure-http` |

```bash
# 本地明文快速起中继
dotrack-plugin-mirror-relay serve --listen 127.0.0.1:8080 --allow-insecure-http --agents-file ./agents.json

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
