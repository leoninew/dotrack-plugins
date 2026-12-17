# Verification / 验证：mirror-mvp

最后修改时间: 2026-12-17 13:33:00

## Review status / 审查状态

Accepted

## Scope and baseline / 验证范围与基线

- 意图文档：`docs/intent/20261217-mirror-mvp.md`（状态：`Accepted`）
- 总计划文档：`docs/plan/20261217-mirror-mvp.md`（方案修订：`rev-1`，状态：`Accepted`）
- 子任务交付：`T01`–`T05` 全部完成并通过主责真实 diff 审查与独立复测（频道 `<internal-id>` 任务 `T1`–`T5` 全部 `done`）。
- 验证基线：`develop @ 7ddff7c` + 阶段 1 完整工作区改动；本机工具链 `.NET SDK 8.0.428` / `10.0.405`、`Go 1.25.12`、`Python 3.13.11`、本地 `DotRack 0.0.2` feed（`./artifacts/dotrack-feed`）与真实 `DotRack.Host` 双目标产物。

## Acceptance verification / 验收核对（A01–A06）

| 验收编号 | 验收要求摘要 | 核对结果 | 实测证据 |
| --- | --- | --- | --- |
| **A01** | 仓骨架与跨语言 `mirror-v1` 协议契约（Go & .NET 共享夹具双向一致） | **PASS** | `protocol/mirror-v1/SPEC.md` + `fixtures/frames.json`（12 json + 6 binary + 6 invalid 样本）；Go `protocol/v1` 与 .NET `ProtocolFixtureContractTests`（`net8.0` + `net10.0`）逐字节核验全通过 |
| **A02** | Go 中继三模式、`agents.json` SHA-256 哈希存储、控制帧抢占、窗口流控、心跳、`generation` 替换 | **PASS** | `go.mod` 仅依赖 `github.com/coder/websocket v1.8.15`；Windows `go vet`/`go test` 5/5 包 PASS + Docker `golang:1.25` Linux `go test -race -count=1 ./...` 5/5 包 PASS（0 race，含 Unix `0600` 校验） |
| **A03** | 5 平台中继二进制 + `checksums.txt` 与插件按需下载/SHA-256 强校验/篡改拒绝/`--binary` 启停 | **PASS** | `scripts/build-relay.sh --version 0.1.0` 产出 5 平台二进制与 `checksums.txt`（`sha256sum -c` 5/5 OK）；单测 `RelayBinaryManagerTests` 与跨进程 E2E `RelayDownload_VerifySha256_TamperReject_AndBinaryStartStop_WorkEndToEnd` 双目标全通过 |
| **A04** | 真实 Go 中继 + 双目标 `DotRack.Host` 端到端命令镜像（`argv[]`/`--shell`/`--` 透传/二进制流/精确退出码/`--output json`/`targets`/`ping`） | **PASS** | `AgentRelayExec_StreamingBinaryPassthroughExitCodesJsonTargetsAndPing_WorkEndToEnd` 在 `net8.0` 与 `net10.0` 均通过（含 `--help`/`--output`/`--verbose`/`--no-plugin` 透传、含 `0x00`/`0xFF` 原始二进制 `stdin`→`stdout`、`0`/`1`/`42`/`127` 与命令不存在 `127`、`--shell`/`--cwd`/`-e`、`--output json` 纯净度） |
| **A05** | 鉴权拒绝、进程树清理无孙进程残留、大输出背压不 OOM、中继重启自动重连、`ISecretStore` 隔离与 `0600` 审计日志 | **PASS** | `SecurityReliability_AuthRejectTimeoutProcessTreeBackpressureReconnectAndAudit_WorkEndToEnd`（双目标）+ `AgentExecutionTests`/`MirrorExecCommandTests` 全通过：错 `agentSecret` 返回 `255`、错 `callerToken` 本地拒绝 `255`、离线 `255`、`--timeout 2` 清理孙进程无残留、4 MiB 输出（8× 512 KiB 窗口）SHA-256 完整一致、中继同端口重启后 Agent 自动重连恢复、`dotrack.mirror.json` 隔离落盘不进 `config.json`、`audit.jsonl` 无明文泄露 |
| **A06** | `DotRack.Sdk 0.0.2` 无警告双目标打包、独立 `DOTRACK_HOME` 安装与 `dotrack doctor --skip-network` 健康 | **PASS** | `scripts/pack-plugins.sh` 无警告打包 `DotRack.Plugin.Mirror.0.1.0.nupkg`；双目标 E2E `PluginInstall_DoctorHealthy_AndAuthSecretStoreIsolation_WorkEndToEnd` 通过 `dotrack plugin install` + `dotrack doctor --skip-network --output json`（`healthy: true`, `summary.fail: 0`）+ `dotrack plugin info`（`status: "healthy"`） |

## Command execution log / 实际执行命令与结果

1. **Go 静态检查与单元测试（Windows 本机 `go1.25.12`）**：
   ```bash
   cd relays/mirror-relay && go vet ./... && go test -count=1 ./...
   ```
   结果：**PASS**（`cmd/mirror-relay`、`internal/config`、`internal/registry`、`internal/server`、`protocol/v1` 5/5 包全部通过）。

2. **Go 竞态检测与 Unix 权限校验（Linux 容器 `golang:1.25`）**：
   ```bash
   docker run --rm -v "$(pwd):/src" -w /src/relays/mirror-relay golang:1.25 go test -race -count=1 ./...
   ```
   结果：**PASS**（5/5 包全部通过，0 data race）。

3. **5 平台中继打包与校验和自检**：
   ```bash
   bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
   ```
   结果：**PASS**（产出 `linux/amd64`、`linux/arm64`、`windows/amd64`、`darwin/arm64`、`darwin/amd64` 共 5 份二进制与 `checksums.txt`，`sha256sum -c checksums.txt` 5/5 `OK`）。

4. **.NET 双目标构建与全量单元 + 跨进程 E2E 测试（`net8.0` & `net10.0`）**：
   ```bash
   dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"
   dotnet test DotRack.Mirror.sln -c Release --no-build --logger "console;verbosity=normal"
   ```
   结果：**PASS**
   - 编译：`0 Warning(s), 0 Error(s)`；
   - `DotRack.Plugin.Mirror.Tests`：`net8.0` **44/44 passed**，`net10.0` **44/44 passed**；
   - `DotRack.Plugin.Mirror.E2E.Tests`：`net8.0` **4/4 passed**，`net10.0` **4/4 passed**。

5. **插件双目标打包脚本**：
   ```bash
   bash scripts/pack-plugins.sh --skip-tests --output ./artifacts/packages
   ```
   结果：**PASS**，产出 `DotRack.Plugin.Mirror.0.1.0.nupkg`（SHA-256 `d801120a98b881d15a6bcebef51e2044e68de08440535e58bfb0eac7ac229a08`）。

6. **架构红线与工作区卫生检查**：
   - 扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs` 匹配 `Console\.|BuildServiceProvider|DotRack\.(Core|Plugins|Host)`：**0 命中**；
   - `git diff --check`：**0 错误**。

## Risks and environment notes / 风险与环境说明

- **本地 `DotRack 0.0.2` Feed**：在 `DotRack.Sdk 0.0.2` 正式推送至公有 NuGet.org 之前，本地与 CI 需传入 `-p:RestoreAdditionalProjectSources`（`scripts/pack-plugins.sh` 已自动探测 `./artifacts/dotrack-feed`）；待 NuGet.org 上架 `0.0.2` 后可直接零参数还原构建。
- **尚未覆盖的外部环境**：
  - GitHub Releases 公网真实下载未执行（仓库远程与 `v0.1.0` Release 尚未发布），下载与 SHA-256 强校验/篡改拒绝均已通过本地 loopback HTTP Mock 完整实测；
  - `relays/mirror-relay/Dockerfile` 未在本机执行多架构 `docker buildx` 推送，但 Dockerfile 已按 `golang:1.25-alpine` → `alpine:3.21` non-root 规范编写并在同版本 `golang:1.25` 容器内通过了 `go test -race`；
  - Linux / macOS 实机真机终端未在本 Windows 宿主机直接执行，`audit.jsonl` / `agents.json` 的 Unix `0600` 与 `mirror-relay` Unix `0755` 逻辑已在代码与 Linux 容器 Go 测试中核验。

## Suggested commit message / 建议提交信息

（按约定未擅自执行 `git commit`/`git push`，待用户确认后分批或整体提交）

```text
feat(mirror): implement stage 1 mirror-mvp protocol, Go relay, DotRack plugin, and dual-target E2E

- Add cross-language mirror-v1 binary framing specification and shared test fixtures
- Implement lightweight Go multi-platform mirror-relay with TLS/trusted-proxy/HTTP modes, SHA-256 agent store, prioritized control framing, sliding-window flow control, Dockerfile, and 5-platform build script
- Implement dual-target (net8.0;net10.0) DotRack.Plugin.Mirror with mirror relay/auth/targets/ping/agent/exec commands, ISecretStore credential isolation, process-tree cleanup, and 0600 audit logging
- Add dual-target unit/contract tests, real cross-process Go relay + DotRack.Host E2E suite, packaging script, and usage/operations documentation
```
