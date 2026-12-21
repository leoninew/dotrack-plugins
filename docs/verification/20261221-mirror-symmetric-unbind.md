# Verification / 验证：20261221-mirror-symmetric-unbind

最后修改时间: 2026-12-21 16:33:30

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- 意图与计划：[docs/intent/20261221-mirror-symmetric-unbind.md](../intent/20261221-mirror-symmetric-unbind.md)、[docs/plan/20261221-mirror-symmetric-unbind.md](../plan/20261221-mirror-symmetric-unbind.md)（`rev-2`，按用户“离线不可连不加戏”拍板收口）
- 频道任务与并行集成：
  - `T6 [unbind/T01]`（`<internal-id>` / `alloc-unbind-t01-01`，执行者 `开发`）：更新 `protocol/mirror-v1/SPEC.md`（帧 `8`/`9` 与第 14 节）并基于 RFC 8032 确定性密钥生成 `protocol/mirror-v1/fixtures/symmetric_unbind.json`；主责复验帧头、载荷与签名向量一致后接受。
  - `T9 [unbind/T02]`（`<internal-id>` / `alloc-unbind-t02-01`，执行者 `Go中继开发`）：在 `relays/dotrack-plugin-mirror-relay/` 实现 `FrameGrantSelfRevoke (8)` / `FrameGrantSelfRevokeResult (9)`、`TunnelSession.RequestGrantSelfRevoke` 与 `failPending()` 通道回收、`Broker.selfRevokeAttempts` IP 滑窗限流与 `pruneLocked` 空 key 清理、`POST /v1/auth/revoke` 盲透传及 4 组 Go 单元/HTTP 测试；零新增第三方依赖；主责复验真实 diff 并在本地 Linux 容器通过 `go test -race` 后接受。
  - `T11 [unbind/T03]`（`<internal-id>` / `alloc-unbind-t03-01`，执行者 `开发`）：在 `plugins/Dotrack.Plugin.Mirror/` 实现双端帧 `8`/`9`、`Ed25519DeviceCrypto.BuildSelfRevokeMessage`、`DeviceAuthService.HandleSelfRevoke`（`±300s` 时间窗 + `grantId` 归属 + Ed25519 验签 + 幂等撤销）、`MirrorAgentRunner` 即时中止在途流并回发 `GRANT_REVOKED (12)`、`IRelayHttpClient.RevokeSelfAsync`、`ClientControlPlane.DisconnectHostWithRemoteRevokeAsync`、`hosts remove` / `disconnect --host` 联调（仅增 `--timeout`，未增 `--local-only`；离线/不可达/旧中继 `404` 直接清理本地返回 `0` 并附一行提示）、`device_revoked` 报错引导、双目标单测、跨进程 E2E 及文档/Skill 同步。
  - 主责审查收口：为 `MirrorSymmetricUnbindE2ETests.cs` 补足跨进程伪造签名（`401 invalid_device_signature`）与错配 `grantId`（`403 device_not_trusted`）实测断言，确保新增测试文件在 Git 索引中使用与既有目录一致的 `tests/Dotrack.Plugin.Mirror.*` 大小写路径（防 Linux CI 大小写分裂）。
- 范围边界核对：中继零业务状态落盘、零新增 Go/NuGet 依赖、未引入 `--local-only`、未触碰 `docs/task/20261221-bundle-size-reduction/`。

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | `protocol/mirror-v1/SPEC.md` 第 3/14 节与 `fixtures/symmetric_unbind.json` 完整定义帧 `8`/`9`、规范原文与 HTTP 契约；Go `TestSharedSymmetricUnbindFixtureContract`（含 Linux `-race`）与 .NET `SymmetricUnbindFixture_FramesAndEd25519Signatures_MatchSpecification`（`net8.0` + `net10.0`）双向编解码与签名向量校验全部通过。 |
| A02 | 通过 | 跨进程 E2E `MirrorSymmetricUnbindE2ETests`（真实 Go 中继 + .NET Agent + .NET Client，双目标 `net8.0` & `net10.0`）实测：控制端执行 `mirror hosts remove ubox --output json` 后返回 `remoteRevoked=true`，在途远端命令即时中断（退出码 `255`），随后使用同一私钥与原 `agentId` 重连被严格拒绝并输出 `device_revoked` 与解绑提示。 |
| A03 | 通过 | Go 单测（`protocol_test.go`、`self_revoke_test.go`）、.NET 单测（`SymmetricUnbindTests.cs`）与跨进程 E2E（`MirrorSymmetricUnbindE2ETests.cs`）均实测验证：篡改签名返回 `401 invalid_device_signature`、错配/跨设备 `grantId` 返回 `403 device_not_trusted`、超 `±300s` 时间窗被拒，且均不影响合法授权继续执行。 |
| A04 | 通过 | 单测覆盖 `503 agent_offline`、旧中继 `404`（`http_404`）、超时与网络不可达均直接清理本地 `paired-targets.json` 与令牌缓存并返回退出码 `0`（无 `--local-only`），附带一行含 `dotrack mirror trust revoke <grantId>` 的提示；跨进程 E2E 实测被控端停机后执行 `mirror disconnect --host offbox --output json` 返回退出码 `0`、`removed=true`、`remoteRevoked=false`、`remoteRevokeReason=agent_offline`。 |
| A05 | 通过 | 既有被控端撤销链路（`MirrorDeviceAuthE2ETests`）全部回归通过，`MirrorErrorCodes.FormatTargetErrorMessage` 与 `MirrorJobsCommands` 统一为 `device_revoked` 附加解绑/重配引导并防重复拼接。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `git diff --check` | **PASS**（零空白与行尾异常） |
| `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)` | **PASS**（6/6 包通过） |
| `docker run --rm ... go-docker:20261215-051022 sh -c "go test -race -count=1 ./..."` | **PASS**（`go1.27.5 linux/amd64`，6/6 包通过，零数据竞态） |
| `dotnet build Dotrack.Plugins.sln -c Release` | **PASS**（`0 Warning(s), 0 Error(s)`，双目标 `net8.0` + `net10.0`） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -f net8.0 -c Release --no-build` | **PASS**（**142/142**，7s） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -f net10.0 -c Release --no-build` | **PASS**（**142/142**，7s） |
| `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -f net8.0 -c Release --no-build --filter "FullyQualifiedName~MirrorSymmetricUnbindE2ETests\|FullyQualifiedName~MirrorDeviceAuthE2ETests"` | **PASS**（**4/4**，38s） |
| `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -f net10.0 -c Release --no-build` | **PASS**（**18/18** 全量通过，2m 53s） |
| `python scripts/agent.py check` & `uv run --with pytest python -m pytest scripts/test_agent.py -q` | **PASS**（派生清单零漂移，`SKILL.md` = `17,548` B ≤ `24,000` B，`46 passed`） |

## Risks and conclusion / 风险与结论

- **结论**：`A01`–`A05` 全部通过验证，批准按阶段 3 独立提交并收口 `T11` 与 `T2`。
- **上线协同备注**：
  1. 公网中继 `relay.example.com` 升级部署本阶段 Go 中继代码后即可启用跨网段控制端在线自撤销；在旧中继未升级期间，新版客户端遇到 `404` 将自动按 `A04` 路径无阻塞完成本地解绑与清理。
  2. `SKILL.md` 已随阶段 2 与阶段 3 更新至 `17,548` 字节，建议用户后续确认执行 `python scripts/agent.py apply` 同步刷新本机四端已安装技能缓存。
