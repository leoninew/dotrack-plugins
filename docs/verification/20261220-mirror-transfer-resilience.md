# Verification: `mirror-transfer-resilience` — 公网低带宽文件传输调优与中继心跳活性加固

- 验收日期：2026-12-20
- 对应意图：[20261220-mirror-transfer-resilience.md](../intent/20261220-mirror-transfer-resilience.md)
- 对应计划：[20261220-mirror-transfer-resilience.md](../plan/20261220-mirror-transfer-resilience.md)
- 结论：**PASS**

## 1. 交付与审查摘要

1. **跨语言协议夹具与规范（Lead）**：
   - `protocol/mirror-v1/fixtures/file_transfer.json` 与 `protocol/mirror-v1/SPEC.md` 同步将 `DefaultFileChunkBytes` 调优至 `65536`（64 KiB）、`DefaultFileWindowBytes` 调优至 `524288`（512 KiB），保持 `[64k..512k]` / `[512k..4m]` 合法区间与全部线缆帧格式 100% 向后兼容；同步补充 §2 有界心跳宽限说明。
2. **T01 Go 中继加固（`Go中继开发` / `T17`）**：
   - `relays/dotrack-plugin-mirror-relay/protocol/v1/file_transfer.go` 同步新默认常量；`go.mod` 零变更（仍仅 `github.com/coder/websocket v1.8.15`）；
   - `relays/dotrack-plugin-mirror-relay/internal/registry/session.go` 新增 `lastActivityUnixNano`（`readLoop` 每次合法解码帧刷新）、`maxHeartbeatGraceDeferrals = 3` 有界心跳宽限、`clearPongWait` 并发安全清理与 `writeRaw` `3 * HeartbeatTimeout` 放宽；
   - `relays/dotrack-plugin-mirror-relay/internal/registry/registry_test.go` 保留既有静默断连测试并新增 `TestHeartbeatDeferredDuringActiveInboundTraffic` 与 `TestHeartbeatBoundedGraceEvictsNonPongAgent`。
3. **T02 .NET 插件同步（`插件开发` / `T18`）**：
   - `MirrorProtocolConstants`、`MirrorPayloads`、`MirrorFileTransferCommands`、`MirrorFileTransferRunner` 同步 `64 KiB` / `512 KiB` 默认值与帮助文案；
   - `FileTransferEngineTests` 补充省略参数默认值解析断言，静态红线 0 违规。
4. **文档同步（Lead）**：
   - 同步更新 `README.md`、`docs/guides/mirror-usage.md` 及 Obsidian `使用手册.md` / `架构与安全设计.md`（同步修正帧头字节数描述）。

## 2. 独立验收命令与结果

| 检查项 | 命令 | 结果 |
| --- | --- | --- |
| Go 静态检查 | `cd relays/dotrack-plugin-mirror-relay && go vet ./...` | PASS（0 警告） |
| Go 全量单测（Windows） | `cd relays/dotrack-plugin-mirror-relay && go test -count=1 ./...` | **6/6 包 PASS**（含 10/10 夹具契约 + 3/3 心跳测试） |
| Go 竞态检测（Docker `golang:1.25`） | `go vet ./... && go test -race -count=1 ./...` | **6/6 包 PASS（0 race）** |
| .NET 双目标构建 | `dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources=...` | **0 Warning(s), 0 Error(s)**（`net8.0` & `net10.0`） |
| .NET 双目标单元测试 | `dotnet test tests/Dotrack.Plugin.Mirror.Tests/... -c Release --no-build` | **`net8.0` 129/129 PASS、`net10.0` 129/129 PASS** |
| 跨进程 Go 中继 + .NET E2E | `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/... -c Release --no-build` | **`net8.0` 17/17 PASS、`net10.0` 17/17 PASS** |
| 实网预验证（前置实测） | `dotrack mirror push --chunk-size 65536 --window-size 524288`（38.3 MiB E2EE 经公网中继） | **EXIT 0，全程 251.6 KiB/s、0 断链、SHA-256 一致** |
