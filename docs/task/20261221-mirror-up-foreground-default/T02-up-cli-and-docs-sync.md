# Task / 子任务 T02：up-cli-and-docs-sync

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：[docs/intent/20261221-mirror-up-foreground-default.md](../../intent/20261221-mirror-up-foreground-default.md)、[docs/plan/20261221-mirror-up-foreground-default.md](../../plan/20261221-mirror-up-foreground-default.md)，任务 `T02`，方案修订 `rev-1`。
- 交付与验收：重构 `mirror up` 默认前台与 `-b|--background` 参数契约、同步服务启动器参数、补齐 E2E 与全套文档/Skill，对应 `A01`、`A02`、`A03`、`A05`。
- 工作范围与直接依赖：
  - 可写文件：`plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpCommand.cs`、`Commands/MirrorStatusAndDisconnectCommands.cs`、`Commands/MirrorServiceCommands.cs`、`Service/AgentServiceManager.cs`（启动器参数同步）、`tests/**`、`README.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/**`；
  - 直接依赖：依赖 `T01` 审查接受后的运行态与后台降级接口。
- 技术方案与检查：
  1. 移除 `MirrorUpCommand` 的 `-f|--foreground`，新增 `-b|--background`（默认 `false`），默认进入前台隧道循环与 `i`/`s`/`q` 热键；
  2. 调整参数互斥校验（`--background` 与 `--events-json`/`--list-codes`/`--clear-codes` 互斥；`--list-codes` 与 `--clear-codes` 互斥）；
  3. 传 `--background` 时先走系统用户级服务，若 Linux 无 `systemd`/D-Bus 则自动调用 `T01` 降级启动并输出 `hostingMode: detached` 与停机提示；
  4. 同步 `AgentServiceManager.BuildAgentArguments`（移除内嵌 `--foreground`），更新 `mirror status`/`mirror service status` 文本与 JSON 输出；
  5. 更新单元测试、跨进程 E2E 测试、仓库 README/指南与 `dotrack-mirror` skill，并运行 `dotnet test Dotrack.Plugins.sln -c Release` 与 `python scripts/agent.py sync && python scripts/agent.py check`。

## Handoff and reception / 交接与接收

- 分配与授权：频道任务 `T8`（`<internal-id>` / `alloc-up-t02-01`），由主责 `产品` 在 `messageSeq: 28` 派发（依赖 `T5` 已验收 `done`）。
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`，分支 `develop`（基于 `bdc60ae` + 已验收 `T5` 工作区）。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：`开发`（`<internal-id>`）已接收并置为 `in_progress`。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部编码、单测、E2E、文档与 `dotrack-mirror` skill 同步，无阻塞；未触碰 `docs/task/20261221-bundle-size-reduction/`，未执行 `git commit` / `git push`。
- 交付：
  1. `plugins/Dotrack.Plugin.Mirror/Commands/MirrorUpCommand.cs`：移除 `-f|--foreground`，新增 `-b|--background`（默认 `false`），默认进入前台隧道循环与 `i`/`s`/`q` 热键；保留 `IsAgentAlive` 智能复用分支（JSON 补充 `hostingMode`）；更新互斥校验（`--background`、`--list-codes`、`--clear-codes` 彼此互斥，`--events-json` 仅限默认前台且与前三者互斥）；`--background` 模式下文本与 JSON 输出均准确呈现 `hostingMode`、`fallbackUsed`、`pid`、`logFilePath` 及降级停机提示 `dotrack mirror disconnect --agent`；失败提示更新为 `dotrack mirror up`（默认前台）。
  2. `plugins/Dotrack.Plugin.Mirror/Service/AgentServiceManager.cs` & `AgentServiceModels.cs`：`BuildAgentArguments` 移除 `--foreground`；Windows `.cmd`、Linux `.service`、macOS `.plist` 原生服务启动器均注入 `DOTRACK_MIRROR_HOSTING_MODE=service`；将 `StartDetachedProcessDefaultAsync` 的 `launchScript` 改为显式纯 LF 常量 `DetachedLaunchScript`（修复 Windows CRLF 检出隐患）。
  3. `plugins/Dotrack.Plugin.Mirror/Commands/MirrorStatusAndDisconnectCommands.cs` & `MirrorServiceCommands.cs`：在文本与 JSON 输出中暴露 `hostingMode`。
  4. 清理 3 处遗留 `'dotrack mirror pair'` 提示为 `'dotrack mirror join <dmj1_...>'`：`Commands/MirrorDeviceCommands.cs:223`、`Exec/MirrorExecRunner.cs:284`、`Transfer/MirrorFileTransferRunner.cs:2451`。
  5. 测试更新：`JoinCodeAndInviteTests.cs`、`MultihostJoinTokenControlPlaneTests.cs`、`ServiceAndShortcutsTests.cs`（含 `DetachedLaunchScript` 无 `\r` 断言与 `MirrorUpCommand` `detached` 降级输出用例）、`SetupAndProfileSettingsTests.cs`、`Stage4UnifiedIdentityTests.cs` 及全部 8 份跨进程 E2E 测试文件移除 `--foreground` 切为默认前台。
  6. 文档与 Skill 同步：`README.md`、`plugins/Dotrack.Plugin.Mirror/README.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`（`17,400` 字节 ≤ `24,000`）与 `references/reference.md`。
- 版本和证据：基线 `develop`（`bdc60ae` + `T5`），工作区未提交交付。
- 检查和验收：
  - `dotnet build Dotrack.Plugins.sln -c Release`：`Build succeeded. 0 Warning(s), 0 Error(s)`（`20.26s`）
  - `dotnet test Dotrack.Plugins.sln -c Release --no-build`：
    - `Dotrack.Plugin.Mirror.E2E.Tests (net8.0)`：**17/17 PASS**（`3m 22s`）
    - `Dotrack.Plugin.Mirror.E2E.Tests (net10.0)`：**17/17 PASS**（`3m 36s`）
    - `Dotrack.Plugin.Mirror.Tests (net10.0)`：**138/138 PASS**（`28s`）
    - `Dotrack.Plugin.Mirror.Tests (net8.0)`：**137/138**（未触及的 `TrustedDeviceStore_ConcurrentAtomicReadsAndWrites_DoNotThrowSharingViolationOrCorruptJson` 在 Windows `.lock` 文件并发重试耗尽时抖动；单独复跑 `--filter` 为 **1/1 PASS**，1s）
  - `python scripts/agent.py sync && python scripts/agent.py check`：**PASS**（`all derived manifests are up to date`，`SKILL.md` = `17,400` bytes）
- 风险与未完成项：`AtomicJsonFileStore.ExecuteWithFileLock` 在 Windows 高负载并发测试下存在偶发重试耗尽（预存问题，未在本任务修改）；真实 Linux 无 `systemd` 容器 `SIGHUP` 存活态留待主责集成终验按需补测。
