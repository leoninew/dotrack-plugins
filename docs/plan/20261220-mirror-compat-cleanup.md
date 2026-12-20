# Plan / 计划：20261220-mirror-compat-cleanup

最后修改时间: 2026-12-20 13:35:00

## Review status / 审查状态

Accepted

## Strategy / 实施方案

本次清理仅涉及 `<workspace>/dotrack-plugins` 单仓，不触碰 `../dotrack` 与 `relays/dotrack-plugin-mirror-relay/**`，拆分为 3 个严格边界隔离的任务（`T01` 与 `T02` 并行，`T03` 合流审查、E2E 迁移、便携包双端验收与独立提交）：

### 1. 收口后的最终 CLI 命令树

保留的顶层 `dotrack mirror`（别名 `dotrack m`）子命令：

| 分类 | 命令 | 职责 |
|---|---|---|
| 日常核心 | `up` | 被控机唯一入口：默认后台启动（或复用运行中实例）+ 签发 15m `dmj1_...` 令牌；`-f\|--foreground` 前台运行（含 `i`/`s`/`q` 热键、`--events-json`）；`--no-join-code` 跳过出码；`--list-codes` / `--clear-codes` 管理有效接入码 |
| 日常核心 | `join <dmj1_...\|->` | 控制机唯一配对入口：校验 `dmj1_...` 自包含口令与指纹、自动完成 Ed25519 信任签发与公钥钉扎、可选 `--as`/`--tag`/`--no-default` |
| 日常核心 | `hosts`（`ls`） / `hosts rename` / `hosts remove`（`rm`） / `use` | 一控多多机清单管理、在线探测、重命名、移除与切换默认目标 |
| 日常核心 | `exec`（`x`） / `cp` / `push` / `pull` / `ping` | 远程命令执行（默认 E2EE + Ed25519）、文件/目录流式传输与探活 |
| 控制面与服务 | `status` / `disconnect` / `service <install\|uninstall\|start\|stop\|status\|logs>` / `shortcut <install\|uninstall\|status>` | UI-Ready 运行态查询、双向断开、用户级后台服务管理与 `dm` 快捷垫片 |
| 高级与运维 | `trust <list\|revoke>` / `device <init\|show\|rotate>` / `auth <set\|show\|clear>`（仅 `relay-api-token`） / `alias` / `run` / `jobs` / `capabilities`（`caps`） / `targets` / `relay` | 信任管理、Ed25519 密钥轮换、中继管理 Bearer 凭据、命令别名、后台作业、能力探测与本地中继管理 |

彻底移除的旧命令与旧脚本：
- `setup`（别名 `init`、`setup agent`、`setup client`）
- `invite`
- `agent`
- `pair`
- `trust pending` / `trust approve` / `trust reject`
- `scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}`

### 2. 线缆协议兼容性红线

- **保留线缆 DTO**：`Protocol/MirrorPayloads.cs`（含 `ExecOpenPayload.CallerToken`、`FileOpenPayload.CallerToken`、`JobControlRequestPayload.CallerToken`、`PairRequestPayload`、`PairDecisionPayload`）与 `Protocol/MirrorErrorCodes.cs` 保持完整，使 `ProtocolFixtureContractTests` 全部 8 份共享夹具（`protocol/mirror-v1/fixtures/*.json`）与线上 `v0.1.0` Go 中继 100% 兼容。
- **彻底剥离运行态双轨**：运行态（`RemoteProcessExecutor`、`AgentFileTransferHandler`、`MirrorAgentRunner`、`MirrorExecRunner`、`MirrorFileTransferRunner`、`DeviceAuthService`、`TrustedDeviceStore`、`MirrorPairingService`、`MirrorSettings`、`MirrorProfileSettings`、`CommandAliasRecord`、`MirrorSecretKeys`、`MirrorCredentialResolver` 及所有 CLI 命令）仅保留单一 Ed25519 设备鉴权与 `joinProof` 校验路径。

### 3. `mirror up` 行为与后台启动器闭环

- **`mirror up` 标志交互规则**：
  1. `--list-codes`：仅列出当前未过期接入码元数据（零明文），返回 `0`（JSON 含 `schemaVersion: 1, count, codes[]`），不启动/不修改后台服务。
  2. `--clear-codes`：清空全部有效接入码，返回 `0`（JSON 含 `schemaVersion: 1, clearedCount`），不启动/不修改后台服务。
  3. `--list-codes`、`--clear-codes`、`-f|--foreground` 彼此互斥；`--events-json` 仅在 `-f|--foreground` 生效（未传 `-f` 时报 usage error 退出 `2`）。
  4. **默认（后台模式）**：若目标 `agentId` 已存活（`AgentRuntimeStateStore.IsAgentAlive`），直接复用隧道并按需签发新 `dmj1_...`（`alreadyRunning: true`）后退出 `0`；否则初始化身份、写 Profile、探活（除非 `--skip-probe`）、按需签发 `dmj1_...`（除非 `--no-join-code`），调用 `AgentServiceManager.InstallAsync(..., StartImmediately = true)` 启动用户级后台服务并打印日志路径与配对命令后退出 `0`（若宿主机无用户级服务管理器导致安装/启动失败，错误信息附加 `Tip: run 'dotrack mirror up --foreground' (or '-f') ...` 提示）。
  5. **`-f|--foreground`（前台模式）**：若已存活同样智能复用不抢占；否则前台运行隧道（含 stdin `i`/`s`/`q` 热键与可选 `--events-json`）。
  6. **`AgentServiceManager.BuildAgentArguments`**：生成 `--profile <profile> mirror up --foreground --no-join-code --skip-probe [--relay ...] [--agent-id ...] [--workdir ...] [--policy-file ...] [--require-e2ee] [--no-shell] [--allow-cleartext-fallback] [--allow ...] [--deny ...] [--allow-cwd ...] [--allow-env ...] [--tag ...] [--expose ...]`，确保重启/开机自启绝不递归装服务也不自动生成多余配对码。

## Task breakdown / 任务拆分

| 任务 | 负责人 | 依赖 | 可写边界 | 核心产出 |
|---|---|---|---|---|
| `T01` | `插件开发`（`<internal-id>`） | 无 | `plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**`、`docs/task/20261220-mirror-compat-cleanup/T01-*.md` | 完成全量代码/命令/兼容构造清理、`mirror up` 默认后台+`-f`+`--list-codes`/`--clear-codes`、纯 `joinProof` 与纯 Ed25519 鉴权、`plugins/Dotrack.Plugin.Mirror/README.md` 更新及双目标全量单测与打包验证 |
| `T02` | `底座开发`（`<internal-id>`） | 无 | 删除 `scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}`，更新 `README.md`、`docs/guides/mirror-usage.md`、`AGENTS.md`、`docs/task/20261220-mirror-compat-cleanup/T02-*.md` | 删除 4 份历史脚本并同步更新仓库文档与使用手册，零残留旧命令与旧脚本引用 |
| `T03` | `产品`（`<internal-id>`） | `T01`、`T02` | `tests/Dotrack.Plugin.Mirror.E2E.Tests/**`、`docs/verification/20261220-mirror-compat-cleanup.md`、`docs/task/20261220-mirror-compat-cleanup/T03-*.md`、`README.md`（验收导航补充） | 合流 Diff 审查与红线扫描、迁移并跑通双目标跨进程 E2E、重打 `win-x64`/`linux-x64` 绿色便携包经本地 `python -m http.server` 完成双端终验、出具验收报告并本地独立提交 |

## Verification & Rollback / 验证与回滚

- **验证门禁**：双目标零警告构建 + `Dotrack.Plugin.Mirror.Tests` 全绿 + `Dotrack.Plugin.Mirror.E2E.Tests` 双目标全绿 + `go test ./...`（确认零回归）+ `scripts/pack-plugins.sh` + `scripts/build-bundle.sh --rid win-x64,linux-x64` + Windows & Docker 裸 Linux HTTP 便携包实测。
- **回滚策略**：独立本地 Git 提交，不改动线缆协议、不改动 Go 中继、不改动 `../dotrack` 底座；如发现异常可直接 `git revert` 该次提交。
