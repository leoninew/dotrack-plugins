# Task / 子任务 T03：dotnet-plugin-core-relay-ops

最后修改时间: 2026-12-17 13:15:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-mvp.md`、`docs/plan/20261217-mirror-mvp.md`（任务 `T03`，方案修订 `rev-1`）。
- 交付与验收：完成 `DotRack.Plugin.Mirror` 跨语言 `mirror-v1` 协议编解码器、配置/凭据解析层、`mirror relay`（`download`/`path`/`start`/`status`）、`mirror auth`（`set`/`show`/`clear`）、`mirror targets`、`mirror ping` 及对应双目标单元测试与协议夹具契约测试；覆盖验收 `A01`（.NET 侧）、`A03`（插件下载校验启动部分）、`A06`（基础打包验证）。
- 工作范围与直接依赖：
  - 可写文件：`plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**`、本子任务文档进度区。
  - 共享约束：只读引用 `protocol/mirror-v1/SPEC.md` 与 `protocol/mirror-v1/fixtures/frames.json`；严禁引用 `DotRack.Core`/`Plugins`/`Host`；严禁在 `Configure` 调用 `BuildServiceProvider()`；严禁直接耦合静态 `Console`；严禁向 `config.json` 写明文机密；严禁触碰 `relays/` 与 `tests/DotRack.Plugin.Mirror.E2E.Tests/`。
  - 直接依赖：`T01`（`DotRack.Mirror.sln`、项目骨架与 `protocol/mirror-v1` 定稿）。
- 技术方案与检查：
  - `Protocol/`：实现 `MirrorFrame`、`MirrorFrameType`、`MirrorFrameFlags`、`MirrorProtocolConstants`、`MirrorFrameCodec`（8 字节大端编解码、严格版本/类型校验）、全部 JSON Payload DTO、错误码常量、`AgentIdValidator`、WebSocket 帧读写封装；
  - `Configuration/` & `Security/`：配置解析（`mirror:relayUrl`、`mirror:defaultTarget`、`mirror:relayRepo` 默认 `leoninew/dotrack-mirror`、`mirror:relayBaseUrl`、`mirror:relayVersion`、`mirror:allowCleartextSecretFallback`）与凭据解析（环境变量优先 → `ISecretStore` scope `dotrack.mirror` per-agent 键 → 默认键；恒定时间 SHA-256 校验辅助）；
  - `Relay/`：实现 `RelayBinaryManager`（按 OS/Arch 解析 5 平台产物名、下载 `checksums.txt` 与二进制、强校验 SHA-256、篡改哈希拒绝并删临时文件、原子落盘至 `<DataDir>/mirror/relay/<version>/`、Unix `chmod 0755`、支持 `--base-url` 与 `--binary` 兜底）及前台进程启动器（优雅转发 `Ctrl+C`）；
  - `Commands/`：注册顶层 `mirror` 及 `relay`（`download`/`path`/`start`/`status`）、`auth`（`set`/`show`/`clear`）、`targets`、`ping`（均支持 `--output text|json` 且 `stdout` 纯净）；
  - `tests/DotRack.Plugin.Mirror.Tests/`：读取 `protocol/mirror-v1/fixtures/frames.json` 验证全部 wire 字节与非法帧边界；本地 HTTP Mock 测试 `RelayBinaryManager` 下载/校验/篡改拒绝/缓存复用/`--binary` 兜底；测试 `auth` / `targets` / `ping` 命令与配置/凭据优先级；
  - 必跑检查：双目标 `dotnet build`（零警告）、`dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release`（`net8.0` + `net10.0`）及 `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release`。

## Handoff and reception / 交接与接收

- 分配与授权：权威登记见 `docs/plan/20261217-mirror-mvp.md`（`rev-1`），分配编号 `A-T03-1`，执行者 `插件开发（<internal-id>）`，授权依据频道 `<internal-id>` 消息 `#3`，频道任务短号 `T3`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 7ddff7c + T01`），前置依赖 `T01` 已验收通过，本地 `DotRack 0.0.2` feed 已就绪于 `./artifacts/dotrack-feed`。
- 回报位置与渠道：更新本文件“进展与交付”章节并维护频道任务 `T3` 状态，完成后在频道 `<internal-id>` 通过 `message_publish` @ `产品` 汇报。
- 接收记录：2026-12-17 13:02 由 `插件开发（<internal-id>）` 接收（分配编号 `A-T03-1`，基线 `develop @ 7ddff7c + T01`，本地 `DotRack 0.0.2` feed 已核验）。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成（无阻塞），待主责验收并派发 `T04`。
- 交付：
  - `plugins/DotRack.Plugin.Mirror/Protocol/`：
    - `MirrorProtocolConstants.cs`、`MirrorFrameType.cs`（含控制帧抢占分级 `IsControlPriority`）、`MirrorFrameFlags.cs`、`MirrorErrorCodes.cs`、`AgentIdValidator.cs`、`MirrorProtocolException.cs`、`MirrorFrame.cs`、`MirrorFrameCodec.cs`（8 字节大端帧编解码 + camelCase JSON 编解码）、`MirrorPayloads.cs`（全部 11 种 JSON 载荷 DTO）、`MirrorWebSocketFrameChannel.cs` 与 `IMirrorWebSocketConnector.cs`（可复用于 `ping` 及 `T04` 的 `agent`/`exec`）。
  - `plugins/DotRack.Plugin.Mirror/Configuration/` & `Security/`：
    - `MirrorConfigurationKeys.cs`、`MirrorSettings.cs`、`MirrorRelayEndpoint.cs`（支持 `http(s)/ws(s)` 规范化与反代子路径保留）；
    - `IEnvironmentVariableProvider.cs`、`MirrorSecretKind.cs`、`MirrorSecretKeys.cs`、`MirrorCredentialResolver.cs`（严格按 `CLI -> 环境变量 -> ISecretStore 节点级键 -> ISecretStore 默认键` 解析，scope 固定 `"dotrack.mirror"`）、`MirrorSecretHasher.cs`（恒定时间 SHA-256 校验辅助，供 `T04` 复用）。
  - `plugins/DotRack.Plugin.Mirror/Relay/`：
    - `RelayPlatform.cs`（5 平台命名与防路径遍历校验）、`RelayChecksumParser.cs`（`checksums.txt` 解析与常量时间 SHA-256 校验）、`RelayBinaryManager.cs`（下载校验、篡改拒绝并清理临时文件、缓存命中、Unix `0755` 权限与原子落盘）、`RelayProcessRunner.cs`（全参数安全透传、输出定向至 `stderr`、取消时优雅终止进程树）、`RelayHttpModels.cs` 与 `RelayHttpClient.cs`（`GET /healthz`、`GET /v1/agents`）。
  - `plugins/DotRack.Plugin.Mirror/Commands/` & `MirrorPlugin.cs`：
    - 注册 `mirror` 根命令、`mirror relay`（`download`/`path`/`start`/`status`）、`mirror auth`（`set`/`show`/`clear`，支持 `--token-stdin` 与 `--allow-cleartext-fallback`，`show` 零明文输出）、`mirror targets`、`mirror ping`（计算端到端 RTT 与中继 RTT，支持 `--output text|json` 与退出码 `0`/`2`/`130`/`255`）。
  - `tests/DotRack.Plugin.Mirror.Tests/`：
    - `TestHelpers/FakeCommandContext.cs`（零静态 `Console` 的 fake 上下文/流/密钥库、跨平台 loopback TCP HTTP Mock 服务、内存双向 `WebSocket` 对）；
    - `ProtocolFixtureContractTests.cs`（读取 `protocol/mirror-v1/fixtures/frames.json` 全量核验常量、12 条 `jsonSamples` 含 `headerHex`、6 条 `binarySamples` 含 `wireHex`、6 条 `invalidFrames`、`validAgentIds`/`invalidAgentIds` 及 `MirrorWebSocketFrameChannel` 分片/关闭）；
    - `RelayBinaryManagerTests.cs`（本地 HTTP Mock 测试下载校验、缓存命中、`--force`、篡改哈希拒绝并删临时文件、`--binary` 兜底与进程取消退出、`path`/`download`/`status`）；
    - `CredentialAndAuthTests.cs`（凭据优先级、恒定时间 SHA-256、`auth set/show/clear` 与零明文泄露）；
    - `TargetsAndPingCommandTests.cs`（`targets` Bearer 鉴权与 `401` 错误、`ping` RTT 与 `agent_offline` 退出 `255`、参数校验异常退出 `2`）；
    - `MirrorPluginRegistrationTests.cs`（验证 `Configure` 全量注册且不调用 `BuildServiceProvider()`）。
- 版本和证据：
  - 工作区基线：`develop @ 7ddff7c + T01`，写入范围严格限定在 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档。
  - 静态扫描 `plugins/DotRack.Plugin.Mirror/`：`Console.`、`BuildServiceProvider`、`DotRack.Core`/`Plugins`/`Host` 均 0 命中。
  - 产物包：`artifacts/packages/DotRack.Plugin.Mirror.0.1.0.nupkg`（包含 `dotrack-plugin.json`、`dotrack/net8.0/` 与 `dotrack/net10.0/`）。
- 检查和验收：
  - `dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：通过（`0 Warning(s), 0 Error(s)`，`net8.0` + `net10.0`）。
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build`：通过（`net8.0`: `28/28 passed`；`net10.0`: `28/28 passed`）。
  - `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：通过，成功生成 `DotRack.Plugin.Mirror.0.1.0.nupkg`。
- 风险与未完成项：无。`mirror agent` 与 `mirror exec` 按计划留待 `T04` 基于本阶段 `Protocol/`、`Configuration/`、`Security/` 直接复用实施。
