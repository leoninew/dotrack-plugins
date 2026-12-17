# Task / 子任务 T04：dotnet-agent-exec-caps-and-jobs

最后修改时间: 2026-12-17 14:53:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-stage3.md`、`docs/plan/20261217-mirror-stage3.md`（任务 `T04`，方案修订 `rev-1`）。
- 交付与验收：实现 Agent 侧后台异步任务管理器（`Agent/DetachedJobManager.cs`），将策略评估、能力探测、E2EE 与 `--detach`/`JOB_CONTROL` 集成到 `mirror agent`、`mirror exec` 与 `mirror targets`，新增 `dotrack mirror capabilities`（别名 `caps`）与 `dotrack mirror jobs <list|status|logs|cancel>` 及完整双目标单测；归属验收 `C03`、`C04`、`C05`、`C06`。
- 工作范围与直接依赖：仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档进度区；依赖 `T03`。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `C-T04-1`，已由主责 `产品` 派发给 `插件开发（<internal-id>）`，对应频道任务 `T14`（`<internal-id>`）。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 0992bca + Stage 3 T01/T02/T03` 均已验收；Go 中继新端点 `GET /v1/agents?tag=`、`GET /v1/agents/{agentId}`、`POST /v1/jobs` 已就绪，请勿修改 `relays/`、`protocol/`、`tests/DotRack.Plugin.Mirror.E2E.Tests/`）。
- 回报位置与渠道：本文件与频道 `<internal-id>`（@ `产品`）。
- 接收记录：2026-12-17 14:41 由 `插件开发（<internal-id>）` 接收（分配编号 `C-T04-1`，基线 `develop @ 0992bca + Stage 3 T01/T02/T03`，已核对 Go 中继 `server.go` / `jobs.go` 与 `SPEC.md` 第 9 节契约）。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成（`done`），无阻塞。
- 交付：
  - **中继 HTTP 客户端扩展**（`plugins/DotRack.Plugin.Mirror/Relay/RelayHttpModels.cs`、`RelayHttpClient.cs`、`Configuration/MirrorRelayEndpoint.cs`）：
    - `RelayAgentInfo` 扩展可选 `Tags`、`Capabilities`；新增 `RelayAgentDetailResponse` 与 `JobControlHttpRequest`；
    - `GetAgentsAsync(relayBaseUri, bearerToken, tag = null, ct)` 支持 `?tag=<tag>`；新增 `GetAgentAsync`（`GET /v1/agents/{agentId}`，404 兜底 `agent_offline`）与 `SendJobControlAsync`（`POST /v1/jobs`，精准解析 `400`/`401`/`403`/`404 (job_not_found)`/`429`/`503` 错误码）。
  - **后台异步任务管理器**（`plugins/DotRack.Plugin.Mirror/Agent/DetachedJobManager.cs`）：
    - 持久化于 `<DataDir>/mirror/jobs/<jobId>/`（`job_<16hex>` 正则防路径穿越、`meta.json` 原子写 + `stdout.log`/`stderr.log` 以 `FileShare.ReadWrite` 异步追加及 Unix `0600` 权限）；
    - 复用 `RemoteProcessExecutor.BuildProcessStartInfo` 与 `DetachProcess()` 互斥门控防止 Windows 释放句柄竞态，生命周期独立于隧道断连/重连；
    - 支持 `list`（含重启后从磁盘加载并按 `startedAt` 倒序）、`status`（不存在返 `job_not_found`）、`logs`（`tailBytes` 默认 `65536`/上限 `262144` 并标记 `Truncated`）、`cancel`（互斥门控下 `Process.Kill(entireProcessTree: true)` 清理整棵进程树并持久化 `cancelled`）。
  - **Agent 集成策略、能力声明、E2EE 与后台任务**（`plugins/DotRack.Plugin.Mirror/Agent/RemoteProcessExecutor.cs`、`MirrorAgentRunner.cs`、`AuditLogWriter.cs`、`Protocol/StreamFlowWindow.cs`、`Commands/MirrorAgentCommand.cs`）：
    - `MirrorAgentCommand` 新增 `--policy-file`、`--allow`、`--deny`、`--allow-cwd`、`--no-shell`、`--allow-env`、`--require-e2ee`、`--tag`、`--expose`，合并策略并由 `ToolCapabilityProber` 生成 `AgentCapabilitiesPayload` 随 `Tags` 上报至 `AUTH_HELLO`；
    - `RemoteProcessExecutor` 在鉴权后执行 `AgentPolicyEvaluator.Evaluate`（拒绝即发 `STREAM_RESET` 并写入 `audit.jsonl` 的 `policyReason`，严禁泄露凭据）、处理 `open.Detach == true`（与 `E2ee` 互斥，返回 `EXEC_STARTED(jobId)` + `EXEC_EXIT(0)`）、处理 `open.E2ee`（X25519 握手并在 `StreamSendWindow.AcquireAtLeastAsync` 下按线缆 `Payload.Length` 计窗双向加解密，密文篡改/错序/明文降级立即重置 `e2ee_handshake_failed`）；
    - `MirrorAgentRunner` 在重连循环外持有 `DetachedJobManager` 保证断连不杀后台任务，分发 `JOB_CONTROL (18)` 并复用同一套 `AuthorizeCredentials` 鉴权后经控制队列返回 `JOB_CONTROL_RESULT (19)`。
  - **Exec、Targets、Capabilities、Jobs 命令与注册**（`plugins/DotRack.Plugin.Mirror/Exec/MirrorExecRunner.cs`、`Commands/MirrorExecCommand.cs`、`Commands/MirrorTargetsCommand.cs`、`Commands/MirrorCapabilitiesCommand.cs`、`Commands/MirrorJobsCommands.cs`、`MirrorPlugin.cs`）：
    - `MirrorExecCommand` 新增 `--e2ee` 与 `--detach`（互斥校验退出 `2`）；`MirrorExecRunner` 实现延迟至 `EXEC_STARTED.e2ee` 握手完成后启动 `PumpStdinAsync`、按线缆长度计窗双向加解密、E2EE 异常时在断连前确保直发 `STREAM_RESET("e2ee_handshake_failed")` 并返 `255`，以及 `--detach` 捕获并输出 `jobId`；
    - `MirrorTargetsCommand` 新增 `--tag` 并展示 `policy` 与 `tags`；新增 `dotrack mirror capabilities`（别名 `caps`）与 `dotrack mirror jobs <list|status|logs|cancel>`（复用与 `MirrorExecRunner` 一致的设备令牌缓存、单次静默刷新与撤销清缓存退出 `255`），完成 DI 与命令注册。
  - **双目标单元测试**（`tests/DotRack.Plugin.Mirror.Tests/Stage3IntegrationTests.cs`、`MirrorPluginRegistrationTests.cs`、`DeviceAuthPairingAndRevocationTests.cs`）：
    - 覆盖策略拦截与 `audit.jsonl` 零泄露、`--require-e2ee` 拒明文、双向 `--e2ee`（含 ~160 KiB `stdin`→`stdout` 多分片与窗口补发、线缆明文零泄露、密文篡改拒绝）、`--e2ee`/`--detach` 互斥、`DetachedJobManager` 重启持久化/日志截断/进程树取消、`MirrorAgentRunner` `AUTH_HELLO` 能力与 `JOB_CONTROL` 鉴权、`mirror targets --tag`/`capabilities`/`jobs` 设备令牌自动刷新与撤销清缓存。
- 版本和证据：
  - `dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"` → `Build succeeded. 0 Warning(s), 0 Error(s)`（`net8.0` & `net10.0`）。
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build --verbosity normal` → **`net8.0`: 80/80 Passed**、**`net10.0`: 80/80 Passed**（74 条既有单测 0 回归 + 6 条新增阶段 3 集成测试全绿）。
  - `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"` → 成功产出 `artifacts/packages/DotRack.Plugin.Mirror.0.1.0.nupkg`。
  - 静态红线扫描 `Select-String -Path "plugins/DotRack.Plugin.Mirror/**/*.cs" -Pattern "Console\.|BuildServiceProvider|DotRack\.Core|DotRack\.Plugins|DotRack\.Host"` → 0 命中。
- 检查和验收：**主责验收结论（2026-12-17 14:55）**：已审查 `DetachedJobManager`、`MirrorCapabilitiesCommand`、`MirrorJobsCommands`、`MirrorAgentCommand` 等核心代码并独立复跑双目标 build（0 警告）与 test（`net8.0` 80/80、`net10.0` 80/80），**验收通过（Accepted）**。
- 风险与未完成项：无（严格隔离写入范围，未触碰 `relays/`、`protocol/`、`tests/DotRack.Plugin.Mirror.E2E.Tests/` 及根目录文件；已可进入 `T05` 全量跨进程 Stage 3 E2E 与文档收口）。
