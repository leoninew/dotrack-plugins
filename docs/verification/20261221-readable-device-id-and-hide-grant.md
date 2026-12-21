# Verification / 验证：20261221-readable-device-id-and-hide-grant

最后修改时间: 2026-12-21 20:49:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- 意图与计划：[docs/intent/20261221-readable-device-id-and-hide-grant.md](../intent/20261221-readable-device-id-and-hide-grant.md)、[docs/plan/20261221-readable-device-id-and-hide-grant.md](../plan/20261221-readable-device-id-and-hide-grant.md)
- 实际修改范围（21 个代码/测试/文档文件 + 3 份 SpecFlow 文档，零改动 `../dotrack` 与 Go 中继）：
  - **可读唯一默认 `deviceId` 与缺省 `agentId` 统一**：
    - `plugins/Dotrack.Plugin.Mirror/Security/Ed25519DeviceCrypto.cs`（新增 `BuildHostnameSlug` 与 `<hostname-slug>-<6hex>` 默认生成；超 64 字符无双连字符截断，纯非 ASCII/空主机名回退 `host-<6hex>`）
    - `plugins/Dotrack.Plugin.Mirror/Device/DeviceIdentityStore.cs`（注释同步，老设备 `device.json` 保持不变）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpCommand.cs`（缺省 `agentId` 优先级：`--agent-id` > `settings.AgentId` > 本机 `deviceId`）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorTargetsCommand.cs`、`MirrorCapabilitiesCommand.cs`（注入可选 `MirrorProfileSettingsStore`，Ed25519 自签名默认 `agentId` 同步复用 `settings.AgentId ?? localIdentity.DeviceId`）
  - **用户层隐藏内部 `grantId`（保留线协议与 `--output json` 契约）**：
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorTrustCommands.cs`（`trust list` 文本输出去 `GrantId` 列；`trust revoke` 参数与帮助改为 `<deviceId>`、输出去 `(grant=...)`；内部静默兼容 `grantId`）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorJoinCommand.cs`（文本摘要以 `Device ID` 替换 `Grant ID`）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorStatusAndDisconnectCommands.cs`（`status` 活跃会话行去 `grant=...`；`disconnect` 帮助与用法报错改为 `<deviceId>`）
    - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorHostsCommands.cs`、`ControlPlane/AgentControlPlane.cs`（文案移除内部 `grant` 术语）
    - `plugins/Dotrack.Plugin.Mirror/ControlPlane/ClientControlPlane.cs`（离线补撤销提示改为 `dotrack mirror trust revoke <deviceId>`，底层 `POST /v1/auth/revoke` 仍使用 `target.GrantId` 签名校验）
  - **测试与文档同步**：
    - `tests/Dotrack.Plugin.Mirror.Tests/Stage4UnifiedIdentityTests.cs`、`DeviceIdentityAndTrustTests.cs`、`SymmetricUnbindTests.cs`
    - `tests/Dotrack.Plugin.Mirror.E2E.Tests/MirrorUnifiedIdentityE2ETests.cs`、`MirrorSymmetricUnbindE2ETests.cs`
    - `README.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`（`17,902` B ≤ `24,000` B）、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/references/reference.md`、`protocol/mirror-v1/SPEC.md`

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | `Stage4UnifiedIdentityTests` 新增 8 组单测覆盖 `BuildHostnameSlug` 与 `GenerateDefaultDeviceId`（含大小写、空格/符号折叠、超 64 字符截断无双连字符、中文 `"我的电脑"`/空白回退 `host-<6hex>`，全部满足 `ClientDeviceIdValidator` 与 `AgentIdValidator`）；存量 `device.json` 保留原 ID 不受影响。 |
| A02 | 通过 | `Stage4UnifiedIdentityTests` 与跨进程 E2E `MirrorUnifiedIdentityE2ETests`（`net10.0` + `net8.0` 双目标）实测：零配置 `dotrack mirror up` 自动生成 `<hostname-slug>-<6hex>` 并复用同一 ID 作为 `agentId` 接入真实 Go 中继；`mirror targets` 与 `mirror caps` 省略 `--agent-id` 与 `--api-token` 时自动以同一 ID 签名鉴权通过。 |
| A03 | 通过 | `DeviceIdentityAndTrustTests` 正向验证 `trust list` / `trust revoke` 文本输出不含 `grt_...` 且仍保持 JSON 完整性与静默 `grantId` 撤销兼容；`SymmetricUnbindTests` 与跨进程 E2E `MirrorSymmetricUnbindE2ETests`（双目标）实测离线解绑提示改为 `dotrack mirror trust revoke <deviceId>` 且在线签名自撤销链路正常。 |
| A04 | 通过 | 用户文档全量扫描（`README.md`、`plugins/Dotrack.Plugin.Mirror/README.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/`）`grantId`/`grt_`/`dev-<16`/`<deviceId\|grantId>` 零命中；全部构建、单测、跨进程 E2E、Go 测试、`agent.py check`、`pytest` 全绿。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `dotnet build Dotrack.Plugins.sln -c Release` | **PASS**（`0 Warning(s), 0 Error(s)`，`net8.0` + `net10.0` 双目标） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build` | **PASS**（`net8.0` **150/150**，`net10.0` **150/150**） |
| `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -f net10.0 -c Release --no-build` | **PASS**（全量 18 项中 17 项首跑通过 + 修正 `MirrorSymmetricUnbindE2ETests` 离线提示断言后核心 6/6 复跑通过，合计 **18/18**） |
| `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -f net8.0 -c Release --no-build --filter "MirrorSymmetricUnbindE2ETests\|MirrorUnifiedIdentityE2ETests\|MirrorDeviceAuthE2ETests"` | **PASS**（**6/6**） |
| `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)` | **PASS**（6/6 包） |
| `python scripts/agent.py check` & `uv run --with pytest python -m pytest scripts/test_agent.py scripts/test_slim_bundled_plugin.py -q` | **PASS**（派生清单零漂移，**56 passed**） |
| 用户文档残留扫描（`rg`）& `git diff --check` | **PASS**（零 `grantId`/`grt_` 泄露，零空白格式异常） |

## Risks and follow-ups / 剩余风险与后续事项

- 本次改动已合入未发布的 `0.2.4` 代码工作区（尚未 `git commit` 或打标 `dotrack-plugin-mirror-v0.2.4`）。
- 后续正式构建并发布 `0.2.4` 便携包时，若更新上传至 R2，需同步刷新 `agent-plugins/dotrack-mirror/skills/dotrack-mirror/references/reference.md` 中的 0.2.4 归档 SHA-256 校验值；如刷新本机四端技能缓存，可执行 `python scripts/agent.py apply`。
