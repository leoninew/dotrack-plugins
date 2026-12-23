# Intent / 意图：mirror-service-env-and-tunnel-watchdog

最后修改时间: 2026-12-23 10:18:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **问题 1（后台服务缺少运行环境变量且缺少启动就绪探活）**：
  - 当宿主通过 `dotnet tool install -g dotrack.host` 安装，且 `.NET` 运行时由版本管理器（如 `vfox`、`mise`、`asdf`、自定义 `DOTNET_ROOT` 或 Homebrew 目录）管理时，执行 `dotrack mirror up -b` 或 `dotrack mirror service install` 生成的 macOS `launchd` `.plist` / Linux `systemd --user` `.service` / Windows `.cmd` 启动脚本仅写入了 `DOTRACK_MIRROR_HOSTING_MODE=service` 和可选的 `DOTRACK_HOME`，未透传非敏感运行环境变量（`DOTNET_ROOT*` 及 Unix `PATH`）。
  - 系统后台服务守护进程（尤其是 macOS `launchd`）不会继承交互式 Shell 的配置文件，导致框架依赖型 `dotrack` 在启动瞬间报 `.NET location: Not found` 并陷入 `KeepAlive` 循环崩溃；即便对于自包含二进制，缺失用户 `PATH` 也会导致远端 `mirror exec` 找不到 Homebrew / `~/.local/bin` / 语言 SDK 工具。
  - 同时，OS 后台服务分支（Windows/macOS/Linux）在调用 `schtasks /Run` / `launchctl load` / `systemctl --user enable --now` 返回 `0` 后立即宣告成功，未校验后台进程是否真正启动存活，导致 `dotrack mirror up -b` 在后台服务启动即崩溃的情况下仍签发不可用的 `dmj1_...` 接入令牌，控制端配对时仅看到 `agent_offline`。
  - 另外，`MirrorServiceInstallCommand` 未像 `MirrorUpCommand` 一样将当前 Profile 的 `AllowCleartextSecretFallback` 传递至服务安装参数，存在配置落差。
- **问题 2（Agent 隧道缺少应用层心跳读超时看门狗，休眠/半开 TCP 易假在线）**：
  - `MirrorAgentRunner.RunSingleSessionAsync` 仅在 `ClientWebSocket` 上设置了 `KeepAliveInterval`（未设置 `.NET 9+` 的 `KeepAliveTimeout`，且在 `net8.0` 上仅发送单向无应答 Pong），`ReceiveFrameAsync` 读循环完全没有应用层活性超时检测，而 `RunControlPollLoopAsync` 每 5 秒仍无条件将本地 `runtime-state.json` 刷新为 `state=connected`。
  - 当笔记本休眠唤醒或 NAT 静默回收半开 TCP 连接且未收到 RST 时，旧 Agent 进程可能长时间卡在已失效的套接字上却维持本地 `connected` 心跳，导致 `mirror up` 误复用僵死进程并吐出不可用令牌。
- **目标**：
  1. 让跨平台用户级后台服务定义安全透传白名单非敏感运行环境变量，并在启动后完成短时就绪探活，启动即崩或超时时直接附带日志尾部报错，阻断 `mirror up -b` 签发假可用令牌；
  2. 为 Agent 隧道增加跨 `net8.0;net10.0` 双目标的应用层心跳探活看门狗（兼顾单调时钟静默与休眠唤醒导致的 UTC 墙钟前向跳变）及 `.NET 9+` `ClientWebSocket.KeepAliveTimeout`，实现半开连接自动断链重连。

## Scope / 范围

- **纳入范围**：
  - `plugins/Dotrack.Plugin.Mirror/Service/IServiceProcessRunner.cs`：`IServicePlatformProvider` / `SystemServicePlatformProvider` 新增白名单非敏感服务运行环境变量捕获（`DOTNET_ROOT`、`DOTNET_ROOT_ARM64`、`DOTNET_ROOT_X64`、Windows `DOTNET_ROOT(x86)` 及 Unix `PATH`）。
  - `plugins/Dotrack.Plugin.Mirror/Service/AgentServiceManager.cs`：三平台服务定义渲染安全写入白名单环境变量（按平台正确转义并净化换行符，绝不写入敏感变量）；`InstallAsync`（`StartImmediately=true`）与 `StartAsync` 增加后台服务就绪轮询，启动崩溃或超时返回 `service_start_failed` 并附带日志尾部。
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorServiceCommands.cs`：`MirrorServiceInstallCommand` 补齐透传 `AllowCleartextSecretFallback`。
  - `plugins/Dotrack.Plugin.Mirror/Protocol/IMirrorWebSocketConnector.cs`：`NET9_0_OR_GREATER` 条件编译设置 `KeepAliveTimeout`。
  - `plugins/Dotrack.Plugin.Mirror/Agent/MirrorAgentRunner.cs`：实现基于 `AUTH_OK` 心跳参数的应用层隧道活性看门狗（单调时钟静默 + 休眠墙钟跳变触发主动 `PING`，超时未收到任何入站帧则判定半开并触发自动重连；探活在途期间不刷新 `connected` 心跳）。
  - `tests/Dotrack.Plugin.Mirror.Tests/`：新增覆盖环境透传与密钥隔离、三平台转义、后台服务启动就绪/崩溃日志透出、`mirror up -b` 失败不吐令牌、半开隧道主动探活与休眠自愈的确定性单元测试。
- **明确不纳入范围**：
  - 不修改 `mirror-v1` 线缆协议帧格式与 Go 中继代码（Go 中继已完整支持 `FramePing -> FramePong` 双向回显与心跳参数下发）；
  - 不更改版本号（`<VersionPrefix>` 保持 `0.2.6`），不打新 Tag 或触发发布流水线；
  - 不修改 `Dotrack` 宿主仓库代码。

## Acceptance criteria / 验收标准

- **A01（非敏感运行环境透传与隔离）**：macOS `.plist`、Linux `systemd` `.service`、Windows `.cmd` 及 Linux detached 回退模式均按平台安全转义写入白名单变量（`DOTNET_ROOT*` 及 Unix `PATH`），保留 `DOTRACK_MIRROR_HOSTING_MODE` 与 `DOTRACK_HOME` 优先级，且严禁将未列白名单的环境变量（如 `DOTRACK_MIRROR_JOIN_TOKEN`、云/Git 令牌）写入服务文件；`MirrorServiceInstallCommand` 正确透传 `AllowCleartextSecretFallback`。
- **A02（后台服务启动就绪探测与阻断假令牌）**：`InstallAsync(..., StartImmediately: true)` 与 `StartAsync` 启动 OS 服务后轮询 `IAgentControlPlane.GetStatus`，新实例进入 `connecting`/`connected` 存活态时迅速返回成功并附带 `Pid`；若新实例写入 `stopped` 或在超时内未就绪，返回 `Ok=false`、`ErrorCode=service_start_failed` 并附带 `agent-<profile>.log` 尾部；`dotrack mirror up -b` 在服务启动失败时返回 `ExitCodes.RuntimeError` 且不签发 `dmj1_...` 令牌。
- **A03（隧道应用层心跳探活与休眠自愈）**：`ClientWebSocketConnector` 在 `net10.0` 启用 `KeepAliveTimeout`；`MirrorAgentRunner` 在 `net8.0` 与 `net10.0` 双目标上均支持：
  1. 超过 `idlePingInterval` 静默或发生 UTC 墙钟前向跳变（模拟系统休眠唤醒）时主动发送 `PING`（`agent-hb:<seq>`）；
  2. 若在 `pingTimeout` 内收到 `PONG` 或任意入站帧，连接保持不断（无误杀）；
  3. 若在 `pingTimeout` 内无任何入站帧，输出 `[mirror:tunnel_disconnected]` 心跳超时日志与 `tunnel_disconnected` 事件（`reason=heartbeat_timeout`），取消僵死会话并自动重连至新 `generation`。
- **A04（双目标构建、测试与仓库门禁通过）**：`dotnet build Dotrack.Plugins.sln -c Release`（`net8.0;net10.0`）0 警告 0 错误；`dotnet test Dotrack.Plugins.sln -c Release` 全量通过；Go 中继 `go vet ./...` 与 `go test -race ./...` 通过；`python scripts/agent.py check` 通过。

## Workload and decomposition / 工作量与拆分

- 变更聚焦单一插件模块 `plugins/Dotrack.Plugin.Mirror` 及其测试工程 `tests/Dotrack.Plugin.Mirror.Tests`，无跨仓库契约变更，采用单一计划（`intent` + `plan` + `verification`）推进，不拆分 `docs/task/` 子任务文档。

## Questions and decisions / 未决问题与决定

- **决定 1（严格白名单透传，禁止全量导出环境变量）**：为遵守仓库零密钥明文落盘红线，仅允许透传 `DOTNET_ROOT`、`DOTNET_ROOT_ARM64`、`DOTNET_ROOT_X64`、`DOTNET_ROOT(x86)`（仅 Windows）和 `PATH`（仅 Unix），绝不导出完整进程环境块。
- **决定 2（OS 服务就绪轮询默认 10s、快失败 `stopped`、保留已运行服务兼容）**：默认 `10s` 上限（150ms 轮询）既可兼容冷启动慢盘/杀软扫描，又能在健康场景下几百毫秒内立即返回；对 `state=stopped` 新实例立即快失败；当调用 `InstallAsync` 前服务本就在线且 OS 命令（如 Linux `enable --now`）保持原存活实例时允许通过，避免误伤。
- **决定 3（应用层探活阈值兼顾单调时钟与系统休眠墙钟跳变）**：默认 `idlePingInterval = HeartbeatIntervalSec + HeartbeatTimeoutSec`（30s），`pingTimeout = HeartbeatTimeoutSec`（10s）。利用单调时钟防 NTP 回拨，叠加 UTC 墙钟前向跳变即时触发主动 `PING`（而非直接断线），从而同时实现“休眠唤醒 10s 内自愈”与“NTP 前跳零误断”。

## Risks and review / 风险与审查记录

- **已知平台边界提醒**：macOS `launchd` 后台服务默认不具备 TCC「文件和文件夹」授权，若将 `--workdir` 指向 `~/Documents` 等受保护目录，远端默认工作目录执行可能被系统权限弹窗阻塞；推荐后台服务将 `--workdir` 设为 `$HOME` 或非受保护目录，或在系统设置中显式授权。
- **授权来源**：用户于 2026-12-23 明确授权采纳修复建议并按 `/conflua:flow` 连续推进记录与修复（对应协作频道消息 `seq: 95`）。
