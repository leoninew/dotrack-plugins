# Plan / 计划：20261221-readable-device-id-and-hide-grant

最后修改时间: 2026-12-21 20:42:00

## Review status / 审查状态

Accepted

## Technical decisions / 技术决策

1. **默认 `deviceId` 格式与 Slug 规则**：
   - 在 `Ed25519DeviceCrypto` 新增 `BuildHostnameSlug(string? machineName = null)` 与重载 `GenerateDefaultDeviceId(string? machineName = null)`：
     - 输入去首尾空白，仅保留 ASCII 字母（转小写）与数字，其余任意连续字符折叠为单个 `-`，去首尾 `-`；
     - 预留 7 字符后缀（`-` + 3 字节随机生成的 6 位小写 hex），Slug 截断上限 `57` 字符并再次去尾 `-`，保证最终长度严格处于 `[8, 64]`；
     - Slug 为空时（纯中文、纯符号或空主机名）回退为 `host`，产出 `host-<6hex>`。
   - 保持 0 参 `GenerateDefaultDeviceId()` 语义（默认读取 `Environment.MachineName`），避免破坏既有调用点。
2. **默认 `agentId` 统一优先级**：
   - `mirror up`：`--agent-id` > `settings.AgentId`（含环境变量/Profile） > 本机 `device.json` 的 `DeviceId`（未初始化时先 `EnsureInitialized` 生成 `<hostname-slug>-<6hex>` 后直接复用）。
   - `mirror targets` / `mirror capabilities`：为构造函数追加可选 `MirrorProfileSettingsStore? profileStore = null`（由 DI 自动注入，不破坏单测既有构造调用），签名用 `agentId` 优先级统一为 `--agent-id` > `settings.AgentId` > `localIdentity.DeviceId`。
3. **用户层隐藏 `grantId`（不破坏协议与 JSON 契约）**：
   - 文本输出收敛：`trust list` 去 `GrantId` 列、`trust revoke` 去 `(grant=...)` 与参数名改为 `deviceId`、`join` 文本输出以 `Device ID` 替代 `Grant ID`、`status` 活跃会话行去 `grant=...`、`disconnect` / `hosts remove` 帮助和文案移除 `grantId` / `grant` 术语；
   - 离线补撤销提示（`ClientControlPlane.TryRevokeRemoteAsync`）：改用 `target.ClientDeviceId ?? identity?.DeviceId ?? "<deviceId>"` 构造 `dotrack mirror trust revoke <deviceId>`，底层 `POST /v1/auth/revoke` 仍使用 `target.GrantId` 签名校验不变；
   - 内部兼容性：`TrustedDeviceStore.RevokeDevice` 继续支持按 `deviceId` 或 `grantId` 查找，`--output json` 与 `audit.jsonl` 结构保持不变。

## File scope / 文件范围

- 代码：`plugins/Dotrack.Plugin.Mirror/` 下 `Security/Ed25519DeviceCrypto.cs`、`Device/DeviceIdentityStore.cs`、`Commands/MirrorUpCommand.cs`、`Commands/MirrorTargetsCommand.cs`、`Commands/MirrorCapabilitiesCommand.cs`、`Commands/MirrorTrustCommands.cs`、`Commands/MirrorJoinCommand.cs`、`Commands/MirrorStatusAndDisconnectCommands.cs`、`Commands/MirrorHostsCommands.cs`、`ControlPlane/AgentControlPlane.cs`、`ControlPlane/ClientControlPlane.cs`。
- 测试：`tests/Dotrack.Plugin.Mirror.Tests/` 下 `DeviceIdentityAndTrustTests.cs`、`Stage4UnifiedIdentityTests.cs`、`SymmetricUnbindTests.cs`；`tests/Dotrack.Plugin.Mirror.E2E.Tests/MirrorUnifiedIdentityE2ETests.cs`。
- 文档：`README.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/references/reference.md`、`protocol/mirror-v1/SPEC.md` 及本 SpecFlow 三文档。

## Steps / 实施步骤

1. 实现 `Ed25519DeviceCrypto.BuildHostnameSlug` 与 `<hostname-slug>-<6hex>` 默认生成，并升级 `MirrorUpCommand` / `MirrorTargetsCommand` / `MirrorCapabilitiesCommand` 默认 `agentId` 复用本机 `deviceId`；
2. 清理人类可读 CLI 输出、帮助描述与离线提示中的 `grantId` 暴露；
3. 更新用户文档、`dotrack-mirror` Skill 与协议默认格式说明；
4. 更新并补充单测与 E2E 断言（严守 `testing-policy` 五不做红线）；
5. 执行双目标构建、单测、E2E、Go 测试、`scripts/agent.py check`、`pytest` 与 `git diff --check`，写入验收报告。

## Verification commands / 检查入口

- `dotnet build Dotrack.Plugins.sln -c Release`
- `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build`
- `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -c Release --no-build`
- `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)`
- `python scripts/agent.py check` & `python -m pytest scripts/test_agent.py scripts/test_slim_bundled_plugin.py -q`
- `git diff --check`

## Risks and rollback / 风险与回退

- **风险 1**：已有脚本若解析 `mirror trust list` 或 `mirror join` 的**纯文本**列可能受列数变化影响；自动化脚本契约已明确规定使用 `--output json`，本次保持 JSON 字段 100% 向后兼容。
- **风险 2**：本次改动落在未打标的 `0.2.4` 上，发布构建前需重新打包 0.2.4 便携包并刷新 R2 产物及 `references/reference.md` 中对应的 SHA-256 校验值。
- **回退**：全部改动限定于 .NET 插件与文档层，零协议/零 Go 中继变更，可随时通过单次 `git revert` 无损回退。
