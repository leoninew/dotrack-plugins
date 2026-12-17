# Intent / 意图：mirror-unified-identity

最后修改时间: 2026-12-17 17:16:00

## Review status / 审查状态

Accepted

## Goal / 目标

将 `dotrack-mirror` 的 **Agent ↔ Relay 隧道鉴权、只读中继 API 鉴权、双端配对与 E2EE 握手** 全部统一到“**一机一持久化 Ed25519 设备身份**”（`<DataDir>/mirror/device.json` + `ISecretStore` `device-private-key`），**彻底移除对称 `agentSecret`（明确不做向前兼容）**，实现：

1. **零手动 `agent-secret` 启动**：在任意机器上直接执行 `dotrack mirror agent`（`--agent-id` 缺省自动取规范化本机 `hostname`）即可自动复用或创建本机 Ed25519 密钥对，通过三步挑战-签名握手安全接入中继；
2. **中继零共享密钥存储**：中继 `agents.json` 升级为 Schema v2，仅持久化 `agentId -> (deviceId, publicKey, fingerprint, revoked)`，彻底根除顶号/劫持且无对称密钥分发成本；
3. **只读 API 设备签名直通**：`GET /v1/agents` 与 `GET /v1/agents/{agentId}` 除 `Bearer <MIRROR_RELAY_API_TOKEN>` 外，原生支持已注册未撤销 Agent 设备的 Ed25519 请求头签名，让已注册节点免额外配置即可使用 `targets` / `capabilities`；
4. **配对公钥钉扎与 E2EE 防中继 MITM**：配对审批返回并钉扎 Agent 公钥至客户端 `paired-targets.json`；`EXEC_STARTED.e2ee` 强制携带 Agent Ed25519 签名，客户端验签并比对钉扎公钥，阻断恶意中继篡改 X25519 临时公钥。

## Scenarios and boundaries / 场景与边界

- **纳入范围**：
  - `protocol/mirror-v1/`：`AUTH_CHALLENGE (6)`、`AUTH_RESPONSE (7)`、`AUTH_HELLO` 纯 Ed25519 载荷（删除 `agentSecret`）、`AUTH_OK` 增加 `deviceId`/`fingerprint`、`PAIR_DECISION` 携带 Agent 公钥钉扎字段、`EXEC_STARTED.e2ee` 强制携带 Agent Ed25519 防 MITM 签名、中继 HTTP API 签名头与 `fixtures/unified_identity.json` 跨语言夹具。
  - `relays/mirror-relay/`：Go 中继 Schema v2 `AgentStore`（移除 `secretHash`/`GenerateSecret`/`agent-secret`）、`/tunnel/v1` 三步 Ed25519 挑战-签名握手（TOFU / 严格白名单 / 防并发竞态 / 撤销永不复活）、`mirror-relay agent <add|rotate|revoke|list>` 公钥管理 CLI、`GET /v1/agents*` Bearer + Ed25519 签名双模鉴权、`PAIR_DECISION` 核验并回传 Agent 公钥。
  - `plugins/DotRack.Plugin.Mirror/`：`mirror agent` 缺省 `hostname` 与自动 Ed25519 身份初始化（移除 `agent-secret` 依赖）、`mirror auth` 移除 `agent-secret` 种类、`mirror targets`/`capabilities` 自动优先 Bearer 否则 Ed25519 签名、`mirror pair` 钉扎 Agent 公钥、`MirrorE2eeSession`/`MirrorExecRunner`/`RemoteProcessExecutor` 强制签名与防 MITM 验签。
  - 全量单测、跨语言夹具测试、双目标真实跨进程 E2E 与文档（`README.md`、`docs/guides/mirror-usage.md`）。
- **明确不做（Non-Goals / 不做向前兼容）**：
  - 依据频道 `<internal-id>` 消息 `#74`–`#75` 用户决策，**不做历史对称 `agentSecret` / `agents.json v1` / 无签名 E2EE 握手的向后兼容**；
  - 不变更阶段 2 的 `callerToken`（`--auth-mode auto|device|token`）客户端侧兼容能力；
  - 本次文档与代码交付完成后，Orbit 生产中继重建部署与旧 `agents.json` 迁移将在验收后按用户授权单独执行。

## Acceptance criteria / 验收标准

- **D01（跨语言协议与夹具一致）**：`protocol/mirror-v1/SPEC.md`、`frames.json`、`device_auth.json`、`stage3.json`、`unified_identity.json` 完整定义 `AUTH_CHALLENGE (6)`、`AUTH_RESPONSE (7)`、纯 Ed25519 `AUTH_HELLO`、HTTP API 签名头、配对 Agent 钉扎与 E2EE 防 MITM 签名，Go 与 .NET 双端测试套件逐字节校验全部 RFC 8032 确定性签名向量通过。
- **D02（Go 中继纯 Ed25519 隧道与 API）**：`go.mod` 保持零新增外部依赖；`/tunnel/v1` 完整执行 `AUTH_HELLO -> AUTH_CHALLENGE -> AUTH_RESPONSE -> AUTH_OK` 三步验签（拒绝错签、篡改挑战 ID、公钥不匹配、已撤销节点、关闭 `--auto-register` 的未注册节点及 `maxAgents` 超限）；`agents.json` v2 原子持久化且拒绝 v1 旧格式；`GET /v1/agents*` 支持 `MIRROR_RELAY_API_TOKEN` 与 Ed25519 签名头（含 ±300s 时间窗与撤销拒访）；Windows 与 Docker Linux `-race` 全绿。
- **D03（.NET 零配置 Agent 启动与移除 `agent-secret`）**：`dotrack mirror agent` 无需 `auth set agent-secret` 且 `--agent-id` 缺省自动使用规范化本机 `hostname`；自动初始化/复用 `<DataDir>/mirror/device.json` 与 `ISecretStore` `device-private-key`；`mirror auth` 与环境变量中不再存在 `agent-secret` / `DOTRACK_MIRROR_AGENT_SECRET`；`mirror targets`/`capabilities` 支持 `relay-api-token` 或本机 Ed25519 设备签名自动鉴权。
- **D04（配对 Agent 公钥钉扎与 E2EE 防中继 MITM）**：`dotrack mirror pair` 校验指纹一致后将 `agentDeviceId`/`agentPublicKey`/`agentFingerprint` 持久化钉扎到 `paired-targets.json`；`mirror exec --e2ee` 强制要求并校验 Agent 对 `(requestId, agentId, agentDeviceId, clientEphPub, agentEphPub)` 的 Ed25519 签名及与钉扎公钥一致，无签名、篡改签名或中继替换为其他密钥时立即中止并返回 `e2ee_handshake_failed`（退出码 `255`）。
- **D05（全量双目标跨进程 E2E 与文档闭环）**：真实 Go 中继 + .NET 双目标（`net8.0` & `net10.0`）跨进程 E2E 完整覆盖零配置 Ed25519 Agent 上线、公钥防顶号、Ed25519 签名查 `targets`/`capabilities`、配对钉扎、签名 E2EE 防 MITM 及既有阶段 1–3 核心用例；`README.md` 与 `docs/guides/mirror-usage.md` 同步更新并清理过时的 `agent-secret` 引导；静态扫描零违规、双目标打包与 5 平台中继构建全绿。
