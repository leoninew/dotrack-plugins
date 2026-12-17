# Intent / 意图：mirror-device-auth

最后修改时间: 2026-12-17 13:36:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- 阶段 1（`mirror-mvp`，已提交 `8cd31bc`）使用轻量预共享凭据 `callerToken` 打通了跨网络命令镜像闭环，但共享令牌在多调用端协作、设备丢失撤销、免人工分发密钥等场景下存在局限。
- 本阶段（阶段 2：`mirror-device-auth`）在保持与阶段 1 `callerToken` 向后兼容的基础上，落地**零信任双端设备鉴权体系**（对标 `conflua/gate` 已验证的配对与挑战-交换架构）：
  - **设备身份与非对称密钥**：每台调用端设备（环境 B）拥有唯一 `deviceId` 与 RFC 8032 **Ed25519** 密钥对，私钥通过 `ISecretStore` 作用域 `dotrack.mirror` 保护，绝不以明文进入 `config.json` 或公共元数据文件，且永不离开本机、永不发送给中继；
  - **首次短确认码配对**：环境 B 发起配对请求并附带私钥所有权证明（`clientProof`），中继仅做限流、短确认码（6 位数字）生成与控制帧转发；环境 A 本地校验 `clientProof` 后展示短确认码，由操作者在环境 A 审批纳入可信设备库；
  - **用户目录可信设备库免反复确认**：已信任设备持久化存储于环境 A 的 `<DataDir>/mirror/trusted-devices.json`（`0600`），后续 `dotrack mirror exec` 自动完成 Ed25519 挑战-签名交换（`POST /v1/auth/challenge` → `POST /v1/auth/exchange`）获取绑定短期设备令牌（可缓存于 B 端 `ISecretStore` 并在失效时自动静默刷新），彻底免去反复输入确认码或共享静态口令；
  - **在线/离线即时撤销**：在环境 A 执行 `dotrack mirror trust revoke` 立即持久化撤销状态；无论 `mirror agent` 当前在线还是离线，被撤销设备均立即丧失后续认证能力；若 `mirror agent` 在线，同时即时清退该授权对应的活跃执行流（`GRANT_REVOKED` + `STREAM_RESET("device_revoked")` + 终止远端进程树）。

## Scope / 范围

### 本阶段纳入范围（Stage 2：`mirror-device-auth`）

1. **跨语言 `mirror-v1` 协议扩展与 Ed25519 共享夹具（`protocol/mirror-v1/`）**：
   - 启用原规范预留的 `10..17` 控制帧（`PAIR_REQUEST`、`PAIR_DECISION`、`GRANT_REVOKED`、`GRANT_REVOKED_ACK`、`DEVICE_AUTH_CHALLENGE`、`DEVICE_AUTH_CHALLENGE_RESULT`、`DEVICE_AUTH_EXCHANGE`、`DEVICE_AUTH_EXCHANGE_RESULT`）；
   - 向 `EXEC_OPEN`（`clientDeviceId`、`deviceAuthToken`）与 `EXEC_STARTED`（`grantId`）添加向后兼容可选字段；
   - 定义域隔离的规范签名消息格式（`dotrack-mirror-v1:pair-proof` 与 `dotrack-mirror-v1:device-auth`）及 RFC 8032 Ed25519 跨语言签名验证夹具 `protocol/mirror-v1/fixtures/device_auth.json`。
2. **Go 中继零信任配对与设备认证代理（`relays/mirror-relay/`）**：
   - 保持零新增第三方依赖（仅用 Go 标准库 `crypto/ed25519` + 现有 `github.com/coder/websocket`）；
   - 新增中继内配对/认证代理 `internal/pairing`：IP 速率限制、单节点待审配对上限、全局配对上限、定时过期清理、敏感票据内存擦除（`wipe`）；
   - 新增 HTTP 端点：`POST /v1/pairings`、`GET /v1/pairings/{requestId}`（经 `X-Mirror-Claim-Secret` 常量时间校验）、`POST /v1/auth/challenge`、`POST /v1/auth/exchange`；
   - 扩展隧道会话：支持控制 RPC（`RequestDeviceAuthChallenge`、`RequestDeviceAuthExchange`）、`SendPairRequest`、`PAIR_DECISION` 回调、`GRANT_REVOKED` → 按 `grantId` 即时中止对应活跃执行流并回发 `GRANT_REVOKED_ACK`；
   - 中继严禁记录日志或落盘 `deviceToken` / `deviceAuthToken` / `claimSecret`。
3. **`DotRack.Plugin.Mirror` Ed25519 设备身份、配对与可信设备库（`plugins/DotRack.Plugin.Mirror/`）**：
   - 引入纯托管 `BouncyCastle.Cryptography`（无原生二进制依赖，由 `DotRack.Sdk` 自动隔离打包于 `dotrack/<tfm>/`）实现跨平台 RFC 8032 Ed25519 签名与验签；
   - **`dotrack mirror device <init|show|rotate>`**：管理本机 `deviceId` + Ed25519 密钥对（公钥与元数据落 `<DataDir>/mirror/device.json`，私钥严格存 `ISecretStore` scope `dotrack.mirror` 键 `device-private-key`）；
   - **`dotrack mirror pair`**（环境 B）：自动确保设备身份就绪，签名 `clientProof` 发起 `POST /v1/pairings`，打印 6 位短确认码与指纹，轮询等待环境 A 审批并在批准后将目标节点配对记录落 `<DataDir>/mirror/paired-targets.json`；
   - **`dotrack mirror trust <list|pending|approve|reject|revoke>`**（环境 A）：管理 `<DataDir>/mirror/trusted-devices.json`（原子写入、`0600`）与待审配对 `<DataDir>/mirror/pending-pairings.json`，支持通过确认码/请求 ID 审批或拒绝，并支持在线/离线即时撤销（与运行中 `mirror agent` 经 `<DataDir>/mirror/` 原子控制文件协同通知）；
   - **`mirror agent` 升级**：支持 `--auth-mode auto|device|token`（默认 `auto`：零信任 Ed25519 设备鉴权始终生效，若配了 `callerToken` 同时兼容阶段 1；`device` 仅允许可信设备；`token` 仅允许阶段 1 令牌）；本地校验 `PAIR_REQUEST` 的 `clientProof`（含时间窗口防重放）、签发单次防重放 `challenge`（30s TTL）并验证 Ed25519 签名、签发与撤销绑定 `grantId` 的短期 `deviceToken`、在线撤销即时中止流并上报告中继 `GRANT_REVOKED`、审计日志追加 `clientDeviceId`/`grantId`/`authMethod`（零凭据明文）；
   - **`mirror exec` 升级**：支持 `--auth-mode auto|device|token`（默认 `auto`），已配对设备自动执行缓存复用或静默 `challenge`→`exchange` 鉴权（无需任何确认码或共享口令），令牌过期自动静默重换一次，被撤销时直接失败返回 `255`（`device_revoked`）。
4. **跨语言测试、双目标真实跨进程 E2E 与文档（`tests/`、`docs/`）**：
   - Go 与 .NET 共享 `device_auth.json` RFC 8032 签名与验签逐字节契约测试；
   - 真实跨进程双目标 E2E 覆盖：设备初始化 → 首次 6 位确认码配对与审批 → 免确认连续 `mirror exec`（含中继/Agent 重启后免重配）→ 在线撤销立即打断执行并拒绝后续访问 → 离线撤销重启后仍拒绝 → 与阶段 1 `callerToken` 兼容性回归。

### 明确排除（Non-Goals）

- 暂不实现阶段 3 能力（受限命令白名单、能力发现、本地命令映射、端到端载荷加密 E2EE、后台 detach 任务）；
- 不依赖浏览器 Cookie 或交互式 PTY 终端（全流程基于 CLI 原子命令与 `X-Mirror-Claim-Secret` 请求头）。

## Acceptance criteria / 验收标准

- **B01（协议扩展与跨语言 Ed25519 契约）**：`protocol/mirror-v1/SPEC.md`、`fixtures/frames.json` 与 `fixtures/device_auth.json` 覆盖全部 `10..17` 帧、新错误码及 RFC 8032 Ed25519 签名向量；Go（`crypto/ed25519`）与 .NET（`BouncyCastle.Cryptography`，`net8.0` & `net10.0`）双向编解码与签名/验签契约测试 100% 通过。
- **B02（Go 中继配对与设备认证代理）**：`/v1/pairings`、`/v1/pairings/{id}`、`/v1/auth/challenge`、`/v1/auth/exchange`、IP/节点/全局限流、TTL 过期与内存擦除、控制 RPC 及 `GRANT_REVOKED` 即时清流均通过 Go 单测与 Linux `-race` 竞态测试；`go.mod` 零新增第三方依赖。
- **B03（设备身份与私钥隔离）**：`mirror device init|show|rotate` 正常生成/展示/轮换 Ed25519 密钥对，私钥仅存 `ISecretStore`（不进 `config.json` 与 `device.json`、`show` 零明文输出），轮换私钥后旧授权失效。
- **B04（首次短确认码配对与可信库免重批）**：真实跨进程完成 `mirror pair` → A 端 `mirror trust pending` / `approve <code>` → 写入 `<DataDir>/mirror/trusted-devices.json`（Unix `0600`）→ 后续多次 `mirror exec` 无需确认码也无需 `callerToken` 自动静默认证成功（含 Agent 重启后免重新配对）；错误 `clientProof` 与拒绝配对被正确拦截。
- **B05（在线与离线即时撤销）**：验证在执行长任务期间于 A 端运行 `mirror trust revoke` 立即中止在途执行（`device_revoked` + 进程树清理）并拒绝后续 `exec`（退出码 `255`）；验证 Agent 离线期间撤销后重启 Agent 仍立即拒绝该设备；审计日志记录 `clientDeviceId`/`grantId`/`authMethod` 且零敏感凭据泄露。
- **B06（向后兼容与双目标打包健康）**：阶段 1 全部 44 条单测与 4 组 E2E 零回归；`DotRack.Plugin.Mirror` 携带 `BouncyCastle.Cryptography` 无警告打包双目标 `.nupkg`，在独立 `DOTRACK_HOME` 安装后经 `dotrack doctor --skip-network` 检测健康（`net8.0` & `net10.0`）。

## Workload and decomposition / 工作量与拆分

按 5 个子任务拆分并并行推进：
- `T01`（主责直推）：扩展 `protocol/mirror-v1/` 规范与共享夹具（`frames.json` + `device_auth.json`），配置 `BouncyCastle.Cryptography 2.7.0` 中央包版本；
- `T02`（`Go中继开发`，依赖 `T01`）：实现 `relays/mirror-relay` 的 `protocol/v1` 扩展、`internal/pairing` 代理、`internal/registry` 控制 RPC 与 `GRANT_REVOKED` 清流、`internal/server` 新 HTTP 端点及单测/`-race`；
- `T03`（`插件开发`，依赖 `T01`，与 `T02` 并行）：实现 .NET `protocol` `10..17` 帧与 `device_auth.json` 契约测试、Ed25519 密码原语、设备身份存储与 `mirror device`、可信设备库/待审队列与 `mirror trust` 及双目标单测；
- `T04`（`插件开发`，依赖 `T03`）：实现 `mirror pair`、`mirror agent` 零信任配对/挑战-交换/在线离线撤销与 `--auth-mode`、`mirror exec` 静默设备认证与自动刷新及双目标单测；
- `T05`（主责 + `Go中继开发` 并行，依赖 `T02`、`T04`）：实现阶段 2 双目标真实跨进程 E2E、更新使用运维文档与 README、执行全量验证并落盘 `docs/verification/20261217-mirror-device-auth.md`。

## Questions and decisions / 未决问题与决定

1. **算法与跨平台依赖决策**：选用 RFC 8032 **Ed25519**（Go 标准库 `crypto/ed25519`，.NET 使用纯托管 `BouncyCastle.Cryptography 2.7.0`，零原生二进制依赖，由 `DotRack.Sdk` ALC 隔离），协议字段保留 `clientKeyAlgorithm: "ed25519"` 以便未来扩展。
2. **CLI 审批与后台 Agent 协同机制**：采用独立子命令 `dotrack mirror trust approve/reject/revoke` 与运行中 `mirror agent` 经 `<DataDir>/mirror/` 原子状态文件协同，兼顾前台终端、systemd/Docker 后台守护进程与无 PTY 跨平台测试。
3. **向后兼容策略**：`mirror agent` 与 `mirror exec` 均提供 `--auth-mode auto|device|token`（默认 `auto`），在零配置 `callerToken` 时默认进入严格零信任 Ed25519 设备模式，配置了 `callerToken` 时平滑兼容阶段 1 脚本与测试。

## Risks and review / 风险与审查记录

- **风险 1（多进程文件并发竞争）**：`mirror agent` 与 `mirror trust` 可能同时读写 `trusted-devices.json` / `pending-pairings.json` / `pair-decisions.json`；需在 .NET 侧统一使用临时文件 + 原子替换 + 命名互斥/文件重试锁避免 Windows `SharingViolation`。
- **风险 2（重放攻击与时钟漂移）**：`clientProof` 含 `clientProofIssuedAt` 时间窗口（±5 分钟）校验；`challenge` 强制 30s TTL、单次消费即删、且绑定 `(agentId, clientDeviceId, challengeId, nonce)`。
- **审查记录**：依据频道 `<internal-id>` 消息 `#15` 用户明确指令推进下一阶段实现，意图与计划同步接受并进入实施。
