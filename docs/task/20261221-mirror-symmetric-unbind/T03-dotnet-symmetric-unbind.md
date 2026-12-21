# Task / 子任务 T03：dotnet-symmetric-unbind

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：[docs/intent/20261221-mirror-symmetric-unbind.md](../../intent/20261221-mirror-symmetric-unbind.md)、[docs/plan/20261221-mirror-symmetric-unbind.md](../../plan/20261221-mirror-symmetric-unbind.md)，任务 `T03`，方案修订 `rev-2`。
- 交付与验收：在 .NET 插件实现控制端自撤销、被控端验签撤销、离线直接清本地收口、跨进程 E2E 与文档/Skill 更新，对应 `A01`–`A05`。
- 工作范围与直接依赖：
  - 可写文件：`plugins/Dotrack.Plugin.Mirror/**`、`tests/**`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/**`；
  - 直接依赖：单测与协议对齐依赖 `T01`，跨进程 E2E 依赖 `T02`。
- 技术方案与检查：
  1. 在 `Protocol/`、`Security/Ed25519DeviceCrypto.cs` 增加 `8`/`9` 帧模型、`BuildSelfRevokeMessage` 与夹具单测；
  2. 在 `Agent/DeviceAuthService.cs` 与 `Agent/MirrorAgentRunner.cs` 消费 `GRANT_SELF_REVOKE`：校验 `±300s` 时间窗、Ed25519 签名与 `grantId` 归属，执行原子撤销并即时终止本地进程树、向中继发送 `GRANT_REVOKED`、回发 `GRANT_SELF_REVOKE_RESULT`；
  3. 在 `Relay/RelayHttpClient.cs` 新增 `RevokeSelfAsync`；更新 `MirrorHostsRemoveCommand` 与 `MirrorDisconnectCommand`（仅增 `--timeout`，不增 `--local-only`；在线则同步远端撤销并清本地，远端离线/不可达/旧中继 `404` 时直接清本地并输出一行提示）；
  4. 完善控制端收到 `device_revoked` 时的错误引导文案；
  5. 新增跨进程 E2E：覆盖控制端在线解绑后即时中止活跃流且不可重连、伪造签名/跨设备 `grantId` 拒绝、以及离线直接清本地不阻塞；
  6. 检查入口：`dotnet test Dotrack.Plugins.sln -c Release` 与 `python scripts/agent.py sync && check`。

## Handoff and reception / 交接与接收

- 分配与授权：频道任务 `T11`（`<internal-id>` / `alloc-unbind-t03-01`），由主责 `产品` 在 `messageSeq: 32` 派发（与 `T9` 并行实施）。
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`，分支 `develop @ 3ac9bf4 + T6`。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：`开发`（`<internal-id>`）已接收并置为 `in_progress`。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成 .NET 协议模型、双端自撤销、离线/旧中继 `404` 直清本地、双目标单元测试、跨进程 E2E 编写及文档/Skill 同步，无阻塞；按并行期约束未触碰 `relays/**`、`protocol/**`、`docs/task/20261221-bundle-size-reduction/`，未跑 `E2E.Tests`（待 `T9` 交付后合流执行），未执行 `git commit` / `git push`。
- 交付：
  1. **协议与密码学**：
     - `Protocol/MirrorFrameType.cs`：新增 `GrantSelfRevoke = 8`、`GrantSelfRevokeResult = 9`（纳入 `IsDefined` 与 `IsControlPriority`）；
     - `Protocol/MirrorProtocolConstants.cs`：新增 `SelfRevokeDomainPrefix`（`dotrack-mirror-v1:self-revoke`）与 `SelfRevokeMaxSkewSeconds`（`300`）；
     - `Protocol/MirrorPayloads.cs`：新增 `GrantSelfRevokePayload`、`GrantSelfRevokeResultPayload`；
     - `Protocol/MirrorErrorCodes.cs`：`FormatTargetErrorMessage` 增加 `device_revoked` 统一引导（提示清理本地条目或重新 `up` + `join --force-pair`，并防止重复拼接），`MirrorJobsCommands.WriteJobError` 复用该 helper；
     - `Security/Ed25519DeviceCrypto.cs`：新增 `BuildSelfRevokeMessage(agentId, clientDeviceId, grantId, timestamp)`。
  2. **被控端验签撤销与实时中止**：
     - `Device/TrustedDeviceStore.cs`：`RevokeDevice` 新增可选 `bool enqueueNotification = true`，避免自撤销路径重复向 `revocations.json` 入队；
     - `Agent/DeviceAuthService.cs`：新增 `HandleSelfRevoke`（严格校验 `±300s` 时间窗、`clientDeviceId`/`grantId` 归属与 Ed25519 签名，幂等返回 `alreadyRevoked=true`）；
     - `Agent/MirrorAgentRunner.cs`：处理 `GRANT_SELF_REVOKE (8)`，首次撤销时立即中止本机 exec/file 流与子进程树并回发 `GRANT_REVOKED (12)`，最后经高优先级控制队列回发 `GRANT_SELF_REVOKE_RESULT (9)`。
  3. **控制端与离线简洁收口（无 `--local-only`）**：
     - `Relay/RelayHttpModels.cs` & `Relay/RelayHttpClient.cs`：新增 `DeviceSelfRevokeRequest`、`DeviceSelfRevokeResponse` 与 `RevokeSelfAsync`（`POST /v1/auth/revoke`）；
     - `ControlPlane/IClientControlPlane.cs` & `ControlPlane/ClientControlPlane.cs`：新增 `DisconnectHostWithRemoteRevokeAsync`（在线发送 Ed25519 签名请求，远端 `200`/`device_revoked` 标 `remoteRevoked=true`，`agent_offline`/`relay_unreachable`/旧中继无 JSON `404`（`http_404`）/超时直清本地返回 `0` 并附一行 `trust revoke <grantId>` 提示；`[ActivatorUtilitiesConstructor]` 自动由 DI 注入 `IRelayHttpClient` 与 `DeviceIdentityStore`）；
     - `Commands/MirrorHostsCommands.cs`（`hosts remove|rm`）与 `Commands/MirrorStatusAndDisconnectCommands.cs`（`disconnect --host`）：仅增加 `--timeout`（默认 `10`），严守不引入 `--local-only`，JSON 与文本输出同步暴露 `remoteRevoked`/`remoteRevokeReason`/`remoteRevokeMessage`。
  4. **测试与文档/Skill**：
     - 新增 `tests/Dotrack.Plugin.Mirror.Tests/SymmetricUnbindTests.cs`（4 组单测，含读取 `protocol/mirror-v1/fixtures/symmetric_unbind.json` 验证 Go 生成的 RFC 8032 Ed25519 签名与帧往返、防伪造/跨设备/超窗/幂等、`MirrorAgentRunner` 控制帧 `8`→`12`+`9`、`hosts remove`/`disconnect --host` 在线/离线/`404`/不可达与引导文案）；更新 `DeviceAuthPairingAndRevocationTests.MockRelayHttpClient`；
     - 新增 `tests/Dotrack.Plugin.Mirror.E2E.Tests/MirrorSymmetricUnbindE2ETests.cs`（已双目标零警告编译通过，待 `T9` 合流后执行）；
     - 更新 `README.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`（`17,548` B ≤ `24,000` B）与 `references/reference.md`。
- 版本和证据：基线 `develop @ 3ac9bf4 + T6`（工作区未提交交付）。
- 检查和验收：
  - `dotnet build Dotrack.Plugins.sln -c Release`：**PASS**（`0 Warning(s), 0 Error(s)`，`4.34s`）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build`：`net8.0` **141/142**、`net10.0` **141/142**（`SymmetricUnbindTests` **4/4** 双目标全过；预存并发 `.lock` 抖动用例单跑 `net8.0` **1/1**、`net10.0` **1/1** PASS）
  - `python scripts/agent.py sync && python scripts/agent.py check`：**PASS**（`all derived manifests are up to date`，`SKILL.md` = `17,548` B）
- 风险与未完成项：`MirrorSymmetricUnbindE2ETests` 需在 `T9`（Go 中继）交付验收后与主责合流实测。
