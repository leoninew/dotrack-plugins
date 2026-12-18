# Plan: 一次性接入码免审批配对（`mirror-join-code`）

- 状态：Done
- 对应意图：[20261218-mirror-join-code.md](../intent/20261218-mirror-join-code.md)

## 任务拆分与并行安排

| 任务 | 负责人 | 依赖 | 写边界 | 验收标准 |
| --- | --- | --- | --- | --- |
| `T01` 协议规范与跨语言夹具 | 主责（Lead） | 无 | `protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/join_code.json`、`docs/{intent,plan,task}/20261218-mirror-join-code*` | 确定性 HMAC-SHA256 夹具落地且 Go / .NET 可直接复用 |
| `T02` Go 中继 `joinProof` 盲透传与契约测试 | Go中继开发 | `T01` | `relays/mirror-relay/**`、`docs/task/20261218-mirror-join-code/T02-*.md` | 零新增第三方依赖；`join_code.json` 全量契约测试通过；`POST /v1/pairings` 校验并盲透传 `joinProof` 且零日志泄露；`go vet` + `go test -race` 全绿 |
| `T03` .NET 接入码存储、自动审批、`invite` 与 `--join-code` | 插件开发 | `T01` | `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**`、`docs/task/20261218-mirror-join-code/T03-*.md` | `join_code.json` 契约全绿；`JoinCodeStore` 跨进程锁+原子写+`0600`+防爆破销毁；`setup agent --start` 默认出码；`mirror invite`、`setup client`/`pair --join-code` 完备；双目标 `net8.0`/`net10.0` 全绿打包 |
| `T04` 跨进程 E2E、文档同步与最终验收 | 主责（Lead） | `T02`、`T03` | `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/mirror-usage.md`、`docs/verification/20261218-mirror-join-code.md` | 真实 Go 中继 + `DotRack.Host` 跨进程 E2E 覆盖正常免审批配对+E2EE 执行、用后即废、错码快速拒绝及 `invite`；双目标全量单测+E2E+Go `-race` 全绿 |

## 安全与架构红线

- 中继严禁记录、持久化或解析 `joinProof` 明文，仅做 `<= 128` 长度校验并透传至 `PAIR_REQUEST (10)`；
- `joinProof` 严格使用常量时间比对，绑定 `agentId`、`clientDeviceId`、`clientPublicKey` 与 `clientProofIssuedAt`（±300s 窗口）；
- 接入码默认 5 分钟过期、单次消费即删除、累计 5 次失败自动锁定销毁；
- .NET 插件严禁静态 `Console.`、`BuildServiceProvider` 或宿主内部包引用；不写反向断言测试不存在的业务。
