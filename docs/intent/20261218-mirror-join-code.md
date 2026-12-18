# Intent: 一次性接入码免审批配对（`mirror-join-code`）

- 状态：Approved（用户已于 `messageSeq: 138` 确认按方案 B 推进）
- 日期：2026-12-18

## 背景与目标

当前首次配对需在控制机发起 `setup client` 后，再到被控机另开终端执行 `dotrack mirror trust approve <6位码>`，在单人跨两台机器快速拉通时多出一步人工确认。

本阶段引入**被控机一次性接入码（`--join-code`）**：
1. 被控机执行 `dotrack mirror setup agent --start` 时默认生成一个 5 分钟有效、单次使用的短接入码（如 `K7M9-P2XQ`），直接打印可一键复制的控制机完整命令（`--no-join-code` 可关闭）；
2. 新增 `dotrack mirror invite` 命令，随时为运行中或未启动的被控机签发新的一次性接入码（支持 `--ttl`、`--uses`、`--list`、`--clear`）；
3. 控制机执行 `dotrack mirror setup client -r <url> -t <agentId> --join-code <code|->` 或 `dotrack mirror pair ... --join-code <code|->` 时，以 `HMAC-SHA256` 绑定自身 Ed25519 公钥提交 `joinProof`（中继全程看不到明文码、无法篡改公钥）；被控机本地验签通过即刻自动批准并销毁接入码，完成公钥钉扎与端到端 `PING`，全程 **0 次二次审批**；
4. 原有 6 位确认码 + `dotrack mirror trust approve` 人工审批流程 100% 保留。

## 非目标

- 不改动现有 6 位确认码人工审批与在线/离线撤销逻辑；
- 不实现交互式前台 TTY `y/n` 审批（用户明确选择方案 B）；
- 不在中继持久化或打印任何明文接入码或 `joinProof`。
