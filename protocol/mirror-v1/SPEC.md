English | [简体中文](SPEC.zh-CN.md)

# Mirror Protocol v1 Specification (`mirror-v1`)

Last updated: 2026-12-22

This specification is the **authoritative cross-language wire protocol contract** shared by the Go relay (`relays/dotrack-plugin-mirror-relay`) and the .NET plugin (`plugins/Dotrack.Plugin.Mirror`, NuGet package `dotrack-plugin-mirror`) in `dotrack-plugins`. All constants, frame header encodings, payload schemas, and edge-case samples are pinned in [fixtures/frames.json](fixtures/frames.json); both test suites MUST load the same fixtures to verify bidirectional encode/decode parity.

Related docs: [Dotrack Mirror User Manual](../../docs/usage/en/dotrack-plugin-mirror/quickstart.md) · [Self-Hosted Go Relay Guide](../../docs/usage/en/dotrack-plugin-mirror/relay.md)

## 1. Transport and Binary Frame Format

All `mirror-v1` frames are carried inside WebSocket `BinaryMessage` payloads. Each WebSocket binary message contains exactly one complete frame:

```text
 0       1       2       3       4       5       6       7       8...
+-------+-------+-------+-------+-------+-------+-------+-------+-----------+
| Ver=1 | Type  |           StreamID (uint32 BE)        | Flags | Payload.. |
+-------+-------+-------+-------+-------+-------+-------+-------+-----------+
  1 byte  1 byte                4 bytes                  2 bytes  0..N bytes
```

- `Version` (`uint8`): fixed to `1`. Decoders MUST reject any version other than `1` (`unsupported_version`).
- `Type` (`uint8`): see the frame type table in Section 3. Decoders MUST reject undefined frame types (`unknown_frame_type`).
- `StreamID` (`uint32`, big-endian):
  - `0`: session-level control channel (authentication, heartbeat, end-to-end probes, control RPCs);
  - `>= 1`: per-execution or per-transfer stream ID. On `/tunnel/v1`, the relay monotonically allocates unique non-zero `StreamID` values within the session; on `/exec/v1`, the caller always uses `StreamID = 1`, and the relay rewrites and maps `StreamID` bidirectionally.
- `Flags` (`uint16`, big-endian bitmask):
  - `0x0000` (`FlagNone`): no flags set;
  - `0x0001` (`FlagFin`): terminal frame for that direction/message (for example, `STDIN_DATA` with `FlagFin` indicates stdin EOF; `STDOUT_DATA`/`STDERR_DATA` with `FlagFin` indicates EOF on that stream; `EXEC_EXIT` and `STREAM_RESET` always set `FlagFin`);
  - `0x0002` (`FlagBinary`): marks `Payload` as an opaque raw byte stream (used by `STDIN_DATA`, `STDOUT_DATA`, `STDERR_DATA`, and `FILE_CHUNK`);
  - `0x0004` (`FlagEncrypted`): Stage 3 end-to-end encryption flag indicating that the `Payload` of `STDIN_DATA`/`STDOUT_DATA`/`STDERR_DATA` (or `FILE_CHUNK`) is encrypted using the X25519 + HKDF-SHA256 + AES-256-GCM construction in Section 9.2 (the relay MUST blindly forward `Flags` and `Payload`).
- Frames shorter than 8 bytes MUST be rejected by decoders (`frame_too_short`).

## 2. Protocol Constants and Limits

| Constant | Value | Description |
| --- | --- | --- |
| `Version` | `1` | Major protocol version |
| `HeaderSizeBytes` | `8` | Fixed big-endian header size in bytes |
| `MaxChunkBytes` | `65536` | Maximum data payload size per frame (64 KiB) |
| `StreamWindowBytes` | `524288` | Initial per-stream per-direction sliding window (512 KiB) |
| `WindowReplenishThresholdBytes` | `262144` | Cumulative consumed bytes threshold (256 KiB) to immediately emit `STREAM_WINDOW` |
| `MaxConcurrentStreams` | `64` | Default maximum concurrent execution streams per relay tunnel |
| `MaxWSMessageSize` | `1048576` | Maximum WebSocket message size in bytes (1 MiB) |
| `HeartbeatIntervalSeconds` | `20` | Tunnel heartbeat interval (seconds) |
| `HeartbeatTimeoutSeconds` | `10` | Baseline heartbeat wait timeout (seconds); active inbound frames may extend a bounded grace window, and write timeouts are relaxed to `3 * HeartbeatTimeout` |

## 3. Frame Type Table

| Value | Name | JSON Key | StreamID | Default Direction | Priority Queue | Payload Type |
| --- | --- | --- | --- | --- | --- | --- |
| `1` | `AUTH_HELLO` | `authHello` | `0` | Agent → Relay | Control | UTF-8 JSON |
| `2` | `AUTH_OK` | `authOk` | `0` | Relay → Agent | Control | UTF-8 JSON |
| `3` | `AUTH_ERROR` | `authError` | `0` | Relay → Peer | Control | UTF-8 JSON |
| `4` | `PING` | `ping` | `0` | Bidirectional | Control | Raw bytes or JSON |
| `5` | `PONG` | `pong` | `0` | Bidirectional | Control | Verbatim echo or JSON |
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
| `22` | `STDIN_DATA` | `stdinData` | `>= 1` | Caller → Relay → Agent | Data | Raw binary bytes |
| `23` | `STDOUT_DATA` | `stdoutData` | `>= 1` | Agent → Relay → Caller | Data | Raw binary bytes |
| `24` | `STDERR_DATA` | `stderrData` | `>= 1` | Agent → Relay → Caller | Data | Raw binary bytes |
| `25` | `EXEC_SIGNAL` | `execSignal` | `>= 1` | Caller → Relay → Agent | Control | UTF-8 JSON |
| `26` | `EXEC_EXIT` | `execExit` | `>= 1` | Agent → Relay → Caller | Data | UTF-8 JSON |
| `30` | `FILE_OPEN` | `fileOpen` | `>= 1` | Caller → Relay → Agent | Data | UTF-8 JSON |
| `31` | `FILE_READY` | `fileReady` | `>= 1` | Agent → Relay → Caller | Data | UTF-8 JSON |
| `32` | `FILE_CHUNK` | `fileChunk` | `>= 1` | Bidirectional (by direction) | Data | Raw binary bytes |
| `33` | `FILE_DONE` | `fileDone` | `>= 1` | Bidirectional (terminal carries `FlagFin`) | Data | UTF-8 JSON |
| `40` | `STREAM_WINDOW` | `streamWindow` | `>= 1` | Bidirectional | Control | UTF-8 JSON |
| `41` | `STREAM_RESET` | `streamReset` | `>= 0` | Bidirectional | Control | UTF-8 JSON |

**Queue Preemption Rule**: Senders maintain `controlCh` (high priority) and `dataCh` (data queue). All `StreamID == 0` frames (`AUTH_*`, `PING`/`PONG`, `PAIR_*`, `GRANT_REVOKED*`, `GRANT_SELF_REVOKE*`, `DEVICE_AUTH_*`, `JOB_CONTROL*`) as well as `EXEC_SIGNAL`, `STREAM_WINDOW`, and `STREAM_RESET` strictly preempt data frames so high-throughput output cannot starve heartbeats, pairing/auth/self-revoke RPCs, revocation notices, signals, or flow-control window replenishment. `EXEC_OPEN`, `EXEC_STARTED`, `STDIN_DATA`, `STDOUT_DATA`, `STDERR_DATA`, `EXEC_EXIT`, and `FILE_OPEN`, `FILE_READY`, `FILE_CHUNK`, `FILE_DONE` flow in FIFO order on the data queue so per-stream lifecycle and data ordering are preserved.

## 4. JSON Payload Contracts

All JSON keys use `camelCase`. Unknown fields MUST be ignored for forward compatibility.

### 4.1 `AUTH_HELLO` (type=1, streamId=0, flags=FlagFin)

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

- Authentication uses the host's persistent Ed25519 device identity exclusively (no compatibility with legacy symmetric `agentSecret`): `deviceId` MUST match the `clientDeviceId` regex, `keyAlgorithm` is fixed to `"ed25519"`, and `publicKey` is the 32-byte raw public key encoded with unpadded `base64url` (43 characters).

### 4.1.1 `AUTH_CHALLENGE` (type=6, streamId=0, flags=FlagFin)

```json
{
  "challengeId": "tchl_0123456789abcdef01234567",
  "nonce": "tunnel_nonce_fixture_0123456789abcdef012345",
  "expiresAt": "2026-12-17T09:15:30Z"
}
```

### 4.1.2 `AUTH_RESPONSE` (type=7, streamId=0, flags=FlagFin)

```json
{
  "challengeId": "tchl_0123456789abcdef01234567",
  "signature": "<64B raw Ed25519 signature base64url (86 chars)>"
}
```

### 4.2 `AUTH_OK` (type=2, streamId=0, flags=FlagFin)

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

### 4.3 `AUTH_ERROR` (type=3, streamId=0, flags=FlagFin)

```json
{
  "code": "auth_failed",
  "message": "Invalid agent credentials"
}
```

### 4.4 `EXEC_OPEN` (type=20, streamId>=1, flags=FlagNone)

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

- `clientDeviceId` / `deviceAuthToken` (Stage 2 zero-trust device authentication): the relay MUST NEVER validate, log, or persist `deviceAuthToken`; it MUST pass it through untouched to the target Agent A for local verification.
- `callerToken` (**legacy reserved / deprecated; current clients do not send it**): retained in Go/.NET JSON structs and historical `fixtures/frames.json` samples solely for cross-version wire compatibility. Current `dotrack-plugin-mirror` builds have removed the `callerToken` authentication path; relays still MUST NEVER validate, log, or persist this field.
- `argv`: required non-empty string array. When `shell == false`, `argv[0]` is invoked directly as the executable and `argv[1..]` are passed as arguments without shell interpretation. When `shell == true`, commands run via `cmd.exe /c` on Windows and `/bin/sh -c` on Unix (when `argv.length == 1`, `argv[0]` is passed verbatim; when `argv.length > 1`, Unix executes `/bin/sh -c 'exec "$@"' _ <argv...>` and Windows safely joins arguments with standard spacing for `cmd.exe /c`).
- `cwd` (optional), `env` (optional map of additional environment variables), `timeoutSec` (`<= 0` uses the Agent's default maximum timeout).
- `hasStdin`: if `false`, the Agent closes child stdin immediately after spawning to prevent hangs waiting on standard input.

### 4.5 `EXEC_STARTED` (type=21, streamId>=1, flags=FlagNone)

```json
{
  "requestId": "req_01",
  "pid": 12345,
  "startedAt": "2026-12-17T05:00:00Z",
  "grantId": "grt_0123456789abcdef"
}
```

- `grantId` (optional): populated by Agent A when authorized via Stage 2 device auth. The relay binds `grantId` to the `StreamHandle` so a subsequent `GRANT_REVOKED` frame immediately terminates all in-flight streams associated with that grant.

### 4.6 `STDIN_DATA` / `STDOUT_DATA` / `STDERR_DATA` (type=22/23/24)

- `Flags` includes `FlagBinary` (`0x0002`), and adds `FlagFin` (`0x0003`) when closing that channel.
- `Payload` holds `0..MaxChunkBytes` arbitrary raw bytes (lossless passthrough of NUL `0x00` and non-UTF-8 binary data).

### 4.7 `EXEC_SIGNAL` (type=25, streamId>=1, flags=FlagNone)

```json
{
  "signal": "SIGINT"
}
```

Valid `signal` values: `"SIGINT"`, `"SIGTERM"`, `"SIGKILL"`.

### 4.8 `EXEC_EXIT` (type=26, streamId>=1, flags=FlagFin)

```json
{
  "requestId": "req_01",
  "exitCode": 0,
  "timedOut": false,
  "cancelled": false,
  "durationMs": 42
}
```

The Agent MUST flush all child `STDOUT_DATA` and `STDERR_DATA` frames before sending `EXEC_EXIT`. If the child executable does not exist, the Agent writes an error diagnostic to `STDERR_DATA` and sends `EXEC_EXIT` with `exitCode: 127`.

### 4.9 `STREAM_WINDOW` (type=40, streamId>=1, flags=FlagNone)

```json
{
  "deltaBytes": 262144
}
```

### 4.10 `STREAM_RESET` (type=41, streamId>=0, flags=FlagFin)

```json
{
  "code": "agent_offline",
  "reason": "Target agent is not connected"
}
```

## 5. Identifiers, Error Codes, and Exit Codes

- **`agentId` regex**: `^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$` (2–64 characters, starts with an ASCII letter or digit, allows `.`, `_`, `-`; defaults to the local `deviceId`).
- **`clientDeviceId` regex**: `^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$` (4–64 characters; defaults to a readable unique `<hostname-slug>-<6-lowercase-hex>`, falling back to `host-<6-lowercase-hex>` for non-ASCII hostnames).
- **Standard error codes**:
  - Stage 1 core codes: `auth_failed`, `caller_auth_failed` (legacy reserved/deprecated; current clients use Ed25519 device auth exclusively), `agent_offline`, `invalid_agent_id`, `invalid_request`, `max_streams_reached`, `exec_start_failed`, `stream_overflow`, `tunnel_disconnected`, `unauthorized`, `internal_error`
  - Stage 2 device auth codes: `device_not_trusted`, `device_revoked`, `invalid_device_auth`, `invalid_device_signature`, `challenge_expired`, `device_token_expired`, `pairing_expired`, `pairing_rejected`, `pairing_rate_limited`
  - Stage 3 policy/E2EE/job codes: `policy_denied`, `e2ee_required`, `e2ee_handshake_failed`, `job_not_found`
  - One-time join code extension: `join_code_invalid`
  - File transfer extension (Stage 5 Phase 1): `file_not_found`, `file_exists`, `is_directory`, `path_denied`, `file_too_large`, `insufficient_space`, `checksum_mismatch`, `transfer_aborted`, `transfer_timeout`
- **Caller-side `dotrack mirror exec` process exit codes**:
  - Remote command completed normally: propagates remote `exitCode` verbatim (`0–255`);
  - Transport / auth / offline / disconnect / timeout error: `255` (also prints `[mirror:<errorCode>] <message>` to `stderr`, and sets `transportOk: false` in `--output json`);
  - Local CLI usage/validation error: `2`;
  - Local `Ctrl+C` interrupt when remote `EXEC_EXIT` does not arrive within the grace period: `130`.

## 6. HTTP and WebSocket Endpoint Contracts

- `GET /healthz`: unauthenticated; returns `200 OK` JSON:
  `{"status":"ok","mode":"direct_tls|trusted_proxy|http","version":"...","onlineAgents":1}`.
- `GET /v1/agents` and `GET /v1/agents/{agentId}`: **authentication required**, supporting either method (failure returns `401` JSON `{"code":"unauthorized","message":"..."}`):
  1. `Authorization: Bearer <token>` (constant-time SHA-256 comparison against relay `--api-token`);
  2. Ed25519 request signature headers from a registered, non-revoked Agent device (see Section 10.2: `X-Mirror-Agent-Id`, `X-Mirror-Device-Id`, `X-Mirror-Timestamp`, `X-Mirror-Signature`).
  Returns `200 OK` JSON where `AgentSnapshot` includes `deviceId` and `fingerprint`.
- `GET /tunnel/v1` (WSS): Agent A outbound persistent tunnel, enforcing the 3-step Ed25519 challenge-signature handshake (no symmetric `agentSecret` compatibility):
  1. Agent sends `AUTH_HELLO` (`1`) declaring `agentId`, `deviceId`, `keyAlgorithm="ed25519"`, and `publicKey`;
  2. Relay validates format, revocation state, existing public key binding, and `autoRegister`/`maxAgents`, then sends a one-time `AUTH_CHALLENGE` (`6`);
  3. Agent signs the canonical tunnel auth message with its private key and replies with `AUTH_RESPONSE` (`7`);
  4. Relay verifies the signature and atomically completes authentication or initial TOFU public-key binding (`agents.json` Schema v2) under lock, increments `generation` monotonically, closes any previous connection with WebSocket close code `4001`, and returns `AUTH_OK` (`2`). Any failure returns `AUTH_ERROR` (`3`) and closes the WebSocket with code `4401`.
- `GET /exec/v1` (WSS, optional query parameter `?agent=<agentId>`):
  - First frame `EXEC_OPEN` (`streamId = 1`): routes to the target online Agent, allocates a new tunnel `streamId`, and bidirectionally bridges all stream frames plus `STREAM_WINDOW`/`EXEC_SIGNAL`/`STREAM_RESET`. Sends `STREAM_RESET` and closes if the target is unavailable.
  - First frame `FILE_OPEN` (`streamId = 1`): validates `agentId` and the relay's concurrent file-transfer stream quota, then reuses `StreamHandle` to blindly proxy `FILE_OPEN`/`FILE_READY` (binding `grantId` for live `GRANT_REVOKED` cancellation)/`FILE_CHUNK`/`FILE_DONE`/`STREAM_WINDOW`/`STREAM_RESET`. Closes cleanly once Agent → Caller `FILE_DONE` with `FlagFin` is forwarded.
  - First frame `PING` (`streamId = 0`, optional payload `{"agentId":"...","clientTsMs":...}`): relay sends a correlated `PING` over the target online Agent's tunnel, awaits `PONG`, and replies with `PONG` (`streamId = 0`) payload `{"agentId":"...","agentOnline":true,"generation":1,"relayRttMs":3,"clientTsMs":...}`. If offline, sends `STREAM_RESET` (`code: "agent_offline"`).

## 7. Stage 2 Zero-Trust Device Authentication and Pairing (`mirror-device-auth`)

Cross-language deterministic Ed25519 vectors and control frame samples are pinned in [fixtures/device_auth.json](fixtures/device_auth.json).

### 7.1 Ed25519 Keys and Canonical Signing Formats

- Algorithm identifier: `ed25519` (RFC 8032).
- Public key and private seed encoding: 32 raw bytes encoded as unpadded `base64url` (43 characters). Signature: 64 raw bytes encoded as unpadded `base64url` (86 characters).
- Public key fingerprint: lowercase 16-character hex string of the first 8 bytes of `SHA-256(pubKey32)`.
- Domain-separated canonical signing messages (UTF-8, LF `\n` delimited, no trailing newline):
  1. Pairing proof of possession (`clientProof`):
     ```text
     dotrack-mirror-v1:pair-proof
     <agentId>
     <clientDeviceId>
     <clientKeyAlgorithm>
     <clientPublicKey>
     <clientProofIssuedAt>
     ```
     Agent A MUST verify both signature validity and `|now - clientProofIssuedAt| <= 300s`.
  2. Device challenge signature (`signature`):
     ```text
     dotrack-mirror-v1:device-auth
     <agentId>
     <clientDeviceId>
     <challengeId>
     <nonce>
     ```
     Agent A MUST burn the single-use `challengeId` (30s TTL) on first verification attempt to prevent replay.

### 7.2 Control Frame Payloads (`type = 10..17`, `streamId = 0`, `flags = FlagFin`)

- `PAIR_REQUEST` (`10`): `{ requestId, agentId, deviceLabel, confirmCode, expiresAt, clientDeviceId, clientKeyAlgorithm, clientPublicKey, clientFingerprint, clientProof, clientProofIssuedAt, joinProof? }` (where `confirmCode` is a legacy reserved/deprecated compatibility field still emitted by the Go relay and kept in fixtures for wire compatibility; current `.NET` clients and Agents have removed the 6-digit manual confirmation workflow and authenticate exclusively via `joinProof` per Section 11)
- `PAIR_DECISION` (`11`): `{ requestId, approved, grantId?, clientDeviceId?, agentDeviceId?, agentPublicKey?, agentFingerprint?, reason? }`
- `GRANT_REVOKED` (`12`): `{ grantId, clientDeviceId? }`
- `GRANT_REVOKED_ACK` (`13`): `{ grantId, closedStreams }`
- `DEVICE_AUTH_CHALLENGE` (`14`): `{ requestId, agentId, clientDeviceId }`
- `DEVICE_AUTH_CHALLENGE_RESULT` (`15`): `{ requestId, ok, errorCode?, challengeId?, nonce?, agentId?, expiresAt? }`
- `DEVICE_AUTH_EXCHANGE` (`16`): `{ requestId, agentId, challengeId, clientDeviceId, signature }`
- `DEVICE_AUTH_EXCHANGE_RESULT` (`17`): `{ requestId, ok, errorCode?, grantId?, deviceToken?, agentId?, expiresAt? }`

### 7.3 Relay Pairing and Device Auth HTTP Endpoints

- `POST /v1/pairings`: accepts `{ agentId, deviceLabel, clientDeviceId, clientKeyAlgorithm, clientPublicKey, clientProof, clientProofIssuedAt, joinProof? }`. The relay enforces IP, per-agent, and global rate/pending limits (defaults: `10/min` per IP, `5` pending per agent, `256` global; returns `429` + `Retry-After: 30` when exceeded), generates `pair_<32hex>`, the legacy compatibility field `confirmCode` (no longer used for manual approval by current `dotrack-plugin-mirror`), and a 32-byte base64url `claimSecret` (default TTL `120s`, max `180s`), dispatches `PAIR_REQUEST` over the tunnel, and returns `200 OK` `{ requestId, agentId, confirmCode, claimSecret, status: "pending", expiresAt }`. Current clients (`dotrack mirror join <dmj1_...>`) always supply `joinProof`; missing or invalid `joinProof` is rejected by current Agents (`join_code_invalid`).
- `GET /v1/pairings/{requestId}`: requires header `X-Mirror-Claim-Secret: <claimSecret>` (constant-time check; missing, invalid, or expired returns `404` `pairing_expired`). Returns `200 OK` `{ requestId, agentId, confirmCode, status: "pending|approved|rejected|expired|offline", grantId?, expiresAt }` (`confirmCode` retained for wire compatibility only).
- `POST /v1/auth/challenge`: accepts `{ agentId, clientDeviceId }`; rate-limited by the relay and proxied via tunnel RPC `DEVICE_AUTH_CHALLENGE` to online Agent A. Returns `200 OK` `{ challengeId, nonce, agentId, expiresAt }`, `403` (`device_not_trusted` / `device_revoked`), or `503` (`agent_offline`).
- `POST /v1/auth/exchange`: accepts `{ agentId, challengeId, clientDeviceId, signature }`; rate-limited by the relay and proxied via tunnel RPC `DEVICE_AUTH_EXCHANGE` to Agent A. Returns `200 OK` `{ status: "authorized", agentId, grantId, deviceToken, expiresAt }` (the relay MUST NEVER log or persist `deviceToken`), `401` (`invalid_device_signature` / `challenge_expired`), or `403` (`device_revoked`).

## 8. Relay Multi-Platform Artifact Naming and Checksum Contract

- Default GitHub Releases repository: `leoninew/dotrack-plugins`
- Default download base URL: `https://github.com/<repo>/releases/download/dotrack-plugin-mirror-relay-v<version>`
- Asset filenames: `dotrack-plugin-mirror-relay-<version>-<os>-<arch>` (with `.exe` suffix on Windows):
  - `dotrack-plugin-mirror-relay-<version>-linux-amd64`
  - `dotrack-plugin-mirror-relay-<version>-linux-arm64`
  - `dotrack-plugin-mirror-relay-<version>-windows-amd64.exe`
  - `dotrack-plugin-mirror-relay-<version>-darwin-arm64`
  - `dotrack-plugin-mirror-relay-<version>-darwin-amd64`
- Checksum manifest: `checksums.txt` (standard `sha256sum` format: `<64-lowercase-hex>  <filename>` per line). The plugin MUST strictly verify SHA-256 before atomically moving the binary into place and executing it.

## 9. Stage 3 Policy, Capabilities, End-to-End Encryption, and Background Jobs (`mirror-stage3`)

Cross-language deterministic RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM test vectors, capability samples, and `JOB_CONTROL` frame samples are pinned in [fixtures/stage3.json](fixtures/stage3.json).

### 9.1 Agent Capability Advertisement and Discovery

- `AUTH_HELLO` adds optional fields `tags?: string[]` and `capabilities?: AgentCapabilitiesPayload`:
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
- The relay stores `tags` and `capabilities` in the online session snapshot and returns them verbatim via `GET /v1/agents` (supporting optional `?tag=<tag>` filtering) and `GET /v1/agents/{agentId}` (authenticated via Bearer token or device Ed25519 signature per Sections 6 and 10.2; returns `200 { "agent": ... }` when online or `404 agent_offline` when offline).

### 9.2 Optional End-to-End Payload Encryption (X25519 + HKDF-SHA256 + AES-256-GCM)

- Algorithm identifier: `x25519-aes256gcm`. Per-frame overhead: `24` bytes (8B `seq` + 16B GCM tag). When E2EE is active, max plaintext per frame is `65512` bytes (wire ciphertext payload `<= 65536` bytes; bidirectional sliding windows always account against wire `Payload.Length`).
- **0-RTT Ephemeral Key Exchange**:
  - `EXEC_OPEN` carries `e2ee: { "algorithm": "x25519-aes256gcm", "ephemeralPublicKey": "<32B base64url>" }`;
  - Agent A generates an ephemeral X25519 key pair, derives the shared secret (rejecting all-zero low-order points), and returns `e2ee: { "algorithm": "x25519-aes256gcm", "ephemeralPublicKey": "<32B base64url>" }` (plus the Ed25519 anti-MITM fields required by Section 10.3) in `EXEC_STARTED`;
  - When `--e2ee` is enabled, Caller B MUST wait for `EXEC_STARTED.e2ee` to initialize the cipher session before sending encrypted `STDIN_DATA`. If the Agent enforces `--require-e2ee` and a request lacks valid `e2ee`, Agent A immediately rejects with `STREAM_RESET("e2ee_required")`.
- **Key Derivation and Per-Channel Replay-Safe Nonces**:
  - `salt = SHA-256(UTF8("dotrack-mirror-v1:e2ee-salt\n" + requestId + "\n" + clientPubB64 + "\n" + agentPubB64))` (32 bytes);
  - `c2aMaterial (44B) = HKDF-SHA256(sharedSecret, salt, "dotrack-mirror-v1:e2ee:c2a")` → `c2aKey = [0..32]`, `c2aBaseIv = [32..44]` (for `STDIN_DATA`);
  - `a2cMaterial (44B) = HKDF-SHA256(sharedSecret, salt, "dotrack-mirror-v1:e2ee:a2c")` → `a2cKey = [0..32]`, `a2cBaseIv = [32..44]` (for `STDOUT_DATA` and `STDERR_DATA`);
  - Each of the three data channels (`STDIN_DATA=22`, `STDOUT_DATA=23`, `STDERR_DATA=24`) maintains an independent strictly monotonic `uint64` sequence number `seq` starting at `0`:
    - `nonce = copy(baseIv)`, `nonce[0] ^= byte(frameType)`, `nonce[4..12] ^= BigEndianUint64(seq)`;
    - 35-byte AAD (omits `StreamID`, immune to relay stream-ID rewriting): `UTF8("dotrack-mirror-v1:frame") || [Ver=1] || [FrameType] || [Flags BE16] || [Seq BE64]`;
    - Encrypted frames set `FlagEncrypted (0x0004)` with wire payload layout: `[Seq BE64 (8B)] || [Ciphertext (N B)] || [GCM Tag (16B)]` (even empty FIN frames MUST be encrypted so `FlagFin` is authenticated).
  - Receivers strictly validate `FlagEncrypted`, channel `seq == expectedSeq`, and the AES-256-GCM authentication tag. Any tampering, replay, reordering, or plaintext downgrade immediately aborts execution with `STREAM_RESET("e2ee_handshake_failed")`.

### 9.3 Background Async Jobs and `JOB_CONTROL` Frames (`type = 18..19`)

- `EXEC_OPEN` adds optional `detach?: bool`; `EXEC_STARTED` adds optional `jobId?: string` (format `job_<16hex>`). When `detach == true`, Agent A performs full auth and policy checks, spawns the job in the background, persists metadata/logs under `<DataDir>/mirror/jobs/<jobId>/` (`0600`), and immediately replies with `EXEC_STARTED` (containing `jobId`) and `EXEC_EXIT(exitCode: 0)`.
- Control frame `JOB_CONTROL` (`18`, `streamId = 0`, `Control` priority):
  `{ requestId, agentId, action ("list"|"status"|"logs"|"cancel"), jobId?, tailBytes?, clientDeviceId?, deviceAuthToken?, callerToken? }` (`callerToken` is a legacy reserved/deprecated field not sent by current clients).
- Control frame `JOB_CONTROL_RESULT` (`19`, `streamId = 0`, `Control` priority):
  `{ requestId, ok, errorCode?, message?, jobs?, job?, stdout?, stderr?, truncated? }`.
- Relay endpoint `POST /v1/jobs`: accepts `{ agentId, action, jobId?, tailBytes?, clientDeviceId?, deviceAuthToken?, callerToken? }`, validates `agentId` and `action`, enforces IP rate limiting, and proxies `JOB_CONTROL`/`JOB_CONTROL_RESULT` over the tunnel to online Agent A (`callerToken` is kept only for wire compatibility and is not sent by current clients; the relay MUST NEVER log or persist `callerToken`/`deviceAuthToken`). Returns `200 OK` when `ok == true`, or maps errors semantically to `400`/`401`/`403`/`404 (job_not_found)`/`429`/`503 (agent_offline)`.

## 10. Stage 4 Unified Dual-Role Ed25519 Identity and Anti-MITM (`mirror-unified-identity`)

Cross-language deterministic vectors (RFC 8032 Vector 2 Agent identity) and frame samples are pinned in [fixtures/unified_identity.json](fixtures/unified_identity.json). Stage 4 completely removes symmetric `agentSecret` (no backward compatibility), unifying a single Ed25519 identity per machine across caller, agent, and relay.

### 10.1 Tunnel Challenge-Signature Canonical Message (`/tunnel/v1`)

Domain-separated canonical message (UTF-8, LF `\n` delimited, no trailing newline):

```text
dotrack-mirror-v1:tunnel-auth
<agentId>
<deviceId>
<publicKey>
<challengeId>
<nonce>
```

- `challengeId` format is `tchl_<24-lowercase-hex>` (12 random bytes); `nonce` is 32 random bytes encoded as unpadded `base64url` (43 characters). TTL is bounded by relay `heartbeatTimeout`, scoped to a single WebSocket handshake, and never replayed.
- Relay `agents.json` uses **Schema v2** (`agentId`, `deviceId`, `keyAlgorithm`, `publicKey`, `fingerprint`, `revoked`, `createdAt`, `updatedAt`, `revokedAt` only). Symmetric secrets and legacy v1 fallback branches are strictly forbidden.

### 10.2 Relay Read-Only HTTP API Device Signature Auth (`GET /v1/agents`, `GET /v1/agents/{agentId}`)

In addition to `Authorization: Bearer <MIRROR_RELAY_API_TOKEN>`, a registered, non-revoked Agent device may authenticate with four Ed25519 signature headers:

- `X-Mirror-Agent-Id: <agentId>`
- `X-Mirror-Device-Id: <deviceId>`
- `X-Mirror-Timestamp: <RFC3339 UTC timestamp>` (relay enforces `|now - timestamp| <= 300s`)
- `X-Mirror-Signature: <64B Ed25519 signature base64url>`

Domain-separated canonical message (`PATH` excludes the query string):

```text
dotrack-mirror-v1:relay-api
<METHOD>
<PATH>
<agentId>
<deviceId>
<timestamp>
```

### 10.3 Pairing Public-Key Pinning and Anti-MITM E2EE Handshake

- **Pairing Pinning**: `PAIR_DECISION` (`approved=true`) and `GET /v1/pairings/{requestId}` return `agentDeviceId`, `agentPublicKey`, and `agentFingerprint` (the relay verifies they match the active authenticated tunnel session's `deviceId`/`publicKey` to prevent spoofing). The client `dotrack mirror join <dmj1_...>` (legacy `dotrack mirror pair` has been removed) verifies the fingerprint and persists the pinned key tuple in `<DataDir>/mirror/paired-targets.json`.
- **Anti-MITM E2EE Signature**: `EXEC_STARTED.e2ee` (and `FILE_READY.e2ee`) MUST carry `agentDeviceId`, `agentPublicKey`, and `signature` (unsigned E2EE handshake responses are rejected):
  ```text
  dotrack-mirror-v1:e2ee-handshake
  <requestId>
  <agentId>
  <agentDeviceId>
  <clientEphemeralPublicKey>
  <agentEphemeralPublicKey>
  ```
  The Agent signs this message with its persistent Ed25519 private key. The client MUST verify signature validity, and whenever `<DataDir>/mirror/paired-targets.json` contains a pinned key for `agentId`, MUST verify exact equality of `agentPublicKey` and `agentDeviceId`. Any missing field, invalid signature, or mismatch immediately aborts with `STREAM_RESET("e2ee_handshake_failed")`.

## 11. One-Time Join-Code Unattended Pairing (`mirror-join-code`)

Cross-language deterministic HMAC-SHA256 vectors, normalization samples, and `PAIR_REQUEST` payload samples are pinned in [fixtures/join_code.json](fixtures/join_code.json). This extension enables unattended pairing via short-lived, single-use join codes issued on the target host **without ever exposing plaintext join codes to the relay**. As of `20261220-mirror-compat-cleanup`, current `dotrack-plugin-mirror` builds have removed the legacy 6-digit manual approval flow (`trust pending|approve|reject`); this mechanism combined with Section 13 `dmj1_` tokens is the sole supported pairing channel (the Go relay and fixtures retain the `confirmCode` wire field for cross-version compatibility).

### 11.1 Join-Code Format and Policy

- **Alphabet**: 30-character Crockford Base32 subset `ABCDEFGHJKMNPQRSTVWXYZ23456789` (excludes visually ambiguous `0`/`O`/`1`/`I`/`L`).
- **Length and Display Format**: 8 random characters (40 bits of cryptographic entropy), formatted as `XXXX-XXXX` (for example, `K7M9-P2XQ`).
- **Normalization Rule**: strip hyphens `-` and whitespace, convert to uppercase, and strictly validate length `8` with every character in the alphabet above.
- **Default Policy**: default TTL `300s` (5 minutes; allowed range `30..3600s`), default `maxUses = 1` (max `20`; burned immediately upon consumption by default), locked and destroyed after `5` failed verification attempts. Persisted in `<DataDir>/mirror/join-codes.json` (atomic writes + cross-process lock + Unix `0600`; pruned immediately once exhausted, expired, or locked).

### 11.2 Zero-Exposure `joinProof` Calculation and Passthrough

When calling `POST /v1/pairings`, a client may include optional `joinProof` (max length `128` characters, unpadded `base64url`):

- **Domain-separated canonical message** (UTF-8, LF `\n` delimited, reusing `clientProofIssuedAt` from `POST /v1/pairings`):
  ```text
  dotrack-mirror-v1:join-proof
  <agentId>
  <clientDeviceId>
  <clientPublicKey>
  <clientProofIssuedAt>
  ```
- **Proof calculation**: `joinProof = base64url_nopad(HMAC-SHA256(key=UTF8(normalizedJoinCode), msg=UTF8(canonicalMessage)))` (32-byte digest → 43 characters).
- **Blind relay passthrough**: the relay checks only the length bound (`<= 128`) and forwards `joinProof` verbatim in `PAIR_REQUEST (10)` to the target Agent. It MUST NEVER log or persist plaintext `joinProof`.
- **Local Agent verification**:
  1. First verify `clientProof` (Ed25519 signature, `±300s` clock window, fingerprint);
  2. When `PAIR_REQUEST.joinProof` is non-empty, compare in constant time against expected `HMAC-SHA256` digests for locally active join codes:
     - **Match**: decrement remaining uses (delete immediately when zero), approve and write to `trusted-devices.json`, and immediately return `PAIR_DECISION(approved=true, grantId, agentDeviceId, agentPublicKey, agentFingerprint)` on the control queue (client completes public-key pinning with zero manual prompts);
     - **Mismatch / no active code / expired**: increment failure counter (destroying the code on the 5th failure) and immediately return `PAIR_DECISION(approved=false, reason="join_code_invalid")`; the client fails fast with `[mirror:join_code_invalid]` (exit code `255`).
  3. When `PAIR_REQUEST.joinProof` is empty, current `.NET` Agents immediately return `PAIR_DECISION(approved=false, reason="join_code_invalid")` (the legacy 6-digit confirmation code and `dotrack mirror trust approve` workflow are removed).
- **Added error code**: `join_code_invalid`.

## 12. Native Chunked File Transfer and Resume (`mirror-file-transfer`)

Cross-language deterministic constants, frame samples, and plaintext/E2EE `FILE_CHUNK` vectors are pinned in [fixtures/file_transfer.json](fixtures/file_transfer.json). Reusing the existing `/exec/v1` WebSocket endpoint and outbound agent tunnel, this extension adds flow-controlled chunked file transfers, default resume, explicit `--overwrite` protection, streaming `SHA-256` atomic commits, and E2EE while keeping the relay **zero-disk, zero-new-routes, and zero-new-dependencies**.

### 12.1 File Stream Constants and Limits

| Constant | Value | Description |
| --- | --- | --- |
| `DefaultFileChunkBytes` | `65536` | Default chunk size (64 KiB; low per-frame drain latency and fast control-frame preemption on low-bandwidth public links) |
| `MinFileChunkBytes` | `65536` | Minimum chunk size (64 KiB) |
| `MaxFileChunkBytes` | `524288` | Maximum chunk size (512 KiB; well below `MaxWSMessageSize = 1 MiB`) |
| `DefaultFileWindowBytes` | `524288` | Default file-stream sliding window (512 KiB; emits `STREAM_WINDOW` every `windowBytes / 2` consumed, balancing anti-bufferbloat on 1–5 Mbps links with 50+ Mbps throughput; high-BDP links can raise up to `4m`) |
| `MinFileWindowBytes` | `524288` | Minimum file-stream sliding window (512 KiB) |
| `MaxFileWindowBytes` | `4194304` | Maximum file-stream sliding window (4 MiB) |
| `DefaultFileIdleTimeoutSeconds` | `60` | No-progress idle timeout in seconds (replaces fixed total-duration timeout) |
| `DefaultMaxTransferStreams` | `8` | Default concurrent file transfer stream quota on Go relay (`--max-transfer-streams`) |

### 12.2 File Stream Frame Contracts (`type = 30..33`, `streamId >= 1`)

- **`FILE_OPEN` (`30`, `flags = FlagNone`, Caller → Relay → Agent)**:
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
  - `direction` MUST be `"upload"` or `"download"`; `remotePath` MUST be non-empty.
  - For `upload`, `fileSize >= 0`. For `download`, if a local `.part` file exists and `resume == true`, the client populates `resumeOffset > 0` and `resumePrefixSha256` (64-char lowercase hex SHA-256 of the existing `.part` file).
  - The relay MUST NEVER validate, log, or persist `deviceAuthToken` or file contents; `callerToken` remains only as a legacy deprecated optional struct field and is not sent by current clients (and MUST NOT be logged or persisted).

- **`FILE_READY` (`31`, `flags = FlagNone`, Agent → Relay → Caller)**:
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
  - When forwarding `FILE_READY`, the relay extracts `grantId` and binds it to `StreamHandle` so live `GRANT_REVOKED` immediately cancels active transfers.
  - `chunkSize` and `windowBytes` reflect the negotiated values clamped to protocol limits.
  - `upload` resume: if a sibling `.part` file exists on the Agent with `0 < partLen <= fileSize` and `resume == true`, the Agent hashes the `.part` file and returns `resumeOffset = partLen` and `resumePrefixSha256`. The client verifies its local source `[0..resumeOffset)` SHA-256 matches before resuming from `resumeOffset` (on mismatch, it MUST emit `STREAM_RESET("checksum_mismatch")` and instruct the user to retry with `--no-resume`, never silently splicing mismatched data).
  - `download` resume: the Agent checks whether `[0..req.resumeOffset)` of the target file matches `req.resumePrefixSha256`; if so it echoes `resumeOffset = req.resumeOffset`, otherwise it safely falls back to `resumeOffset = 0` (the client truncates its local `.part` and downloads from byte 0).

- **`FILE_CHUNK` (`32`, `flags = FlagBinary [| FlagEncrypted] [| FlagFin]`)**:
  - Unidirectional stream per transfer direction (`upload`: Caller → Agent; `download`: Agent → Caller), strictly flow-controlled by the negotiated `windowBytes` sliding window (accounted against wire `Payload.Length`).
  - The final chunk (including an empty terminal chunk for 0-byte files or when `resumeOffset == fileSize`) MUST set `FlagFin`.
  - **E2EE encryption rules**: reuses the exact X25519 + HKDF-SHA256 + AES-256-GCM construction and anti-MITM Ed25519 handshake signature from Sections 9.2 and 10.3. `FILE_CHUNK (32)` maintains its own monotonic `uint64` `seq` (`upload` uses `c2aKey`/`c2aBaseIv`; `download` uses `a2cKey`/`a2cBaseIv`), with `nonce[0] ^= 0x20` (`32`), `nonce[4..12] ^= BigEndianUint64(seq)`, and the 35-byte AAD encoding `FrameType = 32` and `Flags`. When encrypted, per-frame plaintext is capped at `chunkSize - 24` (wire payload `<= chunkSize`).

- **`FILE_DONE` (`33`, UTF-8 JSON)**:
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
  - **`upload` completion handshake**: after sending the final `FILE_CHUNK` with `FlagFin`, the client sends `FILE_DONE` (`flags = FlagNone`). The Agent verifies total byte count and full-file streaming `SHA-256`, atomically moves the sibling `.part` file into the target path, and replies with `FILE_DONE` (`flags = FlagFin`) to confirm durability (on mismatch, it sends `STREAM_RESET("checksum_mismatch")`).
  - **`download` completion handshake**: after sending the final `FILE_CHUNK` with `FlagFin`, the Agent directly sends `FILE_DONE` (`flags = FlagFin`). The client verifies total byte count and full-file streaming `SHA-256`, then atomically replaces the local destination file (on mismatch, exits `255` with `checksum_mismatch` without touching the target file).
  - **Unified relay close rule**: for both uploads and downloads, the relay marks the stream cleanly complete and closes the caller WebSocket if and only if an Agent → Caller `FILE_DONE` with `FlagFin` is forwarded.

### 12.3 Overwrite Protection, Directory Rejection, and Policy Boundaries

- **Overwrite protection**: when `overwrite == false` (default) and the destination file already exists, the receiver MUST reject immediately at `FILE_OPEN` with `STREAM_RESET("file_exists")` and re-verify before atomic replacement.
- **Phase 1 single-file boundary**: if source or destination refers to a directory without automatic filename resolution (such as `pull` of a remote directory or `push` of a local directory without `-R`), reject with `is_directory`.
- **Added standard error codes (9)**: `file_not_found`, `file_exists`, `is_directory`, `path_denied`, `file_too_large`, `insufficient_space`, `checksum_mismatch`, `transfer_aborted`, `transfer_timeout`.

### 12.4 Recursive Directory Transfer and Streaming Compression Extension (`mirror-file-transfer-ext`, Phase 2)

Cross-language forward-compatible fields and test samples are pinned in [fixtures/file_transfer_ext.json](fixtures/file_transfer_ext.json). This extension adds **zero new frame types, zero new relay routes, and zero new external dependencies**, reusing `FILE_OPEN(30)` / `FILE_READY(31)` / `FILE_CHUNK(32)` / `FILE_DONE(33)` together with existing E2EE, sliding window, policy, and live revocation mechanisms:

- **Constants and enums**:
  - `FileEntryTypeFile = "file"` (default), `FileEntryTypeDirectory = "directory"`;
  - `FileCompressionNone = "none"` (default), `FileCompressionGzip = "gzip"`;
  - `MaxDirectoryExcludePatterns = 64`, `MaxDirectoryEntries = 100000`.
- **Forward-compatible optional payload fields**:
  - `FILE_OPEN (30)` adds optional: `entryType?`, `compression?`, `fileCount?`, `totalUncompressedBytes?`, `excludes?: string[]` (applied by the Agent during directory downloads; max 64 patterns);
  - `FILE_READY (31)` adds optional: `entryType?`, `compression?`, `fileCount?`, `totalUncompressedBytes?`;
  - `FILE_DONE (33)` adds optional: `filesTransferred?`, `wireBytesTransferred?` (actual bytes sent over `FILE_CHUNK`, smaller than uncompressed bytes when compressed).
- **Single-file streaming compression (`entryType == "file"`, `compression == "gzip"`)**:
  - Enabling Gzip automatically disables byte-offset resume (`resumeOffset = 0`); compression occurs strictly before E2EE encryption;
  - `FILE_DONE.sha256` is always the SHA-256 of the **uncompressed original file** (computed before compression by sender and after decompression by receiver);
  - Client `--compress` automatically skips already-compressed extensions (`.zip`/`.gz`/`.tgz`/`.bz2`/`.xz`/`.zst`/`.7z`/`.nupkg`/`.jpg`/`.png`/`.mp4`, etc.) unless `--compress-force` is passed.
- **Directory streaming archive and Tar Slip protection (`entryType == "directory"`)**:
  - The sender uses `.NET`'s built-in PAX Tar (`System.Formats.Tar`) to stream relative paths on the fly, optionally through `GZipStream`, chunked into `FILE_CHUNK` frames (no external `tar` binary, no full temporary archive file);
  - `FILE_DONE.sha256` is the SHA-256 of the **uncompressed PAX Tar byte stream**, verified by the receiver while unpacking;
  - The receiver enforces strict Tar Slip defenses: rejects absolute paths, Windows drive prefixes, NUL bytes, `..` path segments, `SymbolicLink`/`HardLink`, and special device entries; verifies every entry's canonical full path and existing parent-directory symlinks resolve strictly inside the destination root; aborts immediately if `MaxDirectoryEntries` or cumulative unpacked `MaxFileSizeBytes` is exceeded;
  - Overwrite protection is identical: rejects with `file_exists` if any destination file exists while `overwrite == false`; each unpacked file writes to a sibling `.part` before atomic move.
- **Go relay validation**: `handleFileOpen` performs lightweight validation on non-empty `entryType`/`compression` and `len(excludes) <= 64`, then blindly forwards all frames unchanged.

---

## 13. Self-Contained Join Token `dmj1_` Specification (`mirror-multihost-and-join-token`)

Cross-language encode/decode fixtures are pinned in [fixtures/join_token.json](fixtures/join_token.json). This specification is **parsed purely locally on client and agent**, adding zero online relay routes or binary frames and remaining 100% compatible with deployed `v0.1.0` relays:

- **Prefix and encoding**:
  - `JoinTokenPrefix = "dmj1_"`, `JoinTokenVersion = 1`;
  - Format: `dmj1_` + unpadded Base64Url encoding of compact UTF-8 JSON containing `v`, `r`, `a`, `c`, and optional `f`:
    ```json
    {"v":1,"r":"https://relay.example.com","a":"win-demo-01","c":"FKGD-T97V","f":"0123456789abcdef"}
    ```
  - `v`: MUST be integer `1`;
  - `r`: required relay base URL; only absolute `http://` or `https://` URIs are accepted, normalized by stripping trailing `/`;
  - `a`: required target `agentId`, matching `^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$`;
  - `c`: required Section 11 one-time join code, validated via `NormalizeJoinCode` and formatted as `XXXX-XXXX`;
  - `f`: optional 16-character lowercase hex Ed25519 public key fingerprint of the target Agent (`^[0-9a-f]{16}$`). When `f` is present, the client MUST verify that the `agentFingerprint` returned by pairing matches `f` exactly; any mismatch MUST fail closed (`agent_identity_mismatch`) to prevent MITM attacks during initial pairing.
- **`mirror up` default join-code lifetime**: `UpDefaultJoinCodeTtlSeconds = 900` (15 minutes, within Section 11's `[30, 3600]` range; `JoinCodeDefaultTtlSeconds = 300` remains unchanged for compatibility).
- **Token length limit**: trimmed input length prior to decoding MUST NOT exceed `MaxJoinTokenLength = 1024`.

---

## 14. Symmetric Unbind and Client Self-Revoke (`mirror-symmetric-unbind`)

Cross-language deterministic RFC 8032 Ed25519 signing vectors, tampered invalid vectors, `GRANT_SELF_REVOKE (8)` / `GRANT_SELF_REVOKE_RESULT (9)` frame samples, and HTTP request/response examples are pinned in [fixtures/symmetric_unbind.json](fixtures/symmetric_unbind.json). Keeping the relay stateless and zero-disk, this extension gives the controller online unbind parity with Agent-side `trust revoke` (revoking a persistent binding credential `grantId: grt_...`).

### 14.1 Domain-Separated Canonical Signing Message

Domain-separated canonical message (UTF-8, LF `\n` delimited, no trailing newline):

```text
dotrack-mirror-v1:self-revoke
<agentId>
<clientDeviceId>
<grantId>
<timestamp>
```

- `timestamp`: RFC3339 UTC timestamp; the Agent MUST enforce `|now - timestamp| <= 300s` (out-of-window requests return `invalid_device_signature`).
- `signature`: 64-byte raw Ed25519 signature over the UTF-8 canonical message using the controller's private key, encoded as unpadded `base64url` (86 characters).
- **Anti-spoofing and ownership check**: the Agent looks up `clientDeviceId` in local `trusted-devices.json`, strictly verifies `record.grantId == payload.grantId`, and validates `signature` against `record.publicKey`. Any failure immediately rejects with `device_not_trusted` or `invalid_device_signature`, ensuring controller A can never revoke controller B's grant.
- **Idempotency and live termination**: upon verification, the Agent atomically marks `revoked = true` (if already revoked, returns `ok: true, revoked: true, alreadyRevoked: true, closedStreams: 0`), terminates all local active streams and process trees tied to `grantId`, emits `GRANT_REVOKED (12)` to terminate in-flight `StreamHandle`s on the relay, and responds with `GRANT_SELF_REVOKE_RESULT (9)`.

### 14.2 Control Frame Payloads (`type = 8..9`, `streamId = 0`, `Control` queue, `flags = FlagFin`)

- **`GRANT_SELF_REVOKE` (`8`, Relay → Agent)**:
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
- **`GRANT_SELF_REVOKE_RESULT` (`9`, Agent → Relay)**:
  - Success / idempotent:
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
  - Failure:
    ```json
    {
      "requestId": "rpc_revoke_01",
      "ok": false,
      "errorCode": "invalid_device_signature",
      "message": "Invalid self-revoke Ed25519 signature or timestamp outside +/-300s window"
    }
    ```

### 14.3 Relay HTTP Endpoint `POST /v1/auth/revoke`

- **Stateless blind passthrough**: the relay validates field formats, reuses `Broker` IP rate limiting, generates a `requestId`, sends `GRANT_SELF_REVOKE (8)` over the tunnel, and waits for `GRANT_SELF_REVOKE_RESULT (9)`. The relay MUST NEVER persist any revocation queue or authorization state.
- **Request body**: `{ agentId, clientDeviceId, grantId, timestamp, signature }`.
- **Response and error-code mapping**:

| HTTP Status | Scenario | Response Body / Error Code |
| --- | --- | --- |
| `200 OK` | Revoked or already revoked (idempotent) | `{ "ok": true, "revoked": true, "alreadyRevoked": false\|true, "grantId": "grt_..." }` |
| `400 Bad Request` | Missing or invalid `agentId`/`clientDeviceId`/`grantId`/`timestamp`/`signature` | `{ "code": "invalid_request", "message": "..." }` |
| `401 Unauthorized` | Invalid signature or timestamp outside `±300s` | `{ "code": "invalid_device_signature", "message": "..." }` |
| `403 Forbidden` | Untrusted device or `grantId` ownership mismatch | `{ "code": "device_not_trusted", "message": "..." }` |
| `429 Too Many Requests` | IP rate limit exceeded (with `Retry-After: 30`) | `{ "code": "pairing_rate_limited", "message": "..." }` (reuses existing `Broker` rate-limit code) |
| `503 Service Unavailable` | Target Agent offline or tunnel disconnected | `{ "code": "agent_offline", "message": "..." }` |
| `504 Gateway Timeout` | Timed out waiting for Agent `GRANT_SELF_REVOKE_RESULT` | `{ "code": "tunnel_disconnected", "message": "..." }` |

### 14.4 Offline and Legacy Relay Compatibility Boundary

- When the controller runs `dotrack mirror hosts remove <selector>` or `dotrack mirror disconnect --host <selector>`, it first attempts `POST /v1/auth/revoke` to revoke the remote `grantId` synchronously.
- If the remote Agent is online and returns `200 OK` (or `device_revoked`), the controller removes local `paired-targets.json`, `device-grant-token:<agentId>`, and any matching `defaultTarget`, exiting `0` (`remoteRevoked: true`).
- If the target Agent is offline (`503 agent_offline`), the relay is unreachable (`relay_unreachable`), or an older relay returns `404` (lacking `/v1/auth/revoke`), the command **does not block and introduces no `--local-only` flag**: it cleans up local pairing state and token cache, exits `0` (`remoteRevoked: false`, `remoteRevokeReason: <errorCode>`), and prints a single concise note explaining that remote revocation could not be synced along with the optional Agent-side follow-up command `dotrack mirror trust revoke <deviceId>` (never exposing the internal `grantId` in human-readable output).
