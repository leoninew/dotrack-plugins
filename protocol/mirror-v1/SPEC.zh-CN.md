[English](SPEC.md) | 简体中文

# Mirror Protocol v1 Specification (`mirror-v1`)

最后修改时间: 2026-12-22

本规范是 `dotrack-plugins` 中 Go 中继（`relays/dotrack-plugin-mirror-relay`）与 .NET 插件（`plugins/Dotrack.Plugin.Mirror`，NuGet 包 `dotrack-plugin-mirror`）共同遵守的**跨语言权威线协议契约**。所有常量、帧头编码、载荷结构与边界样本同步固化在 [fixtures/frames.json](fixtures/frames.json)，双方测试套件必须同时读取同一夹具完成双向编解码核验。

相关文档：[Dotrack Mirror 使用手册](../../docs/usage/zh-CN/dotrack-plugin-mirror/快速开始.md) · [自建 Go 中继指南](../../docs/usage/zh-CN/dotrack-plugin-mirror/中继部署.md)

## 1. 传输与二进制帧格式

所有 `mirror-v1` 帧均通过 WebSocket `BinaryMessage` 承载。每条 WebSocket 二进制消息恰好包含一个完整帧：

```text
 0       1       2       3       4       5       6       7       8...
+-------+-------+-------+-------+-------+-------+-------+-------+-----------+
| Ver=1 | Type  |           StreamID (uint32 BE)        | Flags | Payload.. |
+-------+-------+-------+-------+-------+-------+-------+-------+-----------+
  1 byte  1 byte                4 bytes                  2 bytes  0..N bytes
```

- `Version`（`uint8`）：固定为 `1`。解码器收到非 `1` 版本必须拒绝（`unsupported_version`）。
- `Type`（`uint8`）：见第 3 节帧类型表。解码器收到未定义类型必须拒绝（`unknown_frame_type`）。
- `StreamID`（`uint32`，大端序）：
  - `0`：会话级控制信道（鉴权、心跳、端到端探针）；
  - `>= 1`：单次命令执行流 ID。在 `/tunnel/v1` 上由中继在会话内单调分配唯一非零 `StreamID`；在 `/exec/v1` 上调用端固定使用 `StreamID = 1`，中继负责双向改写映射。
- `Flags`（`uint16`，大端序，位掩码）：
  - `0x0000`（`FlagNone`）：无标志；
  - `0x0001`（`FlagFin`）：该方向/该消息为终结帧（例如 `STDIN_DATA` 带 `FlagFin` 表示标准输入 EOF；`STDOUT_DATA`/`STDERR_DATA` 带 `FlagFin` 表示对应通道 EOF；`EXEC_EXIT`/`STREAM_RESET` 始终带 `FlagFin`）；
  - `0x0002`（`FlagBinary`）：标记 `Payload` 为原始不透明字节流（用于 `STDIN_DATA`、`STDOUT_DATA`、`STDERR_DATA`）；
  - `0x0004`（`FlagEncrypted`）：阶段 3 端到端加密标志，标记 `STDIN_DATA`/`STDOUT_DATA`/`STDERR_DATA` 的 `Payload` 已按第 9.2 节 X25519 + HKDF-SHA256 + AES-256-GCM 规范加密封装（中继必须盲透传 `Flags` 与 `Payload`）。
- 长度不足 8 字节的帧必须被解码器拒绝（`frame_too_short`）。

## 2. 协议常量与限额

| 常量名 | 值 | 说明 |
| --- | --- | --- |
| `Version` | `1` | 协议主版本 |
| `HeaderSizeBytes` | `8` | 固定大端帧头字节数 |
| `MaxChunkBytes` | `65536` | 单帧数据载荷最大字节数（64 KiB） |
| `StreamWindowBytes` | `524288` | 单流每方向初始滑动窗口（512 KiB） |
| `WindowReplenishThresholdBytes` | `262144` | 累计消费达到阈值（256 KiB）立即回发 `STREAM_WINDOW` |
| `MaxConcurrentStreams` | `64` | 单条中继隧道默认最大并发执行流数 |
| `MaxWSMessageSize` | `1048576` | 单条 WebSocket 消息最大字节数（1 MiB） |
| `HeartbeatIntervalSeconds` | `20` | 隧道心跳周期（秒） |
| `HeartbeatTimeoutSeconds` | `10` | 心跳等待基准超时（秒）；活跃入站帧可触发有界宽限，写超时按 `3 * HeartbeatTimeout` 放宽 |

## 3. 帧类型表

| 数值 | 名称 | JSON 键名 | StreamID | 默认方向 | 优先级队列 | 载荷类型 |
| --- | --- | --- | --- | --- | --- | --- |
| `1` | `AUTH_HELLO` | `authHello` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `2` | `AUTH_OK` | `authOk` | `0` | Relay → Agent | Control | UTF-8 JSON |
| `3` | `AUTH_ERROR` | `authError` | `0` | Relay → Peer | Control | UTF-8 JSON |
| `4` | `PING` | `ping` | `0` | 双向 | Control | 原始字节或 JSON |
| `5` | `PONG` | `pong` | `0` | 双向 | Control | 原样回显或 JSON |
| `6` | `AUTH_CHALLENGE` | `authChallenge` | `0` | Relay → Agent | Control | UTF-8 JSON |
| `7` | `AUTH_RESPONSE` | `authResponse` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `8` | `GRANT_SELF_REVOKE` | `grantSelfRevoke` | `0` | Relay → Agent | Control | UTF-8 JSON |
| `9` | `GRANT_SELF_REVOKE_RESULT` | `grantSelfRevokeResult` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `10` | `PAIR_REQUEST` | `pairRequest` | `0` | Relay → Agent | Control | UTF-8 JSON |
| `11` | `PAIR_DECISION` | `pairDecision` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `12` | `GRANT_REVOKED` | `grantRevoked` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `13` | `GRANT_REVOKED_ACK` | `grantRevokedAck` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `14` | `DEVICE_AUTH_CHALLENGE` | `deviceAuthChallenge` | `0` | Relay → Agent | Control | UTF-8 JSON |
| `15` | `DEVICE_AUTH_CHALLENGE_RESULT` | `deviceAuthChallengeResult` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `16` | `DEVICE_AUTH_EXCHANGE` | `deviceAuthExchange` | `0` | Relay → Agent | Control | UTF-8 JSON |
| `17` | `DEVICE_AUTH_EXCHANGE_RESULT` | `deviceAuthExchangeResult` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `18` | `JOB_CONTROL` | `jobControl` | `0` | Relay → Agent | Control | UTF-8 JSON |
| `19` | `JOB_CONTROL_RESULT` | `jobControlResult` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `20` | `EXEC_OPEN` | `execOpen` | `>= 1` | Caller → Relay → Agent | Data | UTF-8 JSON |
| `21` | `EXEC_STARTED` | `execStarted` | `>= 1` | Agent → Relay → Caller | Data | UTF-8 JSON |
| `22` | `STDIN_DATA` | `stdinData` | `>= 1` | Caller → Relay → Agent | Data | 原始二进制字节 |
| `23` | `STDOUT_DATA` | `stdoutData` | `>= 1` | Agent → Relay → Caller | Data | 原始二进制字节 |
| `24` | `STDERR_DATA` | `stderrData` | `>= 1` | Agent → Relay → Caller | Data | 原始二进制字节 |
| `25` | `EXEC_SIGNAL` | `execSignal` | `>= 1` | Caller → Relay → Agent | Control | UTF-8 JSON |
| `26` | `EXEC_EXIT` | `execExit` | `>= 1` | Agent → Relay → Caller | Data | UTF-8 JSON |
| `30` | `FILE_OPEN` | `fileOpen` | `>= 1` | Caller → Relay → Agent | Data | UTF-8 JSON |
| `31` | `FILE_READY` | `fileReady` | `>= 1` | Agent → Relay → Caller | Data | UTF-8 JSON |
| `32` | `FILE_CHUNK` | `fileChunk` | `>= 1` | 双向（按方向） | Data | 原始二进制字节 |
| `33` | `FILE_DONE` | `fileDone` | `>= 1` | 双向（终结附 `FlagFin`） | Data | UTF-8 JSON |
| `40` | `STREAM_WINDOW` | `streamWindow` | `>= 1` | 双向 | Control | UTF-8 JSON |
| `41` | `STREAM_RESET` | `streamReset` | `>= 0` | 双向 | Control | UTF-8 JSON |

**队列抢占规则**：发送器维护 `controlCh`（高优先级）与 `dataCh`（数据队列）。所有 `StreamID == 0` 帧（`AUTH_*`、`PING`/`PONG`、`PAIR_*`、`GRANT_REVOKED*`、`GRANT_SELF_REVOKE*`、`DEVICE_AUTH_*`、`JOB_CONTROL*`）以及 `EXEC_SIGNAL`、`STREAM_WINDOW`、`STREAM_RESET` 严格抢占数据帧发送，防止高吞吐输出阻塞心跳、配对/鉴权/自撤销 RPC、撤销通知、中断或流控补窗；`EXEC_OPEN`、`EXEC_STARTED`、`STDIN_DATA`、`STDOUT_DATA`、`STDERR_DATA`、`EXEC_EXIT` 与 `FILE_OPEN`、`FILE_READY`、`FILE_CHUNK`、`FILE_DONE` 按 FIFO 走数据队列以保证单流生命周期与数据顺序不被打乱。

## 4. 载荷 JSON 契约

所有 JSON 键均采用 `camelCase`。未知字段应被前向兼容忽略。

### 4.1 `AUTH_HELLO`（type=1, streamId=0, flags=FlagFin）

```json
{
  "agentId": "build-linux-01",
  "deviceId": "dev-agent0123456789ab",
  "keyAlgorithm": "ed25519",
  "publicKey": "PUAXw-hDiVqStwqnTRt-vJyYLM8uxJaMwM1V8Sr0Zgw",
  "os": "linux",
  "arch": "amd64",
  "hostname": "dev-box",
  "workDir": "/workspace",
  "agentVersion": "0.1.0",
  "protocolVersion": 1
}
```

- 统一使用本机持久化 Ed25519 设备身份认证（不兼容历史对称 `agentSecret`）：`deviceId` 须符合 `clientDeviceId` 正则、`keyAlgorithm` 固定为 `"ed25519"`、`publicKey` 为 32 字节 raw 公钥的无填充 `base64url` 编码（43 字符）。

### 4.1.1 `AUTH_CHALLENGE`（type=6, streamId=0, flags=FlagFin）

```json
{
  "challengeId": "tchl_0123456789abcdef01234567",
  "nonce": "tunnel_nonce_fixture_0123456789abcdef012345",
  "expiresAt": "2026-12-17T09:15:30Z"
}
```

### 4.1.2 `AUTH_RESPONSE`（type=7, streamId=0, flags=FlagFin）

```json
{
  "challengeId": "tchl_0123456789abcdef01234567",
  "signature": "<64B raw Ed25519 signature base64url (86 chars)>"
}
```

### 4.2 `AUTH_OK`（type=2, streamId=0, flags=FlagFin）

```json
{
  "agentId": "build-linux-01",
  "deviceId": "dev-agent0123456789ab",
  "fingerprint": "39f713d0a644253f",
  "generation": 1,
  "heartbeatIntervalSec": 20,
  "heartbeatTimeoutSec": 10,
  "streamWindowBytes": 524288,
  "maxChunkBytes": 65536
}
```

### 4.3 `AUTH_ERROR`（type=3, streamId=0, flags=FlagFin）

```json
{
  "code": "auth_failed",
  "message": "Invalid agent credentials"
}
```

### 4.4 `EXEC_OPEN`（type=20, streamId>=1, flags=FlagNone）

```json
{
  "agentId": "build-linux-01",
  "requestId": "req_01",
  "clientDeviceId": "dev-9f8e7d6c5b4a3210",
  "deviceAuthToken": "mdt_example_bound_token",
  "argv": ["git", "status", "--short"],
  "shell": false,
  "cwd": "/workspace",
  "env": {
    "LC_ALL": "C.UTF-8"
  },
  "timeoutSec": 60,
  "hasStdin": true
}
```

- `clientDeviceId` / `deviceAuthToken`（阶段 2 零信任设备鉴权）：中继**严禁**校验、记录日志或落盘 `deviceAuthToken`，仅透传给目标 Agent A 本地验证。
- `callerToken`（**历史预留/已废弃，现行客户端不发送**）：阶段 1 兼容字段仅出于跨版本线格式兼容保留在 Go/.NET JSON 结构体与 `fixtures/frames.json` 历史样本中；现行 `dotrack-plugin-mirror` 已移除 `callerToken` 鉴权路径，中继仍**严禁**校验、记录日志或落盘该字段。
- `argv`：必填非空字符串数组。`shell == false` 时 `argv[0]` 直接作为可执行文件、`argv[1..]` 作为参数列表（不经 shell 解释）；`shell == true` 时在 Windows 上通过 `cmd.exe /c`、在 Unix 上通过 `/bin/sh -c` 执行（当 `argv.length == 1` 时原样传入 `argv[0]`；当 `argv.length > 1` 时 Unix 传 `/bin/sh -c 'exec "$@"' _ <argv...>`，Windows 以标准空格安全拼接参数调用 `cmd.exe /c`）。
- `cwd`（可选）、`env`（可选追加环境变量映射）、`timeoutSec`（`<= 0` 表示使用 Agent 默认最大超时）。
- `hasStdin`：若为 `false`，Agent 启动子进程后立即关闭其标准输入，避免等待 stdin 挂起。

### 4.5 `EXEC_STARTED`（type=21, streamId>=1, flags=FlagNone）

```json
{
  "requestId": "req_01",
  "pid": 12345,
  "startedAt": "2026-12-17T05:00:00Z",
  "grantId": "grt_0123456789abcdef"
}
```

- `grantId`（可选）：当本次执行经由阶段 2 设备授权通过时由 Agent A 填入；中继将 `grantId` 绑定至该 `StreamHandle`，在后续收到 `GRANT_REVOKED` 时可按 `grantId` 即时中止全部关联在途执行流。

### 4.6 `STDIN_DATA` / `STDOUT_DATA` / `STDERR_DATA`（type=22/23/24）

- `Flags` 含 `FlagBinary`（`0x0002`），该通道结束时附加 `FlagFin`（`0x0003`）。
- `Payload` 为 `0..MaxChunkBytes` 原始任意字节（支持 NUL `0x00` 与非 UTF-8 二进制序列无损透传）。

### 4.7 `EXEC_SIGNAL`（type=25, streamId>=1, flags=FlagNone）

```json
{
  "signal": "SIGINT"
}
```

合法 `signal` 值：`"SIGINT"`、`"SIGTERM"`、`"SIGKILL"`。

### 4.8 `EXEC_EXIT`（type=26, streamId>=1, flags=FlagFin）

```json
{
  "requestId": "req_01",
  "exitCode": 0,
  "timedOut": false,
  "cancelled": false,
  "durationMs": 42
}
```

Agent 必须将子进程全部 `STDOUT_DATA` 与 `STDERR_DATA` 发送完毕后再发送 `EXEC_EXIT`。当子进程可执行文件不存在时，Agent 向 `STDERR_DATA` 写入错误诊断并发送 `EXEC_EXIT`（`exitCode: 127`）。

### 4.9 `STREAM_WINDOW`（type=40, streamId>=1, flags=FlagNone）

```json
{
  "deltaBytes": 262144
}
```

### 4.10 `STREAM_RESET`（type=41, streamId>=0, flags=FlagFin）

```json
{
  "code": "agent_offline",
  "reason": "Target agent is not connected"
}
```

## 5. 标识符、错误码与退出码契约

- **`agentId` 正则**：`^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`（2–64 字符，字母/数字开头，允许 `.`、`_`、`-`；缺省复用本机 `deviceId`）。
- **`clientDeviceId` 正则**：`^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$`（4–64 字符，默认生成可读唯一的 `<hostname-slug>-<6位小写hex>`，纯非 ASCII 主机名回退 `host-<6位小写hex>`）。
- **标准错误码**：
  - 阶段 1 基础码：`auth_failed`、`caller_auth_failed`（历史预留/已废弃，现行客户端统一使用 Ed25519 设备鉴权）、`agent_offline`、`invalid_agent_id`、`invalid_request`、`max_streams_reached`、`exec_start_failed`、`stream_overflow`、`tunnel_disconnected`、`unauthorized`、`internal_error`
  - 阶段 2 设备鉴权码：`device_not_trusted`、`device_revoked`、`invalid_device_auth`、`invalid_device_signature`、`challenge_expired`、`device_token_expired`、`pairing_expired`、`pairing_rejected`、`pairing_rate_limited`
  - 阶段 3 策略/加密/任务码：`policy_denied`、`e2ee_required`、`e2ee_handshake_failed`、`job_not_found`
  - 一次性接入码扩展：`join_code_invalid`
  - 文件传输扩展（阶段 5 一期）：`file_not_found`、`file_exists`、`is_directory`、`path_denied`、`file_too_large`、`insufficient_space`、`checksum_mismatch`、`transfer_aborted`、`transfer_timeout`
- **B 端 `dotrack mirror exec` 进程退出码**：
  - 远端命令正常结束：原样透传远端 `exitCode`（`0–255`）；
  - 传输层/鉴权/离线/断连/超时异常：`255`（同时在 `stderr` 输出 `[mirror:<errorCode>] <message>`，`--output json` 中 `transportOk: false`）；
  - 本地命令行参数校验错误：`2`；
  - 本地 `Ctrl+C` 中断且宽限期内未收到远端 `EXEC_EXIT`：`130`。

## 6. HTTP 与 WebSocket 端点契约

- `GET /healthz`：无需鉴权，返回 `200 OK` JSON：
  `{"status":"ok","mode":"direct_tls|trusted_proxy|http","version":"...","onlineAgents":1}`。
- `GET /v1/agents` 与 `GET /v1/agents/{agentId}`：**必须鉴权**，支持两种方式（任一通过即可；失败返回 `401` JSON `{"code":"unauthorized","message":"..."}`）：
  1. `Authorization: Bearer <token>`（与中继 `--api-token` 常量时间 SHA-256 校验）；
  2. 已注册未撤销 Agent 设备的 Ed25519 请求签名头（见第 10.2 节：`X-Mirror-Agent-Id`、`X-Mirror-Device-Id`、`X-Mirror-Timestamp`、`X-Mirror-Signature`）。
  成功返回 `200 OK` JSON，其中 `AgentSnapshot` 包含 `deviceId` 与 `fingerprint` 字段。
- `GET /tunnel/v1`（WSS）：A 端出站长连隧道，统一采用 Ed25519 三步挑战-签名握手（不做对称 `agentSecret` 兼容）：
  1. Agent 发送 `AUTH_HELLO`（`1`）声明 `agentId`、`deviceId`、`keyAlgorithm="ed25519"`、`publicKey`；
  2. Relay 预校验合法性、撤销状态、已有公钥绑定与 `autoRegister`/`maxAgents` 后返回一次性 `AUTH_CHALLENGE`（`6`）；
  3. Agent 使用私钥对规范隧道认证原文签名并回发 `AUTH_RESPONSE`（`7`）；
  4. Relay 验签并在锁内原子完成认证或首次 TOFU 公钥绑定（`agents.json` schema v2），单调递增 `generation`、关闭旧连接 `4001` 并返回 `AUTH_OK`（`2`）；任一步失败返回 `AUTH_ERROR`（`3`）并关闭 WS `4401`。
- `GET /exec/v1`（WSS，可选查询参数 `?agent=<agentId>`）：
  - 首帧为 `EXEC_OPEN`（`streamId = 1`）：路由至目标在线 Agent 分配新隧道 `streamId` 并双向桥接所有流帧及 `STREAM_WINDOW`/`EXEC_SIGNAL`/`STREAM_RESET`；目标不可用时发 `STREAM_RESET` 并关闭。
  - 首帧为 `FILE_OPEN`（`streamId = 1`）：校验 `agentId` 与中继文件流并发配额后，复用同一套 `StreamHandle` 盲透传 `FILE_OPEN`/`FILE_READY`（绑定 `grantId` 支持在线 `GRANT_REVOKED` 实时中断）/`FILE_CHUNK`/`FILE_DONE`/`STREAM_WINDOW`/`STREAM_RESET`；转发 Agent → Caller 的 `FILE_DONE`（含 `FlagFin`）后正常收口关闭。
  - 首帧为 `PING`（`streamId = 0`，可选载荷 `{"agentId":"...","clientTsMs":...}`）：中继向目标在线 Agent 隧道发送带关联探针的 `PING` 并等待 `PONG`，返回 `PONG`（`streamId = 0`）载荷 `{"agentId":"...","agentOnline":true,"generation":1,"relayRttMs":3,"clientTsMs":...}`；节点离线时发 `STREAM_RESET`（`code: "agent_offline"`）。

## 7. 阶段 2 零信任设备鉴权与配对协议（`mirror-device-auth`）

跨语言 Ed25519 确定性向量与控制帧样本固化于 [fixtures/device_auth.json](fixtures/device_auth.json)。

### 7.1 Ed25519 密钥与规范签名格式

- 算法标识：`ed25519`（RFC 8032）。
- 公钥与私钥种子编码：32 字节 raw 字节经 `base64url` 无填充编码（43 字符）；签名：64 字节 raw 字节经 `base64url` 无填充编码（86 字符）。
- 公钥指纹：`SHA-256(pubKey32)` 前 8 字节的小写 16 位十六进制字符串。
- 域隔离规范签名原文（UTF-8，LF `\n` 分隔，无末尾换行）：
  1. 配对持有证明（`clientProof`）：
     ```text
     dotrack-mirror-v1:pair-proof
     <agentId>
     <clientDeviceId>
     <clientKeyAlgorithm>
     <clientPublicKey>
     <clientProofIssuedAt>
     ```
     Agent A 须同时校验签名有效且 `|now - clientProofIssuedAt| <= 300s`。
  2. 设备挑战签名（`signature`）：
     ```text
     dotrack-mirror-v1:device-auth
     <agentId>
     <clientDeviceId>
     <challengeId>
     <nonce>
     ```
     Agent A 须在首次校验时即刻销毁单次 `challengeId`（30s TTL），防止重放。

### 7.2 控制帧载荷（`type = 10..17`, `streamId = 0`, `flags = FlagFin`）

- `PAIR_REQUEST`（10）：`{ requestId, agentId, deviceLabel, confirmCode, expiresAt, clientDeviceId, clientKeyAlgorithm, clientPublicKey, clientFingerprint, clientProof, clientProofIssuedAt, joinProof? }`（其中 `confirmCode` 为历史预留/已废弃兼容字段，Go 中继仍会生成并保留在夹具中以维持线格式兼容，现行 `.NET` 客户端与 Agent 已移除 6 位确认码人工审批流程，统一使用 `joinProof` 校验，见第 11 节）
- `PAIR_DECISION`（11）：`{ requestId, approved, grantId?, clientDeviceId?, agentDeviceId?, agentPublicKey?, agentFingerprint?, reason? }`
- `GRANT_REVOKED`（12）：`{ grantId, clientDeviceId? }`
- `GRANT_REVOKED_ACK`（13）：`{ grantId, closedStreams }`
- `DEVICE_AUTH_CHALLENGE`（14）：`{ requestId, agentId, clientDeviceId }`
- `DEVICE_AUTH_CHALLENGE_RESULT`（15）：`{ requestId, ok, errorCode?, challengeId?, nonce?, agentId?, expiresAt? }`
- `DEVICE_AUTH_EXCHANGE`（16）：`{ requestId, agentId, challengeId, clientDeviceId, signature }`
- `DEVICE_AUTH_EXCHANGE_RESULT`（17）：`{ requestId, ok, errorCode?, grantId?, deviceToken?, agentId?, expiresAt? }`

### 7.3 中继配对与设备鉴权 HTTP 端点

- `POST /v1/pairings`：请求 `{ agentId, deviceLabel, clientDeviceId, clientKeyAlgorithm, clientPublicKey, clientProof, clientProofIssuedAt, joinProof? }`；中继执行 IP/单节点/全局限流（默认单 IP `10/min`、单节点待审 `5`、全局 `256`；超限返回 `429` + `Retry-After: 30`），生成 `pair_<32hex>`、兼容字段 `confirmCode`（历史预留/已废弃，现行 `dotrack-plugin-mirror` 不再用于人工审批）与 32 字节 base64url `claimSecret`（默认 TTL `120s`，上限 `180s`），经隧道发送 `PAIR_REQUEST`，返回 `200 OK` `{ requestId, agentId, confirmCode, claimSecret, status: "pending", expiresAt }`。现行客户端（`dotrack mirror join <dmj1_...>`）始终携带 `joinProof`，缺失或无效将被现行 Agent 拒绝（`join_code_invalid`）。
- `GET /v1/pairings/{requestId}`：须带请求头 `X-Mirror-Claim-Secret: <claimSecret>`（常量时间校验，缺失/错误或已过期返回 `404` `pairing_expired`）；返回 `200 OK` `{ requestId, agentId, confirmCode, status: "pending|approved|rejected|expired|offline", grantId?, expiresAt }`（`confirmCode` 同样仅作历史兼容字段保留）。
- `POST /v1/auth/challenge`：请求 `{ agentId, clientDeviceId }`；中继限流并经隧道 RPC `DEVICE_AUTH_CHALLENGE` 透传至目标在线 Agent A；成功返回 `200 OK` `{ challengeId, nonce, agentId, expiresAt }`，未信任/已撤销返回 `403`（`device_not_trusted` / `device_revoked`），离线返回 `503`（`agent_offline`）。
- `POST /v1/auth/exchange`：请求 `{ agentId, challengeId, clientDeviceId, signature }`；中继限流并经隧道 RPC `DEVICE_AUTH_EXCHANGE` 透传至 Agent A；成功返回 `200 OK` `{ status: "authorized", agentId, grantId, deviceToken, expiresAt }`（中继严禁记录或落盘 `deviceToken`），验签失败返回 `401`（`invalid_device_signature` / `challenge_expired`），撤销返回 `403`（`device_revoked`）。

## 8. 中继多平台产物命名与校验契约

- 默认 GitHub Releases 仓库：`leoninew/dotrack-plugins`
- 默认下载基址：`https://github.com/<repo>/releases/download/dotrack-plugin-mirror-relay-v<version>`
- 资产文件名：`dotrack-plugin-mirror-relay-<version>-<os>-<arch>`（Windows 附加 `.exe`）：
  - `dotrack-plugin-mirror-relay-<version>-linux-amd64`
  - `dotrack-plugin-mirror-relay-<version>-linux-arm64`
  - `dotrack-plugin-mirror-relay-<version>-windows-amd64.exe`
  - `dotrack-plugin-mirror-relay-<version>-darwin-arm64`
  - `dotrack-plugin-mirror-relay-<version>-darwin-amd64`
- 校验清单：`checksums.txt`（标准 `sha256sum` 格式，每行 `<64位小写hex>  <filename>`）。插件下载后必须先强校验 SHA-256 通过再原子落盘运行。

## 9. 阶段 3 策略、能力声明、端到端加密与后台任务协议（`mirror-stage3`）

跨语言 RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM 确定性加密向量、能力样本与 `JOB_CONTROL` 帧样本固化于 [fixtures/stage3.json](fixtures/stage3.json)。

### 9.1 节点能力声明与发现

- `AUTH_HELLO` 新增可选字段 `tags?: string[]` 与 `capabilities?: AgentCapabilitiesPayload`：
  ```json
  {
    "policyMode": "unrestricted | allowlist",
    "allowShell": true,
    "allowedCommands": ["git", "dotnet"],
    "exposedTools": [
      { "name": "git", "available": true, "path": "/usr/bin/git" }
    ],
    "supportsE2EE": true,
    "requireE2EE": false,
    "supportsDetach": true
  }
  ```
- 中继将 `tags` 与 `capabilities` 保存于在线会话快照，并在 `GET /v1/agents`（支持可选查询参数 `?tag=<tag>` 筛选）及新增的 `GET /v1/agents/{agentId}`（Bearer 或设备 Ed25519 签名鉴权，见第 6 节与第 10.2 节；在线返 `200 { "agent": ... }`，离线返 `404 agent_offline`）中原样返回。

### 9.2 可选端到端载荷加密（X25519 + HKDF-SHA256 + AES-256-GCM）

- 算法标识：`x25519-aes256gcm`；开销：`24` 字节/帧（8B `seq` + 16B GCM Tag）；启用加密时单帧明文上限 `65512` 字节（密文载荷 `<= 65536` 字节，双向滑动窗口统一按线缆 `Payload.Length` 计费）。
- **0 额外 RTT 临时密钥握手**：
  - `EXEC_OPEN` 附带 `e2ee: { "algorithm": "x25519-aes256gcm", "ephemeralPublicKey": "<32B base64url>" }`；
  - Agent A 收到后生成临时 X25519 密钥对并计算共享密钥（拒绝全零低阶点），在 `EXEC_STARTED` 中返回 `e2ee: { "algorithm": "x25519-aes256gcm", "ephemeralPublicKey": "<32B base64url>" }`；
  - 调用端 B 启用 `--e2ee` 时须在收到 `EXEC_STARTED.e2ee` 完成会话初始化后再发送加密的 `STDIN_DATA`；若节点启用 `--require-e2ee` 且请求未携带合法 `e2ee`，Agent A 立即发 `STREAM_RESET("e2ee_required")` 拒绝。
- **密钥派生与分通道防重放 Nonce**：
  - `salt = SHA-256(UTF8("dotrack-mirror-v1:e2ee-salt\n" + requestId + "\n" + clientPubB64 + "\n" + agentPubB64))`（32 字节）；
  - `c2aMaterial (44B) = HKDF-SHA256(sharedSecret, salt, "dotrack-mirror-v1:e2ee:c2a")` → `c2aKey = [0..32]`、`c2aBaseIv = [32..44]`（用于 `STDIN_DATA`）；
  - `a2cMaterial (44B) = HKDF-SHA256(sharedSecret, salt, "dotrack-mirror-v1:e2ee:a2c")` → `a2cKey = [0..32]`、`a2cBaseIv = [32..44]`（用于 `STDOUT_DATA` 与 `STDERR_DATA`）；
  - 三个数据通道（`STDIN_DATA=22`、`STDOUT_DATA=23`、`STDERR_DATA=24`）各自维护独立单调递增 `uint64` 序列号 `seq`（从 `0` 起）：
    - `nonce = copy(baseIv)`，`nonce[0] ^= byte(frameType)`，`nonce[4..12] ^= BigEndianUint64(seq)`；
    - 35 字节 AAD（不含 `StreamID`，免疫中继流号改写）：`UTF8("dotrack-mirror-v1:frame") || [Ver=1] || [FrameType] || [Flags BE16] || [Seq BE64]`；
    - 加密帧置位 `FlagEncrypted (0x0004)`，线缆载荷格式：`[Seq BE64 (8B)] || [Ciphertext (N B)] || [GCM Tag (16B)]`（含空 FIN 帧也必须加密以认证 `FlagFin`）。
  - 接收端严格校验 `Flags` 含 `FlagEncrypted`、通道 `seq == expectedSeq` 且 AES-256-GCM 认证标签通过，任何篡改、重放、乱序或明文降级立即以 `STREAM_RESET("e2ee_handshake_failed")` 中止执行。

### 9.3 后台异步任务与 `JOB_CONTROL` 控制帧（`type = 18..19`）

- `EXEC_OPEN` 新增可选字段 `detach?: bool`；`EXEC_STARTED` 新增可选字段 `jobId?: string`（格式 `job_<16hex>`）。`detach == true` 时 Agent A 执行完整鉴权与策略校验后在后台拉起任务并持久化至 `<DataDir>/mirror/jobs/<jobId>/`（`0600`），立即返回 `EXEC_STARTED`（含 `jobId`）与 `EXEC_EXIT(exitCode: 0)`。
- 控制帧 `JOB_CONTROL`（`18`, `streamId = 0`, `Control` 优先）：
  `{ requestId, agentId, action ("list"|"status"|"logs"|"cancel"), jobId?, tailBytes?, clientDeviceId?, deviceAuthToken?, callerToken? }`（`callerToken` 为历史预留/已废弃字段，现行客户端不发送）
- 控制帧 `JOB_CONTROL_RESULT`（`19`, `streamId = 0`, `Control` 优先）：
  `{ requestId, ok, errorCode?, message?, jobs?, job?, stdout?, stderr?, truncated? }`
- 中继端点 `POST /v1/jobs`：接收 `{ agentId, action, jobId?, tailBytes?, clientDeviceId?, deviceAuthToken?, callerToken? }`，校验 `agentId` 与 `action`、执行 IP 速率限制并经隧道 RPC `JOB_CONTROL`/`JOB_CONTROL_RESULT` 透传至目标在线 Agent A（`callerToken` 仅作历史线格式兼容，现行客户端不发送；中继严禁记录日志或落盘 `callerToken`/`deviceAuthToken`）；`ok == true` 返回 `200 OK`，错误按语义映射 `400`/`401`/`403`/`404 (job_not_found)`/`429`/`503 (agent_offline)`。

## 10. 阶段 4 统一双端 Ed25519 设备身份与防中继 MITM（`mirror-unified-identity`）

跨语言确定性向量（RFC 8032 Vector 2 Agent 身份）与帧样本固化于 [fixtures/unified_identity.json](fixtures/unified_identity.json)。本阶段彻底移除对称 `agentSecret`（不做向前兼容），实现一机一 Ed25519 身份贯穿调用端、被控端与中继。

### 10.1 隧道挑战-签名规范原文（`/tunnel/v1`）

域隔离规范原文（UTF-8，LF `\n` 分隔，无末尾换行）：

```text
dotrack-mirror-v1:tunnel-auth
<agentId>
<deviceId>
<publicKey>
<challengeId>
<nonce>
```

- `challengeId` 格式为 `tchl_<24位小写hex>`（12 字节随机），`nonce` 为 32 字节随机无填充 `base64url`（43 字符），TTL 受中继 `heartbeatTimeout` 约束且绑定单条 WebSocket 握手，永不重放。
- 中继 `agents.json` 升级至 **Schema v2**（仅存 `agentId`、`deviceId`、`keyAlgorithm`、`publicKey`、`fingerprint`、`revoked`、`createdAt`、`updatedAt`、`revokedAt`），严禁出现对称密钥或旧版 v1 兼容分支。

### 10.2 中继只读 HTTP API 设备签名鉴权（`GET /v1/agents`、`GET /v1/agents/{agentId}`）

除 `Authorization: Bearer <MIRROR_RELAY_API_TOKEN>` 外，已注册且未撤销的 Agent 设备可使用 4 个请求头进行 Ed25519 签名鉴权：

- `X-Mirror-Agent-Id: <agentId>`
- `X-Mirror-Device-Id: <deviceId>`
- `X-Mirror-Timestamp: <RFC3339 UTC 时间戳>`（中继校验 `|now - timestamp| <= 300s`）
- `X-Mirror-Signature: <64B Ed25519 签名 base64url>`

域隔离规范原文（`PATH` 不含查询字符串）：

```text
dotrack-mirror-v1:relay-api
<METHOD>
<PATH>
<agentId>
<deviceId>
<timestamp>
```

### 10.3 配对公钥钉扎与 E2EE 握手防中继 MITM

- **配对钉扎**：`PAIR_DECISION`（`approved=true`）与 `GET /v1/pairings/{requestId}` 返回 `agentDeviceId`、`agentPublicKey`、`agentFingerprint`（中继侧核对须与当前已认证隧道会话的 `deviceId`/`publicKey` 一致，防止伪造）；客户端 `dotrack mirror join <dmj1_...>`（历史命令 `dotrack mirror pair` 已移除）校验指纹匹配后将其持久化钉扎到 `<DataDir>/mirror/paired-targets.json`。
- **E2EE 防 MITM 签名**：`EXEC_STARTED.e2ee` 强制携带 `agentDeviceId`、`agentPublicKey` 与 `signature`（不再接受无签名的 E2EE 握手响应）：
  ```text
  dotrack-mirror-v1:e2ee-handshake
  <requestId>
  <agentId>
  <agentDeviceId>
  <clientEphemeralPublicKey>
  <agentEphemeralPublicKey>
  ```
  Agent 使用本机 Ed25519 私钥签名；客户端必检签名有效，且当 `paired-targets.json` 中存在该 `agentId` 的钉扎公钥时，强制校验 `agentPublicKey` 与 `agentDeviceId` 完全一致，任何不匹配或缺失立即以 `STREAM_RESET("e2ee_handshake_failed")` 拒绝执行。

## 11. 一次性接入码免审批配对（`mirror-join-code`）

跨语言确定性 HMAC-SHA256 向量、规范化样本与 `PAIR_REQUEST` 载荷样本固化于 [fixtures/join_code.json](fixtures/join_code.json)。本扩展通过被控机签发短时效、一次性接入码实现免人工审批配对，且**中继全程看不到明文接入码**。自 `20261220-mirror-compat-cleanup` 起，现行 `dotrack-plugin-mirror` 已移除早期 6 位确认码人工审批流程（`trust pending|approve|reject`），本机制与第 13 节 `dmj1_` 令牌组合成为唯一受支持的配对通道（Go 中继与夹具仍保留 `confirmCode` 线格式字段以保持跨版本兼容）。

### 11.1 接入码格式与策略

- **字符表**：30 字符 Crockford Base32 子集 `ABCDEFGHJKMNPQRSTVWXYZ23456789`（排除易混淆字符 `0`/`O`/`1`/`I`/`L`）。
- **长度与展示格式**：8 位随机字符（40 bit 密码学熵），展示为 `XXXX-XXXX`（如 `K7M9-P2XQ`）。
- **规范化规则**：去除连字符 `-` 与空白字符，转换为全大写，并严格校验长度为 8 且每位均属于上述字符表。
- **默认策略**：默认 TTL `300s`（5 分钟，允许范围 `30..3600s`）、默认 `maxUses = 1`（上限 `20`，默认单次即废）、单码累计失败达 `5` 次即锁定销毁；持久化于 `<DataDir>/mirror/join-codes.json`（原子写 + 跨进程锁 + Unix `0600`，用毕/过期/锁定时立即清理）。

### 11.2 零暴露 `joinProof` 证明与透传

客户端在发起 `POST /v1/pairings` 时，可附加可选字段 `joinProof`（最大长度 `128` 字符，无填充 `base64url`）：

- **域隔离规范原文**（UTF-8，LF `\n` 分隔，复用 `POST /v1/pairings` 的 `clientProofIssuedAt` 时间戳）：
  ```text
  dotrack-mirror-v1:join-proof
  <agentId>
  <clientDeviceId>
  <clientPublicKey>
  <clientProofIssuedAt>
  ```
- **证明计算**：`joinProof = base64url_nopad(HMAC-SHA256(key=UTF8(normalizedJoinCode), msg=UTF8(canonicalMessage)))`（32 字节摘要 → 43 字符）。
- **中继盲透传**：中继仅做长度上限校验（`<= 128`），将 `joinProof` 原样写入 `PAIR_REQUEST (10)` 下发至目标 Agent，**严禁在日志或内存中持久化明文 `joinProof`**。
- **Agent 本地核验**：
  1. 先完成 `clientProof`（Ed25519 签名、`±300s` 时间窗、指纹）校验；
  2. 当 `PAIR_REQUEST.joinProof` 非空时，以常量时间比对本地活跃接入码的期望 `HMAC-SHA256`：
     - **匹配**：扣减可用次数（归零立即删除）、直接批准并写入 `trusted-devices.json`，立即经控制队列回发 `PAIR_DECISION(approved=true, grantId, agentDeviceId, agentPublicKey, agentFingerprint)`（客户端完成公钥钉扎，全程 0 次人工审批）；
     - **不匹配 / 无有效码 / 已过期**：累计失败计数（达 5 次立即销毁该码），立即回发 `PAIR_DECISION(approved=false, reason="join_code_invalid")`，客户端以 `[mirror:join_code_invalid]`（退出码 `255`）快速失败。
  3. 当 `PAIR_REQUEST.joinProof` 为空时，现行 `.NET` Agent 直接回发 `PAIR_DECISION(approved=false, reason="join_code_invalid")`（早期 6 位确认码与 `dotrack mirror trust approve` 人工审批流程已废弃移除，不再受支持）。
- **新增错误码**：`join_code_invalid`。

## 12. 原生单文件分片传输与断点续传（`mirror-file-transfer`）

跨语言确定性常量、帧样本与明文/E2EE `FILE_CHUNK` 向量固化于 [fixtures/file_transfer.json](fixtures/file_transfer.json)。本扩展在复用既有 `/exec/v1` WebSocket 入口与单条出站隧道的前提下，提供大文件分片流控、默认断点续传、显式 `--overwrite` 保护、流式 `SHA-256` 原子落盘与端到端加密能力，**中继保持零落盘、零新增路由、零新增外部依赖**。

### 12.1 文件流常量与限额

| 常量名 | 值 | 说明 |
| --- | --- | --- |
| `DefaultFileChunkBytes` | `65536` | 默认分片大小（64 KiB，公网低带宽链路下单帧排空延迟低、控制帧抢占快） |
| `MinFileChunkBytes` | `65536` | 最小分片大小（64 KiB） |
| `MaxFileChunkBytes` | `524288` | 最大分片大小（512 KiB，远低于 `MaxWSMessageSize = 1 MiB`） |
| `DefaultFileWindowBytes` | `524288` | 文件流默认滑动窗口（512 KiB，每消费 `windowBytes / 2` 回发 `STREAM_WINDOW`，兼顾公网 1–5 Mbps 链路防缓冲膨胀与 50+ Mbps 满速吞吐；高 BDP 专线可显式调至 `4m`） |
| `MinFileWindowBytes` | `524288` | 文件流最小滑动窗口（512 KiB） |
| `MaxFileWindowBytes` | `4194304` | 文件流最大滑动窗口（4 MiB） |
| `DefaultFileIdleTimeoutSeconds` | `60` | 无数据进展空闲超时（秒，替代固定总时长超时） |
| `DefaultMaxTransferStreams` | `8` | Go 中继并发文件传输流默认配额（`--max-transfer-streams`） |

### 12.2 文件流帧契约（`type = 30..33`, `streamId >= 1`）

- **`FILE_OPEN`（`30`, `flags = FlagNone`, Caller → Relay → Agent）**：
  ```json
  {
    "agentId": "build-linux-01",
    "requestId": "req_file_transfer_01",
    "direction": "upload",
    "remotePath": "/workspace/release.bin",
    "fileSize": 27,
    "chunkSize": 262144,
    "windowBytes": 2097152,
    "resume": true,
    "overwrite": false,
    "resumeOffset": 0,
    "resumePrefixSha256": "",
    "mtimeUnixMs": 1766040000000,
    "clientDeviceId": "dev-9f8e7d6c5b4a3210",
    "deviceAuthToken": "mdt_sample_file_transfer_token",
    "e2ee": {
      "algorithm": "x25519-aes256gcm",
      "ephemeralPublicKey": "<32B base64url>"
    }
  }
  ```
  - `direction` 仅允许 `"upload"` 或 `"download"`；`remotePath` 必填非空；
  - `upload` 时 `fileSize >= 0`；`download` 时客户端若本地存在 `.part` 且开启 `resume`，填写 `resumeOffset > 0` 与 `resumePrefixSha256`（已有 `.part` 内容的 64 位小写 hex SHA-256）。
  - 中继**严禁**校验、记录日志或落盘 `deviceAuthToken` 或任何文件内容；`callerToken` 仅作为历史预留/已废弃可选字段保留在 Go/.NET 结构体中，现行客户端不发送（中继同样严禁记录日志或落盘）。

- **`FILE_READY`（`31`, `flags = FlagNone`, Agent → Relay → Caller）**：
  ```json
  {
    "requestId": "req_file_transfer_01",
    "grantId": "grt_0123456789abcdef",
    "direction": "upload",
    "remotePath": "/workspace/release.bin",
    "fileSize": 27,
    "chunkSize": 262144,
    "windowBytes": 2097152,
    "resumeOffset": 16,
    "resumePrefixSha256": "<64-hex SHA-256 of existing .part prefix>",
    "mtimeUnixMs": 1766040000000,
    "e2ee": {
      "algorithm": "x25519-aes256gcm",
      "ephemeralPublicKey": "<32B base64url>",
      "agentDeviceId": "dev-agent0123456789ab",
      "agentPublicKey": "<32B Ed25519 pub base64url>",
      "signature": "<64B Ed25519 sig base64url>"
    }
  }
  ```
  - 中继在转发 `FILE_READY` 时提取 `grantId` 并绑定至 `StreamHandle`，确保在线 `GRANT_REVOKED` 实时中断正在传输的文件流；
  - `chunkSize` 与 `windowBytes` 为双端协商后的有效值（钳制在限额内）；
  - `upload` 续传：若 Agent 本地同目录 `.part` 存在且 `0 < partLen <= fileSize` 且 `resume == true`，Agent 计算 `.part` 全量 SHA-256 返回 `resumeOffset = partLen` 与 `resumePrefixSha256`；客户端核验本地源文件 `[0..resumeOffset)` SHA-256 一致后从 `resumeOffset` 续传（若不一致须发送 `STREAM_RESET("checksum_mismatch")` 并提示使用 `--no-resume`，绝不静默错拼）；
  - `download` 续传：Agent 校验目标文件 `[0..req.resumeOffset)` SHA-256 与 `req.resumePrefixSha256` 一致则返回 `resumeOffset = req.resumeOffset`，否则安全回退 `resumeOffset = 0`（客户端截断本地 `.part` 从零拉取）。

- **`FILE_CHUNK`（`32`, `flags = FlagBinary [| FlagEncrypted] [| FlagFin]`）**：
  - 按方向单向流式传输（`upload`：Caller → Agent；`download`：Agent → Caller），线缆载荷受协商后的 `windowBytes` 双向滑动窗口严格背压（均按线缆 `Payload.Length` 计窗）；
  - 末片（含 0 字节文件或 `resumeOffset == fileSize` 的空终结帧）必须置位 `FlagFin`；
  - **E2EE 加密规则**：复用第 9.2 节与第 10.3 节同一套 X25519 + HKDF-SHA256 + AES-256-GCM 与防 MITM Ed25519 握手签名；`FILE_CHUNK (32)` 维护独立单调递增 `uint64` `seq`（`upload` 用 `c2aKey`/`c2aBaseIv`，`download` 用 `a2cKey`/`a2cBaseIv`），`nonce[0] ^= 0x20`（`32`）、`nonce[4..12] ^= BigEndianUint64(seq)`，35 字节 AAD 含 `FrameType = 32` 与 `Flags`；启用加密时单帧明文上限 `chunkSize - 24`（线缆载荷 `<= chunkSize`）。

- **`FILE_DONE`（`33`, UTF-8 JSON）**：
  ```json
  {
    "requestId": "req_file_transfer_01",
    "remotePath": "/workspace/release.bin",
    "sha256": "<64-hex full-file SHA-256>",
    "bytesTransferred": 11,
    "totalBytes": 27,
    "mtimeUnixMs": 1766040000000
  }
  ```
  - **`upload` 终结握手**：客户端发完带 `FlagFin` 的末片 `FILE_CHUNK` 后发送 `FILE_DONE`（`flags = FlagNone`）；Agent 核验总字节数与完整文件流式 `SHA-256` 一致后将同目录 `.part` 原子 `Move` 替换为目标文件，随后回发 `FILE_DONE`（`flags = FlagFin`）确认落盘成功（校验失败则发 `STREAM_RESET("checksum_mismatch")`）；
  - **`download` 终结握手**：Agent 发完带 `FlagFin` 的末片 `FILE_CHUNK` 后直接发送 `FILE_DONE`（`flags = FlagFin`）；客户端核验总字节数与完整文件流式 `SHA-256` 一致后原子替换本地目标文件（校验失败以 `checksum_mismatch` 退出 `255` 且不污染目标文件）；
  - **中继收口统一规则**：无论上传还是下载，当且仅当 Agent → Caller 方向转发带有 `FlagFin` 的 `FILE_DONE` 后，中继将流标记为正常结束并关闭调用端 WebSocket。

### 12.3 覆盖保护、目录拒绝与策略边界

- **覆盖保护**：当 `overwrite == false`（默认）且目标正式文件已存在时，接收方必须在 `FILE_OPEN` 阶段立即拒绝（`STREAM_RESET("file_exists")`），并在最终原子落盘前做二次检查；
- **一期单文件边界**：若源或目标路径指向目录，且未自动补全文件名（如 `pull` 远端目录、`push` 本地目录），必须拒绝并返回 `is_directory`；
- **新增标准错误码（9 个）**：`file_not_found`、`file_exists`、`is_directory`、`path_denied`、`file_too_large`、`insufficient_space`、`checksum_mismatch`、`transfer_aborted`、`transfer_timeout`。

### 12.4 目录递归传输与流式压缩扩展（`mirror-file-transfer-ext`，二期）

跨语言前向兼容字段与验证样本固化于 [fixtures/file_transfer_ext.json](fixtures/file_transfer_ext.json)。本扩展**零新增帧类型、零新增中继路由、零新增外部依赖**，继续复用 `FILE_OPEN(30)` / `FILE_READY(31)` / `FILE_CHUNK(32)` / `FILE_DONE(33)` 与既有 E2EE、滑动窗口、策略边界和在线撤销机制：

- **常量与枚举**：
  - `FileEntryTypeFile = "file"`（缺省值）、`FileEntryTypeDirectory = "directory"`；
  - `FileCompressionNone = "none"`（缺省值）、`FileCompressionGzip = "gzip"`；
  - `MaxDirectoryExcludePatterns = 64`、`MaxDirectoryEntries = 100000`。
- **前向兼容可选载荷字段**：
  - `FILE_OPEN (30)` 新增可选：`entryType?`、`compression?`、`fileCount?`、`totalUncompressedBytes?`、`excludes?: string[]`（下载目录时由 Agent 过滤，最多 64 条）；
  - `FILE_READY (31)` 新增可选：`entryType?`、`compression?`、`fileCount?`、`totalUncompressedBytes?`；
  - `FILE_DONE (33)` 新增可选：`filesTransferred?`、`wireBytesTransferred?`（实际经过 `FILE_CHUNK` 传输的线缆字节数，压缩场景下小于原始字节数）。
- **单文件流式压缩（`entryType == "file"`, `compression == "gzip"`）**：
  - 启用 Gzip 压缩时自动禁用字节偏移续传（`resumeOffset = 0`），并在 E2EE 加密之前执行压缩；
  - `FILE_DONE.sha256` 始终为**未压缩原始文件**的 SHA-256（发送端压缩前计算、接收端解压后计算）；
  - 客户端 `--compress` 对已压缩常见后缀（`.zip`/`.gz`/`.tgz`/`.bz2`/`.xz`/`.zst`/`.7z`/`.nupkg`/`.jpg`/`.png`/`.mp4` 等）默认智能跳过压缩（传 `--compress-force` 可强制压缩）。
- **目录流式归档与 Tar Slip 防护（`entryType == "directory"`）**：
  - 发送端使用 `.NET` 内置 PAX Tar（`System.Formats.Tar`）将相对路径文件逐一写入流，可选经 `GZipStream` 压缩，再按 `chunkSize` 分片通过 `FILE_CHUNK` 发送（零外部 `tar` 命令、零全量临时归档文件）；
  - `FILE_DONE.sha256` 为**未压缩 PAX Tar 字节流**的 SHA-256，接收端边解压边校验完整流哈希；
  - 接收端强制执行 Tar Slip 防护：拒绝绝对路径、Windows 盘符前缀、NUL 字符、含 `..` 路径段、`SymbolicLink`/`HardLink` 及非常规设备条目，校验每个条目的规范全路径与已存在父目录符号链接目标严格位于目标根目录内，超 `MaxDirectoryEntries` 或累计解包字节超 `MaxFileSizeBytes` 立即中止；
  - 覆盖保护一致：目标目录内已存在同名文件且 `overwrite == false` 时拒绝并返回 `file_exists`；每个文件先写同目录 `.part` 再原子替换。
- **Go 中继校验规则**：`handleFileOpen` 对非空 `entryType` / `compression` 与 `len(excludes) <= 64` 做轻量校验后继续原样盲透传全部字节。

---

## 13. 自包含接入令牌 `dmj1_` 规范（`mirror-multihost-and-join-token`）

跨语言编解码校验夹具固化于 [fixtures/join_token.json](fixtures/join_token.json)。本规范**完全在客户端与被控端本地解析**，零新增在线中继路由或二进制帧，与线上已部署的 `v0.1.0` 中继服务 100% 兼容：

- **前缀与编码**：
  - `JoinTokenPrefix = "dmj1_"`，`JoinTokenVersion = 1`；
  - 编码格式：`dmj1_` + 无填充（unpadded）Base64Url 编码的紧凑 UTF-8 JSON（`v`、`r`、`a`、`c`，可选 `f`）：
    ```json
    {"v":1,"r":"https://relay.example.com","a":"win-demo-01","c":"FKGD-T97V","f":"0123456789abcdef"}
    ```
  - `v`：必须为整数 `1`；
  - `r`：必填中继基地址，仅允许绝对 `http://` 或 `https://` URI，规范化时去除末尾 `/`；
  - `a`：必填被控端 `agentId`，必须满足 `^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`；
  - `c`：必填第 11 节一次性接入码，经 `NormalizeJoinCode` 校验并格式化为 `XXXX-XXXX`；
  - `f`：可选 16 位小写十六进制被控端 Ed25519 公钥指纹（`^[0-9a-f]{16}$`）；当 `f` 存在时，客户端完成配对后必须校验服务端返回的 `agentFingerprint` 与 `f` 严格一致，不一致必须失败关闭（`agent_identity_mismatch`）以阻断首次配对阶段的中间人攻击。
- **`mirror up` 默认接入码有效期**：`UpDefaultJoinCodeTtlSeconds = 900`（15 分钟，仍落于第 11 节 `[30, 3600]` 区间内；不改变 `JoinCodeDefaultTtlSeconds = 300` 以保持向后兼容）。
- **令牌长度保护**：解码前令牌文本去除首尾空白后总长度不得超过 `MaxJoinTokenLength = 1024`。

---

## 14. 对等解除绑定与控制端自撤销（`mirror-symmetric-unbind`）

跨语言确定性 RFC 8032 Ed25519 签名向量、篡改无效向量、`GRANT_SELF_REVOKE (8)` / `GRANT_SELF_REVOKE_RESULT (9)` 帧样本与 HTTP 请求/响应样例固化于 [fixtures/symmetric_unbind.json](fixtures/symmetric_unbind.json)。本扩展在保持中继零业务状态、零落盘的前提下，为控制端补齐与被控端 `trust revoke` 对等的在线解除绑定能力（撤销对象为持久绑定凭据 `grantId: grt_...`）。

### 14.1 域隔离规范签名原文

域隔离规范原文（UTF-8，纯 LF `\n` 分隔，无末尾换行）：

```text
dotrack-mirror-v1:self-revoke
<agentId>
<clientDeviceId>
<grantId>
<timestamp>
```

- `timestamp`：RFC3339 UTC 时间戳，被控端须校验 `|now - timestamp| <= 300s`（超窗返回 `invalid_device_signature`）。
- `signature`：控制端使用本机 Ed25519 私钥对上述规范原文 UTF-8 字节签名的 64 字节 raw 签名，经无填充 `base64url` 编码（86 字符）。
- **防伪造与归属校验**：被控端按 `clientDeviceId` 查找本地 `trusted-devices.json`，强制核验 `record.grantId == payload.grantId` 并使用 `record.publicKey` 校验 `signature`；任一项失败立即拒绝（`device_not_trusted` 或 `invalid_device_signature`），绝不允许控制端 A 撤销控制端 B 的授权。
- **幂等与实时中止**：校验通过后原子标记 `revoked = true`（已撤销时返回 `ok: true, revoked: true, alreadyRevoked: true, closedStreams: 0`），立即终止该 `grantId` 在被控端关联的全部活跃流与子进程树并回发 `GRANT_REVOKED (12)` 中止中继侧在途 `StreamHandle`，随后返回 `GRANT_SELF_REVOKE_RESULT (9)`。

### 14.2 控制帧载荷（`type = 8..9`, `streamId = 0`, `Control` 队列, `flags = FlagFin`）

- **`GRANT_SELF_REVOKE`（`8`, Relay → Agent）**：
  ```json
  {
    "requestId": "rpc_revoke_01",
    "agentId": "build-linux-01",
    "clientDeviceId": "dev-9f8e7d6c5b4a3210",
    "grantId": "grt_0123456789abcdef",
    "timestamp": "2026-12-21T08:00:00Z",
    "signature": "<64B raw Ed25519 signature base64url (86 chars)>"
  }
  ```
- **`GRANT_SELF_REVOKE_RESULT`（`9`, Agent → Relay）**：
  - 成功 / 幂等：
    ```json
    {
      "requestId": "rpc_revoke_01",
      "ok": true,
      "revoked": true,
      "alreadyRevoked": false,
      "grantId": "grt_0123456789abcdef",
      "closedStreams": 2
    }
    ```
  - 失败：
    ```json
    {
      "requestId": "rpc_revoke_01",
      "ok": false,
      "errorCode": "invalid_device_signature",
      "message": "Invalid self-revoke Ed25519 signature or timestamp outside +/-300s window"
    }
    ```

### 14.3 中继 HTTP 端点 `POST /v1/auth/revoke`

- **无状态盲透传**：中继仅做字段格式校验与复用 `Broker` 的 IP 速率限制，生成 `requestId` 经隧道发送 `GRANT_SELF_REVOKE (8)` 并等待 `GRANT_SELF_REVOKE_RESULT (9)`；**严禁在中继侧持久化任何撤销队列或业务授权状态**。
- **请求体**：`{ agentId, clientDeviceId, grantId, timestamp, signature }`。
- **响应与错误码映射**：

| HTTP 状态 | 场景 | 响应体 / 错误码 |
| --- | --- | --- |
| `200 OK` | 撤销成功或已撤销（幂等） | `{ "ok": true, "revoked": true, "alreadyRevoked": false\|true, "grantId": "grt_..." }` |
| `400 Bad Request` | 缺失字段或非法 `agentId`/`clientDeviceId`/`grantId`/`timestamp`/`signature` | `{ "code": "invalid_request", "message": "..." }` |
| `401 Unauthorized` | 签名无效或时间窗超出 `±300s` | `{ "code": "invalid_device_signature", "message": "..." }` |
| `403 Forbidden` | 设备未信任或 `grantId` 归属不匹配 | `{ "code": "device_not_trusted", "message": "..." }` |
| `429 Too Many Requests` | 命中 IP 速率限制（附 `Retry-After: 30`） | `{ "code": "pairing_rate_limited", "message": "..." }`（复用既有 `Broker` 限流错误码） |
| `503 Service Unavailable` | 目标被控端离线或隧道断开 | `{ "code": "agent_offline", "message": "..." }` |
| `504 Gateway Timeout` | 等待被控端 `GRANT_SELF_REVOKE_RESULT` 超时 | `{ "code": "tunnel_disconnected", "message": "..." }` |

### 14.4 离线与旧中继兼容边界

- 控制端执行 `dotrack mirror hosts remove <selector>` 或 `dotrack mirror disconnect --host <selector>` 时，先尝试调用 `POST /v1/auth/revoke` 同步撤销远端 `grantId`；
- 若远端在线并返回 `200 OK`（或 `device_revoked`），清理本地 `paired-targets.json`、`device-grant-token:<agentId>` 与匹配的 `defaultTarget`，返回退出码 `0`（`remoteRevoked: true`）；
- 若远端当前离线（`503 agent_offline`）、中继不可达（`relay_unreachable`）或旧中继返回 `404`（未升级支持 `/v1/auth/revoke`），**不阻断、不引入 `--local-only` 参数**，直接清理控制端本地记录与令牌缓存并返回退出码 `0`（`remoteRevoked: false`，`remoteRevokeReason: <errorCode>`），仅打印一行简明提示说明远端未同步撤销及可选被控端补撤销命令 `dotrack mirror trust revoke <deviceId>`（不在人类可读输出中暴露内部 `grantId`）。
