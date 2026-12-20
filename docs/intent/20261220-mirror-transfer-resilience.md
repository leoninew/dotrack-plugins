# Intent: `mirror-transfer-resilience` — 公网低带宽大文件传输流控调优与中继心跳活性判定

- 日期：2026-12-20
- 所属频道：`1220 便携包与多机演进`（`<internal-id>`）
- 触发来源：生产实测（`workstation-01` → 华为云公网中继 `relay.example.com` → `win-demo-01`，链路实测带宽 `~252 KiB/s`）

## 1. 问题与目标

在 2026-12-20 跨公网推送 `38.3 MiB` 便携包实测中，使用默认参数执行 `dotrack mirror push` 在写入恰好 1 个满窗口（`2 MiB` / 8 × 256 KiB）后触发中继 `close=1001 heartbeat timeout` 断链；而显式传入 `--chunk-size 65536 --window-size 524288` 后，全程稳定跑满 `251.6 KiB/s`、0 断线、一次性完成 38.3 MiB E2EE 校验落盘。

根因分为两层：

1. **客户端默认窗口与公网中继小带宽不匹配**：`2 MiB` 默认滑动窗口 + `256 KiB` 默认分片在 1–2 Mbps 公网/代理链路下会在 OS TCP / 代理发送缓冲中堆积 `8–16s` 字节，导致排在后方的 `PING` 无法在 `10s` 内被被控机读到并回发 `PONG`。
2. **中继心跳超时仅认 `PONG`、忽略实时入站活性**：`TunnelSession.heartbeatLoop` 在 `HeartbeatTimeout`（10s）未收到 `FramePong` 时直接断链，即便同一时间内持续收到被控机发回的有效帧（如 `STREAM_WINDOW`、`FILE_CHUNK`、`STDOUT_DATA`）；同时 `writeRaw` 单次写超时也硬绑 `1 * HeartbeatTimeout`。

## 2. 范围与非目标

### 本期范围

1. **跨语言默认流控常量调优（100% 向后兼容 `mirror-v1`）**：
   - `DefaultFileChunkBytes`：`262144`（256 KiB）→ **`65536`（64 KiB）**
   - `DefaultFileWindowBytes`：`2097152`（2 MiB）→ **`524288`（512 KiB）**
   - 保持 `Min/Max` 区间（`64k–512k`、`512k–4m`）不变，与已部署的 `v0.1.0` 中继及 `0.2.1` 被控机完全兼容，且无需升级中继即可立即改善默认参数大文件上传稳定性。
2. **Go 中继入站活性感知的有界心跳宽限与写超时放宽**：
   - `TunnelSession.readLoop` 收到任意合法解码帧即刷新 `lastActivityUnixNano`；
   - `heartbeatLoop` 仍按 `HeartbeatInterval` 发送 `PING`，但若 `HeartbeatTimeout` 到期时 `time.Since(lastActivity) < HeartbeatTimeout`（连接确有有效入站流量），则允许最多 **3 次**有界宽限（总计不超过 `4 * HeartbeatTimeout`），期间若无入站帧或超过上限仍无 `PONG` 则正常断链，确保半开死连接与永远不回 `PONG` 的异常端均能确定性回收；
   - `writeRaw` 写入超时改为 `3 * HeartbeatTimeout`（默认 30s），避免低带宽高拥塞下大帧被误杀。

### 非目标

- 不修改 `mirror-v1` 帧头、帧类型编号或新增协议字段；
- 不新增任何 Go 或 NuGet 第三方依赖；
- 本期不自动重新部署线上华为云中继（代码与镜像/发布由验收后用户决定）。

## 3. 验收标准

1. `protocol/mirror-v1/fixtures/file_transfer.json`、`SPEC.md`、Go `protocol/v1` 与 .NET `MirrorProtocolConstants` 四处常量完全一致；
2. Go 中继 6/6 包 `go vet`、`go test` 与 Docker `golang:1.25` `go test -race` 全通过，包含「入站活跃帧延迟 `PONG` 不误杀」「无流量死连接照常超时回收」「持续发非 `PONG` 帧超上限仍回收」三类确定性单测；
3. .NET `net8.0` / `net10.0` 双目标零警告构建，全部单测与跨进程 E2E 测试通过；
4. 实测不带 `--chunk-size`/`--window-size` 的默认参数大文件 E2EE 传输通过无超时。
