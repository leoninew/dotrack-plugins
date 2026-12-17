# Task / 任务：T02 - mirror-setup-agent-and-client

最后修改时间: 2026-12-17 18:04:00

## Review status / 审查状态

Accepted

## Goal / 目标

在 `plugins/DotRack.Plugin.Mirror/` 实现插件级多 Profile 持久化非机密配置存储与一行配置命令 `dotrack mirror setup agent` / `dotrack mirror setup client`（别名 `init`），使被控机与控制机均可一条命令完成配置、Ed25519 身份初始化、中继连通探测与配对钉扎，并在后续支持零冗余参数运行 `dotrack mirror agent` / `dotrack mirror exec -- <cmd>`。

## Scope & writable boundaries / 范围与可写边界

- 执行者：`插件开发（<internal-id>）`
- **严格可写边界**：仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 及本任务文档。严禁触碰 `../dotrack/**`、`relays/**`、`tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/`。

## Key requirements / 实施要点

1. **多 Profile 持久化设置存储（`Configuration/MirrorProfileSettingsStore.cs` & `MirrorSettings.cs`）**：
   - 基于 `AtomicJsonFileStore` 读写 `<DataDir>/mirror/profiles/<sanitizedProfile>.json`（防路径穿越、跨进程安全、绝不写入任何密钥/令牌）；
   - 字段涵盖：`RelayUrl`、`DefaultTarget`、`AgentId`、`WorkDir`、`Tags`、`ExposeTools`、`RequireE2ee`、`DefaultE2ee`、`AuthMode`、`AllowCleartextSecretFallback`、`RelayRepo`、`RelayBaseUrl`、`RelayVersion`、`UpdatedAt`；
   - `MirrorSettings.FromContext(ICommandContext context)` 严格按 `Host IConfiguration`（`dotrack config set` / 环境变量）> `MirrorProfileSettingsStore` > 默认值 优先级合并（保留 `FromConfiguration(IConfiguration)` 供单测与纯配置调用）。
2. **复用配对与探测核心（避免代码重复）**：
   - 将 `MirrorPairCommand` 的核心配对与 Agent 公钥钉扎逻辑抽离为可复用的内部服务（如 `PairWorkflowService` / `MirrorPairCommand` 委托调用），将 `MirrorPingCommand` 的端到端探针逻辑复用给 `setup client`。
3. **`dotrack mirror setup`（别名 `init`）命令组（`Commands/MirrorSetupCommands.cs` + `MirrorPlugin.cs` 注册）**：
   - **`dotrack mirror setup agent`**：
     - 选项：`-r|--relay`、`-a|--agent-id`（可选默认规范化 hostname）、`--label`、`--workdir`、`--auth-mode`、`--tag`、`--expose`、`--require-e2ee`、`--allow-cleartext-fallback`、`--skip-probe`、`--start`、`--policy-file`、`--allow`、`--deny`、`--allow-cwd`、`--no-shell`、`--allow-env`、`--timeout`；
     - 校验必填 `relayUrl`（允许从已有配置继承），原子写入 Profile 设置，自动初始化 Ed25519 身份（`DeviceIdentityStore.EnsureInitialized`），除非 `--skip-probe` 否则探测 `GET /healthz`（失败返 `255` 且可带诊断），输出本机 `agentId`/`deviceId`/`publicKey`/`fingerprint` 与控制机复制命令 `dotrack mirror setup client -r <url> -t <agentId>`；若传 `--start` 则直接进入 `MirrorAgentRunner.RunAsync` 启动服务。
   - **`dotrack mirror setup client`**：
     - 选项：`-r|--relay`、`-t|--target`、`--label`、`--e2ee` / `--no-e2ee`（未传时默认写入 `defaultE2ee=true`）、`--api-token-stdin`（经 `ICommandStreams.StandardInput` 安全存 `ISecretStore` 键 `relay-api-token`）、`--allow-cleartext-fallback`、`--skip-probe`、`--no-pair`、`--force-pair`、`--timeout`；
     - 原子写入 Profile 设置，初始化本机 Ed25519 身份，探测 `/healthz`（除非 `--skip-probe`），当有目标且未 `--no-pair` 时：若 `paired-targets.json` 中该 `(agentId, relayUrl)` 尚未配对或传 `--force-pair`，直接执行 6 位确认码配对（确认码写入 `stderr` 保持 `--output json` 下 `stdout` 纯净）并钉扎 Agent 公钥，完成后执行端到端 `PING` 校验并返回结构化结果（含 `paired`、`alreadyPaired`、`pingOk`、`defaultE2ee`）。
4. **全量命令消费 `MirrorSettings.FromContext(context)`**：
   - `MirrorAgentCommand`：从 `MirrorSettings` 继承 `RelayUrl`、`AgentId`、`WorkDir`、`Tags`、`ExposeTools`、`RequireE2ee`、`AuthMode`、`AllowCleartextSecretFallback`（显式 CLI 参数始终覆盖）；
   - `MirrorExecCommand`：新增 `--no-e2ee` 选项；未显式传 `--e2ee`/`--no-e2ee` 且非 `--detach` 时按 `settings.DefaultE2ee` 自动启用 `--e2ee`；显式同时传 `--e2ee` 与 `--detach` 仍抛 `CommandUsageException` 退出 `2`；
   - `MirrorPairCommand`、`MirrorTargetsCommand`、`MirrorCapabilitiesCommand`、`MirrorPingCommand`、`MirrorJobsCommands`、`MirrorRunCommand`、`MirrorRelayCommands` 同步切到 `MirrorSettings.FromContext(context)`。
5. **双目标单元测试（`tests/DotRack.Plugin.Mirror.Tests/`）**：
   - 新增 `SetupAndProfileSettingsTests.cs`：覆盖多 Profile 隔离存储、优先级（`CLI > IConfiguration > ProfileStore`）、零机密落盘、`setup agent`（含探测失败返 `255`、`--skip-probe`、`--start` 启动）、`setup client`（首次自动配对+PING、已配对跳过重复配对、`--force-pair`、`--api-token-stdin`、`--no-pair`）、零参 `mirror agent` 与零参 `mirror exec` 继承 `defaultE2ee` 及 `--no-e2ee` 覆盖；同步更新 `MirrorPluginRegistrationTests.cs`。

## Acceptance checks / 验收标准

- `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"` 0 Warning, 0 Error；
- `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build` 双目标全绿；
- `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` 成功产出 `dotrack-mirror-plugin.0.1.0.nupkg`；
- 静态红线扫描 `plugins/DotRack.Plugin.Mirror/` 0 命中。

## Execution & delivery log / 接收与交付记录

- **接收记录**：`插件开发（<internal-id>）` 于 `2026-12-17` 接收任务 `T02`（频道任务 `T26`，分配编号 `O-T02-1`），严格遵守仅写入 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档的隔离边界。
- **核心变更摘要**：
  - **多 Profile 持久化设置存储**：
    - 新增 `plugins/DotRack.Plugin.Mirror/Configuration/MirrorProfileSettingsStore.cs`（复用 `AtomicJsonFileStore` 跨进程文件锁 + 原子写落盘 `<DataDir>/mirror/profiles/<sanitizedProfile>.json`，严格过滤路径穿越，绝不写入任何密钥或令牌）；
    - 扩展 `MirrorConfigurationKeys.cs` 与 `MirrorSettings.cs`：新增 `AgentId`、`WorkDir`、`Tags`、`ExposeTools`、`RequireE2ee`、`DefaultE2ee`、`AuthMode` 字段及 `MirrorSettings.FromContext(ICommandContext)`（严格按 `Host IConfiguration` > `MirrorProfileSettingsStore` > 内置默认值合并，兼容 `IConfiguration` 列表与极简 stub，并保留 `FromConfiguration(IConfiguration)` 兼容既有调用）。
  - **共享配对与探针服务抽离**：
    - 新增 `plugins/DotRack.Plugin.Mirror/Device/MirrorPairingService.cs`（统一封装 Ed25519 身份初始化、6 位确认码申请与 `stderr` 提示、轮询审批、Agent 公钥与指纹核验及 `paired-targets.json` 钉扎，`MirrorPairCommand` 与 `MirrorSetupClientCommand` 共享）；
    - 新增 `plugins/DotRack.Plugin.Mirror/Relay/MirrorPingService.cs`（统一封装 `/exec/v1?agent=<id>` 端到端 `PING`/`PONG` 探测，`MirrorPingCommand` 与 `MirrorSetupClientCommand` 共享）。
  - **一行配置命令组（`dotrack mirror setup` / 别名 `init`）**：
    - 新增 `plugins/DotRack.Plugin.Mirror/Commands/MirrorSetupCommands.cs` 并在 `MirrorPlugin.cs` 完成命令与服务注册；
    - `dotrack mirror setup agent`：支持 `-r|--relay`、`-a|--agent-id`、`--label`、`--workdir`、`--auth-mode`、`--tag`、`--expose`、`--require-e2ee`、`--allow-cleartext-fallback`、`--skip-probe`、`--start`、`--policy-file`、`--allow`、`--deny`、`--allow-cwd`、`--no-shell`、`--allow-env`、`--timeout`；原子写 Profile、初始化 Ed25519 身份、探测 `/healthz`（失败返 `255`）、输出 `agentId`/`deviceId`/`publicKey`/`fingerprint` 及控制机复制命令 `dotrack mirror setup client -r <url> -t <agentId>`；`--start` 无缝拉起 `MirrorAgentRunner.RunAsync`；
    - `dotrack mirror setup client`：支持 `-r|--relay`、`-t|--target`、`--label`、`--e2ee`/`--no-e2ee`（默认写入 `defaultE2ee=true`，冲突返 `2`）、`--api-token-stdin`（经 `ICommandStreams.StandardInput` 存 `ISecretStore` `relay-api-token`）、`--allow-cleartext-fallback`、`--skip-probe`、`--no-pair`、`--force-pair`（冲突返 `2`）、`--timeout`；原子写 Profile、初始化身份、探测 `/healthz`、按 `(agentId, relayUrl, clientDeviceId)` 自动判断首次配对或幂等跳过、`--force-pair` 强制重新配对、复用 `MirrorPingService` 执行端到端 `PING` 验证并输出纯净 `text|json` 结构化摘要。
  - **全量命令消费 `MirrorSettings.FromContext(context)`**：
    - `MirrorAgentCommand` 继承 `RelayUrl`、`AgentId`、`WorkDir`、`Tags`、`ExposeTools`、`RequireE2ee`、`AuthMode`、`AllowCleartextSecretFallback`（显式 CLI 始终覆盖）；
    - `MirrorExecCommand` 新增 `--no-e2ee`，未显式指定 `--e2ee`/`--no-e2ee` 且非 `--detach` 时按 `settings.DefaultE2ee` 自动启用防 MITM E2EE（`--e2ee --detach` 与 `--e2ee --no-e2ee` 均返用法错误 `2`）；
    - `MirrorPairCommand`、`MirrorTargetsCommand`、`MirrorCapabilitiesCommand`、`MirrorPingCommand`、`MirrorJobsCommands`、`MirrorRunCommand`、`MirrorRelayCommands`、`MirrorAuthCommands`、`MirrorAliasCommands`、`MirrorDeviceCommands` 全量切换至 `MirrorSettings.FromContext(context)`。
  - **双目标单元测试**：
    - 新增 `tests/DotRack.Plugin.Mirror.Tests/SetupAndProfileSettingsTests.cs`（6 组端到端单测覆盖多 Profile 隔离、防路径穿越、优先级合并、零机密落盘、`setup agent` 成功/失败/`--skip-probe`/`--start`、`setup client` 首次配对+PING+API Token 隔离+幂等跳过+`--force-pair`+`--no-pair`+冲突校验、零参 `mirror agent` 与零参 `mirror exec` 默认 E2EE 及 `--no-e2ee`/`--detach` 覆盖）并更新 `MirrorPluginRegistrationTests.cs`。
- **验证证据**：
  - `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：**0 Warning(s), 0 Error(s)**（`net8.0` + `net10.0` 全工程）；
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build`：**`net8.0` 101/101 PASS、`net10.0` 101/101 PASS**；
  - `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed`：零警告产出 `artifacts/packages/dotrack-mirror-plugin.0.1.0.nupkg`（SHA-256 `39130d4defb06b531b80ca04d85c2c8806db12a86291bfbce6961e40f9ddc7c1`）；
  - 静态红线扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs`（`Console\.|BuildServiceProvider|DotRack\.(Core|Plugins|Host)|agent-secret|DOTRACK_MIRROR_AGENT_SECRET|AgentSecret`）：**0 命中**。
