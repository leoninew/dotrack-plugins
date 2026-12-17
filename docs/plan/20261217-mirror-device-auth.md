# Plan / 计划：mirror-device-auth

最后修改时间: 2026-12-17 13:37:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：`docs/intent/20261217-mirror-device-auth.md`（状态：`Accepted`，依据频道 `<internal-id>` 消息 `#15` 授权推进）。
- 验收标准覆盖：`B01`、`B02`、`B03`、`B04`、`B05`、`B06`。
- 基线提交：`develop @ 8cd31bc`（阶段 1 `mirror-mvp` 已提交并全绿）。

## Technical decisions / 技术设计与决策

### 1. 跨语言 `mirror-v1` 设备鉴权协议扩展（`protocol/mirror-v1/`）

- 启用预留控制帧号 `10..17`（全部 `StreamID == 0`、`IsControlPriority == true`）：
  - `10` = `PAIR_REQUEST`（Relay → Agent）
  - `11` = `PAIR_DECISION`（Agent → Relay）
  - `12` = `GRANT_REVOKED`（Agent → Relay）
  - `13` = `GRANT_REVOKED_ACK`（Relay → Agent）
  - `14` = `DEVICE_AUTH_CHALLENGE`（Relay → Agent）
  - `15` = `DEVICE_AUTH_CHALLENGE_RESULT`（Agent → Relay）
  - `16` = `DEVICE_AUTH_EXCHANGE`（Relay → Agent）
  - `17` = `DEVICE_AUTH_EXCHANGE_RESULT`（Agent → Relay）
- 向后兼容扩展现有帧：
  - `EXEC_OPEN` 新增可选字段 `clientDeviceId`、`deviceAuthToken`（均 `omitempty` / null 忽略）；
  - `EXEC_STARTED` 新增可选字段 `grantId`（供中继记录于 `StreamHandle.GrantID` 实现在线撤销即时清流）。
- 新增错误码：`device_not_trusted`、`device_revoked`、`invalid_device_auth`、`invalid_device_signature`、`challenge_expired`、`device_token_expired`、`pairing_expired`、`pairing_rejected`、`pairing_rate_limited`。
- `clientDeviceId` 校验规则：`^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$`（4–64 字符）。
- Ed25519 编码与规范签名原文（UTF-8，LF `\n` 分隔，无尾部换行）：
  - 公钥/私钥种子：32 字节 raw base64url 无填充（43 字符）；签名：64 字节 raw base64url 无填充（86 字符）；指纹：`SHA256(pubKey32)` 前 8 字节小写 16 位十六进制；
  - `pair-proof` 原文：`dotrack-mirror-v1:pair-proof\n<agentId>\n<clientDeviceId>\n<clientKeyAlgorithm>\n<clientPublicKey>\n<clientProofIssuedAt>`
  - `device-auth` 原文：`dotrack-mirror-v1:device-auth\n<agentId>\n<clientDeviceId>\n<challengeId>\n<nonce>`
- 共享测试夹具：`protocol/mirror-v1/fixtures/device_auth.json`（含 RFC 8032 向量 1 的确定性密钥对、公钥、指纹、pair-proof 签名、device-auth 签名及全部 `10..17` 帧 wire 样本），Go 与 .NET 双方测试同步验证。

### 2. Go 中继配对与设备认证代理（`relays/mirror-relay/`）

- 零新增第三方依赖（仅标准库 `crypto/ed25519` + 既有 `github.com/coder/websocket v1.8.15`）。
- `internal/registry`：
  - `TunnelSession` 增加控制 RPC 协程安全映射（`pendingChallenges`、`pendingExchanges`）、`SendPairRequest`、`RequestDeviceAuthChallenge`、`RequestDeviceAuthExchange`、`onPairDecision` 回调，以及收到 `GRANT_REVOKED` 时按 `st.GrantID()` 遍历中止全部匹配活跃流（发送 `STREAM_RESET("device_revoked")`）并回发 `GRANT_REVOKED_ACK { grantId, closedStreams }`；
  - `StreamHandle` 增加原子 `GrantID`，由 `session.handleFrame` 解析 `EXEC_STARTED.grantId` 时自动绑定；
- `internal/pairing`：
  - `Broker` 维护 `pairings`（最大 256 全局、单节点默认最多 5 待审、单 IP 默认每分钟 10 次创建/挑战/交换）、TTL（默认 120s、上限 180s）、领用记忆 TTL（60s）、定时 5s 清理与 `wipe()` 敏感字段擦除；
  - `POST /v1/pairings`：校验请求，生成 `pair_<32hex>`、6 位数字 `confirmCode`、32 字节 base64url `claimSecret`，经隧道发送 `PAIR_REQUEST`，返回票据与 `claimSecret`；
  - `GET /v1/pairings/{requestId}`：通过请求头 `X-Mirror-Claim-Secret` 常量时间鉴权（避免依赖浏览器 Cookie），返回状态（`pending`/`approved`/`rejected`/`expired`/`offline`）及批准后的 `grantId`；
  - `POST /v1/auth/challenge` 与 `POST /v1/auth/exchange`：校验请求与限流，经隧道 RPC 透传至目标在线 Agent A 并返回结果，严禁打印或持久化 `deviceToken`。
- `internal/config`：新增 `PairingTTL`（默认 120s，上限 180s）、`PairRateLimitPerMinute`（默认 10）、`PairMaxPendingPerAgent`（默认 5）及对应环境变量/CLI 覆盖。

### 3. .NET 插件零信任设备鉴权与可信设备库（`plugins/DotRack.Plugin.Mirror/`）

- 中央包新增 `BouncyCastle.Cryptography 2.7.0`（纯托管 IL，无原生依赖）。
- `Security/` & `Device/`：
  - `Ed25519DeviceCrypto`：密钥生成、从 32 字节种子派生公钥、指纹计算、规范签名与验签；
  - `DeviceIdentityStore`：管理 `<DataDir>/mirror/device.json`（公开元数据）与 `ISecretStore` 键 `device-private-key`（私钥种子），提供 `EnsureInitialized`/`Get`/`Rotate`；
  - `TrustedDeviceStore`：原子文件读写（同目录临时文件 + 重试锁 + 原子重命名 + Unix `0600`）管理 `<DataDir>/mirror/trusted-devices.json`、`<DataDir>/mirror/pending-pairings.json`、`<DataDir>/mirror/pair-decisions.json`、`<DataDir>/mirror/revocations.json` 与 `<DataDir>/mirror/paired-targets.json`。
- 新增命令组与命令：
  - `dotrack mirror device <init|show|rotate>`
  - `dotrack mirror pair`（`-t|--target`、`-r|--relay`、`--label`、`--timeout`、`--allow-cleartext-fallback`）
  - `dotrack mirror trust <list|pending|approve|reject|revoke>`
- 既有命令增强：
  - `dotrack mirror agent`：新增 `--auth-mode auto|device|token`（默认 `auto`）；内置 `DeviceAuthService` 处理 `PAIR_REQUEST` 校验（`clientProof` + ±5 分钟时间窗）与落盘、轮询（~150ms）本地审批/撤销文件发送 `PAIR_DECISION` / `GRANT_REVOKED` 并即时中止对应 `grantId` 活跃进程树、处理 `DEVICE_AUTH_CHALLENGE`（30s TTL 单次 nonce）与 `DEVICE_AUTH_EXCHANGE`（验签 + 签发绑定 `grantId` 的短期 `mdt_` 令牌，默认 10 分钟 TTL）；`RemoteProcessExecutor` 在每次 `EXEC_OPEN` 实时校验设备令牌或兼容 `callerToken`，并在 `EXEC_STARTED` 回填 `grantId`、在审计日志记录 `clientDeviceId`/`grantId`/`authMethod`。
  - `dotrack mirror exec`：新增 `--auth-mode auto|device|token`（默认 `auto`）；设备模式下优先复用 `ISecretStore` 缓存的 `device-grant-token:<agentId>`，缺失或过期/被拒时静默执行 `challenge` → Ed25519 签名 → `exchange` 换新令牌并重试一次；收到 `device_revoked`/`device_not_trusted` 立即失败退出 `255` 并清理缓存令牌。

## Implementation steps / 实施步骤

1. **`T01`（主责直推）**：扩展 `protocol/mirror-v1/SPEC.md`、`fixtures/frames.json`，新增 `fixtures/device_auth.json`（RFC 8032 向量），配置 `BouncyCastle.Cryptography 2.7.0` 并验证双目标编译打包无警告。
2. **`T02` 与 `T03` 并行**：
   - `T02`（`Go中继开发`）：实现 Go 中继协议扩展、`internal/pairing`、`internal/registry` 控制 RPC 与 `GRANT_REVOKED`、`internal/server` 新端点及单测/`-race`。
   - `T03`（`插件开发`）：实现 .NET 协议 `10..17` 帧与 `device_auth.json` 夹具测试、Ed25519 密码层、`DeviceIdentityStore`、`TrustedDeviceStore`、`mirror device`、`mirror trust` 及双目标单测。
3. **`T04`（`插件开发`，依赖 `T03`）**：实现 `mirror pair`、`mirror agent` 设备鉴权与在线/离线撤销引擎、`mirror exec` 静默设备认证与自动刷新、向后兼容 `--auth-mode` 与双目标单测。
4. **`T05`（主责 + `Go中继开发` 并行，依赖 `T02`、`T04`）**：实现阶段 2 双目标真实跨进程 E2E、更新 `README.md` 与 `docs/guides/mirror-usage.md`，执行全量验证门禁并输出 `docs/verification/20261217-mirror-device-auth.md`。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-1`、`<workspace>/dotrack-mirror`、主责 `产品（<internal-id>）`（频道 `<internal-id>`）。
- 阶段授权：用户于频道 `<internal-id>` 消息 `#15` 明确授权推进下一阶段（`mirror-device-auth`）实施。

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261217-mirror-device-auth/T01-protocol-device-auth-v1.md` | 无（基线 `8cd31bc`） | `protocol/mirror-v1/SPEC.md`、`fixtures/frames.json`、`fixtures/device_auth.json`、`BouncyCastle.Cryptography` 配置（归属 `B01`） |
| T02 | `docs/task/20261217-mirror-device-auth/T02-go-relay-pairing-and-auth.md` | `T01` | Go 中继 `protocol/v1`、`internal/pairing`、`internal/registry`、`internal/server` 扩展与单测/`-race`（归属 `B01`、`B02`） |
| T03 | `docs/task/20261217-mirror-device-auth/T03-dotnet-ed25519-and-trust-store.md` | `T01` | .NET 协议扩展与夹具测试、Ed25519、设备身份与可信设备库、`mirror device`/`mirror trust` 与单测（归属 `B01`、`B03`、`B06`） |
| T04 | `docs/task/20261217-mirror-device-auth/T04-dotnet-pairing-exec-and-revocation.md` | `T03` | `mirror pair`、`mirror agent` 设备鉴权与在线/离线撤销、`mirror exec` 静默认证与自动刷新、向后兼容与单测（归属 `B04`、`B05`） |
| T05 | `docs/task/20261217-mirror-device-auth/T05-device-auth-e2e-and-docs.md` | `T02`、`T04` | 双目标真实跨进程设备鉴权 E2E、文档更新与阶段 2 验收报告（归属 `B03`、`B04`、`B05`、`B06`） |

动态执行状态以频道 `<internal-id>` 任务 `T6`–`T10` 为准：

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | 产品（Lead） | `B-T01-1` | `develop @ 8cd31bc + Stage2 T01` | 已验收：RFC 8032 Ed25519 夹具与 8 帧核验通过、BouncyCastle 2.7.0 双目标编译打包 0 警告 |
| T02 | accepted | Go中继开发（`<internal-id>`） | `B-T02-1` | `develop @ 8cd31bc + Stage2 T01/T02` | 已验收：`go.mod` 零新增外部依赖，Windows `go test` 6/6 + Docker `go test -race` 6/6 全绿，`GRANT_REVOKED` 清流与 `X-Mirror-Claim-Secret` 核验通过 |
| T03 | accepted | 插件开发（`<internal-id>`） | `B-T03-1` | `develop @ 8cd31bc + Stage2 T01/T03` | 已验收：双目标 49/49 PASS、RFC 8032 Ed25519 与 8 帧契约全绿（主责顺手修复 Windows `audit.jsonl` 共享读测试竞态） |
| T04 | accepted | 插件开发（`<internal-id>`） | `B-T04-1` | `develop @ 8cd31bc + Stage2 T01/T03/T04` | 已验收：双目标 54/54 PASS（0 警告），主责顺手加固 `DeviceIdentityStore` 轮换/重初始化时同步清理 `ISecretStore` 缓存 `device-grant-token:*` |
| T05 | accepted | 产品 + Go中继开发 | `B-T05-1` | `develop @ 8cd31bc + Stage2 T01..T05` | 已验收：双目标单测 54/54 × 2、跨进程 E2E 7/7 × 2、Go 6/6 + Docker `-race` 6/6、5 平台打包与插件打包全绿，验收报告已出具（`docs/verification/20261217-mirror-device-auth.md`） |

- 写入边界隔离：`T02` 仅写 `relays/mirror-relay/**`；`T03`/`T04` 仅写 `plugins/DotRack.Plugin.Mirror/**` 与 `tests/DotRack.Plugin.Mirror.Tests/**`；`T05` 写 `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/mirror-usage.md`。
- 分配历史：
  - `2026-12-17 13:37`：`T01` 分配给主责 `产品`（`B-T01-1`），依据频道 `<internal-id>` 消息 `#15` 授权。
  - `2026-12-17 13:38`：`T01` 验收通过；并行派发 `T02` 给 `Go中继开发`（`B-T02-1`，任务 `T7`）与 `T03` 给 `插件开发`（`B-T03-1`，任务 `T8`）。
  - `2026-12-17 13:47`：`T02`、`T03` 验收通过；派发 `T04` 给 `插件开发`（`B-T04-1`，任务 `T9`）。
  - `2026-12-17 13:58`：`T04` 验收通过；启动 `T05`（`B-T05-1`，任务 `T10`），主责推进跨进程 E2E，并派发文档更新给 `Go中继开发`。

## Checks and review / 检查与审查记录

- Go 质量门禁：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` + Docker `golang:1.25` `go test -race -count=1 ./...`；
- .NET 双目标质量门禁：`dotnet build DotRack.Mirror.sln -c Release`（0 警告）、`dotnet test DotRack.Mirror.sln -c Release --no-build`（`net8.0` + `net10.0` 全量单测 + 跨进程 E2E）、`bash scripts/pack-plugins.sh`、`bash scripts/build-relay.sh`。
