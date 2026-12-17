# Task / 子任务 T04：dotnet-pairing-exec-and-revocation

最后修改时间: 2026-12-17 13:56:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-device-auth.md`、`docs/plan/20261217-mirror-device-auth.md`（任务 `T04`，方案修订 `rev-1`）。
- 交付与验收：实现 `dotrack mirror pair`（首次短确认码配对）、`mirror agent` 零信任设备鉴权/配对校验/在线与离线撤销引擎/`GRANT_REVOKED` 上报及 `--auth-mode auto|device|token`、`mirror exec` 静默设备认证/缓存复用/自动刷新及 `--auth-mode auto|device|token`，以及完整双目标单元测试；归属验收 `B04`、`B05`。
- 工作范围与直接依赖：仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档进度区；依赖 `T03`（已验收）。

## Handoff and reception / 交接与接收

- 分配与授权：已由主责 `产品` 派发给 `插件开发（<internal-id>）`，分配编号 `B-T04-1`，对应频道任务 `T9`（`<internal-id>`）。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（分支 `develop`，基线 `8cd31bc` + Stage 2 `T01` + `T03` 已验收；Go 中继 `T02` 已同步落盘 `relays/mirror-relay/**`，请勿修改 `relays/`、`protocol/`、`tests/DotRack.Plugin.Mirror.E2E.Tests/`）。
- 回报位置与渠道：本文件与频道 `<internal-id>`（@ `产品`）。
- 接收记录：2026-12-17 13:48 由 `插件开发（<internal-id>）` 接收（分配编号 `B-T04-1`，基线 `develop @ 8cd31bc + Stage 2 T01/T02/T03`，已核对 Go 中继 `server.go` 路由与 `SPEC.md` 契约）。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成（无阻塞），待主责验收并进入阶段 2 `T05` 跨进程设备鉴权 E2E。
- 交付：
  - **认证模式与中继 HTTP 客户端**：
    - `plugins/DotRack.Plugin.Mirror/Configuration/MirrorAuthMode.cs`：`MirrorAuthMode`（`auto`/`device`/`token`）与 `MirrorAuthModeParser`。
    - `plugins/DotRack.Plugin.Mirror/Relay/RelayHttpModels.cs` & `RelayHttpClient.cs`：新增 `CreatePairingAsync`（`POST /v1/pairings`）、`GetPairingStatusAsync`（`GET /v1/pairings/{requestId}` 携带 `X-Mirror-Claim-Secret`）、`RequestDeviceAuthChallengeAsync`（`POST /v1/auth/challenge`）、`ExchangeDeviceAuthAsync`（`POST /v1/auth/exchange`）及 Go 中继全部阶段 2 错误码精准解析映射。
  - **首次短确认码配对命令**：
    - `plugins/DotRack.Plugin.Mirror/Commands/MirrorPairCommand.cs`：实现 `dotrack mirror pair`（`-t|--target`、`-r|--relay`、`--label`、`--timeout`、`--allow-cleartext-fallback`、`--output text|json`），自动初始化本地 Ed25519 设备身份、签发 `pair-proof`、将 6 位 `confirmCode`/指纹/审批提示输出至 `stderr`（保持 `--output json` 下 `stdout` 单条纯净 JSON）、按 ~250ms 轮询状态并在批准后落盘 `paired-targets.json`（退出码 `0`/`130`/`255`）。
  - **`mirror agent` 零信任设备鉴权与在线/离线撤销引擎**：
    - `plugins/DotRack.Plugin.Mirror/Agent/DeviceAuthService.cs`：处理 `PAIR_REQUEST (10)`（校验 Ed25519 `clientProof`、±300s 时间窗与公钥指纹，非法即刻返回 `PAIR_DECISION(approved=false, reason="invalid_proof")`，合法落盘 `pending-pairings.json` 并向 `stderr` 打印 6 位确认码）、`DEVICE_AUTH_CHALLENGE (14)`（实时重读 `trusted-devices.json` 并签发 30s 单次 `chl_<24hex>` + 32B `nonce`）、`DEVICE_AUTH_EXCHANGE (16)`（原子删除单次挑战防重放、二次核验信任状态、验签并签发绑定 `(grantId, clientDeviceId)` 的 600s `mdt_<43base64url>` 令牌）及 `ValidateDeviceAuthToken`（含 `trusted-devices.json` 实时撤销二次核验，即时拦截离线撤销）与 `InvalidateGrant`。
    - `plugins/DotRack.Plugin.Mirror/Agent/MirrorAgentRunner.cs`：分发控制帧 `10`/`13`/`14`/`16`，新增 ~150ms 后台轮询消费 `DrainPendingDecisions()` 发送 `PAIR_DECISION (11)` 与 `DrainPendingRevocations()` 即时失效内存令牌、中止匹配 `grantId` 的活跃进程树并发送 `GRANT_REVOKED (12)`。
    - `plugins/DotRack.Plugin.Mirror/Agent/RemoteProcessExecutor.cs` & `AuditLogWriter.cs` & `Commands/MirrorAgentCommand.cs`：支持 `--auth-mode auto|device|token`（`auto` 默认无需 `callerToken` 但 fail-closed；`device` 禁用 `callerToken` 并禁止 `--allow-no-caller-token`；`token` 保持阶段 1 行为），`EXEC_STARTED` 回填 `grantId`，支持 `AbortStreamsByGrant(grantId, "device_revoked")`，审计日志新增 `clientDeviceId`/`grantId`/`authMethod` 且零凭据明文泄露。
  - **`mirror exec` 静默设备认证与自动刷新**：
    - `plugins/DotRack.Plugin.Mirror/Exec/MirrorExecRunner.cs` & `Commands/MirrorExecCommand.cs` & `MirrorPlugin.cs`：支持 `--auth-mode auto|device|token` 与 `--allow-cleartext-fallback`；设备模式下优先复用 `ISecretStore` 缓存键 `device-grant-token:<agentId>`，缺失或遇 `device_token_expired`/`caller_auth_failed` 时静默走 `challenge` → Ed25519 签名 → `exchange` 缓存并重试一次；遇 `device_revoked`/`device_not_trusted` 立即清除缓存令牌并退出 `255`；完成 `MirrorPlugin.Configure` 全量命令与 DI 服务注册。
  - **双目标单元测试**：
    - 新增 `tests/DotRack.Plugin.Mirror.Tests/DeviceAuthPairingAndRevocationTests.cs` 覆盖 `mirror pair`（成功/拒绝/过期/限流）、`RelayHttpClient` 实网 loopback 头部与错误解析、`DeviceAuthService`（非法/超时 `clientProof`、单次挑战防重放、离线撤销）、`mirror exec`（首次静默认证、缓存 0-HTTP 复用、过期自动刷新重试、撤销清缓存退出 `255`）与在线撤销（杀活跃远端进程树 + 发 `GRANT_REVOKED` + 审计日志零泄露）；
    - 更新 `AgentExecutionTests.cs`（覆盖 `--auth-mode auto|device|token`）与 `MirrorPluginRegistrationTests.cs`。
- 版本和证据：
  - 工作区基线：`develop @ 8cd31bc + Stage 2 T01/T02/T03`，写入范围严格限定在 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档。
  - 静态扫描 `plugins/DotRack.Plugin.Mirror/`：`Console.`、`BuildServiceProvider`、`DotRack.Core`/`Plugins`/`Host` 均 0 命中。
  - 产物包：`artifacts/packages/DotRack.Plugin.Mirror.0.1.0.nupkg`。
- 检查和验收：
  - `dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：通过（`0 Warning(s), 0 Error(s)`，`net8.0` + `net10.0`）。
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build`：通过（`net8.0`: `54/54 passed`；`net10.0`: `54/54 passed`）。
  - `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：通过。
  - **主责验收结论（2026-12-17 13:58）**：已审查 `DeviceAuthService`、`MirrorPairCommand`、`MirrorExecRunner`、`MirrorExecCommand`、`MirrorAgentRunner`、`RemoteProcessExecutor`、`MirrorAgentCommand`、`RelayHttpClient` 真实 diff，主责顺手补充了 `DeviceIdentityStore.Rotate` / `Force` 重初始化时清理 `ISecretStore` 缓存 `device-grant-token:*` 以消除轮换后旧短期令牌残留窗口，独立复跑双目标 build（0 警告）与 test（54/54 × 2），**验收通过（Accepted）**。
- 风险与未完成项：无，已就绪进入阶段 2 `T05` 真实 Go 中继 + 双目标 `DotRack.Host` 跨进程设备鉴权 E2E。
