# Task / 子任务 T04：dotnet-agent-and-exec

最后修改时间: 2026-12-17 13:25:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-mvp.md`、`docs/plan/20261217-mirror-mvp.md`（任务 `T04`，方案修订 `rev-1`）。
- 交付与验收：完成 `DotRack.Plugin.Mirror` 中环境 A 端 `dotrack mirror agent` 与环境 B 端 `dotrack mirror exec` 完整流式执行引擎、双向窗口流控、断线重连、进程树清理、`0600` 审计日志、精确退出码传播与对应双目标单元测试；覆盖验收 `A04`、`A05`（.NET 侧实现与单测）。
- 工作范围与直接依赖：
  - 可写文件：`plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**`、本子任务文档进度区。
  - 共享约束：遵守 `DotRack 0.0.2` 全部硬约束（`ICommandStreams`、`AllowUnmatchedTokens`、`ISecretStore`、零静态 `Console` 耦合、零编译警告）；严禁触碰 `relays/` 与 `protocol/mirror-v1/`。
  - 直接依赖：`T03`（协议层、凭据层与插件骨架验收通过）。
- 技术方案与检查：
  - `Agent/`：
    - `MirrorAgentRunner`：出站 WSS 连接 `/tunnel/v1`，发送 `AUTH_HELLO`，接收 `AUTH_OK`/`AUTH_ERROR`；控制队列严格抢占数据队列；回应 `PING`→`PONG`；断线按指数退避 + 抖动重连；
    - `RemoteProcessExecutor`：在 A 端本地执行常量时间 SHA-256 `callerToken` 比对（默认 fail-closed，除非 `--allow-no-caller-token`）；并发流信号量上限（`--max-concurrent`）与最大超时上限（`--max-timeout`）；默认 `argv[]` 直接传 `ProcessStartInfo.ArgumentList`，`--shell` 走 `cmd.exe /c`（Windows）或 `/bin/sh -c`（Unix）；原始字节流式转发 `stdin`/`stdout`/`stderr` 并执行双向 512 KiB 窗口背压；收到 `EXEC_SIGNAL`、超时、`STREAM_RESET` 或隧道断开时先尝试温和中断再宽限期后 `Process.Kill(entireProcessTree: true)`；确保所有 stdout/stderr 帧排空后再发 `EXEC_EXIT`；可执行文件不存在时向 stderr 输出错误并返回 `exitCode = 127`；
    - `AuditLogWriter`：原子追加 JSONL 记录至 `<DataDir>/mirror/audit.jsonl`（Unix `0600`，绝不写入 `callerToken`/`agentSecret`）；
  - `Exec/`：
    - `MirrorExecCommand`（`AllowUnmatchedTokens = true`）：校验参数并从 `context.UnmatchedTokens` 读取远端 `argv[]`（空则抛 `CommandUsageException` 退出 `2`）；通过 `/exec/v1?agent=<target>` 发起 `EXEC_OPEN`；流式上行 `context.Streams.OpenStandardInput()`（当 `IsInputRedirected` 且未 `--no-stdin`）；`text`/`--raw` 模式向 `OpenStandardOutput()`/`OpenStandardError()` 原始字节无损输出；`--output json` 模式收集并仅输出单条纯净 JSON；本地 `Ctrl+C` 发 `EXEC_SIGNAL("SIGINT")` 并等待远端退出（超时则返回 `130`）；传输层错误返回 `255` 并在 `stderr` 打印结构化错误码；
  - `tests/DotRack.Plugin.Mirror.Tests/`：覆盖 `callerToken` 恒定时间验权、窗口流控与大输出背压、进程树终止无孙进程残留、`AuditLogWriter` 无凭据泄露、`MirrorExecCommand` 退出码契约（`0`/`1`/`42`/`127`/`2`/`130`/`255`）与 `--output json` 纯净度；
  - 必跑检查：双目标 `dotnet build`（零警告）与 `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release`。

## Handoff and reception / 交接与接收

- 分配与授权：权威登记见 `docs/plan/20261217-mirror-mvp.md`（`rev-1`），分配编号 `A-T04-1`，执行者 `插件开发（<internal-id>）`，授权依据频道 `<internal-id>` 消息 `#3`，频道任务短号 `T4`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 7ddff7c + T01 + T02 + T03`），前置依赖 `T03` 已验收通过（含主责补齐 `RelayProcessRunner` 默认传 `serve` 子命令及默认 `--agents-file`），本地 `DotRack 0.0.2` feed 已就绪于 `./artifacts/dotrack-feed`。
- 回报位置与渠道：更新本文件“进展与交付”章节并维护频道任务 `T4` 状态，完成后在频道 `<internal-id>` 通过 `message_publish` @ `产品` 汇报。
- 接收记录：2026-12-17 13:16 由 `插件开发（<internal-id>）` 接收（分配编号 `A-T04-1`，基线 `develop @ 7ddff7c + T01 + T02 + T03`，已核对 Go 中继 `exec.go` 与 `session.go` 线协议契约）。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成（无阻塞），待主责验收并进入 `T05` 跨进程 E2E。
- 交付：
  - `plugins/DotRack.Plugin.Mirror/Protocol/`：
    - `PrioritizedFrameSender.cs`：控制队列（`StreamID == 0`、`EXEC_SIGNAL`、`STREAM_WINDOW`、`STREAM_RESET`）严格抢占数据队列（`EXEC_OPEN`、`EXEC_STARTED`、`STDIN/STDOUT/STDERR_DATA`、`EXEC_EXIT`），带单次写入超时与数据队列背压；
    - `StreamFlowWindow.cs`：双向滑动窗口流控（`StreamSendWindow` 512 KiB 初始信用 + `STREAM_RESET`/断连立即唤醒防死锁；`StreamReceiveWindow` 消费满 256 KiB 触发 `STREAM_WINDOW` 补窗）。
  - `plugins/DotRack.Plugin.Mirror/Agent/`：
    - `AuditLogWriter.cs`：串行追加 JSONL 审计日志至 `<DataDir>/mirror/audit.jsonl`（Unix `0600` 权限，仅记录 `envKeys` 绝不记录 `callerToken`/`agentSecret` 或环境变量值）；
    - `RemoteProcessExecutor.cs`：A 端本地 `MirrorSecretHasher` 常量时间校验 `callerToken`（默认 fail-closed，失败回 `STREAM_RESET("caller_auth_failed")` 并记审计）、并发上限（超限回 `max_streams_reached`）、默认 `argv[]` 直传 `ArgumentList` / `--shell` 走 `cmd.exe /d /s /c`（Win）或 `/bin/sh -c`（Unix）、可执行文件不存在写 `STDERR_DATA` 并发 `EXEC_EXIT(127)`、双向 `<=64 KiB` 原始二进制流与 512 KiB 窗口背压、严格排空全部 stdout/stderr 帧后再发 `EXEC_EXIT`、信号/超时/重置/断连宽限后 `Process.Kill(entireProcessTree: true)` 清理整棵进程树（超时设 `timedOut=true, exitCode=124`）；
    - `MirrorAgentRunner.cs`：出站连接 `/tunnel/v1` 发 `AUTH_HELLO`，收到 `AUTH_ERROR` 快速失败返回 `255`（不死循环重试），断开/重启走指数退避 + ±25% 抖动重连，高优先级原样回显空心跳及 `probe:<n>` `PING`→`PONG`。
  - `plugins/DotRack.Plugin.Mirror/Exec/`：
    - `MirrorExecRunner.cs`：连接 `/exec/v1?agent=<target>` 发 `EXEC_OPEN(streamId=1)`，按 `hasStdin` 分块上行 `STDIN_DATA`（受 512 KiB 窗口约束，EOF 附 `FlagBinary|FlagFin`）；`text`/`--raw` 经 `ICommandStreams` 无损写原始字节（先 `context.Output.Flush()`），`--output json` 全量缓冲输出单条纯净 JSON；下行满 256 KiB 回发 `STREAM_WINDOW`；本地 `Ctrl+C` 发 `EXEC_SIGNAL("SIGINT")` 并宽限 3 秒等待 `EXEC_EXIT`，超时发 `STREAM_RESET` 返回 `130`；严格透传远端退出码 `0–255`、传输错误 `255`、用法错误 `2`。
  - `plugins/DotRack.Plugin.Mirror/Commands/` & `MirrorPlugin.cs`：
    - `MirrorAgentCommand.cs`（fail-closed 校验 + 全量选项校验）、`MirrorExecCommand.cs`（`AllowUnmatchedTokens = true`，支持 `-t|--target`、`-r|--relay`、`--cwd`、`--timeout`、`--shell`、`--raw`、`--no-stdin`、`-e|--env`），并在 `MirrorPlugin.Configure` 注册全部服务与命令（零 `BuildServiceProvider()`、零静态 `Console`）。
  - `tests/DotRack.Plugin.Mirror.Tests/`：
    - `AgentExecutionTests.cs`：覆盖 fail-closed、`callerToken` 验权与 `audit.jsonl` 零凭据泄露、`PrioritizedFrameSender` 控制帧抢占、>= 2 MiB 大输出 512 KiB 窗口背压与排空、`EXEC_SIGNAL` 终止整棵进程树无孙进程残留、命令不存在 `127`/超时 `124`/并发超限 `max_streams_reached`、`AUTH_ERROR` 快速失败与断线退避重连/`PING` 回显；
    - `MirrorExecCommandTests.cs`：覆盖全部退出码（`0`/`1`/`42`/`127`/`2`/`130`/`255`）、无损二进制 `stdin`/`stdout`/`stderr` 与 `STREAM_WINDOW` 补窗、`--output json` 单条纯净输出、以及内存桥接 `MirrorExecCommand` + `RemoteProcessExecutor` 真实子进程联调；
    - 更新 `MirrorPluginRegistrationTests.cs` 与 `TestHelpers/FakeCommandContext.cs`。
- 版本和证据：
  - 工作区基线：`develop @ 7ddff7c + T01 + T02 + T03`，写入范围严格限定在 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档。
  - 静态扫描 `plugins/DotRack.Plugin.Mirror/`：`Console.`、`BuildServiceProvider`、`DotRack.Core`/`Plugins`/`Host` 均 0 命中。
  - 产物包：`artifacts/packages/DotRack.Plugin.Mirror.0.1.0.nupkg`（已重新打包包含 `mirror agent` 与 `mirror exec`）。
- 检查和验收：
  - `dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：通过（`0 Warning(s), 0 Error(s)`，`net8.0` + `net10.0`）。
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build`：通过（`net8.0`: `44/44 passed`；`net10.0`: `44/44 passed`）。
  - `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：通过。
- 风险与未完成项：无，已就绪进入 `T05` 真实 Go 中继 + 双目标 `DotRack.Host` 跨进程 E2E。
