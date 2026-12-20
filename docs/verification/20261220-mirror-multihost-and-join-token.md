# Verification / 验收：20261220-mirror-multihost-and-join-token

最后修改时间: 2026-12-20 12:32:00

## Scope and baseline / 验收范围与基线

- **总意图**：[docs/intent/20261220-mirror-multihost-and-join-token.md](../intent/20261220-mirror-multihost-and-join-token.md)（`Accepted`）
- **总计划**：[docs/plan/20261220-mirror-multihost-and-join-token.md](../plan/20261220-mirror-multihost-and-join-token.md)（`rev1`）
- **基线版本**：`<workspace>/dotrack-plugins` `develop` @ `149c15e`（第 1 期完成后），`<workspace>/dotrack` `develop` @ `b97b038`
- **阶段交付任务**：
  - `T01`（频道 `T54` / `P2-T01-1`，`插件开发`）：`dmj1_` 编解码、配置优先级修复、一控多多机清单与别名路由（`hosts`/`use`/`-t <alias>`/`cp <alias>:`）、极简 `up`/`join`、UI-Ready 控制面（`runtime-state.json`、`--events-json`、`IAgentControlPlane`/`IClientControlPlane`、`status`/`disconnect`）与双目标单测
  - `T02`（频道 `T55` / `P2-T02-1`，`Go中继开发`）：Go `protocol/v1/join_token.go` 与 `TestSharedJoinTokenFixtureContract` 跨语言夹具契约测试（零新增依赖、不改变线上 `v0.1.0` 中继运行时行为）
  - `T03`（频道 `T56` / `P2-T03-1`，`产品` Lead）：Diff 与静态红线审查、新增并跑通真实跨进程「一控二（双中继 + 双 Agent + 单 Client）」E2E 实测与验收报告

## Acceptance matrix / 验收标准核对（A01–A04）

| 编号 | 验收标准 | 结果 | 真实核验证据 |
| --- | --- | --- | --- |
| `A01` | `protocol/mirror-v1/SPEC.md` §13 与 `fixtures/join_token.json` 在 Go 与 .NET 双向逐项通过；带指纹 `f` 的 `dmj1_` 在配对返回指纹不匹配时 fail-closed 返回 `agent_identity_mismatch` | **PASS** | Go `go vet ./...` PASS、Windows `go test -count=1 ./...` 6/6 PASS、Docker `golang:1.25` `go test -race -count=1 ./...` 6/6 PASS（0 race，`TestSharedJoinTokenFixtureContract` 9/9 PASS）；.NET `ProtocolFixtureContractTests` 逐字节通过全部常量、2 条有效与 7 条无效样本；`MultihostJoinTokenControlPlaneTests` 验证指纹不匹配返回 `agent_identity_mismatch`（exit `255`）且不写入 `paired-targets.json` |
| `A02` | 被控机 `dotrack mirror up` 单命令上线并输出 `dmj1_...`（15 分钟 TTL）；前台经 `ICommandStreams.StandardInput` 支持 `i`/`s`/`q`；本机已有活跃 Agent 时再次 `up` 智能复用不抢占隧道；控制机 `dotrack mirror join <dmj1_...> --as <alias>` 一步配对并 `PING` | **PASS** | 双目标单测（`net8.0` 129/129 + `net10.0` 129/129 PASS）验证前台 `i`/`s`/`q` 热键、EOF 静默退出不中断隧道、stdin `-` / `DOTRACK_MIRROR_JOIN_TOKEN`；真实跨进程 E2E `MirrorMultihostAndJoinTokenE2ETests`（`net8.0` & `net10.0` 双过）验证 `up` 上线产出 `dmj1_...`、二次 `up --output json` 返回 `alreadyRunning: true` 且 `generation == 1` 不抢占隧道、`join --as win/linux` 零审批完成配对与 `PING` |
| `A03` | 一控多多机（1 Client → 2 Agents 跨 2 套中继）全链路通畅；配置优先级为 CLI > 环境变量 > 目标主机 > Profile > 宿主 `IConfiguration`（含 `BundledDefault`），零误报 `config_shadowed` | **PASS** | `MirrorMultihostAndJoinTokenE2ETests` 在客户端预埋干扰性宿主配置 `mirror:relayUrl=http://127.0.0.1:9` 后，仍零 `config_shadowed` 完成双中继双机 `join`、`hosts --probe`（2/2 online）、无 `-r` 默认路由至 `linux`（Relay 2）、`-t win` 与 `cp <local> win:from-client.txt` 自动路由至 `win`（Relay 1）、`mirror use win` 切换默认、`hosts rename win win-prod` 后 `-t win-prod` 执行全通过 |
| `A04` | `runtime-state.json`（零机密）实时反映隧道与活跃会话；`--events-json` 输出 `schemaVersion: 1` NDJSON；`mirror status` 与 `mirror disconnect`（`--stream`/`--device [--revoke]`/`--agent`/`--host`）经控制面工作；旧命令兼容；静态红线 0 命中 | **PASS** | E2E 实测 `--events-json` 输出 `schemaVersion: 1, event: "tunnel_connected"`、`runtime-state.json` 实时包含活跃 `exec` `streamId` 且不含任何私钥/令牌、`mirror status --output json` 返回 `schemaVersion: 1`、`disconnect --stream <id>` 精准中断长耗时命令且保留设备信任（后续命令仍通过）、`disconnect --agent` 优雅停机并落盘 `state: "stopped"`、`disconnect --host linux` 清理主机清单；既往 `MirrorJoinCodeE2ETests` 与 `MirrorOneLineOnboardingE2ETests` 双目标全绿；静态扫描 `Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)` **0 命中**，`go.mod`/`.csproj`/`Directory.Packages.props` **0 变更** |

## Verdict / 结论

- **验收结论**：**通过（Accepted）**，`A01`–`A04` 全部满足，批准按第 2 期独立批次提交 `<workspace>/dotrack-plugins`，并立即推进第 3 期（`20261220-mirror-service-and-shortcuts`）。
