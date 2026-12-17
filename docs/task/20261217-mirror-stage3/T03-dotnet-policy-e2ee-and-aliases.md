# Task / 子任务 T03：dotnet-policy-e2ee-and-aliases

最后修改时间: 2026-12-17 14:39:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-stage3.md`、`docs/plan/20261217-mirror-stage3.md`（任务 `T03`，方案修订 `rev-1`）。
- 交付与验收：实现 .NET 协议阶段 3 扩展与 `stage3.json` 跨语言 E2EE/帧契约测试、远端策略评估引擎（`Policy/`）、X25519+HKDF-SHA256+AES-256-GCM 端到端加密会话（`Security/MirrorE2eeSession.cs`）、本地命令映射库与 `mirror alias <set|list|show|remove|export-shims>` / `mirror run` 及双目标单测；归属验收 `C01`、`C03`、`C04`、`C05`。
- 工作范围与直接依赖：仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档进度区；依赖 `T01`。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `C-T03-1`，执行者 `插件开发（<internal-id>）`，授权依据频道 `<internal-id>` 消息 `#26`，频道任务短号 `T13`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 0992bca + Stage 3 T01` 已验收，零新增 NuGet 包）。
- 回报位置与渠道：本文件与频道 `<internal-id>`（@ `产品`）。
- 接收记录：2026-12-17 14:27 由 `插件开发（<internal-id>）` 接收（分配编号 `C-T03-1`，基线 `develop @ 0992bca + Stage 3 T01`，已核对 `SPEC.md` 第 9 节、`frames.json` 与 `stage3.json` RFC 7748 加密夹具）。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成（`done`），无阻塞。
- 交付：
  - 协议层阶段 3 扩展（`plugins/DotRack.Plugin.Mirror/Protocol/`）：
    - `MirrorFrameFlags.cs` / `MirrorFrame.cs`：新增 `Encrypted = 0x0004` 与 `MirrorFrame.IsEncrypted`。
    - `MirrorFrameType.cs`：新增 `JobControl = 18`、`JobControlResult = 19`（纳入 `IsDefined` 与 `IsControlPriority == true`）。
    - `MirrorErrorCodes.cs`：新增 `policy_denied`、`e2ee_required`、`e2ee_handshake_failed`、`job_not_found` 并同步至 `StandardErrorCodes`。
    - `MirrorProtocolConstants.cs`：新增 E2EE 常量（`E2eeAlgorithmX25519Aes256Gcm`、`E2eeFrameOverheadBytes = 24`、`E2eeMaxPlaintextChunkBytes = 65512`、`E2eeAadPrefix`、`E2eeSaltPrefix`、`E2eeInfoC2A`、`E2eeInfoA2C`）。
    - `MirrorPayloads.cs`：向后兼容扩展 `AuthHelloPayload`（`Tags`、`Capabilities`）、`ExecOpenPayload`（`E2ee`、`bool? Detach`）、`ExecStartedPayload`（`E2ee`、`JobId`），新增 `ExposedToolPayload`、`AgentCapabilitiesPayload`（显式映射 `supportsE2EE`/`requireE2EE`）、`E2eeHandshakePayload`、`JobSummaryPayload`、`JobControlPayload`、`JobControlResultPayload`。
  - 端到端加密会话（`plugins/DotRack.Plugin.Mirror/Security/MirrorE2eeSession.cs`）：基于既有 `BouncyCastle.Cryptography 2.7.0`（X25519，拒绝全零低阶点）+ .NET BCL `HKDF.DeriveKey`（SHA-256）+ `AesGcm` 实现 RFC 7748 密钥协商、双向密钥/IV 派生、35B AAD 与分通道（`STDIN_DATA`/`STDOUT_DATA`/`STDERR_DATA`）独立严格单调 `seq` 加解密（含空 FIN 帧加密、防篡改/防重放/防明文降级）。
  - 远端策略与能力探测（`plugins/DotRack.Plugin.Mirror/Policy/`）：新增 `AgentPolicyConfig.cs`、`AgentPolicyFileLoader.cs`、`AgentPolicyEvaluator.cs`、`ToolCapabilityProber.cs`；支持默认 `unrestricted` 兼容、`allowlist` 模式、`DeniedCommands` 优先、Windows `.exe`/大小写归一化与路径劫持/穿越防护、`AllowedCwds` 规范化目录边界检查、`AllowShell` 门控、危险环境变量拦截与 `AllowedEnvKeys`、`RequireE2ee`、`DevicePolicies` 按设备覆盖，以及跨平台 `PATH` 工具探测。
  - 本地命令映射与快捷透传（`plugins/DotRack.Plugin.Mirror/Aliases/AliasStore.cs`、`Commands/MirrorAliasCommands.cs`、`Commands/MirrorRunCommand.cs`、`Exec/MirrorExecRunner.cs`、`MirrorPlugin.cs`）：基于 `AtomicJsonFileStore` 管理 `<DataDir>/mirror/aliases.json`，提供 `mirror alias <set|list|show|remove|export-shims>`（生成 Unix `0755` POSIX sh 与 Windows `.cmd` 垫片）与 `mirror run <name>`（拼接附加参数、复用 Stage 1/Stage 2 鉴权与 `MirrorExecRunner`，透传退出码），并完成无 `BuildServiceProvider()` DI 注册。
  - 双目标契约与单元测试（`tests/DotRack.Plugin.Mirror.Tests/`）：
    - 扩展 `ProtocolFixtureContractTests.cs` 校验 `frames.json` 与 `stage3.json` 全部 RFC 7748 X25519/HKDF/4 条加密帧 `wireHex`（含篡改密文、伪造 `FlagFin`、重放 `seq`、明文降级、全零低阶点拒绝）及 3 条阶段 3 JSON 样本。
    - 扩展 `MirrorPluginRegistrationTests.cs` 核验新增别名/运行命令与服务注册。
    - 新增 `Stage3PolicyE2eeAliasTests.cs` 覆盖策略引擎、策略文件加载与合并、工具能力探测、>= 256 KiB 双向 E2EE 流式加解密、`AliasStore`/`mirror alias`/`export-shims`/`mirror run` 端到端测试。
- 版本和证据：
  - `dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"` → `Build succeeded. 0 Warning(s), 0 Error(s)`（`net8.0` & `net10.0`）。
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build --verbosity normal` → **`net8.0`: 74/74 Passed**、**`net10.0`: 74/74 Passed**（既有 54 条 0 回归 + 新增 20 条全部通过）。
  - `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"` → 成功生成 `artifacts/packages/DotRack.Plugin.Mirror.0.1.0.nupkg`。
  - 静态红线扫描 `Select-String -Path "plugins/DotRack.Plugin.Mirror/**/*.cs" -Pattern "Console\.|BuildServiceProvider|DotRack\.Core|DotRack\.Plugins|DotRack\.Host"` → 0 命中。
- 检查和验收：**主责验收结论（2026-12-17 14:41）**：已审查 `MirrorE2eeSession`、`AgentPolicyEvaluator`、`MirrorRunCommand` 等真实代码并独立复跑双目标 build（0 警告）与 test（`net8.0` 74/74、`net10.0` 74/74），**验收通过（Accepted）**。
- 风险与未完成项：无（严格隔离写入范围，未触碰 `relays/`、`protocol/`、`tests/DotRack.Plugin.Mirror.E2E.Tests/` 及根目录文件；待 `T04` 接入 `MirrorAgentRunner`/`RemoteProcessExecutor`/`MirrorExecRunner` E2EE 流式传输与后台任务控制）。
