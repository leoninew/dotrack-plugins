# Task / 子任务 T03：dotnet-file-transfer-engine

最后修改时间: 2026-12-18 18:40:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-mirror-file-transfer.md`、`docs/plan/20261218-mirror-file-transfer.md`、`T03`、`rev1`
- 交付与验收：`.NET` 插件完成大文件分片流控、默认断点续传、显式 `--overwrite` 保护、增量 SHA-256 原子落盘、E2EE、路径策略审计、进度渲染及 `push`/`pull` 命令（`A01`、`A03`–`A07`）
- 工作范围与直接依赖：
  - 仅允许修改 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档；
  - 直接依赖 `T01` 产出的 `protocol/mirror-v1/SPEC.md` 与 `protocol/mirror-v1/fixtures/file_transfer.json`；
  - 严格遵守架构红线：双目标 `net8.0;net10.0`、零静态 `Console.`、零 `BuildServiceProvider()`、零宿主内部包引用、不写反向断言测试不存在的业务。
- 技术方案与检查：
  1. `Protocol/` & `Security/`：新增 `FILE_OPEN (30)`–`FILE_DONE (33)`、9 个错误码、常量与载荷 DTO；扩展 `MirrorE2eeSession` 支持 `FILE_CHUNK (32)` 独立单调序列加解密；在 `ProtocolFixtureContractTests` 逐字节校验 `file_transfer.json`；
  2. `Policy/` & `Agent/`：扩展 `AgentPolicyConfig`/`DevicePolicyOverride`（`AllowFileUpload`、`AllowFileDownload`、`AllowedTransferRoots`、`MaxFileSizeBytes`）及路径规范化与符号链接逃逸拦截；在 `MirrorAgentRunner` 新增 `FILE_OPEN` 处理（鉴权、策略、磁盘空间检查、`.part` 续传前缀校验、大窗口分片收发、空闲超时、原子落盘、`audit.jsonl` 审计及 `AbortStreamsByGrant` 联动中断）；
  3. `Transfer/` & `Commands/`：实现客户端 `MirrorFileTransferRunner`、TTY/非 TTY/`--progress-json` 节流进度渲染器（全部通过 `ICommandStreams.StandardError`，保持 `stdout` 纯净）、`dotrack mirror push` 与 `dotrack mirror pull` 命令并在 `MirrorPlugin.cs` 注册；默认 `--resume`（支持 `--no-resume`）、显式 `--overwrite`、拒绝目录并提示一期仅支持单文件；
  4. 单测：覆盖 `file_transfer.json` 契约、大文件分片与窗口流控、续传命中/前缀篡改拒绝/`--no-resume`、`--overwrite` 保护、目录拒绝、路径与符号链接越权拦截、E2EE 分片加解密与篡改拒绝、TTY/非 TTY/JSON 进度渲染与 DI 注册；
  5. 检查入口：双目标 `dotnet build DotRack.Plugins.sln -c Release`（0 Warning/0 Error）与 `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release` 全绿。

## Handoff and reception / 交接与接收

- 分配与授权：`F-T03-1`，派发给 `插件开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 165`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（分支 `develop`，基线 `b8cacd5` + 已验收 `T01` 产物 `protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/file_transfer.json`）
- 回报位置与渠道：回写本文件并在 Conflua 频道 `<internal-id>` 回报 `@产品`
- 接收记录：`插件开发`（`<internal-id>`）于 `2026-12-18` 接收任务 `T03`（频道任务 `T34`，分配编号 `F-T03-1`），已审阅 `SPEC.md` 第 12 节、`file_transfer.json` 与总计划，严格遵守写边界与双目标红线。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部编码、契约/单元测试、双目标构建与打包验证，无阻塞。
- 交付：
  - **协议与 E2EE 扩展（`Protocol/`、`Security/`）**：
    - `MirrorFrameType.cs` 新增 `FileOpen = 30`、`FileReady = 31`、`FileChunk = 32`、`FileDone = 33`（均非 Control 优先）；
    - `MirrorProtocolConstants.cs` 新增第 12 节全部 8 项常量与方向常量；`MirrorErrorCodes.cs` 新增 9 个文件传输错误码并纳入 `StandardErrorCodes`；`MirrorPayloads.cs` 新增 `FileOpenPayload`、`FileReadyPayload`、`FileDonePayload`；
    - `MirrorE2eeSession.cs` 扩展 `FILE_CHUNK (32)` 独立单调 `uint64` 序列加解密（`upload` 走 `c2aKey`/`c2aBaseIv`，`download` 走 `a2cKey`/`a2cBaseIv`，`nonce[0] ^= 32`，AAD 含 `FrameType=32`，支持 `chunkSize - 24` 明文上限与空 `FlagFin` 加密）。
  - **安全策略、审计与 Agent 文件传输引擎（`Policy/`、`Agent/`、`Transfer/FileTransferHelpers.cs`）**：
    - `AgentPolicyConfig.cs`、`AgentPolicyFileLoader.cs`、`AgentPolicyEvaluator.cs` 新增 `AllowFileUpload`/`AllowFileDownload`/`AllowedTransferRoots`（回退 `AllowedCwds`）/`MaxFileSizeBytes` 与 `ResolvePathWithSymlinks` 逐级父目录与叶子符号链接解析防逃逸；
    - `AuditLogWriter.cs` 新增文件传输审计字段（`Action`/`RemotePath`/`BytesTotal`/`BytesTransferred`/`ResumedFrom`/`E2ee`）；
    - 新增 `Agent/AgentFileTransferHandler.cs` 并接入 `MirrorAgentRunner.cs`：完整实现 `FILE_OPEN`/`FILE_READY`/`FILE_CHUNK`/`FILE_DONE` 鉴权、策略校验、目录拒绝（`is_directory`）、覆盖保护（`file_exists` + 落盘二次检查）、`DriveInfo` 磁盘空间检查（`insufficient_space`）、同目录隐藏 `.mirror-<sha256[..12]>.part`（Unix `0600`）断点续传前缀 SHA-256 核验、大窗口背压（`windowBytes / 2` 补窗）、空闲超时（`transfer_timeout`）、增量 SHA-256 原子替换、`audit.jsonl` 审计及 `GRANT_REVOKED` 联动 `AbortStreamsByGrant` 实时中断并保留 `.part`。
  - **客户端引擎、进度渲染与 `push`/`pull` 命令（`Transfer/`、`Commands/`、`MirrorPlugin.cs`）**：
    - 新增 `Transfer/TransferProgressReporter.cs`：全部经 `ICommandStreams.OpenStandardError()` 输出，零静态 `Console.`、零 `stdout` 污染，支持 TTY 150ms 节流 `\r` 进度条、非 TTY 每 10%/5s 无 ANSI 里程碑行、`--progress-json` NDJSON 与 `--no-progress`；
    - 新增 `Transfer/MirrorFileTransferRunner.cs`：复用设备令牌缓存+单次静默刷新+`paired-targets.json` E2EE 防 MITM 钉扎、大窗口双向流控、上传续传前缀 SHA-256 校验（不匹配即发 `STREAM_RESET("checksum_mismatch")` 并提示 `--no-resume`）、下载 `.part` 校验落盘与 `Ctrl+C` 保留 `.part` 返回 `130`；
    - 新增 `Commands/MirrorFileTransferCommands.cs`（`dotrack mirror push <localPath> [remotePath]` 与 `dotrack mirror pull <remotePath> [localPath]`，支持全量选项与 Profile `defaultE2ee` 继承、本地目录前置 `is_directory` 拒绝）并完成 `MirrorPlugin.cs` 注册。
  - **双目标契约与单元测试（`tests/DotRack.Plugin.Mirror.Tests/`）**：
    - `ProtocolFixtureContractTests.cs` 逐字节校验 `protocol/mirror-v1/fixtures/file_transfer.json` 全部常量、错误码、4 条 `jsonSamples`、2 条 `binarySamples` 与 4 条 `e2eeVector.encryptedFrames`（含 Ed25519 握手签名与密文篡改拒绝）；
    - 新增 `FileTransferEngineTests.cs` 并更新 `MirrorPluginRegistrationTests.cs`。
- 版本和证据：
  - `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`：**0 Warning(s), 0 Error(s)**（`net8.0` + `net10.0` 全工程）；
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build`：**`net8.0` 115/115 PASS、`net10.0` 115/115 PASS**；
  - `scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed`：零警告产出 `artifacts/packages/dotrack-mirror-plugin.0.1.0.nupkg`（SHA-256 `ef0a96e213afb0d5f8519969422efef8299e3e3d8bf02018ed34e07993b205bd`）；
  - 静态红线扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs`（`Console\.|BuildServiceProvider|DotRack\.(Core|Plugins|Host)|agent-secret|DOTRACK_MIRROR_AGENT_SECRET|AgentSecret`）：**0 命中**。
- 检查和验收：待 `@产品` 验收。
- 风险与未完成项：无。
