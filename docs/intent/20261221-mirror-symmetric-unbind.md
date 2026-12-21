# Intent / 意图：20261221-mirror-symmetric-unbind

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **场景与问题**：
  - 当前被控端与控制端的解除绑定是不对等的：
    - **被控端**执行 `dotrack mirror trust revoke <deviceId|grantId>` 或 `dotrack mirror disconnect --device <id> --revoke` 时，会原子撤销 `trusted-devices.json` 并经高优先级 `GRANT_REVOKED` 控制帧实时掐断中继与被控端全部活跃流，该控制端立即彻底失联（`device_revoked`）；
    - **控制端**执行 `dotrack mirror hosts remove <selector>` 或 `dotrack mirror disconnect --host <selector>` 时，仅删除本地 `paired-targets.json` 与 `ISecretStore` 令牌缓存，**被控端 `trusted-devices.json` 仍保留该控制端信任记录**。只要控制端私钥未被轮换，后续依然可以通过原始 `agentId` + `challenge-exchange` 重新连上被控机。
- **需求与评估目标**：
  - 用户提出：“控制端 / 被控端都要有对等的解除绑定能力，任意一方解除绑定，绑定凭据即失效不可再连”，需完成**协议可行性、失效语义与离线边界**评估并沉淀可执行方案。
- **核心概念澄清（接入码 vs 持久绑定）**：
  1. **一次性接入码（`dmj1_...` / `joinCode`）**：默认 `maxUses=1`，在 `mirror join` 成功瞬间即已被被控端原子扣减删除，本身不可复用；仅当被控端显式签发多用码（`--join-code-uses > 1`）时才会剩余次数，且多用码面向其他待接入设备。
  2. **配对后的持久绑定凭据（`grantId: grt_...` + 双方信任记录 + 短期 `mdt_` 令牌）**：这是“已配对后能持续免确认重连”的真正凭据。因此“任意一方解除绑定即不可再连”的核心对象是 **`grantId` 对应的信任授权**。

## Scope / 范围

- **本轮纳入（设计评估与实现范围）**：
  1. **新增控制端发起的在线自撤销协议（`mirror-v1` 扩展）**：
     - Go 中继新增轻量盲透传端点 `POST /v1/auth/revoke`（复用 `/v1/auth/*` 限流体系）与一对 `streamId=0` 高优先级控制帧 `GRANT_SELF_REVOKE (8)` / `GRANT_SELF_REVOKE_RESULT (9)`；
     - 控制端使用本机 Ed25519 私钥对域隔离规范原文（`dotrack-mirror-v1:self-revoke\n<agentId>\n<clientDeviceId>\n<grantId>\n<timestamp>`）签名发起自撤销；
     - 被控端校验时间戳窗口（`±300s`）、Ed25519 签名（对照 `trusted-devices.json` 中已信任的 `clientPublicKey`）及 `clientDeviceId`/`grantId` 归属一致后，执行与 `trust revoke` 完全等价的撤销落盘并回发 `GRANT_REVOKED` 即时中止在途流，随后返回确认结果；
     - 控制端收到成功回执后清理本地 `paired-targets.json`、`device-grant-token:<agentId>` 与匹配的 `defaultTarget`。
  2. **离线与不可达边界处理（已拍板：当前已经不可连，不加戏）**：
     - 中继保持零信任、不持久化业务授权状态；
     - 控制端执行 `mirror disconnect --host <selector>` 与 `mirror hosts remove <selector>` 时，先尝试在线通知被控机自撤销；若远端在线则同步撤销 `grantId` 并中止在途流；
     - 若远端当前离线、中继不可达或旧中继返回 `404`（当前本就不可连），**不做 fail-closed 阻断，不引入 `--local-only` 等多余参数**，直接干净移除控制端本地记录与令牌缓存，并打印一行简明提示（远端不可达仅清理本地；如后续远端上线仍需回收授权，可在被控端执行 `dotrack mirror trust revoke <grantId>`）。
  3. **被控端解绑后的控制端体验收口**：
     - 被控端执行 `trust revoke` / `disconnect --device --revoke` 后，控制端下次发起 `exec`/`push`/`pull`/`jobs` 收到 `device_revoked` 时，除清除本地缓存 `mdt_` 令牌外，明确提示“已被被控端解除绑定，可执行 `dotrack mirror hosts remove <alias>` 清理本地条目或用新 `dmj1_...` 重新配对”。
  4. **跨语言协议夹具、Go 中继、.NET 插件双目标单测与跨进程 E2E**。
- **本轮不包含**：
  - 不在中继侧持久化离线撤销队列或离线墓碑表（避免破坏中继“无业务状态、零信任哑管道”边界）；
  - 不改变多用 `dmj1_` 接入码（`--join-code-uses > 1`）面向其他未配对设备的默认语义（若被控端需要作废未用接入码，继续使用 `dotrack mirror up --clear-codes`）。

## Acceptance criteria / 验收标准

- A01：`protocol/mirror-v1/SPEC.md` 与新增夹具 `fixtures/symmetric_unbind.json` 定义清晰、无歧义，Go `go test -race` 与 .NET `net8.0`/`net10.0` 双向编解码与签名向量校验一致。
- A02：**控制端在线解绑闭环**：控制端对在线被控机执行 `mirror disconnect --host <alias>`（或 `mirror hosts remove <alias>`）后，被控端 `trusted-devices.json` 中对应 `grantId` 立即变为 `revoked=true`，该设备的活跃流与子进程树即时中止，控制端本地清册与令牌缓存同步清除；随后即使使用同一控制端 Ed25519 私钥与原 `agentId` 发起 `exec`/`challenge-exchange`，被控端严格拒绝（`device_revoked`），且旧 `dmj1_` 不可复用。
- A03：**伪造与重放防护**：篡改签名、使用非归属 `grantId`、或时间窗超出 `±300s` 的自撤销请求均被被控端拒绝（`invalid_device_signature` / `device_not_trusted`），无法借此撤销其他控制端设备的授权。
- A04：**离线/不可达场景简洁收口**：被控机离线、中继不可达或旧中继返回 `404` 时，控制端 `hosts remove` / `disconnect --host` 直接完成本地清册与令牌清理并返回 `0`（不阻断、不要求额外参数），输出一行提示说明远端未同步撤销及可选被控端补撤销命令。
- A05：**被控端解绑对等性**：被控端执行 `trust revoke` / `disconnect --device --revoke` 后，该控制端在线流即时中断、缓存令牌失效且不可再连；控制端侧报错清晰指明已被远端解除绑定。

## Workload and decomposition / 工作量与拆分

- **拆分理由**：本任务横跨跨语言线协议、Go 中继、.NET 控制端与被控端三层，且需同步升级线上 Go 中继才能启用在线自撤销，是典型的独立大任务。按仓库标准跨语言分层拆分为 3 个子任务：
  - `T01`：跨语言协议规范（`SPEC.md`）与确定性夹具（`fixtures/symmetric_unbind.json`）；
  - `T02`：Go 中继新增 `GRANT_SELF_REVOKE` / `GRANT_SELF_REVOKE_RESULT` 帧与 `POST /v1/auth/revoke` 限流盲透传及 `-race` 测试；
  - `T03`：.NET 插件控制端自撤销、被控端验签撤销、离线直接清本地收口、跨进程 E2E 与文档/Skill 更新。

## Questions and decisions / 未决问题与决定

- **已拍板（离线解绑策略，频道 `<internal-id>` `messageSeq: 21`）**：当前远端已经不可连，不加戏——不引入 `--local-only` 与离线报错阻断；控制端解绑时在线则同步远端自撤销，离线/不可达/旧中继 `404` 时直接清理本地记录并附一行简明说明即可。
- **部署协同**：上线在线自撤销能力需同步部署 Go 中继新版本到公网中继 `relay.example.com`；在旧中继未升级前，控制端遇到 `404` 会自然按不可达路径完成本地清理，零阻塞。

## Risks and review / 风险与审查记录

- **风险**：
  1. 自撤销请求虽带 `±300s` 时间戳窗口，但撤销本身是幂等单向操作（已撤销后重放只会返回已撤销，无安全放大风险）；仍须严格校验 `clientDeviceId` 与 `grantId` 归属，杜绝设备 A 撤销设备 B；
  2. 需要确保中继 `POST /v1/auth/revoke` 纳入现有 IP 速率限制（复用 `Broker` 限流器），防止未授权恶意请求消耗被控机验签 CPU。
- **审查与授权来源**：由 `用户` 在 Conflua 频道 `<internal-id>` `messageSeq: 19` 立项并在 `messageSeq: 21` 拍板离线边界并确认通过（`Accepted`）。
