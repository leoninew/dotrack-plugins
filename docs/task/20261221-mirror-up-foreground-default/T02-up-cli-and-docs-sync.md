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

- 分配与授权：尚未分配（`Draft`）。
- 工作区、基线和前置版本：待 `T01` 验收后登记。
- 回报位置与渠道：写入本文件“进展与交付”并回报 Conflua 频道 `<internal-id>` 主责 `产品`。
- 接收记录：待接收。

## Progress and submission / 进展与交付

- 进展与阻塞：等待 `T01`。
- 交付：待交付。
- 版本和证据：待记录。
- 检查和验收：待执行。
- 风险与未完成项：需核对所有已有单元测试与 E2E 中调用 `mirror up -f` / `mirror up --foreground` 的用例并同步切换为默认前台或 `--background`。
