# Mirror Protocol v1 Specification (`mirror-v1`)

最后修改时间: 2026-12-17 13:00:00

本规范是 `dotrack-mirror` 中 Go 中继（`relays/mirror-relay`）与 .NET 插件（`plugins/DotRack.Plugin.Mirror`）共同遵守的**跨语言权威线协议契约**。所有常量、帧头编码、载荷结构与边界样本同步固化在 [fixtures/frames.json](fixtures/frames.json)，双方测试套件必须同时读取同一夹具完成双向编解码核验。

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
  - `0x0002`（`FlagBinary`）：标记 `Payload` 为原始不透明字节流（用于 `STDIN_DATA`、`STDOUT_DATA`、`STDERR_DATA`）。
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
| `HeartbeatTimeoutSeconds` | `10` | 心跳等待超时与单次写入超时（秒） |

## 3. 帧类型表

| 数值 | 名称 | JSON 键名 | StreamID | 默认方向 | 优先级队列 | 载荷类型 |
| --- | --- | --- | --- | --- | --- | --- |
| `1` | `AUTH_HELLO` | `authHello` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `2` | `AUTH_OK` | `authOk` | `0` | Relay → Agent | Control | UTF-8 JSON |
| `3` | `AUTH_ERROR` | `authError` | `0` | Relay → Peer | Control | UTF-8 JSON |
| `4` | `PING` | `ping` | `0` | 双向 | Control | 原始字节或 JSON |
| `5` | `PONG` | `pong` | `0` | 双向 | Control | 原样回显或 JSON |
| `10..19` | *预留* | — | — | — | — | 预留给阶段 2 `mirror-device-auth` |
| `20` | `EXEC_OPEN` | `execOpen` | `>= 1` | Caller → Relay → Agent | Data | UTF-8 JSON |
| `21` | `EXEC_STARTED` | `execStarted` | `>= 1` | Agent → Relay → Caller | Data | UTF-8 JSON |
| `22` | `STDIN_DATA` | `stdinData` | `>= 1` | Caller → Relay → Agent | Data | 原始二进制字节 |
| `23` | `STDOUT_DATA` | `stdoutData` | `>= 1` | Agent → Relay → Caller | Data | 原始二进制字节 |
| `24` | `STDERR_DATA` | `stderrData` | `>= 1` | Agent → Relay → Caller | Data | 原始二进制字节 |
| `25` | `EXEC_SIGNAL` | `execSignal` | `>= 1` | Caller → Relay → Agent | Control | UTF-8 JSON |
| `26` | `EXEC_EXIT` | `execExit` | `>= 1` | Agent → Relay → Caller | Data | UTF-8 JSON |
| `40` | `STREAM_WINDOW` | `streamWindow` | `>= 1` | 双向 | Control | UTF-8 JSON |
| `41` | `STREAM_RESET` | `streamReset` | `>= 0` | 双向 | Control | UTF-8 JSON |

**队列抢占规则**：发送器维护 `controlCh`（高优先级）与 `dataCh`（数据队列）。`AUTH_*`、`PING`/`PONG`、`EXEC_SIGNAL`、`STREAM_WINDOW`、`STREAM_RESET` 严格抢占数据帧发送，防止高吞吐输出阻塞心跳、中断或流控补窗；`EXEC_OPEN`、`EXEC_STARTED`、`STDIN_DATA`、`STDOUT_DATA`、`STDERR_DATA`、`EXEC_EXIT` 按 FIFO 走数据队列以保证单流生命周期与输出顺序不被打乱。

## 4. 载荷 JSON 契约

所有 JSON 键均采用 `camelCase`。未知字段应被前向兼容忽略。

### 4.1 `AUTH_HELLO`（type=1, streamId=0, flags=FlagFin）

```json
{
  "agentId": "build-linux-01",
  "agentSecret": "sec_example_secret_token_value",
  "os": "linux",
  "arch": "amd64",
  "hostname": "dev-box",
  "workDir": "/workspace",
  "agentVersion": "0.1.0",
  "protocolVersion": 1
}
```

### 4.2 `AUTH_OK`（type=2, streamId=0, flags=FlagFin）

```json
{
  "agentId": "build-linux-01",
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
  "callerToken": "tok_example_caller",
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

- `callerToken`（可选字段，省略或空字符串表示未提供）：中继**严禁**校验、记录日志或落盘 `callerToken`，仅透传给目标 Agent A，由 Agent A 在本地使用恒定时间 SHA-256 比对验证。
- `argv`：必填非空字符串数组。`shell == false` 时 `argv[0]` 直接作为可执行文件、`argv[1..]` 作为参数列表（不经 shell 解释）；`shell == true` 时在 Windows 上通过 `cmd.exe /c`、在 Unix 上通过 `/bin/sh -c` 执行（当 `argv.length == 1` 时原样传入 `argv[0]`；当 `argv.length > 1` 时 Unix 传 `/bin/sh -c 'exec "$@"' _ <argv...>`，Windows 以标准空格安全拼接参数调用 `cmd.exe /c`）。
- `cwd`（可选）、`env`（可选追加环境变量映射）、`timeoutSec`（`<= 0` 表示使用 Agent 默认最大超时）。
- `hasStdin`：若为 `false`，Agent 启动子进程后立即关闭其标准输入，避免等待 stdin 挂起。

### 4.5 `EXEC_STARTED`（type=21, streamId>=1, flags=FlagNone）

```json
{
  "requestId": "req_01",
  "pid": 12345,
  "startedAt": "2026-12-17T05:00:00Z"
}
```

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

- **`agentId` 正则**：`^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`（2–64 字符，字母/数字开头，允许 `.`、`_`、`-`）。
- **标准错误码**：
  - `auth_failed`
  - `caller_auth_failed`
  - `agent_offline`
  - `invalid_agent_id`
  - `invalid_request`
  - `max_streams_reached`
  - `exec_start_failed`
  - `stream_overflow`
  - `tunnel_disconnected`
  - `unauthorized`
  - `internal_error`
- **B 端 `dotrack mirror exec` 进程退出码**：
  - 远端命令正常结束：原样透传远端 `exitCode`（`0–255`）；
  - 传输层/鉴权/离线/断连/超时异常：`255`（同时在 `stderr` 输出 `[mirror:<errorCode>] <message>`，`--output json` 中 `transportOk: false`）；
  - 本地命令行参数校验错误：`2`；
  - 本地 `Ctrl+C` 中断且宽限期内未收到远端 `EXEC_EXIT`：`130`。

## 6. HTTP 与 WebSocket 端点契约

- `GET /healthz`：无需鉴权，返回 `200 OK` JSON：
  `{"status":"ok","mode":"direct_tls|trusted_proxy|http","version":"...","onlineAgents":1}`。
- `GET /v1/agents`：**必须鉴权**（`Authorization: Bearer <token>`，支持中继 `--api-token` 或任一有效未撤销的 `agentSecret`，均以常量时间 SHA-256 校验；失败返回 `401` JSON `{"code":"unauthorized","message":"..."}`）。成功返回 `200 OK` JSON：
  `{"agents":[{"agentId":"...","generation":1,"os":"...","arch":"...","hostname":"...","workDir":"...","agentVersion":"...","connectedAt":"...","lastHeartbeatAt":"...","activeStreams":0}]}`。
- `GET /tunnel/v1`（WSS）：A 端出站长连隧道。首帧须为 `AUTH_HELLO`，鉴权失败返回 `AUTH_ERROR` 并关闭 WS `4401`；鉴权成功单调递增 `generation`、关闭旧连接 `4001` 并返回 `AUTH_OK`。
- `GET /exec/v1`（WSS，可选查询参数 `?agent=<agentId>`）：
  - 首帧为 `EXEC_OPEN`（`streamId = 1`）：路由至目标在线 Agent 分配新隧道 `streamId` 并双向桥接所有流帧及 `STREAM_WINDOW`/`EXEC_SIGNAL`/`STREAM_RESET`；目标不可用时发 `STREAM_RESET` 并关闭。
  - 首帧为 `PING`（`streamId = 0`，可选载荷 `{"agentId":"...","clientTsMs":...}`）：中继向目标在线 Agent 隧道发送带关联探针的 `PING` 并等待 `PONG`，返回 `PONG`（`streamId = 0`）载荷 `{"agentId":"...","agentOnline":true,"generation":1,"relayRttMs":3,"clientTsMs":...}`；节点离线时发 `STREAM_RESET`（`code: "agent_offline"`）。

## 7. 中继多平台产物命名与校验契约

- 默认 GitHub Releases 仓库：`leoninew/dotrack-mirror`
- 默认下载基址：`https://github.com/<repo>/releases/download/v<version>`
- 资产文件名：`mirror-relay-<version>-<os>-<arch>`（Windows 附加 `.exe`）：
  - `mirror-relay-<version>-linux-amd64`
  - `mirror-relay-<version>-linux-arm64`
  - `mirror-relay-<version>-windows-amd64.exe`
  - `mirror-relay-<version>-darwin-arm64`
  - `mirror-relay-<version>-darwin-amd64`
- 校验清单：`checksums.txt`（标准 `sha256sum` 格式，每行 `<64位小写hex>  <filename>`）。插件下载后必须先强校验 SHA-256 通过再原子落盘运行。
