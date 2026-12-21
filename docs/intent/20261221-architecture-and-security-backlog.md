# Intent / 意图：20261221-architecture-and-security-backlog

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **场景与目标**：
  - 将 2026-12-21 三视角评审中已达成共识但**暂不进入立即开发、或采用按需触发策略**的架构边界与安全演进事项，统一结构化沉淀在 SpecFlow 基线记录中，防止后续迭代丢失决策上下文或过早过度设计。
  - 同时明确“单点中继仅运行中连接占内存”的核验检查项，确保短中期单二进制中继长期常驻运行不发生隐性内存增长。

## Scope / 范围

本基线记录覆盖以下 4 项决策与按需规划边界：

1. **单点中继内存占用边界核验（低成本预防性审计，按需触发）**：
   - **决策**：保持轻量单二进制 Go 中继形态，不做重型分布式集群；确保**仅有运行中的活跃隧道/活跃流占用内存**，短期内单点扩展性不是瓶颈。
   - **已核查与待复核点**：
     - 已确认 `internal/pairing/broker.go` 通过 5 秒周期 `cleanupLoop` → `pruneLocked` 主动擦除（`wipe()`）并删除过期 `pairings` 及超过 1 分钟窗口的 IP 限流切片（`pairAttempts`、`authChallengeAttempts`、`authExchangeAttempts`、`jobControlAttempts`）；`internal/registry/session.go` 在隧道关闭时经 `failPending()` 清空挂起 RPC 与流表；
     - 后续中继升级或长稳压测时需顺带核验：`pruneAttemptMap` 对归零 IP key 是否彻底 `delete(attempts, ip)`（避免海量来源 IP 探测后 map key 残留），以及 `AgentStore`（`agents.json`）仅保留有限元数据而不缓存活跃连接对象。
2. **高频短命令建连开销与同网段大文件绕中继瓶颈（按需规划，明确触发条件）**：
   - **决策**：采纳“按需规划、不过早复杂化”原则，维持现有 `/exec/v1` 单次建连与全中继盲透传的简洁架构；
   - **触发条件与备选演进方向**：
     - **控制端短生命周期连接复用**：当 AI Agent 或批处理脚本出现持续高频短命令调用（如单主机连续 `> 20 次/分钟` 且单次建连 RTT 成为明显瓶颈）时，在控制端引入可选本地复用连接/多路复用通道，减少重复 TLS/WSS 与 X25519 握手；
     - **同网段直连数据面加速（LAN Direct）**：当出现内网同网段大文件传输（持续 `> 100 MiB/s` 或跨公网中继带宽费用/延迟不可接受）时，在不改变现有中继控制面、Ed25519 身份与 E2EE 体系的前提下，按需评估可选直连数据面探测与自动回落中继。
3. **默认自动注册（TOFU）与被控端白名单预设（延后规划）**：
   - **决策**：白名单的合理默认集因业务主机与运维场景差异极大，强行制定易造成误拦截或虚假安全感，因此**默认 `--auto-register=true` 与被控端白名单预设（如 `--policy-preset readonly`）均延后至真实业务场景沉淀后再专项规划**；当前继续由有严格限制需求的宿主机通过现有 `--policy-file` / `--allow` / `--allow-cwd` / `--no-shell` 与中继 `--auto-register=false` 手工配置。
4. **分发通道与早期兼容策略（明确不纳入范围）**：
   - **决策**：产品当前处于开发早期，默认以绿色便携包分发，**不做**旧包名（`dotrack-mirror-plugin`）或 `PATH` 多版本冲突的自动探测与历史兼容兜底，保持底座与插件代码极简。

## Acceptance criteria / 验收标准

- A01：所有已确认延后或按需触发的架构/安全项均清晰记录“现状、决策依据、触发阈值与未来进入 Plan 的前提”，避免团队重复争论或提前过度工程化。
- A02：当任一触发条件满足（或中继长稳压测前），可直接基于本基线拆分独立的 `<yyyymmdd>-<feature>` Intent 与 Plan。

## Workload and decomposition / 工作量与拆分

- 本记录为架构决策与待办基线（Intent Only），**当前阶段不创建 Plan 与子任务**；各子项达到触发条件后按独立 SpecFlow 变更立项。

## Questions and decisions / 未决问题与决定

- 全部 4 项边界均已在 Conflua 频道 `<internal-id>` `messageSeq: 19` 由 `用户` 明确拍板：
  - 单点中继：聚焦确保仅运行中连接占内存，暂不分布式化；
  - 短命令建连与大文件绕中继：按需规划；
  - 默认注册与白名单：延后规划；
  - 打包分发为主，早期不加 `PATH`/旧包兼容兜底。

## Risks and review / 风险与审查记录

- **风险**：公网共享中继维持 `--auto-register=true` 期间，需通过常规运维观测 `/healthz` 的 `onlineAgents` 与 `agents.json` 规模，若发现异常注册洪泛则提前触发中继注册限流与过期清理专项。
- **审查与授权来源**：源自 Conflua 频道 `<internal-id>` `messageSeq: 19`（`用户`），当前状态 `Draft`。
