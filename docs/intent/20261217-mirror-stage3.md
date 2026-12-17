# Intent / 意图：mirror-stage3（策略白名单、能力发现、本地命令映射、可选 E2EE 与后台任务）

最后修改时间: 2026-12-17 14:25:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- 阶段 1（`mirror-mvp`，`8cd31bc`）打通了跨网络非交互命令镜像闭环，阶段 2（`mirror-device-auth`，`0992bca`）落地了 RFC 8032 Ed25519 零信任双端设备配对与在线/离线撤销。
- 面向生产环境、多节点协作与高频日常使用，仍需补齐 `README.md` 规划的阶段 3 核心增强能力，同时**保持对阶段 1 与阶段 2 的 100% 向后兼容**、**Go 中继零新增第三方依赖**、**.NET 插件零新增外部依赖**：
  1. **远端执行策略与受限白名单模式**：允许受控节点 A 通过 CLI 参数或策略 JSON 文件配置命令白名单/黑名单、工作目录沙箱、禁用 `--shell`、环境变量键白名单（拦截 `LD_PRELOAD`/`PATH` 等危险覆盖）以及按设备（`clientDeviceId`）细粒度覆盖策略；
  2. **节点能力声明与发现**：节点 A 在 `AUTH_HELLO` 中声明标签（`tags`）、策略模式、允许命令、暴露工具可用性与特性开关（`supportsE2EE`/`requireE2EE`/`supportsDetach`），调用端 B 可通过 `dotrack mirror targets --tag` 与 `dotrack mirror capabilities`（别名 `caps`）直观发现节点能力；
  3. **本地命令映射与快捷透传（Aliases & Shims）**：支持 `dotrack mirror alias <set|list|show|remove|export-shims>` 与 `dotrack mirror run <name> [-- <extra-args...>]`，将高频远端命令封装为短别名或本地 PATH 可执行脚本；
  4. **可选端到端载荷加密（E2EE）**：基于临时 X25519 密钥交换 + HKDF-SHA256 + AES-256-GCM，在 0 额外 RTT 下对 `STDIN_DATA`/`STDOUT_DATA`/`STDERR_DATA` 帧进行认证加密（`FlagEncrypted = 0x0004`），中继完全盲透传无法窃听或篡改数据载荷，支持节点 A 配置 `--require-e2ee` 强制加密；
  5. **后台异步任务（Detached Jobs）**：支持 `dotrack mirror exec --detach` 在节点 A 后台运行长任务并立即返回 `jobId`，通过 `dotrack mirror jobs <list|status|logs|cancel>` 经控制帧 `18..19` 查询状态、拉取输出日志或终止整棵后台进程树（断网不丢任务）。

## Scope / 范围

### 本阶段纳入范围（Stage 3：`mirror-stage3`）

1. **跨语言 `mirror-v1` 阶段 3 协议扩展与共享加密夹具（`protocol/mirror-v1/`）**：
   - 新增标志位 `FlagEncrypted = 0x0004`；
   - 启用预留控制帧 `18`（`JOB_CONTROL`）与 `19`（`JOB_CONTROL_RESULT`），`StreamID == 0`，控制优先级；
   - 新增标准错误码：`policy_denied`、`e2ee_required`、`e2ee_handshake_failed`、`job_not_found`；
   - 向后兼容扩展现有 JSON 载荷：`AUTH_HELLO`（`tags`、`capabilities`）、`EXEC_OPEN`（`e2ee`、`detach`）、`EXEC_STARTED`（`e2ee`、`jobId`）；
   - 定义 X25519 + HKDF-SHA256 + AES-256-GCM 端到端加密规范（含免疫中继 `StreamID` 改写的 AAD 与分通道防重放 nonce），并在 `protocol/mirror-v1/fixtures/stage3.json` 固化确定性 RFC 7748 X25519/HKDF/AES-GCM 加密向量与 `18..19` 帧样本，Go 与 .NET 双向逐字节核验。
2. **Go 中继能力透传与任务控制代理（`relays/mirror-relay/`）**：
   - 保持零新增第三方依赖（利用 Go 1.24+ 标准库 `crypto/ecdh`、`crypto/hkdf`、`crypto/aes`、`crypto/cipher` 验证夹具）；
   - `TunnelSession` & `AgentSnapshot` 保存并透传 `tags` 与 `capabilities`；`GET /v1/agents` 支持可选 `?tag=<tag>` 过滤，新增 `GET /v1/agents/{agentId}` 单节点查询（Bearer 鉴权）；
   - 新增 `POST /v1/jobs`（透传至目标在线 Agent 的 `JOB_CONTROL` 18 / `JOB_CONTROL_RESULT` 19 控制 RPC，盲透传 `callerToken`/`deviceAuthToken`，严禁打印日志或落盘任何凭据）；
   - `/exec/v1` 透传 `FlagEncrypted` 与密文载荷不变。
3. **`.NET` 插件策略引擎、能力发现、别名、E2EE 与后台任务（`plugins/DotRack.Plugin.Mirror/`）**：
   - **策略引擎（`Policy/`）**：`AgentPolicyConfig`、`AgentPolicyEvaluator`，支持 `--policy-file`、`--allow`、`--deny`、`--allow-cwd`、`--no-shell`、`--allow-env`、`--require-e2ee` 及按 `clientDeviceId` 覆盖策略；拒绝时返回 `STREAM_RESET("policy_denied")` 并记入 `audit.jsonl`；
   - **能力发现**：`mirror agent` 支持 `--tag`、`--expose` 并自动探测暴露工具可用性上报至 `AUTH_HELLO`；`mirror targets` 支持 `--tag` 过滤；新增 `dotrack mirror capabilities`（别名 `caps`）；
   - **本地别名与脚本垫片（`Aliases/`）**：原子存储 `<DataDir>/mirror/aliases.json`，新增 `dotrack mirror alias <set|list|show|remove|export-shims>` 与 `dotrack mirror run <name> [-- <extra-args...>]`；
   - **端到端加密（`Security/MirrorE2eeSession.cs`）**：使用既有 `BouncyCastle.Cryptography`（X25519）+ .NET 标准库 `HKDF`/`AesGcm`，支持 `mirror exec --e2ee` 与 `mirror agent --require-e2ee`，篡改/重放/错序立即中止；
   - **后台任务（`Agent/DetachedJobManager.cs` + `Commands/MirrorJobsCommands.cs`）**：持久化于 `<DataDir>/mirror/jobs/<jobId>/`（`0600`），支持 `mirror exec --detach` 与 `mirror jobs <list|status|logs|cancel>`，复用阶段 1/阶段 2 鉴权（含设备令牌自动刷新）与策略引擎。
4. **跨语言契约测试、双目标真实跨进程 E2E 与文档（`tests/`、`docs/`、`README.md`）**：
   - Go 与 .NET 共享 `stage3.json` 逐字节加密与帧契约测试；
   - 新增真实跨进程双目标 E2E 覆盖策略拦截、能力发现、E2EE 加密传输与 `--require-e2ee`、本地别名/`run`/`export-shims` 及 `--detach`/`mirror jobs` 完整生命周期与进程树清理。

### 明确排除（Non-Goals）

- 不实现全交互式 PTY 终端（ConPTY / `openpty` / `SIGWINCH`）；
- 不改变中继作为轻量无状态/少状态传输代理的定位（策略评估、E2EE 加解密、后台任务持久化均在端侧完成，中继绝不解密业务数据、绝不保存业务令牌）。

## Acceptance criteria / 验收标准

- **C01（跨语言协议与 E2EE 密码学契约）**：`protocol/mirror-v1/SPEC.md`、`fixtures/frames.json`、`fixtures/stage3.json` 覆盖 `FlagEncrypted`、`18..19` 控制帧、4 种新错误码、能力载荷及 RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM 向量；Go 与 .NET（`net8.0` & `net10.0`）双向契约测试 100% 逐字节通过。
- **C02（Go 中继扩展与零新增依赖）**：`go.mod` 仍仅依赖 `github.com/coder/websocket v1.8.15`；`GET /v1/agents?tag=`、`GET /v1/agents/{agentId}`、`POST /v1/jobs`（含 `JOB_CONTROL` RPC 与错误映射、敏感凭据零日志泄露）及加密帧盲透传通过 Windows 单测与 Docker Linux `-race` 检测。
- **C03（远端策略引擎与能力发现）**：验证受限白名单模式放行白名单命令，拦截非法可执行文件、`..` 目录逃逸、`--shell` 与危险环境变量覆盖并返回 `255`（`policy_denied`）且记录 `audit.jsonl`；验证 `mirror targets --tag` 与 `mirror capabilities` 准确返回节点标签、策略模式与已暴露工具。
- **C04（端到端载荷加密 E2EE）**：验证 `--require-e2ee` 拒绝明文请求（`255`, `e2ee_required`）；验证 `mirror exec --e2ee` 完成二进制流与大输出无损传输且线缆帧携带 `FlagEncrypted` 密文；单测验证密文篡改、伪造 `FlagFin` 与错序/重放均立即失败拒绝。
- **C05（本地命令映射与后台异步任务）**：验证 `mirror alias set/list/show/remove/export-shims` 与 `mirror run <name>` 透传参数及退出码；验证 `mirror exec --detach` 启动后台任务并返回 `jobId`，`mirror jobs list/status/logs/cancel` 正常查询日志并在 `cancel` 后彻底清理后台进程树无孙进程残留。
- **C06（全量零回归与双目标健康打包）**：阶段 1（4 组）与阶段 2（3 组）既有跨进程 E2E 及全部 54 条既有单测零回归；`DotRack.Plugin.Mirror` 双目标无警告编译打包，`dotrack doctor --skip-network` 健康，静态红线扫描 0 命中。

## Workload and decomposition / 工作量与拆分

按 5 个子任务并行推进：
- `T01`（主责直推）：扩展 `protocol/mirror-v1/SPEC.md`、`fixtures/frames.json`，生成 `fixtures/stage3.json`（确定性 RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM 与 `18..19` 控制帧夹具）；
- `T02`（`Go中继开发`，依赖 `T01`）：实现 Go 中继 `protocol/v1` 阶段 3 扩展与 E2EE 夹具核验、`internal/registry` 能力存储与 `RequestJobControl`、`internal/server` `GET /v1/agents?tag=` / `GET /v1/agents/{id}` / `POST /v1/jobs` 及全量单测/`-race`；
- `T03`（`插件开发`，依赖 `T01`，与 `T02` 并行）：实现 .NET 协议阶段 3 扩展与 `stage3.json` 跨语言契约测试、`Policy/` 策略引擎、`Security/MirrorE2eeSession.cs`、`Aliases/` + `mirror alias` / `mirror run` 及双目标单测；
- `T04`（`插件开发`，依赖 `T03`）：实现 `DetachedJobManager`、集成策略/能力探测/E2EE/`--detach`/`JOB_CONTROL` 到 `mirror agent`、集成 `--e2ee`/`--detach` 到 `mirror exec`、扩展 `mirror targets --tag`、新增 `mirror capabilities` 与 `mirror jobs <list|status|logs|cancel>` 及双目标单测；
- `T05`（主责 + `Go中继开发` 并行，依赖 `T02`、`T04`）：实现 `MirrorStage3E2ETests` 双目标真实跨进程 E2E、更新 `README.md` 与 `docs/guides/mirror-usage.md`、执行全量门禁并输出 `docs/verification/20261217-mirror-stage3.md`。

## Questions and decisions / 未决问题与决定

1. **E2EE 算法与零新增依赖决策**：选用临时 **X25519 + HKDF-SHA256 + AES-256-GCM**（0 额外 RTT：随 `EXEC_OPEN` / `EXEC_STARTED` 完成握手，使用 `FlagEncrypted = 0x0004`；AAD 不含 `StreamID` 以兼容中继流号改写，分通道 `stdin`/`stdout`/`stderr` 独立 `seq` + `frameType` 混入 nonce 杜绝并发乱序与 nonce 复用）；Go 侧全用 Go 1.24+ 标准库，.NET 侧复用既有 `BouncyCastle.Cryptography`（X25519）+ .NET 标准库 `HKDF`/`AesGcm`。
2. **策略默认向后兼容决策**：未传入策略参数/文件时默认 `policyMode = "unrestricted"`，保持阶段 1/2 零破坏；一旦传入 `--allow` 或策略文件启用白名单，默认自动禁用 `--shell` 并拦截危险环境变量覆盖（除非显式放开）。
3. **阶段授权**：依据频道 `<internal-id>` 消息 `#26` 用户明确指示「推进下一阶段实现」，意图与计划同步接受并进入并行实施。

## Risks and review / 风险与审查记录

- **风险 1（E2EE 与 `--detach` 语义冲突）**：后台任务输出需持久化至节点 A 磁盘日志供后续 `mirror jobs logs` 异步查询，无法使用一次性临时流密钥回放；因此在 CLI 参数校验层显式禁止 `--detach` 与 `--e2ee` 同时使用（返回退出码 `2` 并给出清晰说明）。
- **风险 2（后台任务并发与进程树回收）**：`DetachedJobManager` 复用经阶段 2 验证的 `DetachProcess()` 互斥门控模式，避免 Windows 取消后台任务时提前释放进程句柄遗漏孙进程。
- **审查记录**：已核对阶段 1/2 基线（`develop @ 0992bca`）与全仓架构红线，状态 `Accepted`。
