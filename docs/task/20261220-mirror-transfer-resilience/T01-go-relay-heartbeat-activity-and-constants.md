# T01: Go 中继默认文件流常量同步与入站活性感知心跳宽限

- 任务状态：`done`
- 责任角色：`Go中继开发`
- 分配编号：`TR-T01-1`
- 对应计划：[20261220-mirror-transfer-resilience.md](../../plan/20261220-mirror-transfer-resilience.md)
- 严格可写范围：`relays/dotrack-plugin-mirror-relay/**` 与本任务文档（严禁触碰 `protocol/**`、`plugins/**`、`tests/**`、`docs/guides/**`、`README.md`）

## 目标与要求

1. **同步 `protocol/v1` 文件流默认常量**（对齐已更新的 `protocol/mirror-v1/fixtures/file_transfer.json`）：
   - `relays/dotrack-plugin-mirror-relay/protocol/v1/file_transfer.go`：
     - `DefaultFileChunkBytes = 65536`
     - `DefaultFileWindowBytes = 524288`
   - 保持 `go.mod` 零新增外部依赖（仍仅 `github.com/coder/websocket`）。
2. **加固 `internal/registry/session.go` 心跳活性与写超时**：
   - `TunnelSession` 新增 `lastActivityUnixNano atomic.Int64`，初始化为当前 UTC 纳秒时间戳；
   - `readLoop` 在成功 `v1.DecodeFrame(raw)` 后立即刷新 `lastActivityUnixNano`；
   - `writeRaw` 单次写超时由 `s.cfg.HeartbeatTimeout` 放宽为 `s.cfg.HeartbeatTimeout * 3`（确保单测短 `HeartbeatTimeout` 依然快速收敛，生产 10s → 30s）；
   - `heartbeatLoop` 每次发送 `PING` 后引入有界宽限（`maxHeartbeatGraceDeferrals = 3`）：
     - 收到 `pongWait` 立即正常结束本轮；
     - 若 `timer.C` 触发时 `time.Since(lastActivity) < s.cfg.HeartbeatTimeout && deferrals < maxHeartbeatGraceDeferrals`，记 `slog.Debug("tunnel heartbeat deferred due to recent inbound activity", ...)`、递增 `deferrals` 并 `timer.Reset(s.cfg.HeartbeatTimeout)`；
     - 若无近期入站帧或达到 `maxHeartbeatGraceDeferrals` 仍无 `PONG`，执行原有 `slog.Warn("tunnel heartbeat timeout", ...)` + `s.Close(websocket.StatusGoingAway, "heartbeat timeout")`；
     - 注意并发安全：确保 `timer.Stop()` 及 `s.pongMu` 清理无数据竞争。
3. **补充确定性单元测试**（`internal/registry/registry_test.go`）：
   - 既有 `TestHeartbeatTimeoutAndKeepalive` 必须继续 PASS（验证完全静默连接仍在 `~HeartbeatTimeout` 被回收）；
   - 新增 `TestHeartbeatDeferredDuringActiveInboundTraffic`：模拟被控机延迟回复 `PONG`（如 `1.8 * HeartbeatTimeout`）但持续发送非 `PONG` 合法帧（如 `FrameStreamWindow`），验证隧道不被误断、收到延迟 `PONG` 后保持健康在线；
   - 新增 `TestHeartbeatBoundedGraceEvictsNonPongAgent`：模拟异常端持续发送非 `PONG` 帧但永不回复 `PONG`，验证在达到 `maxHeartbeatGraceDeferrals` 上限后仍被确定性断开回收。

## 必跑验证命令

1. Windows：`cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...`（含 `TestSharedFileTransferFixtureContract` 与新增心跳测试）
2. Docker `golang:1.25`：`go vet ./... && go test -race -count=1 ./...`（6/6 包 0 race）
3. 完成后将本文件补充「交付证据」并更新频道任务为 `done`，@产品 汇报验收。

## 交付证据

- **交付时间**：2026-12-20 16:34（`TR-T01-1` / 频道任务 `T17`）
- **改动文件（严格隔离，零新增外部依赖，未 `git commit`/`push`）**：
  - `relays/dotrack-plugin-mirror-relay/protocol/v1/file_transfer.go`：同步 `DefaultFileChunkBytes = 65536`、`DefaultFileWindowBytes = 524288`；
  - `relays/dotrack-plugin-mirror-relay/internal/registry/session.go`：
    - 新增 `maxHeartbeatGraceDeferrals = 3` 与 `TunnelSession.lastActivityUnixNano atomic.Int64`（构造时初始化，并在 `readLoop` 成功 `v1.DecodeFrame(raw)` 后实时刷新）；
    - `writeRaw` 单次写超时放宽为 `s.cfg.HeartbeatTimeout * 3`（生产 10s → 30s）；
    - `heartbeatLoop` 引入基于入站帧活性的有界心跳宽限：仅在 `time.Since(lastActivity) < s.cfg.HeartbeatTimeout && deferrals < maxHeartbeatGraceDeferrals` 时记 `slog.Debug` 并 `timer.Reset(s.cfg.HeartbeatTimeout)`；静默连接 0 次宽限即时回收，异常不回 `PONG` 连接在 `deferrals == 3` 时确定性回收，且各退出分支均安全清理 `timer` 与 `s.pongCh`；
  - `relays/dotrack-plugin-mirror-relay/internal/registry/registry_test.go`：新增 `TestHeartbeatDeferredDuringActiveInboundTraffic` 与 `TestHeartbeatBoundedGraceEvictsNonPongAgent`。
- **实测结果**：
  - `go.mod` 零变更（仍仅 `github.com/coder/websocket v1.8.15`）；
  - Windows `cd relays/dotrack-plugin-mirror-relay && go vet ./...`：PASS（0 警告）；
  - Windows `go test -v -count=1 ./protocol/v1 -run TestSharedFileTransferFixtureContract`：10/10 子用例 PASS；
  - Windows `go test -v -count=1 ./internal/registry -run TestHeartbeat`：3/3 PASS（`TestHeartbeatTimeoutAndKeepalive` 静默连接 `deferrals=0` 回收、`TestHeartbeatDeferredDuringActiveInboundTraffic` 延迟 `1.8x` PONG 存活且后续 `Probe` 成功、`TestHeartbeatBoundedGraceEvictsNonPongAgent` 在 `deferrals=3` 确定性回收）；
  - Windows `go test -count=1 ./...`：6/6 包全部 PASS；
  - Docker `golang:1.25` `go vet ./... && go test -race -count=1 ./...`：6/6 包全部 PASS（0 data race）。
