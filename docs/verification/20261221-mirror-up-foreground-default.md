# Verification / 验证：20261221-mirror-up-foreground-default

最后修改时间: 2026-12-21 16:17:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- 意图与计划：[docs/intent/20261221-mirror-up-foreground-default.md](../intent/20261221-mirror-up-foreground-default.md)、[docs/plan/20261221-mirror-up-foreground-default.md](../plan/20261221-mirror-up-foreground-default.md)
- 频道任务与串行集成：
  - `T5 [up/T01]`（`<internal-id>` / `alloc-up-t01-01`，执行者 `开发`）：扩展 `ControlPlaneModels.cs`、`AgentRuntimeStateStore.cs`、`MirrorAgentRunner.cs`、`AgentServiceModels.cs`、`AgentServiceManager.cs` 及对应单测；主责审查接受并指出 `DetachedLaunchScript` 需防止 Windows CRLF 打包进 Linux DLL。
  - `T8 [up/T02]`（`<internal-id>` / `alloc-up-t02-01`，执行者 `开发`）：在 `T5` 基线上重构 `MirrorUpCommand.cs`（默认前台、移除 `-f|--foreground`、新增 `-b|--background` 与互斥校验）、同步三平台服务启动器（去除 `--foreground` 并注入 `DOTRACK_MIRROR_HOSTING_MODE=service`）、将 `DetachedLaunchScript` 固定为纯 LF 常量并补单测、在 `status`/`service status` 暴露 `hostingMode`、顺手清理 3 处运行期残留 `'dotrack mirror pair'` 提示，同步 5 份单测、8 份跨进程 E2E 与 `README.md` / `plugins/Dotrack.Plugin.Mirror/README.md` / `docs/guides/mirror-usage.md` / `agent-plugins/dotrack-mirror/`；主责审查补齐 `docs/guides/mirror-usage.md` 2 处遗漏标题/步骤描述后通过。
- 范围边界核对：未改动 Go 中继与 `mirror-v1` 线协议；未引入新第三方依赖；未触碰独立 Worktree 成员的 `docs/task/20261221-bundle-size-reduction/`。

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | `MirrorUpCommand.cs` 已默认前台运行并移除 `-f|--foreground`、新增 `-b|--background`；`JoinCodeAndInviteTests.cs` 覆盖 `--background`/`--events-json`/`--list-codes`/`--clear-codes` 完整互斥矩阵（退出码 `2`）；8 份跨进程 E2E 文件已切换为无 `-f` 默认前台并通过。 |
| A02 | 通过 | `ServiceAndShortcutsTests.cs` 覆盖 Windows `.cmd`、Linux `.service`、macOS `.plist` 启动器断言：不含 `--foreground`、携带 `--no-join-code --skip-probe` 并注入 `DOTRACK_MIRROR_HOSTING_MODE=service`；`MirrorUpCommand` `--background` 路径在有系统服务时正常返回 `hostingMode=service`。 |
| A03 | 通过 | `AgentServiceManager.InstallAsync` 识别 Linux `systemctl` exit `127` 与 user D-Bus 不可用错误，清理无效 unit 并降级 `StartDetachedFallbackAsync`（`hostingMode=detached`、`fallbackUsed=true`、`DOTRACK_MIRROR_HOSTING_MODE=detached`、短轮询就绪、快速失败附日志尾部）；`ServiceAndShortcutsTests.cs` 覆盖降级、`status`/`service status` 展示与 `StopAsync`/`disconnect --agent` 优雅停机；`DetachedLaunchScript` 已断言不含 `\r` 并在本地 `debian:bookworm-slim` 容器实测 `/bin/sh -c` + `setsid` 子进程在父 wrapper 退出后保持存活与日志落盘。 |
| A04 | 通过 | `AgentRuntimeState` 新增 `processStartTimeUtc`（ISO-8601 UTC）、`instanceNonce`（16 字节随机 hex）、`hostingMode`（零机密，`schemaVersion: 1`）；`AgentRuntimeStateStore.IsAgentAlive` 结合可注入探针校验进程启动时间（`±2s` 容差内判活、超容差判 PID 复用返回 `false`、读取受限回退既有窗口），由 `ServiceAndShortcutsTests.cs` 与 `MultihostJoinTokenControlPlaneTests.cs` 完整覆盖。 |
| A05 | 通过 | `Dotrack.Plugins.sln` 双目标（`net8.0` + `net10.0`）`Release` 构建零警告零错误；双目标单测与跨进程 E2E 全量通过；`README.md`、`plugins/Dotrack.Plugin.Mirror/README.md`、`docs/guides/mirror-usage.md` 与 `dotrack-mirror` skill（`SKILL.md` = `17,400` B ≤ `24,000` B）同步完成且 `scripts/agent.py check` 无派生清单漂移、`pytest scripts/test_agent.py` 46/46 通过。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `git diff --check` | **PASS**（零空白与行尾异常） |
| `dotnet build Dotrack.Plugins.sln -c Release` | **PASS**（`0 Warning(s), 0 Error(s)`，双目标 `net8.0` + `net10.0`） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build` | **PASS**（`net10.0` 138/138 一次通过；`net8.0` 137/138 + 预存 Windows 并发 `.lock` 抖动用例 `TrustedDeviceStore_ConcurrentAtomicReadsAndWrites` 单独复跑 1/1 PASS，合计 138/138） |
| `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -c Release --no-build` | **PASS**（执行者全量 `net8.0` 17/17 + `net10.0` 17/17 PASS；主责独立复验核心套件 `net10.0` 6/6 + `net8.0` 1/1 PASS） |
| `docker run --rm debian:bookworm-slim /bin/sh -c ...`（`DetachedLaunchScript` 实测） | **PASS**（`spawned_pid=8`、`alive_after_wrapper_exit=true`、日志成功落盘） |
| `python scripts/agent.py check` & `uv run --with pytest python -m pytest scripts/test_agent.py -q` | **PASS**（派生清单零漂移，`SKILL.md` 更新后提示本地四端已安装缓存待按需 `apply` 刷新；`46 passed`） |
| 残留文案扫描（`rg`） | **PASS**（代码与现行指南零遗留 `up -f` / `默认后台` / `dotrack mirror pair`） |

## Risks and conclusion / 风险与结论

- **结论**：`A01`–`A05` 全部满足，批准按阶段 2 独立提交并收口 `T8` 与 `T1`。
- **已知备注（非阻断）**：
  1. `AtomicJsonFileStore.ExecuteWithFileLock`（`plugins/Dotrack.Plugin.Mirror/Device/AtomicJsonFileStore.cs:187`）在 Windows 高负载 12 线程并发压测下偶发耗尽重试次数（预存问题，本阶段未改动）。
  2. `SKILL.md` 已更新至 `17,400` 字节，本机已安装的 `claude`/`codex`/`grok`/`agy` 本地插件缓存待本轮任务收尾后由用户确认执行 `python scripts/agent.py apply` 同步刷新。
  3. 完整 `linux-x64` 便携包二进制在真实无 `systemd` 容器内拉起 `dotrack mirror up --background` 端到端实测可在后续发布构建 `linux-x64` 便携包时复核（核心 `/bin/sh` + `setsid` 启动脚本与跨进程 `MirrorUpCommand` 已验证通过）。
