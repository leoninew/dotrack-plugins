# Task / 任务：T01 插件全量兼容层清理、`mirror up` 默认后台收口与双目标单测

最后修改时间: 2026-12-20 13:35:00

## 元信息

- **批次**：`20261220-mirror-compat-cleanup`
- **负责人**：`插件开发`（`<internal-id>`）
- **工作仓库**：`<workspace>/dotrack-plugins`（基线 `6d55438`）
- **依赖**：无（与 `T02` 并行）
- **可写范围（严格隔离）**：
  - `plugins/Dotrack.Plugin.Mirror/**`（含 `plugins/Dotrack.Plugin.Mirror/README.md`）
  - `tests/Dotrack.Plugin.Mirror.Tests/**`
  - `docs/task/20261220-mirror-compat-cleanup/T01-plugin-compat-cleanup-and-unit-tests.md`
- **禁止修改**：`relays/**`、`protocol/**`、`scripts/**`、`README.md`、`AGENTS.md`、`docs/guides/**`、`tests/Dotrack.Plugin.Mirror.E2E.Tests/**`、`../dotrack/**`。
- **禁止执行**：`git commit`、`git push`、OBS 上传。

## 任务清单

### 1. 删除冗余命令、兼容枚举与所有兼容构造函数
- **删除文件**：
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorInviteCommand.cs`
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorSetupCommands.cs`（将其中的 `MirrorSetupConfigShadowDetector` 迁至 `Configuration/MirrorConfigShadowDetector.cs` 供 `MirrorUpCommand` / `MirrorJoinCommand` 复用）
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorAgentCommand.cs`
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorPairCommand.cs`
  - `plugins/Dotrack.Plugin.Mirror/Configuration/MirrorAuthMode.cs`
- **清理全部兼容/便捷构造函数与重载**：
  - 删除 `MirrorUpCommand`、`MirrorCapabilitiesCommand`、`MirrorExecCommand`、`MirrorPingCommand`、`MirrorTargetsCommand` 等全目录所有 `Compatibility constructor` / `Convenience constructor` 重载，仅保留单一 DI 主构造函数；
  - 删除 `MirrorSettings.FromConfiguration(IConfiguration)` 兼容重载（统一使用 `MirrorSettings.FromContext(ICommandContext, MirrorProfileSettingsStore?, IEnvironmentVariableProvider?)` 或显式参数版本）。
- **同步注册表与 `dm` 垫片子命令表**：
  - `MirrorPlugin.cs`：移除 `MirrorSetup*`、`MirrorInviteCommand`、`MirrorAgentCommand`、`MirrorPairCommand`、`MirrorTrustPendingCommand`、`MirrorTrustApproveCommand`、`MirrorTrustRejectCommand` 的注册；
  - `Shortcuts/MirrorShortcutManager.cs`：`KnownSubcommands` 移除 `"invite"`, `"setup"`, `"init"`, `"agent"`, `"pair"`。

### 2. 边界 1 收口：`mirror up` 默认后台常驻并出码 + `-f|--foreground` + 接入码管理
- **`Commands/MirrorUpCommand.cs`**：
  - 移除 `-d|--background`、`--auth-mode`；
  - 新增 `-f|--foreground`（默认 `false`）：默认模式为**后台服务启动 + 输出 15m `dmj1_...` 配对令牌并立即返回 `0`**；传入 `-f|--foreground` 时前台附着运行（含 `ICommandContext.Streams.StandardInput` `i`/`s`/`q` 热键与 `--events-json`）；
  - 新增 `--list-codes`（列出当前有效接入码元数据，零明文，JSON 含 `schemaVersion: 1, count, codes[]`，直接返回 `0`）与 `--clear-codes`（清空全部有效接入码，JSON 含 `schemaVersion: 1, clearedCount`，直接返回 `0`）；
  - 参数冲突校验（均抛 `CommandUsageException` 退出 `2`）：`--list-codes` 与 `--clear-codes` 互斥、二者均不能与 `--foreground` 同时使用；`--events-json` 仅允许配合 `--foreground` 使用；
  - 保留 `--no-join-code`（用于断开重连或无需生成新口令时）、`--join-code-ttl`（默认 `900`）、`--join-code-uses`（默认 `1`）、智能防抢占复用（检测到同 `agentId` 已存活时直接复用隧道并按需签发新 `dmj1_...`）；
  - 默认后台模式调用 `_serviceManager.InstallAsync` 失败时，在错误提示中追加指引：`Tip: run 'dotrack mirror up --foreground' (or '-f') if no user service manager is available in this environment.`；
  - 移除文本/热键状态行中的 `pendingPairings=...` 字段。
- **`Service/AgentServiceModels.cs` & `Service/AgentServiceManager.cs`**：
  - `BuildAgentArguments` 改为生成：`["--profile", profile, "mirror", "up", "--foreground", "--no-join-code", "--skip-probe", ...]`；
  - `AgentServiceInstallOptions` 可选透传策略/运行参数（`RelayUrl`、`AgentId`、`WorkDir`、`PolicyFile`、`RequireE2ee`、`NoShell`、`AllowCleartextFallback`、`Tags`、`ExposeTools`、`AllowCommands`、`DenyCommands`、`AllowCwds`、`AllowEnvKeys`），并在 `MirrorUpCommand` 默认后台路径完整传入。

### 3. 边界 2 极简鉴权与配对：纯 `joinProof` 配对 + 唯一 Ed25519 设备鉴权
- **移除 6 位人工确认码配对链路**：
  - `Commands/MirrorTrustCommands.cs`：删除 `MirrorTrustPendingCommand`、`MirrorTrustApproveCommand`、`MirrorTrustRejectCommand`，仅保留 `trust list` 与 `trust revoke`；更新命令描述；
  - `Device/TrustStoreModels.cs` & `Device/TrustedDeviceStore.cs`：删除 `PendingPairingRecord`、`PairDecisionRecord`、`TrustApproveResult`、`TrustRejectResult`、`GetPendingPairingsPath`、`GetPairDecisionsPath`、`AddOrUpdatePendingPairing`、`ListPendingPairings`、`ApprovePairing`、`RejectPairing`、`DrainPendingDecisions` 及相关私有辅助；
  - `Agent/DeviceAuthService.cs`：`HandlePairRequest` 改为必返回非空 `PairDecisionPayload`——`IsValidPairRequest` 失败返回 `invalid_proof`；`request.JoinProof` 为空或 `_joinCodeStore.TryConsumeMatchingProof` 失败立即记录 `[mirror:pair_auto_rejected]` 并返回 `join_code_invalid`；校验通过调用 `_trustStore.ApproveDirect` 并立即返回 `Approved = true` 与 Agent 公钥三元组；
  - `Agent/MirrorAgentRunner.cs`：删除 `DrainPendingDecisions` 定时轮询逻辑与 `pair-decisions.json` 依赖，收到 `PAIR_REQUEST` 同步发送 `HandlePairRequest` 返回的 `PAIR_DECISION`；
  - `Device/MirrorPairingService.cs`：`NormalizedJoinCode` 改为必填（缺失抛 `ArgumentException`/`CommandUsageException`），移除 `ResolveJoinCodeAsync` 与 6 位人工确认码等待提示分支；`MirrorPairingOutcome` 移除 `ConfirmCode`；
  - `ControlPlane/IAgentControlPlane.cs`、`AgentControlPlane.cs`、`MirrorStatusAndDisconnectCommands.cs`：移除 `AgentStatusSnapshot.PendingPairingCount`（及任何 `ListPendingPairings` 引用）。
- **移除 Stage 1 `callerToken` 与 `--auth-mode`**：
  - `Security/MirrorSecretKind.cs` & `Security/MirrorSecretKeys.cs` & `Security/MirrorCredentialResolver.cs`：删除 `MirrorSecretKind.CallerToken`、`EnvCallerToken`、`DefaultCallerTokenKey`、`EnvJoinCode` 及 `caller-token` 解析分支；`MirrorSecretKeys.ParseKind` 仅接受 `relay-api-token`；
  - `Commands/MirrorAuthCommands.cs`：`auth set|show|clear` 仅管理 `relay-api-token`（移除 `--agent-id` 节点级 `caller-token` 逻辑与视图）；
  - `Configuration/MirrorConfigurationKeys.cs`、`MirrorProfileSettingsStore.cs`、`MirrorSettings.cs`、`Aliases/AliasStore.cs`：移除 `AuthMode` 键与属性（注：`System.Text.Json` 默认忽略旧 JSON 文件中的未知字段，旧 Profile/Alias 文件可平滑读取不崩溃）；
  - `Agent/MirrorAgentRunner.cs`、`Agent/RemoteProcessExecutor.cs`、`Agent/AgentFileTransferHandler.cs`：删除 `ExpectedCallerToken`、`AllowNoCallerToken`、`AuthMode` 与 `AuthorizeCredentials` 中的 `callerToken` 参数/分支，统一仅走 `DeviceAuthService.ValidateExecutionToken(clientDeviceId, deviceAuthToken)`；
  - `Exec/MirrorExecRunner.cs`、`Transfer/MirrorFileTransferRunner.cs`、`Commands/MirrorExecCommand.cs`、`MirrorFileTransferCommands.cs`、`MirrorRunCommand.cs`、`MirrorCapabilitiesCommand.cs`、`MirrorJobsCommands.cs`、`MirrorAliasCommands.cs`：移除 `CallerToken`、`AuthMode`、`UseDeviceAuth` 选项与分支，统一始终使用 Ed25519 设备鉴权（未配对时报错引导执行 `dotrack mirror join <dmj1_...>`）；
  - **线缆协议红线**：保留 `Protocol/MirrorPayloads.cs` 与 `Protocol/MirrorErrorCodes.cs` 中的线缆 DTO 字段及常量，确保 `ProtocolFixtureContractTests` 全部 8 份共享夹具 100% 保持原样通过。

### 4. 插件 README 与双目标单元测试同步
- 更新 `plugins/Dotrack.Plugin.Mirror/README.md`，移除旧命令/旧认证模式描述，准确反映 `up`（默认后台 + `-f` + `--list-codes`/`--clear-codes`）与 `join`。
- 整理 `tests/Dotrack.Plugin.Mirror.Tests/**`：
  - **完整保留** `ProtocolFixtureContractTests.cs`（8 份共享夹具零删减）；
  - 删除/重构依赖已删命令或已删模式的单测文件/用例（如 `SetupAndProfileSettingsTests.cs` 中旧 `setup`、`JoinCodeAndInviteTests.cs` 中旧 `invite`/`setup`/`pair`、`CredentialAndAuthTests.cs` 中旧 `caller-token`、`DeviceAuthPairingAndRevocationTests.cs` 中 6 位确认码审批与 `callerToken` 分支）；
  - 补充并覆盖新契约单测：`up` 默认后台模式调用 `AgentServiceManager` + 出码 + 失败给出 `--foreground` 提示；`up --no-join-code`；`up -f|--foreground` 热键与 `--events-json`；`up --list-codes` / `--clear-codes` 与参数冲突退出 `2`；`AgentServiceManager` 三平台启动器均调用 `mirror up --foreground --no-join-code --skip-probe`；`DeviceAuthService` 无 `JoinProof` 立即返回 `join_code_invalid`；纯 Ed25519 鉴权拒绝无设备令牌的 `EXEC_OPEN`/`FILE_OPEN`；`MirrorPluginRegistrationTests` 断言已删命令不存在且保留命令树精准匹配；`MirrorShortcutManager` 不再包含已删子命令。

## 必跑验证命令（验收前实测并回写结果）

```bash
# 1. 双目标全溶液构建（0 Warning, 0 Error）
dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"

# 2. 双目标全量单元测试（net8.0 & net10.0）
dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build

# 3. 插件打包与包内清单核验
bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed

# 4. 静态红线与残留扫描（均须 0 命中）
grep -rnE "Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)|Compatibility constructor|Convenience constructor|MirrorAuthMode|PendingPairingRecord|PairDecisionRecord|AllowNoCallerToken" plugins/Dotrack.Plugin.Mirror/
```

## 交付记录（由执行人回写）

- 状态：已完成（2026-12-20 `插件开发` / `<internal-id>` 完成 `C-T01-1` / `T14`）
- 主要变更摘要：
  1. **删除冗余命令与兼容构造**：删除 `MirrorInviteCommand.cs`、`MirrorSetupCommands.cs`（迁出 `Configuration/MirrorConfigShadowDetector.cs`）、`MirrorAgentCommand.cs`、`MirrorPairCommand.cs`、`Configuration/MirrorAuthMode.cs`；全量移除 `Compatibility constructor` / `Convenience constructor` 及 `MirrorSettings.FromConfiguration(IConfiguration)`；清理 `MirrorPlugin.cs` 注册表与 `MirrorShortcutManager.KnownSubcommands`（剔除 `invite`/`setup`/`init`/`agent`/`pair`）；同步重写 `plugins/Dotrack.Plugin.Mirror/README.md`。
  2. **边界 1 收口（`mirror up` 默认后台常驻 + 出码）**：`MirrorUpCommand` 移除 `-d|--background` 与 `--auth-mode`，默认安装/启动用户级后台服务（或智能复用已存活隧道）并签发 15 分钟 `dmj1_...` 后退出 `0`；后台服务失败时追加 `Tip: run 'dotrack mirror up --foreground' (or '-f') ...` 提示；新增 `-f|--foreground`、`--list-codes`、`--clear-codes` 及参数冲突校验（`--list-codes`/`--clear-codes` 彼此及与 `-f` 互斥，`--events-json` 必须配 `-f`）；`AgentServiceManager.BuildAgentArguments` 切至 `--profile <profile> mirror up --foreground --no-join-code --skip-probe ...` 并透传策略与运行参数。
  3. **边界 2 极简鉴权与配对（纯 `joinProof` + 唯一 Ed25519）**：删除 `trust pending|approve|reject`（仅留 `trust list|revoke`）、`PendingPairingRecord`、`PairDecisionRecord`、`pending-pairings.json`、`pair-decisions.json`、`DrainPendingDecisions`、`PendingPairingCount`；`DeviceAuthService.HandlePairRequest` 缺失或无效 `JoinProof` 立即返回 `join_code_invalid`；`MirrorPairingService` 强制必填 `NormalizedJoinCode`；全量清除 Stage 1 `callerToken` / `--auth-mode` / `--allow-no-caller-token`（`MirrorAuthCommands` 仅管 `relay-api-token`）；保留 `Protocol/MirrorPayloads.cs` 与 `Protocol/MirrorErrorCodes.cs` 线缆 DTO 以 100% 兼容 `v0.1.0` 中继与 8 份共享协议夹具。
  4. **单测同步与新契约覆盖**：新增 `tests/Dotrack.Plugin.Mirror.Tests/TestHelpers/TestDeviceAuthHelper.cs`，同步更新 16 个单测文件并补齐 `up` 默认后台/失败提示/`--no-join-code`/`-f`/`--list-codes`/`--clear-codes`/互斥校验、`AgentServiceManager` 三平台 `up --foreground` 参数、强制 `JoinProof` 拒绝、纯 Ed25519 执行与文件传输鉴权、`auth set caller-token` 拒绝、插件注册唯一构造及 `MirrorShortcutManager.KnownSubcommands` 断言；`ProtocolFixtureContractTests` 全部 8 份共享夹具零改动 100% 通过。
- 验证实测证据：
  - `dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`：`Build succeeded. 0 Warning(s), 0 Error(s)`（`net8.0` & `net10.0`）。
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build`：
    - `net8.0`：`Passed! - Failed: 0, Passed: 129, Skipped: 0, Total: 129`
    - `net10.0`：`Passed! - Failed: 0, Passed: 129, Skipped: 0, Total: 129`
  - `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed`：零警告产出 `artifacts/packages/dotrack-plugin-mirror.0.1.0.nupkg`（SHA-256：`47cfd81a1073774928f89359cf02cc7dd0efe2d0fb9e592bef2e27c97b742f0c`），解包核验 `dotrack-plugin.json` 中 `mirror` 含 `"aliases": ["m"]`。
  - 静态红线扫描 `plugins/Dotrack.Plugin.Mirror/**/*.cs`（`Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)|Compatibility constructor|Convenience constructor|MirrorAuthMode|PendingPairingRecord|PairDecisionRecord|AllowNoCallerToken`）：**0 命中**；`CallerToken` 仅保留在 `Protocol/MirrorPayloads.cs` 与 `Relay/RelayHttpModels.cs` 线缆 DTO（4 处）。
  - `git status --short` 确认写入范围严格隔离于 `plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**` 与本任务文档，未触碰任何禁改路径，未执行提交/推送。
