# Intent / 意图：20261220-mirror-multihost-and-join-token

最后修改时间: 2026-12-20 12:12:00

## Review status / 审查状态

Accepted

## Goal / 目标

在完整保留既有 Ed25519 密钥认证、`ISecretStore` 机密存储、一次性 HMAC-SHA256 接入码、E2EE 加密与线上 `v0.1.0` Go 中继 100% 兼容的前提下，大幅简化日常配对与一控多操作体验，并为未来桌面/托盘/Web 可视化界面预留清晰的服务层与双向控制面契约（本期不构建 UI）：

1. **极简双向接入（消除 `up` 与 `invite` 重叠）**：
   - 被控端日常只需一条 `dotrack mirror up`：自动复用 `defaults/config.json` 中继地址与主机名初始化身份、启动隧道并打印自包含一次性接入令牌 `dmj1_...`（默认 15 分钟有效）；前台支持 `i`+Enter 在不断连状态下热签发新令牌、`s`+Enter 查看状态、`q`+Enter 安全停止；若本机已有同 `agentId` 的活跃 Agent 正在运行，再次执行 `dotrack mirror up` 智能直接签发新 `dmj1_...` 令牌而不抢占隧道；保留 `dotrack mirror invite` 作为二级运维命令（`--list`/`--clear`/`--uses`）；
   - 控制端只需粘贴一条 `dotrack mirror join <dmj1_...> [--as <alias>]`：本地解析中继地址、目标 `agentId`、一次性接入码与可选被控端指纹钉扎，自动完成配对、信任存储与端到端 `PING` 验证。
2. **一控多多机管理（1 台控制机管理 N 台被控机，支持跨不同中继）**：
   - 升级 `<DataDir>/mirror/paired-targets.json` 为一等主机清单（兼容旧字段，新增 `alias`、`tags`、`lastUsedAt` 及逐主机独立 `relayUrl`）；
   - 新增 `dotrack mirror hosts`（别名 `ls`，支持 `--probe` 并发探测在线与 RTT、`*` 标记当前默认主机）、`dotrack mirror hosts rename`、`dotrack mirror hosts remove`、`dotrack mirror use <alias|agentId>`；
   - `exec`/`push`/`pull`/`cp`/`ping`/`capabilities`/`jobs`/`run` 全面支持 `-t <alias>` 与 `cp <alias>:<path>` 自动按目标主机独立 `relayUrl` 路由；
   - 修复配置优先级为 **CLI 参数 > 环境变量 > 目标主机记录 > 插件 Profile > 宿主 `IConfiguration`（含 `BundledDefault`）> 内置默认**，彻底消除 `config_shadowed` 冲突。
3. **面向未来可视化的无 UI 契约预留（可连接设备、当前连接、连接与断开操作）**：
   - 全部新增管理/状态 JSON 输出统一携带 `"schemaVersion": 1`；
   - `mirror up`/`mirror agent` 支持 `--events-json` 输出 NDJSON 生命周期事件至 `stderr`，并持续原子更新无任何机密的只读状态文件 `<DataDir>/mirror/runtime-state.json`（含隧道状态与 `activeSessions[]`）；
   - 在插件内部抽离与 CLI 渲染解耦的 `IAgentControlPlane` / `IClientControlPlane`，同时覆盖**连接**与**断开**（按 `streamId` 断开单条会话、按设备断开全部活跃会话及可选撤销信任、优雅停止 Agent 隧道、控制端移除/解绑主机），并暴露 `dotrack mirror status` 与 `dotrack mirror disconnect` 命令供 CLI 与未来 UI 共用。

## Acceptance criteria / 验收标准

- **`A01`（`dmj1_` 跨语言令牌契约与指纹防 MITM）**：`protocol/mirror-v1/SPEC.md` §13 与 `fixtures/join_token.json` 在 `go test` 与 `dotnet test` 中双向逐项通过；带 `f` 指纹字段的 `dmj1_` 在配对返回指纹不匹配时失败关闭（`agent_identity_mismatch`）。
- **`A02`（极简 `up`/`join` 与智能防抢占）**：被控机仅执行 `dotrack mirror up`（无需手动 `-r`）即可基于 `BundledDefault` 上线并输出 `dmj1_...`；前台 `i`+Enter 在不断连下签发新码；本机已有活跃 Agent 时再次 `dotrack mirror up` 不抢占隧道而是直接出新码；控制机执行 `dotrack mirror join <dmj1_...> --as <alias>` 一步完成配对、钉扎与 `PING` 验证。
- **`A03`（一控多多机与配置优先级）**：1 台控制机配对 2 台被控机（`win`、`linux`，可跨不同中继），`mirror hosts [--probe]`、`mirror use`、`mirror hosts rename/remove`、`-t <alias>`、`cp <alias>:<path>` 全链路通畅；Profile / 目标主机 `relayUrl` 优先于 `BundledDefault` 与历史宿主 `config.json`（零误报 `config_shadowed`），环境变量 `DOTRACK_MIRROR__*` 仍高于 Profile。
- **`A04`（可视化控制面预留与双向断开）**：`runtime-state.json`（零机密）实时反映隧道与活跃会话；`--events-json` 输出完整 NDJSON 生命周期事件；`mirror status` 与 `mirror disconnect`（`--stream` / `--device [--revoke]` / `--agent` / `--host`）全经控制面执行并产出 `"schemaVersion": 1` JSON；旧命令（`setup`、`agent`、`pair`、`invite`、`exec`、`cp`）100% 向后兼容；零静态 `Console.`、零 `BuildServiceProvider()`、零新增第三方 NuGet 依赖。

## Non-goals / 非目标

- 不修改线上 `v0.1.0` Go 中继运行时协议行为（Go 侧仅新增纯协议层 `join_token.json` 契约校验）。
- 不在本期构建桌面 GUI、系统托盘或 Web 面板。
- 不在本期实现系统后台常驻服务与 `dm` 快捷垫片（归第 3 期）。

## References / 相关背景

- 频道授权：`<internal-id>` `messageSeq: 245, 249, 251, 252, 255, 258`
- 前置第 1 期验收与提交：`dotrack @ b97b038`、`dotrack-plugins @ 149c15e`、[docs/verification/20261220-dotrack-portable-bundle.md](../verification/20261220-dotrack-portable-bundle.md)
