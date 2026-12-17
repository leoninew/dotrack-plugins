# Plan / 计划：mirror-stage3

最后修改时间: 2026-12-17 14:25:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：`docs/intent/20261217-mirror-stage3.md`（状态：`Accepted`，依据频道 `<internal-id>` 消息 `#26` 授权推进）。
- 验收标准覆盖：`C01`、`C02`、`C03`、`C04`、`C05`、`C06`。
- 基线提交：`develop @ 0992bca`（阶段 1 `mirror-mvp` + 阶段 2 `mirror-device-auth` 已提交并全绿）。

## Technical decisions / 技术设计与决策

### 1. 跨语言 `mirror-v1` 阶段 3 协议与加密规范（`protocol/mirror-v1/`）

- **标志位**：新增 `FlagEncrypted = 0x0004`（与 `FlagBinary`/`FlagFin` 按位组合，例如 `0x0006` / `0x0007`）。
- **帧类型**：启用预留控制帧 `18` = `JOB_CONTROL`（Relay → Agent）、`19` = `JOB_CONTROL_RESULT`（Agent → Relay），均 `StreamID == 0`、`IsControlPriority == true`。
- **新错误码**：`policy_denied`、`e2ee_required`、`e2ee_handshake_failed`、`job_not_found`。
- **载荷向后兼容扩展**：
  - `AUTH_HELLO` 新增可选 `tags?: string[]`、`capabilities?: { policyMode, allowShell, allowedCommands?, exposedTools?: [{ name, available, path? }], supportsE2EE, requireE2EE, supportsDetach }`；
  - `EXEC_OPEN` 新增可选 `e2ee?: { algorithm: "x25519-aes256gcm", ephemeralPublicKey }`、`detach?: bool`；
  - `EXEC_STARTED` 新增可选 `e2ee?: { algorithm: "x25519-aes256gcm", ephemeralPublicKey }`、`jobId?: string`。
- **X25519 + HKDF-SHA256 + AES-256-GCM 精确构造**：
  - `salt = SHA256(UTF8("dotrack-mirror-v1:e2ee-salt\n" + requestId + "\n" + clientPubB64 + "\n" + agentPubB64))`
  - `c2aMaterial (44B) = HKDF-SHA256(sharedSecret, salt, "dotrack-mirror-v1:e2ee:c2a")` → `c2aKey = [0..32]`, `c2aBaseIv = [32..44]`
  - `a2cMaterial (44B) = HKDF-SHA256(sharedSecret, salt, "dotrack-mirror-v1:e2ee:a2c")` → `a2cKey = [0..32]`, `a2cBaseIv = [32..44]`
  - 通道独立单调 `seq`（`STDIN_DATA`=22、`STDOUT_DATA`=23、`STDERR_DATA`=24 各自从 `0` 递增）：`nonce = baseIv` 拷贝后 `nonce[0] ^= byte(frameType)` 且 `nonce[4..12] ^= BigEndianUint64(seq)`；
  - AAD（35 字节，免疫中继 `StreamID` 改写）：`UTF8("dotrack-mirror-v1:frame") || [Ver=1] || [FrameType] || [Flags BE16] || [Seq BE64]`；
  - 密文载荷：`[Seq BE64 (8B)] || [Ciphertext (N B)] || [GCM Tag (16B)]`（单帧明文上限 `MaxChunkBytes - 24 = 65512B`，保证密文帧载荷 `<= 65536B`，滑动窗口统一按线缆 `Payload.Length` 双向计费）。
- **共享夹具**：`protocol/mirror-v1/fixtures/stage3.json`（含 RFC 7748 X25519 确定性向量、HKDF 派生键值、加密 `STDIN_DATA`/`STDOUT_DATA` 完整 wire 帧样本、`JOB_CONTROL` 18..19 与 `AUTH_HELLO` 能力样本）。

### 2. Go 中继能力查询与任务控制代理（`relays/mirror-relay/`）

- 零新增第三方依赖（仅 `github.com/coder/websocket v1.8.15` + Go 1.24+ 标准库）。
- `protocol/v1`：新增 `FlagEncrypted`、`FrameJobControl(18)`/`FrameJobControlResult(19)`、4 种新错误码、新 Payload 结构体与 `stage3.json` 完整加密/帧契约测试。
- `internal/registry`：
  - `TunnelSession` & `AgentSnapshot` 保存 `Tags`、`Capabilities`；
  - `TunnelSession.RequestJobControl(ctx, req)` 复用 `doControlRPC` 机制发送 `JOB_CONTROL (18)` 并等待 `JOB_CONTROL_RESULT (19)`。
- `internal/server`：
  - `GET /v1/agents` 返回 `tags` & `capabilities` 并支持 `?tag=<tag>` 精确/不区分大小写筛选；
  - 新增 `GET /v1/agents/{agentId}`（Bearer 鉴权，在线返回 `200 { "agent": ... }`，离线返回 `404 agent_offline`）；
  - 新增 `POST /v1/jobs`：校验 `agentId`、`action`（`list|status|logs|cancel`），限流，经 `RequestJobControl` 盲透传 `callerToken`/`clientDeviceId`/`deviceAuthToken` 至目标在线 Agent（绝不日志记录或落盘凭据），返回 `200 OK` 或精准 HTTP 错误码（`401`/`403`/`404 job_not_found`/`429`/`503`）。

### 3. .NET 插件阶段 3 能力体系（`plugins/DotRack.Plugin.Mirror/`）

- 零新增 NuGet 包（复用 `BouncyCastle.Cryptography 2.7.0` + .NET 8/10 标准库）。
- **`Policy/`**：`AgentPolicyConfig`、`AgentPolicyEvaluator`、`AgentPolicyFileLoader`、`ToolCapabilityProber`。
  - 默认 `unrestricted` 保持向后兼容；传入 `--allow` 或策略文件 `allowedCommands` 后进入 `allowlist` 模式，自动默认 `allowShell = false` 并拦截危险环境变量（`PATH`、`LD_PRELOAD`、`LD_LIBRARY_PATH`、`DYLD_INSERT_LIBRARIES`、`NODE_OPTIONS`、`PYTHONSTARTUP`、`PYTHONPATH`、`DOTNET_STARTUP_HOOKS`、`COMPLUS_StartupHooks` 等，除非显式列入 `allowedEnvKeys`）；
  - `allowedCwds` 使用 `Path.GetFullPath` 规范化后做目录边界前缀匹配，严防 `..` 越权；
  - 支持按 `clientDeviceId` 覆盖策略（`devicePolicies`）。
- **`Security/MirrorE2eeSession.cs`**：实现 X25519 临时密钥对生成、低阶全零共享密钥拒绝、HKDF-SHA256 双向密钥派生、分通道 AES-256-GCM 加解密与严格单调序列号验重放；Client B 启用 `--e2ee` 时等待 `EXEC_STARTED.e2ee` 完成握手后再启动 `PumpStdinAsync`。
- **`Aliases/` + `Commands/MirrorAliasCommands.cs` + `Commands/MirrorRunCommand.cs`**：
  - 原子文件 `<DataDir>/mirror/aliases.json` 管理别名（含目标、中继、cwd、timeout、shell、raw、noStdin、env、authMode、e2ee、baseArgv）；
  - `dotrack mirror alias <set|list|show|remove|export-shims>`；`export-shims --dir <dir>` 生成 Unix `0755` sh 脚本与 Windows `.cmd` 垫片；
  - `dotrack mirror run <name> [-- <extra-args...>]` 合并别名配置与附加参数透明委托 `MirrorExecRunner`。
- **`Agent/DetachedJobManager.cs` + `Commands/MirrorJobsCommands.cs` + `Commands/MirrorCapabilitiesCommand.cs`**：
  - 后台任务元数据与 `stdout.log`/`stderr.log` 落盘 `<DataDir>/mirror/jobs/<jobId>/`（Unix `0600`），启动前强制走同一套鉴权 + `AgentPolicyEvaluator` 检查；`cancel` 复用 `DetachProcess()` 互斥门控杀整棵进程树；
  - `dotrack mirror capabilities`（别名 `caps`）：调用 `GET /v1/agents` 或 `GET /v1/agents/{agentId}` 展示完整能力与策略摘要；
  - `dotrack mirror jobs <list|status|logs|cancel>`：支持 `--auth-mode auto|device|token`（自动复用/刷新 `ISecretStore` `device-grant-token:<agentId>` 或 `callerToken`），经 `POST /v1/jobs` 管理远端后台任务。

## Implementation steps / 实施步骤

1. **`T01`（主责直推）**：更新 `protocol/mirror-v1/SPEC.md`、`fixtures/frames.json`，生成 `fixtures/stage3.json` 并用 Go/Python 双重核验确定性 X25519 + HKDF-SHA256 + AES-256-GCM 向量。
2. **`T02` 与 `T03` 并行**：
   - `T02`（`Go中继开发`）：实现 Go 中继 `protocol/v1`、`internal/registry`、`internal/server` 阶段 3 扩展及单测/`-race`。
   - `T03`（`插件开发`）：实现 .NET 协议阶段 3 扩展与 `stage3.json` 跨语言契约测试、`Policy/`、`Security/MirrorE2eeSession.cs`、`Aliases/` + `mirror alias`/`mirror run` 及双目标单测。
3. **`T04`（`插件开发`，依赖 `T03`）**：实现 `DetachedJobManager`，将策略/能力探测/E2EE/`--detach`/`JOB_CONTROL` 集成到 `mirror agent`/`mirror exec`/`mirror targets`，新增 `mirror capabilities` 与 `mirror jobs` 及双目标单测。
4. **`T05`（主责 + `Go中继开发` 并行，依赖 `T02`、`T04`）**：编写 `MirrorStage3E2ETests` 双目标跨进程 E2E、更新 `README.md` 与 `docs/guides/mirror-usage.md`、执行全量门禁并输出 `docs/verification/20261217-mirror-stage3.md`。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-1`、`<workspace>/dotrack-mirror`、主责 `产品（<internal-id>）`（频道 `<internal-id>`）。
- 阶段授权：用户于频道 `<internal-id>` 消息 `#26` 明确授权推进下一阶段（`mirror-stage3`）实施。

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261217-mirror-stage3/T01-protocol-stage3-v1.md` | 无（基线 `0992bca`） | `protocol/mirror-v1/SPEC.md`、`fixtures/frames.json`、`fixtures/stage3.json`（归属 `C01`） |
| T02 | `docs/task/20261217-mirror-stage3/T02-go-relay-capabilities-and-jobs.md` | `T01` | Go 中继 `protocol/v1`、`internal/registry`、`internal/server` 扩展与单测/`-race`（归属 `C01`、`C02`） |
| T03 | `docs/task/20261217-mirror-stage3/T03-dotnet-policy-e2ee-and-aliases.md` | `T01` | .NET 协议扩展与 `stage3.json` 夹具测试、`Policy/`、`MirrorE2eeSession`、`Aliases/` + `mirror alias`/`run` 与单测（归属 `C01`、`C03`、`C04`、`C05`） |
| T04 | `docs/task/20261217-mirror-stage3/T04-dotnet-agent-exec-caps-and-jobs.md` | `T03` | `DetachedJobManager`、`mirror agent`/`exec`/`targets` 集成、`mirror capabilities`、`mirror jobs` 与双目标单测（归属 `C03`、`C04`、`C05`、`C06`） |
| T05 | `docs/task/20261217-mirror-stage3/T05-stage3-e2e-and-docs.md` | `T02`、`T04` | 双目标真实跨进程 Stage 3 E2E、文档更新与阶段 3 验收报告（归属 `C03`、`C04`、`C05`、`C06`） |

动态执行状态以频道 `<internal-id>` 任务 `T11`–`T15` 为准：

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | 产品（Lead） | `C-T01-1` | `develop @ 0992bca + Stage3 T01` | 已验收：`SPEC.md`、`frames.json` 与 `stage3.json`（RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM 4 条加密帧与 3 条控制/能力样本）核验通过 |
| T02 | accepted | Go中继开发（`<internal-id>`） | `C-T02-1` | `develop @ 0992bca + Stage3 T01/T02` | 已验收：`go.mod` 零新增外部依赖，Windows 6/6 与 Docker `-race` 6/6 全绿，`GET /v1/agents?tag=`、`GET /v1/agents/{id}`、`POST /v1/jobs` 与 `stage3.json` 加密夹具核验通过 |
| T03 | accepted | 插件开发（`<internal-id>`） | `C-T03-1` | `develop @ 0992bca + Stage3 T01/T03` | 已验收：双目标 74/74 PASS（0 警告），RFC 7748 X25519+HKDF+AES-GCM 与策略引擎/别名/垫片全部核验通过 |
| T04 | accepted | 插件开发（`<internal-id>`） | `C-T04-1` | `develop @ 0992bca + Stage3 T01..T04` | 已验收：双目标 80/80 PASS（0 警告），策略/能力/E2EE/后台任务全量集成与单测通过 |
| T05 | accepted | 产品 + Go中继开发 | `C-T05-1` | `develop @ 0992bca + Stage3 T01..T05` | 已验收：双目标单测 80/80 × 2、跨进程 E2E 10/10 × 2、Go 6/6 + Docker `-race` 6/6、5 平台与插件打包全绿，验收报告已出具（`docs/verification/20261217-mirror-stage3.md`） |

- 写入边界隔离：`T02` 仅写 `relays/mirror-relay/**`；`T03`/`T04` 仅写 `plugins/DotRack.Plugin.Mirror/**` 与 `tests/DotRack.Plugin.Mirror.Tests/**`；`T05` 写 `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/mirror-usage.md`。
- 分配历史：
  - `2026-12-17 14:25`：`T01` 分配给主责 `产品`（`C-T01-1`），依据频道 `<internal-id>` 消息 `#26` 授权。
  - `2026-12-17 14:27`：`T01` 验收通过；并行派发 `T02` 给 `Go中继开发`（`C-T02-1`，任务 `T12`）与 `T03` 给 `插件开发`（`C-T03-1`，任务 `T13`）。
  - `2026-12-17 14:40`：`T02`、`T03` 验收通过；派发 `T04` 给 `插件开发`（`C-T04-1`，任务 `T14`）。
  - `2026-12-17 14:55`：`T04` 验收通过；启动 `T05`（`C-T05-1`，任务 `T15`），主责推进跨进程 E2E，并派发文档更新给 `Go中继开发`。

## Checks and review / 检查与审查记录

- Go 质量门禁：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` + Docker `golang:1.25` `go test -race -count=1 ./...`；
- .NET 双目标质量门禁：`dotnet build DotRack.Mirror.sln -c Release`（0 警告）、`dotnet test DotRack.Mirror.sln -c Release --no-build`（`net8.0` + `net10.0` 全量单测 + Stage 1/2/3 跨进程 E2E）、`bash scripts/pack-plugins.sh`、`bash scripts/build-relay.sh`。
