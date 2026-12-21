# Intent / 意图：20261221-readable-device-id-and-hide-grant

最后修改时间: 2026-12-21 20:42:00

## Review status / 审查状态

Accepted

## Goal / 目标

在 `dotrack-plugin-mirror 0.2.4` 发布前收口设备标识体验，消除普通用户面对多个 ID（不可读随机 `dev-<16hex>`、裸 `hostname` `agentId` 与内部 `grantId`）的心智负担：

1. **一机一可读且唯一的默认 `deviceId`**：将默认设备 ID 从随机 `dev-<16hex>` 改为 `<hostname-slug>-<6位小写hex>`（如 `leon-mbp-a3f9c2`；纯非 ASCII/空主机名回退为 `host-<6位小写hex>`），严格满足 `^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$`；
2. **默认 `agentId` 复用本机 `deviceId`**：当 `mirror up`、`mirror targets`、`mirror capabilities` 未显式传 `--agent-id` 且未在 Profile/配置中指定 `agentId` 时，默认统一复用本机 `deviceId`，既让一台设备默认只呈现一个可读 ID，又根治公网共享中继上同名容器（如多个 `ubuntu`）撞号注册失败的问题；
3. **底层 `grantId` 从用户文档与人类可读 CLI 视野彻底隐藏**：`grantId` 仅作为内部线协议、存储、审计与 `--output json` 字段保留，不再暴露在用户文档、使用指南、Skill、CLI `--help`、表格输出、加入摘要及离线解绑提示中（CLI 撤销命令仍静默兼容内部 `grantId` 传参）。

## Scenarios and boundaries / 场景与边界

- **纳入范围**：
  - `plugins/Dotrack.Plugin.Mirror/`：`Ed25519DeviceCrypto`（`BuildHostnameSlug` + `<hostname-slug>-<6hex>` 默认生成）、`MirrorUpCommand` / `MirrorTargetsCommand` / `MirrorCapabilitiesCommand` 缺省 `agentId` 复用本机 `deviceId`、人类可读 CLI 输出/帮助/离线提示清理 `grantId`（`MirrorTrustCommands`、`MirrorJoinCommand`、`MirrorStatusAndDisconnectCommands`、`MirrorHostsCommands`、`AgentControlPlane`、`ClientControlPlane`）；
  - 单元测试与跨进程 E2E 测试更新及新增 slug/单 ID/CLI 文本输出验证；
  - 面向用户的文档与技能同步：`README.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/references/reference.md` 及 `protocol/mirror-v1/SPEC.md` 中的默认格式/提示条款。
- **不纳入范围**：
  - 不改动 `mirror-v1` 线协议帧结构、Go 中继代码及跨语言夹具（新默认格式 100% 满足既有正则）；
  - 不破坏既有 `--output json` 响应字段（保留 `grantId` 以免破坏自动化脚本）与已有 `device.json` 存量设备的既有 `deviceId`；
  - 不改动 `../dotrack` 宿主仓与 `0.2.4` 版本号（直接合入未发布的 `0.2.4` 基线）。

## Acceptance criteria / 验收标准

- **A01（可读唯一默认 `deviceId`）**：`Ed25519DeviceCrypto.GenerateDefaultDeviceId` 默认输出 `<hostname-slug>-<6位小写hex>`；覆盖大小写/空格/符号折叠、超 64 字符截断（总长 ≤ 64 且无双连字符）、纯中文/空白主机名回退 `host-<6hex>`、全部满足 `ClientDeviceIdValidator` 与 `AgentIdValidator`；老设备 `device.json` 不被强改。
- **A02（缺省 `agentId` 统一复用 `deviceId`）**：未传 `--agent-id` 且无已保存 `settings.AgentId` 时，`mirror up` 自动初始化/读取本机 `deviceId` 并将其作为默认 `agentId` 连接中继；`mirror targets` 与 `mirror capabilities` 的 Ed25519 自签名请求同样默认取 `settings.AgentId ?? localIdentity.DeviceId`，零配置跨进程 E2E 实测端到端通过。
- **A03（用户层隐藏 `grantId`）**：`mirror trust list`、`mirror trust revoke`、`mirror join`、`mirror status`、`mirror disconnect`、`mirror hosts remove` 的人类可读文本输出、帮助描述与离线补撤销提示不再展示 `grt_...` / `<deviceId|grantId>`；同时保留内部 `grantId` 线协议校验、静默兼容按 `grantId` 撤销及 `--output json` 完整性。
- **A04（文档同步与全量回归通过）**：`README.md`、`docs/guides/mirror-usage.md`、`dotrack-mirror` skill（含 `SKILL.md` 与 `references/reference.md`）与 `protocol/mirror-v1/SPEC.md` 同步完成且用户文档零 `grantId` / `grt_` 暴露；双目标构建、双目标单测、跨进程 E2E、`go test`、`scripts/agent.py check`、`pytest` 全部通过。
