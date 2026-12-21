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

- 分配与授权：尚未分配（`Draft`）。
- 工作区、基线和前置版本：待前置任务验收后登记。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：待接收。

## Progress and submission / 进展与交付

- 进展与阻塞：等待 `T01` / `T02`。
- 交付：待交付。
- 版本和证据：待记录。
- 检查和验收：待执行。
- 风险与未完成项：需实测旧版 `0.1.0` 中继返回 `404` 时的友好降级提示，避免报晦涩的 HTTP 原始错误。
