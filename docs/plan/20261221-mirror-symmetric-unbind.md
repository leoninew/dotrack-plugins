# Plan / 计划：20261221-mirror-symmetric-unbind

最后修改时间: 2026-12-21 16:33:30

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261221-mirror-symmetric-unbind.md](../intent/20261221-mirror-symmetric-unbind.md)
- 已确认范围：跨语言 `GRANT_SELF_REVOKE` 协议与夹具、Go 中继 `POST /v1/auth/revoke` 盲透传、.NET 双端对等解绑（离线直接清本地并提示）、跨进程 E2E。
- 覆盖验收编号：`A01`–`A05`。

## Technical decisions / 技术设计与决策

1. **线协议扩展（`mirror-v1` 前向兼容新增 2 个控制帧）**：
   - `GRANT_SELF_REVOKE`（建议帧类型 `27` 或 `8`—待 `T01` 确认帧号不冲突，推荐占用控制帧区间 **`8`**、`9`：`GRANT_SELF_REVOKE = 8`、`GRANT_SELF_REVOKE_RESULT = 9`，`streamId = 0`，`Control` 高优先级队列，`flags = FlagFin`）；
   - 域隔离签名原文（UTF-8，LF `\n` 分隔，无末尾换行）：
     ```text
     dotrack-mirror-v1:self-revoke
     <agentId>
     <clientDeviceId>
     <grantId>
     <timestamp>
     ```
   - 中继 HTTP 端点：`POST /v1/auth/revoke`，载荷 `{ agentId, clientDeviceId, grantId, timestamp, signature }`；中继仅校验格式与 IP 限流（复用 `Broker` 滑窗清理），生成 `requestId` 经隧道发送 `GRANT_SELF_REVOKE` 等待 `GRANT_SELF_REVOKE_RESULT`，不保存任何撤销业务状态；
   - 错误码映射：节点离线 `503 (agent_offline)`、签名/时间窗无效 `401 (invalid_device_signature)`、设备未信任或 `grantId` 不匹配 `403 (device_not_trusted)`、成功或已撤销幂等返回 `200 { ok: true, revoked: true, alreadyRevoked, grantId }`。
2. **被控端验签与实时中止**：
   - `DeviceAuthService` 新增 `HandleSelfRevoke(payload)`：校验 `|now - timestamp| <= 300s`，按 `clientDeviceId` 查找 `trusted-devices.json` 记录，核验 `record.GrantId == payload.GrantId` 并使用 `record.PublicKey` 校验 Ed25519 签名；
   - 校验通过后原子标记 `revoked = true` 并调用现有撤销链路：终止该 `grantId` 在本机的全部活跃执行/文件流子进程树，并向中继发送 `GRANT_REVOKED`（同步中止中继侧所有关联 `StreamHandle`），最后回发 `GRANT_SELF_REVOKE_RESULT(ok=true)`。
3. **控制端命令面与离线简洁收口（已拍板，不加戏）**：
   - `MirrorHostsRemoveCommand`（`hosts remove|rm`）与 `MirrorDisconnectCommand`（`disconnect --host`）保持精简命令面，仅增加可选 `--timeout`（默认 `10`），**不新增 `--local-only` 开关**；
   - 执行时先通过 `IRelayHttpClient.RevokeSelfAsync` 尝试在线通知被控端撤销；
   - 若收到 `200 ok` 或 `device_revoked`：标记 `remoteRevoked=true`，清理本地记录并返回 `0`；
   - 若远端离线（`agent_offline`）、中继不可达（`relay_unreachable`）或旧中继返回 `404`：直接执行 `ClientControlPlane.DisconnectHost` 清理本地记录并返回 `0`（JSON 字段 `remoteRevoked=false`、`remoteRevokeReason=<errorCode>`），仅打印一行简明说明（远端当前不可达，已清理本地记录；如需回收被控端信任可执行 `dotrack mirror trust revoke <grantId>`）。

## Implementation steps / 实施步骤

1. **T01（协议与夹具）**：更新 `protocol/mirror-v1/SPEC.md`，新增 `protocol/mirror-v1/fixtures/symmetric_unbind.json`（含 RFC 8032 确定性签名向量与帧编码样本）。
2. **T02（Go 中继）**：在 `relays/dotrack-plugin-mirror-relay/` 实现 `8`/`9` 帧编解码、`TunnelSession` RPC 等待表、`Broker` 限流与 `POST /v1/auth/revoke` 处理函数，补齐 `go test -race` 与夹具单测。
3. **T03（.NET 插件与文档）**：在 `plugins/Dotrack.Plugin.Mirror/` 实现双端编解码、被控端 `DeviceAuthService` 验签撤销、控制端 `IRelayHttpClient` + `hosts remove` / `disconnect --host` 联调（离线直接清本地并提示）、双目标单测、跨进程 E2E 与指南/Skill 同步。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-2`，权威根 `<workspace>/dotrack-plugins`，主责 `产品`
- 阶段授权：源自频道 `<internal-id>` `messageSeq: 21, 23` 用户授权，先串行完成 `T01`，随后按写入目录隔离并行实施 `T02`（`Go中继开发`）与 `T03`（`开发`），主责完成合流跨进程 E2E 与 `-race` 集成验收

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | [docs/task/20261221-mirror-symmetric-unbind/T01-protocol-and-fixtures.md](../task/20261221-mirror-symmetric-unbind/T01-protocol-and-fixtures.md) | 无 | `SPEC.md` 扩展 + `fixtures/symmetric_unbind.json`（A01） |
| T02 | [docs/task/20261221-mirror-symmetric-unbind/T02-go-relay-self-revoke.md](../task/20261221-mirror-symmetric-unbind/T02-go-relay-self-revoke.md) | T01 审查接受 | Go 中继 `POST /v1/auth/revoke` + 控制帧盲透传 + `-race` 测试（A01, A02, A03） |
| T03 | [docs/task/20261221-mirror-symmetric-unbind/T03-dotnet-symmetric-unbind.md](../task/20261221-mirror-symmetric-unbind/T03-dotnet-symmetric-unbind.md) | T01 + T02 审查接受（可与 T02 并行开发单测，E2E 依赖 T02） | .NET 双端自撤销、离线直清本地、E2E 与文档/Skill 同步（A01–A05） |

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | `开发`（`<internal-id>`） | `alloc-unbind-t01-01` | `develop @ 3ac9bf4` 工作区交付（频道任务 `T6`） | 已审查接受；确定性 Ed25519 向量与 4 帧样本交叉验签通过 |
| T02 | accepted | `Go中继开发`（`<internal-id>`） | `alloc-unbind-t02-01` | `develop @ 3ac9bf4 + T6` 工作区交付（频道任务 `T9`） | 已审查接受；`go vet`、`go test` 与 Linux 容器 `go test -race` 6/6 全绿 |
| T03 | accepted | `开发`（`<internal-id>`） | `alloc-unbind-t03-01` | `develop @ 3ac9bf4 + T6` 工作区交付（频道任务 `T11`） | 已审查接受；主责增补跨进程伪造签名 `401` / 错配 `grantId` `403` E2E 断言并校正新测试文件 Git 索引小写目录名 |

- 集成顺序与责任：`T01 → (T02 || T03) → 主责跨进程 E2E 与 -race 整体验收`（已完成）。
- 分配历史：`alloc-unbind-t01-01`（`T6`，`done`）→ `alloc-unbind-t02-01`（`T9`，`done`）|| `alloc-unbind-t03-01`（`T11`，`done`）。

## Checks and review / 检查与审查记录

- **检查入口**：
  - `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)`
  - `dotnet build Dotrack.Plugins.sln -c Release && dotnet test Dotrack.Plugins.sln -c Release --no-build`
  - `python scripts/agent.py sync && python scripts/agent.py check`
- **当前状态**：`Accepted`，验收报告见 [docs/verification/20261221-mirror-symmetric-unbind.md](../verification/20261221-mirror-symmetric-unbind.md)。
