# Task / 子任务 T02：go-mirror-relay

最后修改时间: 2026-12-17 13:13:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-mvp.md`、`docs/plan/20261217-mirror-mvp.md`（任务 `T02`，方案修订 `rev-1`）。
- 交付与验收：完成 `relays/mirror-relay/` 独立 Go module 中继服务、协议夹具契约测试、单元测试与并发/背压测试、多架构 `Dockerfile` 及 5 平台打包脚本 `scripts/build-relay.sh`；覆盖验收 `A01`（Go 侧）、`A02`、`A03`（打包产物部分）。
- 工作范围与直接依赖：
  - 可写文件：`relays/mirror-relay/**`、`scripts/build-relay.sh`、本子任务文档进度区。
  - 共享约束：只读引用 `protocol/mirror-v1/SPEC.md` 与 `protocol/mirror-v1/fixtures/frames.json`，禁止修改 `.NET` 工程与 `protocol/mirror-v1/`；严禁引入除 `github.com/coder/websocket` 外的第三方 Go 依赖。
  - 直接依赖：`T01`（`protocol/mirror-v1/SPEC.md` 与 `fixtures/frames.json` 定稿）。
- 技术方案与检查：
  - `protocol/v1`：完整实现 8 字节大端帧编解码、载荷结构、错误码、`agentId` 校验，读取 `../../../../protocol/mirror-v1/fixtures/frames.json` 断言逐字节 wire 匹配及非法帧拒绝；
  - `internal/config`：实现直连 TLS / `trusted-proxy` / `--allow-insecure-http` 三模式配置校验，以及 `AgentStore`（`agents.json` 仅存 `sha256:<hex>`、原子 temp+fsync+rename、`0600`、`add/list/rotate/revoke`、TOFU `--auto-register` 与 `--max-agents`、常量时间校验）；
  - `internal/registry`：实现 `TunnelSession`（`controlCh` 严格抢占 `dataCh`、心跳与超时断连、单调 `generation` 原子替换旧会话并关旧连 `4001`）与 `StreamHandle`（收件箱上限、背压窗口、安全并发清理）；
  - `internal/server`：实现 `/healthz`、`/v1/agents`（Bearer 鉴权：比对 `--api-token` 或任一未撤销 `agentSecret`）、`/tunnel/v1`、`/exec/v1`（`EXEC_OPEN` 双向帧与 `STREAM_WINDOW` 桥接，绝不落盘或打印 `callerToken`；以及 `PING` 端到端 RTT 探测）；
  - `cmd/mirror-relay`：实现 `serve`、`agent <add|list|rotate|revoke>`、`version` 子命令、环境变量叠加、优雅停机（支持 `:0` 监听并在启动日志输出实际地址）；
  - `Dockerfile`（多架构无根运行时）与 `scripts/build-relay.sh`（5 平台 + `checksums.txt`）；
  - 必跑检查：`go vet ./...`、`go test -race -count=1 ./...`、`bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist`。

## Handoff and reception / 交接与接收

- 分配与授权：权威登记见 `docs/plan/20261217-mirror-mvp.md`（`rev-1`），分配编号 `A-T02-1`，执行者 `Go中继开发（<internal-id>）`，授权依据频道 `<internal-id>` 消息 `#3`，频道任务短号 `T2`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 7ddff7c + T01`），前置依赖 `T01` 已验收通过（`protocol/mirror-v1/SPEC.md` 与 `protocol/mirror-v1/fixtures/frames.json` 已锁定）。
- 回报位置与渠道：更新本文件“进展与交付”章节并维护频道任务 `T2` 状态，完成后在频道 `<internal-id>` 通过 `message_publish` @ `产品` 汇报。
- 接收记录：2026-12-17 13:02，执行者 `Go中继开发（<internal-id>）` 已接收分配 `A-T02-1`（频道任务 `T2`），已核对 `protocol/mirror-v1/SPEC.md`、`fixtures/frames.json` 与写入边界，进入实施。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部实现与验证（`done`），无阻塞。
- 交付：
  - `relays/mirror-relay/go.mod`、`relays/mirror-relay/go.sum`（独立 module `github.com/leoninew/dotrack-mirror/relays/mirror-relay`，Go 1.24+，第三方依赖仅 `github.com/coder/websocket v1.8.15`）；
  - `relays/mirror-relay/protocol/v1/`（`frames.go`、`errors.go`、`protocol_test.go`）：8 字节大端帧编解码、14 种帧类型、标志位、载荷结构体、11 种错误码、`agentId` 正则校验与控制优先级判定，直接读取 `../../../../protocol/mirror-v1/fixtures/frames.json` 逐字节验证全部 12 条 `jsonSamples`、6 条 `binarySamples`、6 条 `invalidFrames` 及全部常量与标识符；
  - `relays/mirror-relay/internal/config/`（`config.go`、`agents.go`、`config_test.go`）：直连 TLS / `--trusted-proxy` + `--public-origin https://...`（含 `--trusted-proxy-cidrs`）/ `--allow-insecure-http` 三模式严格互斥校验、环境变量覆盖、`AgentStore`（仅持久化 `sha256:<hex>`、原子 temp+fsync+rename、Unix `0600`、常量时间比对、`add/list/rotate/revoke`、TOFU `--auto-register` >=16 字符与 `--max-agents` 上限且永不复活已撤销节点）；
  - `relays/mirror-relay/internal/registry/`（`stream.go`、`session.go`、`registry.go`、`registry_test.go`）：`TunnelSession`（`controlCh` 严格抢占 `dataCh`、单调 `generation` 原子替换并以 WS `4001` 关闭旧连、双向心跳与超时立即驱逐、并发关联 `Probe`）、`StreamHandle`（收件箱上限溢出保护 `stream_overflow` 防 OOM、最大并发流配额与安全清理）；
  - `relays/mirror-relay/internal/server/`（`server.go`、`exec.go`、`server_test.go`）：`GET /healthz`、`GET /v1/agents`（Bearer 常量时间比对 `--api-token` 或未撤销 `agentSecret`，失败 `401`）、`GET /tunnel/v1`、`GET /exec/v1`（`EXEC_OPEN` 双向流帧 + `EXEC_SIGNAL` + 双向 `STREAM_WINDOW` 透传且零日志/落盘 `callerToken`，`PING` 端到端 RTT 探针与离线重置）、`trusted_proxy` CIDR/HTTPS 校验及 `:0` 随机端口实际地址日志；
  - `relays/mirror-relay/cmd/mirror-relay/`（`main.go`、`main_test.go`）：`serve`、`agent <add|list|rotate|revoke>`、`version` CLI 与优雅停机；
  - `relays/mirror-relay/Dockerfile`（多架构构建 + Alpine non-root `relay` 运行时）；
  - `scripts/build-relay.sh`（5 平台交叉编译 + 标准 `sha256sum` 格式 `checksums.txt` 自检）。
- 版本和证据：
  - 工作基线：`develop @ 7ddff7c + T01`（严格仅写入 `relays/mirror-relay/**`、`scripts/build-relay.sh` 与本任务文档，未触碰 `protocol/mirror-v1/`、`plugins/`、`tests/` 及根 `.NET` 配置）。
  - 5 平台产物已输出至 `./artifacts/relay-dist/`（`linux/amd64`、`linux/arm64`、`windows/amd64`、`darwin/arm64`、`darwin/amd64` + `checksums.txt`）。
- 检查和验收：
  - Windows 本机（`go1.25.12`）：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` 5/5 包全部通过；
  - Linux 容器（`golang:1.25`，含完整 CGO `-race` 与 Unix `0600` 权限校验）：`docker run --rm -v "<workspace>/dotrack-mirror:/src" -w /src/relays/mirror-relay golang:1.25 go test -race -count=1 ./...` 5/5 包全部通过（0 竞态）；
  - 5 平台打包验证（Git Bash）：`scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist` 全部 5 产物编译成功且 `sha256sum -c checksums.txt` 5/5 `OK`，Windows 二进制实测 `version --json` 返回 `version: 0.1.0, protocolVersion: 1`。
- 风险与未完成项：无（说明：Windows 宿主机未安装 `gcc` 无法开启本机 `CGO_ENABLED=1`，已通过本机 `docker` 的 `golang:1.25` 容器完成完整 `go test -race -count=1 ./...` 验证）。
