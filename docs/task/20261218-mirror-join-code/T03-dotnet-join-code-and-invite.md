# T03: .NET 接入码存储、自动审批、`mirror invite` 与 `--join-code`

- 状态：done
- 负责人：插件开发
- 工作区：`<workspace>/dotrack-plugins`
- 可写边界：`plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档

## 实施要求

1. **协议与密码原语（`Protocol/`、`Security/`）**：
   - `MirrorErrorCodes` 新增 `JoinCodeInvalid = "join_code_invalid"`；`MirrorProtocolConstants` 新增 `JoinCodeDomainPrefix = "dotrack-mirror-v1:join-proof"`、`JoinCodeAlphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789"`、`JoinCodeLength = 8`、`JoinCodeDefaultTtlSeconds = 300`、`JoinCodeMinTtlSeconds = 30`、`JoinCodeMaxTtlSeconds = 3600`、`JoinCodeDefaultMaxUses = 1`、`JoinCodeMaxUsesLimit = 20`、`JoinCodeMaxFailedAttempts = 5`、`MaxJoinProofLength = 128`；
   - `PairRequestPayload`、`CreatePairingRequest` 新增可选 `JoinProof` 字段；
   - 新增 `Security/JoinCodeCrypto.cs`：`Generate()`（CSPRNG 产出 `XXXX-XXXX`）、`TryNormalize(input, out normalized)`、`FormatDisplay(normalized)`、`BuildJoinProofMessage(agentId, clientDeviceId, clientPublicKey, clientProofIssuedAt)`、`ComputeProof(joinCode, ...)`、`VerifyProof(joinCode, ..., expectedProof)`（`CryptographicOperations.FixedTimeEquals` 常量时间比对）。
2. **多进程安全接入码存储（`Device/JoinCodeStore.cs`）**：
   - 复用 `AtomicJsonFileStore` 落盘 `<DataDir>/mirror/join-codes.json`（跨进程锁 + 原子替换 + Unix `0600`）；
   - 支持 `Create(dataDir, agentId, ttlSeconds, maxUses, label, now)`（返回 `JoinCodeRecord` + `DisplayCode`）、`ListActive(dataDir, now)`（自动剔除过期项）、`Clear(dataDir, agentId)`；
   - 支持 `TryConsumeMatchingProof(dataDir, agentId, clientDeviceId, clientPublicKey, clientProofIssuedAt, joinProof, now)`：在单次文件锁内原子清理过期项、按 `agentId`（或空全局作用域）常量时间校验 `joinProof`：
     - 匹配：扣减 `RemainingUses`（归零立即移除记录），落盘并返回 `Matched = true`；
     - 不匹配：对候选活跃码递增 `FailedAttempts`（达 `MaxFailedAttempts = 5` 立即销毁），落盘并返回 `Matched = false`。
3. **被控机自动审批、`setup agent` 默认出码与 `mirror invite`**：
   - `TrustedDeviceStore` 新增 `ApproveDirect(...)`（不经 `pending-pairings.json` 直接签发 `grt_<24hex>` 写入 `trusted-devices.json`）；
   - `DeviceAuthService.HandlePairRequest(...)`：先执行原有 `clientProof` Ed25519 验签/时间窗/指纹校验；若 `request.JoinProof` 非空：
     - 调用 `JoinCodeStore.TryConsumeMatchingProof(...)`，匹配则立即 `ApproveDirect` 并返回 `PAIR_DECISION(approved=true, grantId, agentDeviceId, agentPublicKey, agentFingerprint)`（诊断日志输出 `[mirror:pair_auto_approved] ...`，绝不输出明文 `joinCode`/`joinProof`）；
     - 不匹配则立即返回 `PAIR_DECISION(approved=false, reason="join_code_invalid")`，绝不落入 `pending-pairings.json`；
   - `MirrorSetupAgentCommand` 新增 `--no-join-code`（bool，默认 `false`）与 `--join-code-ttl <sec>`（默认 `300`，校验 `30..3600`）：当 `--start` 且未传 `--no-join-code` 时，自动调用 `JoinCodeStore.Create(...)` 签发一次性码并打印可直接复制的完整客户端命令：`dotrack mirror setup client -r <relayUrl> -t <agentId> --join-code <XXXX-XXXX>`（JSON 模式同步输出 `joinCode` 与 `joinCodeExpiresAt`）；
   - 新增 `Commands/MirrorInviteCommand.cs`（并在 `MirrorPlugin.cs` 注册，命令名 `invite`）：
     - 直接运行 `dotrack mirror invite` 即签发一次性接入码并打印可复制的 `setup client --join-code` 命令（支持 `-a|--agent-id`、`-r|--relay`、`--ttl` 默认 300、`--uses` 默认 1、`--label`、`--list`、`--clear`、`--output text|json`；`--list` 绝不输出明文 `code`，仅输出 `id`/`agentId`/`expiresAt`/`remainingUses`/`failedAttempts`）。
4. **控制机 `--join-code` 免审批接入**：
   - `MirrorSetupClientCommand`、`MirrorPairCommand`、`MirrorPairingService`、`RelayHttpClient` 全部支持 `--join-code <code|->`（以及环境变量 `DOTRACK_MIRROR_JOIN_CODE`；CLI 优先；若传 `-` 则从 `ICommandStreams.StandardInput` 读取一行，严禁静态 `Console`）：
     - 先本地 `JoinCodeCrypto.TryNormalize` 校验格式（非法抛 `CommandUsageException` 退出 `2`）；
     - 使用同一 `clientProofIssuedAt` 计算 `joinProof` 随 `POST /v1/pairings` 提交；
     - 绝不在 stdout/stderr 打印 `joinCode` 或 `joinProof`；收到 `rejected` 且 `reason == "join_code_invalid"` 时输出 `[mirror:join_code_invalid]` 并返回 `255`；
     - `setup client` 传入 `--join-code` 且已配对时：若未传 `--no-pair`，仍保持幂等（或搭配 `--force-pair` 走新码重配）；传入 `--join-code` 与 `--no-pair` 冲突时抛 `CommandUsageException` 退出 `2`。
5. **双目标契约与单元测试（`tests/DotRack.Plugin.Mirror.Tests/`）**：
   - `ProtocolFixtureContractTests.cs` 读取 `protocol/mirror-v1/fixtures/join_code.json` 逐字节核验规范化、无效码、确定性 `joinProof` 与帧编解码；
   - 新增 `JoinCodeAndInviteTests.cs` 覆盖：`JoinCodeStore` 单次消费即删、多次可用、过期清理、5 次错码自动锁定销毁、跨进程并发；`DeviceAuthService` 自动秒批 + 错码快拒 + 审计零明文泄露；`MirrorInviteCommand`（签发、`--list` 不泄露明文、`--clear`）；`MirrorSetupAgentCommand` 默认出码与 `--no-join-code`；`MirrorSetupClientCommand` / `MirrorPairCommand` `--join-code`（含 `-` stdin 读取）全链路与冲突校验。
6. **验证命令**（使用 `DotRack.Plugins.sln` 与本地 feed `./artifacts/dotrack-feed`）：
   - `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`（0 Warning / 0 Error）
   - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build`（`net8.0` & `net10.0` 全绿）
   - `scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed`
   - 静态扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs` 确保 `Console.`、`BuildServiceProvider`、`DotRack.(Core|Plugins|Host)` 0 命中。

## 接收与交付记录

- **接收记录**：`插件开发（<internal-id>）` 于 `2026-12-18` 接收 `mirror-join-code` `T03`（频道任务 `T30`，分配编号 `J-T03-1`），工作区 `<workspace>/dotrack-plugins`，严格遵守仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档的隔离边界。
- **核心变更摘要**：
  - **协议与密码原语**：
    - `MirrorErrorCodes.cs` 新增 `JoinCodeInvalid = "join_code_invalid"` 并纳入 `StandardErrorCodes`；`MirrorProtocolConstants.cs` 新增第 11 节全部常量；`MirrorSecretKeys.cs` 新增 `EnvJoinCode = "DOTRACK_MIRROR_JOIN_CODE"`；
    - `PairRequestPayload`、`CreatePairingRequest` 新增可选 `JoinProof` 字段，`PairingStatusResponse` 新增可选 `Reason` 字段；
    - 新增 `Security/JoinCodeCrypto.cs`：CSPRNG 生成 `XXXX-XXXX`、`TryNormalize` / `NormalizeOrThrow` / `FormatDisplay`、`BuildJoinProofMessage`、`ComputeProof` 与 `CryptographicOperations.FixedTimeEquals` 常量时间 `VerifyProof`。
  - **多进程安全接入码存储（`Device/JoinCodeStore.cs`）**：
    - 基于 `AtomicJsonFileStore` 原子读写 `<DataDir>/mirror/join-codes.json`（跨进程锁 + 原子替换 + Unix `0600`）；
    - 实现 `Create`、`ListActive`（返回不含明文 `code` 的 `JoinCodeSummary` 并自动剔除过期项）、`Clear` 与原子 `TryConsumeMatchingProof`（匹配扣减归零立删；不匹配递增 `FailedAttempts` 达 5 次立即锁定销毁）。
  - **被控机自动审批、`setup agent` 默认出码与 `mirror invite`**：
    - `TrustedDeviceStore.ApproveDirect` 直接签发 `grt_<24hex>` 写入 `trusted-devices.json`（不经 `pending-pairings.json`）；
    - `DeviceAuthService.HandlePairRequest` 先验 `clientProof`（Ed25519 + ±300s 时间窗 + 指纹），携带 `JoinProof` 时原子核验并立即返回 `PAIR_DECISION(approved=true, grantId, agentDeviceId, agentPublicKey, agentFingerprint)`（日志输出 `[mirror:pair_auto_approved]`，零明文泄露）或 `PAIR_DECISION(approved=false, reason="join_code_invalid")`（绝不落入 `pending-pairings.json`）；`MirrorAgentRunner` 透传 `JoinCodeStore` 与 Agent 公钥三元组；
    - `MirrorSetupAgentCommand` 新增 `--no-join-code`（默认 `false`）与 `--join-code-ttl`（默认 `300`，范围 `30..3600`），默认自动签发一次性接入码并输出可直接复制的 `dotrack mirror setup client -r <relayUrl> -t <agentId> --join-code <XXXX-XXXX>`（JSON 输出 `joinCode` 与 `joinCodeExpiresAt`）；
    - 新增 `Commands/MirrorInviteCommand.cs` 并在 `MirrorPlugin.cs` 注册 `invite` 与 `JoinCodeStore`（支持 `-a`/`-r`/`--ttl`/`--uses`/`--label`/`--list`/`--clear`/`--output text|json`，`--list` 零明文输出）。
  - **控制机 `--join-code` 免审批接入**：
    - `MirrorSetupClientCommand`、`MirrorPairCommand`、`MirrorPairingService` 全面支持 `--join-code <code|->`（`-` 经 `ICommandStreams.StandardInput` 读行，零静态 `Console`）与 `DOTRACK_MIRROR_JOIN_CODE` 环境变量（CLI 优先）；本地校验格式失败退出 `2`、复用 `clientProofIssuedAt` 计算 `joinProof`、零明文日志泄露、拒绝原因 `join_code_invalid` 输出 `[mirror:join_code_invalid]` 返回 `255`；`setup client` 保持已配对幂等并拦截 `--join-code --no-pair` 冲突（退出 `2`）。
  - **双目标契约与单元测试**：
    - `ProtocolFixtureContractTests.cs` 逐字节核验 `protocol/mirror-v1/fixtures/join_code.json` 全部策略常量、规范化样本、无效码、确定性 HMAC-SHA256 向量与 `PAIR_REQUEST` 帧样本；
    - 新增 `tests/DotRack.Plugin.Mirror.Tests/JoinCodeAndInviteTests.cs` 并更新 `MirrorPluginRegistrationTests.cs`。
- **验证证据**：
  - `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`：**0 Warning(s), 0 Error(s)**（`net8.0` + `net10.0` 全工程）；
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build`：**`net8.0` 107/107 PASS、`net10.0` 107/107 PASS**；
  - `scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed`：零警告产出 `artifacts/packages/dotrack-mirror-plugin.0.1.0.nupkg`（SHA-256 `3aed28822fe1843fac606e1591ac74612a01833d689f4b81bccf72267265072e`）；
  - 静态红线扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs`：**0 命中**。
