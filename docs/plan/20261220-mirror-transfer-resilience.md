# Plan: `mirror-transfer-resilience` — 流控默认调优与中继心跳活性加固

- 对应意图：[20261220-mirror-transfer-resilience.md](../intent/20261220-mirror-transfer-resilience.md)
- 日期：2026-12-20

## 1. 技术方案

### 1.1 协议夹具与常量（Lead 已完成）

- [protocol/mirror-v1/fixtures/file_transfer.json](../../protocol/mirror-v1/fixtures/file_transfer.json)：
  - `constants.defaultFileChunkBytes`: `65536`
  - `constants.defaultFileWindowBytes`: `524288`
  - 其余 `min`/`max`、`jsonSamples`、`binarySamples`、`e2eeVector` 保持不变。
- [protocol/mirror-v1/SPEC.md](../../protocol/mirror-v1/SPEC.md)：同步 §2 心跳宽限说明与 §12.1 默认常量表。

### 1.2 Go 中继加固（T01，由 `Go中继开发` 实施）

- `relays/dotrack-plugin-mirror-relay/protocol/v1/file_transfer.go`：
  - `DefaultFileChunkBytes = 65536`
  - `DefaultFileWindowBytes = 524288`
- `relays/dotrack-plugin-mirror-relay/internal/registry/session.go`：
  - `TunnelSession` 新增 `lastActivityUnixNano atomic.Int64`（初始化同 `now.UnixNano()`）；
  - `readLoop` 成功 `v1.DecodeFrame(raw)` 后立即 `s.lastActivityUnixNano.Store(time.Now().UTC().UnixNano())`；
  - `writeRaw` 超时改为 `s.cfg.HeartbeatTimeout * 3`（保持单测短 `HeartbeatTimeout` 仍快速结束）；
  - `heartbeatLoop` 每次发 `PING` 后进入有界宽限等待：定义常量 `maxHeartbeatGraceDeferrals = 3`；收到 `pongWait` 立即结束本轮；若 `timer.C` 到期时 `time.Since(lastActivity) < s.cfg.HeartbeatTimeout && deferrals < maxHeartbeatGraceDeferrals`，记录 `slog.Debug`、递增 `deferrals` 并 `timer.Reset(s.cfg.HeartbeatTimeout)`；否则触发 `slog.Warn("tunnel heartbeat timeout", ...)` 并 `s.Close(websocket.StatusGoingAway, "heartbeat timeout")`。
- `relays/dotrack-plugin-mirror-relay/internal/registry/registry_test.go`：
  - 保持既有 `TestHeartbeatTimeoutAndKeepalive` 通过；
  - 新增 `TestHeartbeatDeferredDuringActiveInboundTraffic` 与 `TestHeartbeatBoundedGraceEvictsNonPongAgent`。

### 1.3 .NET 插件同步（T02，由 `插件开发` 实施）

- `plugins/Dotrack.Plugin.Mirror/Protocol/MirrorProtocolConstants.cs`：
  - `DefaultFileChunkBytes = 65_536`（更新 XML 注释为 `64 KiB`）
  - `DefaultFileWindowBytes = 524_288`（更新 XML 注释为 `512 KiB`）
- `plugins/Dotrack.Plugin.Mirror/Commands/MirrorFileTransferCommands.cs` 与 `Transfer/MirrorFileTransferRunner.cs`：
  - 更新 `--chunk-size`（`default: 64k`）、`--window-size`（`default: 512k`）帮助文案与 XML 注释。
- `tests/Dotrack.Plugin.Mirror.Tests/`：
  - 核验 `ProtocolFixtureContractTests`、`FileTransferEngineTests`（若有默认值断言同步校验 `65_536` / `524_288`，同时保留解析 `2m`/`4m` 合法性测试）全部双目标通过。

## 2. 任务拆分与文件隔离

| 任务 | 责任角色 | 可写范围 | 依赖 |
| --- | --- | --- | --- |
| T01 | `Go中继开发` | `relays/dotrack-plugin-mirror-relay/**` + `docs/task/20261220-mirror-transfer-resilience/T01-*.md` | 依赖 Lead 协议夹具（已就绪） |
| T02 | `插件开发` | `plugins/Dotrack.Plugin.Mirror/**` + `tests/Dotrack.Plugin.Mirror.Tests/**` + `docs/task/20261220-mirror-transfer-resilience/T02-*.md` | 依赖 Lead 协议夹具（已就绪） |
| 集成验收 | `产品`（Lead） | E2E 测试验证、文档同步（`docs/guides/mirror-usage.md`、Obsidian）、实网验证、验收报告 | T01 + T02 |
