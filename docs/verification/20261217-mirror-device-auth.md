# Verification / 验证：mirror-device-auth

最后修改时间: 2026-12-17 14:10:00

## Review status / 审查状态

Accepted

## Scope and baseline / 验证范围与基线

- 意图文档：`docs/intent/20261217-mirror-device-auth.md`（状态：`Accepted`）
- 总计划文档：`docs/plan/20261217-mirror-device-auth.md`（方案修订：`rev-1`，状态：`Accepted`）
- 子任务交付：`T01`–`T05` 全部完成并通过主责真实 diff 审查与独立复测（频道 `<internal-id>` 任务 `T6`–`T10` 全部 `done`）。
- 验证基线：`develop @ 8cd31bc`（阶段 1 `mirror-mvp`）+ 阶段 2 完整工作区改动；本机工具链 `.NET SDK 8.0.428` / `10.0.405`、`Go 1.25.12`、`Python 3.13.11`、Docker `golang:1.25`、本地 `DotRack 0.0.2` feed（`./artifacts/dotrack-feed`）与真实 `DotRack.Host` 双目标产物。

## Acceptance verification / 验收核对（B01–B06）

| 验收编号 | 验收要求摘要 | 核对结果 | 实测证据 |
| --- | --- | --- | --- |
| **B01** | 跨语言 `mirror-v1` 控制帧 `10..17` 与 RFC 8032 Ed25519 共享夹具双向一致 | **PASS** | `protocol/mirror-v1/SPEC.md`、`fixtures/frames.json` 与 `fixtures/device_auth.json`（RFC 8032 Test Vector 1 密钥对、指纹 `21fe31dfa154a261`、`pair-proof` 与 `device-auth` 签名、8 帧 wire 样本）；Go `protocol/v1` 与 .NET `ProtocolFixtureContractTests`（`net8.0` + `net10.0`）逐字节双向核验全通过 |
| **B02** | Go 中继配对代理、设备认证 RPC、限流与 `GRANT_REVOKED` 在线即时清流（零新增外部依赖） | **PASS** | `relays/mirror-relay/go.mod` 外部依赖仍仅 `github.com/coder/websocket v1.8.15`（Ed25519 全用 Go 标准库 `crypto/ed25519`）；Windows `go vet`/`go test` 6/6 包 PASS + Docker `golang:1.25` `go test -race -count=1 ./...` 6/6 包 PASS（0 race），覆盖 `/v1/pairings`（`X-Mirror-Claim-Secret` 常量时间校验）、`/v1/auth/challenge`、`/v1/auth/exchange`、`429` 限流、`GRANT_REVOKED` 精准中止匹配 `grantId` 在途流并回发 `ACK`、敏感令牌零日志泄漏 |
| **B03** | 本地 Ed25519 设备身份管理（`mirror device init/show/rotate`），私钥仅存 `ISecretStore`、轮换即刻失效旧授权 | **PASS** | 单测 `DeviceIdentityAndTrustTests` + 跨进程 E2E `DeviceIdentity_InitShowRotate_PrivateKeySecretStoreIsolation_AndDoctorHealthy_WorkEndToEnd` & `ZeroTrustPairing_...`（双目标）：私钥仅入 `config/secrets/dotrack.mirror.json`（键 `device-private-key`），`device.json`/`config.json`/`device show` 零泄露；`device rotate` 同步清除 `ISecretStore` 缓存 `device-grant-token:*` 并立即拦截旧授权（`invalid_device_signature`）直至重配 |
| **B04** | 首次 6 位确认码配对（`pair` + `trust pending/approve/reject`）与后续免确认静默 `exec`（含 Agent 重启自动刷新免重配） | **PASS** | 跨进程 E2E `ZeroTrustPairing_SilentRepeatedExec_AgentRestartPersistence_Reject_AndKeyRotation_WorkEndToEnd`（双目标）全通过：无 `callerToken` 启动 Agent（`--auth-mode auto` fail-closed）→ 未配对拒绝 `255`（`device_not_trusted`）→ 6 位确认码配对批准落盘 `trusted-devices.json` & `paired-targets.json` → 多次静默 `mirror exec` 成功且缓存 `device-grant-token:<agentId>` → 重启 `mirror agent` 后无需重配静默刷新通过 → `trust reject` 返 `255`（`pairing_rejected`） |
| **B05** | 在线即时撤销（中断在途命令并清理整棵远端进程树、不影响其他设备）与离线撤销（重启仍拒绝）及审计日志记录 | **PASS** | 跨进程 E2E `DeviceRevocation_OnlineInstantKill_OfflineRestartReject_MultiDeviceIsolation_AndAuditLog_WorkEndToEnd`（双目标）全通过：在线 `trust revoke dev-e2e-alpha` 触发 `[mirror:revoked]` + `[mirror:revoked-ack]`，在途 `mirror exec` 即刻以 `255`（`device_revoked`）退出且远端孙进程无残留，同隧道 `dev-e2e-beta` 不受影响；离线 `trust revoke <grant2>` 重启 Agent 后拒绝 `255`（`device_revoked`）；`audit.jsonl` 准确记录 `clientDeviceId`/`grantId`/`authMethod="device"` 且不含 `agentSecret` 或 `mdt_` 令牌 |
| **B06** | 阶段 1 `callerToken` 向后兼容零回归、`BouncyCastle.Cryptography` 双目标无警告打包与 `dotrack doctor --skip-network` 健康 | **PASS** | `scripts/pack-plugins.sh` 无警告打包 `DotRack.Plugin.Mirror.0.1.0.nupkg`（双目标均内置 `BouncyCastle.Cryptography.dll`）；双目标 `DotRack.Plugin.Mirror.Tests` 54/54 × 2 PASS + `DotRack.Plugin.Mirror.E2E.Tests`（阶段 1 全部 4 个 E2E + 阶段 2 全部 3 个 E2E）7/7 × 2 PASS；`dotrack doctor --skip-network` 返回 `healthy: true`, `summary.fail: 0` |

## Lead review & integration fixes / 主责审查与集成阶段修复记录

1. **Windows 审计日志共享读竞态加固**：将 `AuditLogWriter` 文件打开模式调整为 `FileShare.ReadWrite`，并加固 `AgentExecutionTests.WaitForFileLinesAsync` 使用 `FileShare.ReadWrite | FileShare.Delete` 共享读取与瞬态 `IOException` 重试。
2. **密钥轮换缓存即时失效**：在 `DeviceIdentityStore.Rotate` 与 `EnsureInitialized(Force = true)` 中增加 `ClearCachedDeviceGrantTokens`，轮换或强制重置 Ed25519 密钥对时即刻清除 `ISecretStore` 中的 `device-grant-token:*` 缓存，消除旧短期令牌残留窗口。
3. **在线撤销/断开时 Windows 进程树清理竞态修复（真实跨进程 E2E 暴露并验证）**：在 `RemoteProcessExecutor.ActiveStream` 中新增 `DetachProcess()` 互斥保护，并将 `AbortInternal` 调整为在持锁状态下先完成 `Process.Kill(entireProcessTree: true)` 再取消 I/O 泵，彻底杜绝 `using (process)` 在 Windows 遍历子进程前提前释放进程句柄导致孙进程残留。
4. **双目标并行 E2E 打包互斥锁**：将 E2E 夹具升级为共享 `[Collection("MirrorE2E")]` 并在 `MirrorE2EFixture.PackMirrorPluginAsync` 增加跨进程锁文件，消除 `dotnet test DotRack.Mirror.sln` 并行运行 `net8.0` 与 `net10.0` 宿主时的 `.nuspec` 写入冲突。

## Command execution log / 实际执行命令与结果

1. **Go 静态检查与单元测试（Windows 本机 `go1.25.12`）**：
   ```bash
   cd relays/mirror-relay && go vet ./... && go test -count=1 ./...
   ```
   结果：**PASS**（`cmd/mirror-relay`、`internal/config`、`internal/pairing`、`internal/registry`、`internal/server`、`protocol/v1` 6/6 包全部通过）。

2. **Go 竞态检测与 Unix 权限校验（Linux 容器 `golang:1.25`）**：
   ```bash
   docker run --rm -v "$(pwd):/repo" -w /repo/relays/mirror-relay golang:1.25 sh -c "go vet ./... && go test -race -count=1 ./..."
   ```
   结果：**PASS**（6/6 包全部通过，0 data race）。

3. **5 平台中继打包与校验和自检**：
   ```bash
   bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
   ```
   结果：**PASS**（5 平台二进制 + `checksums.txt`，`sha256sum -c checksums.txt` 5/5 `OK`）。

4. **.NET 双目标构建与全量单元 + 跨进程 E2E 测试（`net8.0` & `net10.0`）**：
   ```bash
   dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"
   dotnet test DotRack.Mirror.sln -c Release --no-build
   ```
   结果：**PASS**
   - 编译：`0 Warning(s), 0 Error(s)`；
   - `DotRack.Plugin.Mirror.Tests`：`net8.0` **54/54 passed**，`net10.0` **54/54 passed**；
   - `DotRack.Plugin.Mirror.E2E.Tests`：`net8.0` **7/7 passed**（39 s），`net10.0` **7/7 passed**（43 s）。

5. **插件双目标打包脚本与产物核验**：
   ```bash
   bash scripts/pack-plugins.sh --skip-tests --output ./artifacts/packages
   ```
   结果：**PASS**，产出 `DotRack.Plugin.Mirror.0.1.0.nupkg`（SHA-256 `58f78b0692b6aa3ab4a9200c83a55f10e3140f472f7d6b9b97fb6f967b8462db`），包内包含 `dotrack-plugin.json`、`dotrack/net8.0/BouncyCastle.Cryptography.dll` 与 `dotrack/net10.0/BouncyCastle.Cryptography.dll`。

6. **架构红线与工作区卫生检查**：
   - 递归扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs` 匹配 `Console\.|BuildServiceProvider|DotRack\.(Core|Plugins|Host)`：**0 命中**；
   - `git diff --check`：**0 错误**。

## Risks and environment notes / 风险与环境说明

- **本地 `DotRack 0.0.2` Feed**：在 `DotRack.Sdk 0.0.2` 发布至 NuGet.org 前，仍需通过 `./artifacts/dotrack-feed`（`RestoreAdditionalProjectSources`）构建打包。
- **未直接实测的外部环境**：
  - GitHub Releases 公网真实下载、多架构 `docker buildx` 镜像推送以及原生 Linux/macOS 桌面密钥环（macOS Keychain / Linux libsecret）未在本 Windows 宿主机直接实测；Unix `0600` 权限与 Go 竞态检测已在 Linux `golang:1.25` 容器内实测，插件密钥隔离已在 Windows 独立 `DOTRACK_HOME` 实测。

## Suggested commit message / 建议提交信息

（按约定未擅自执行 `git commit`/`git push`，待用户确认后提交）

```text
feat(mirror): implement stage 2 mirror-device-auth zero-trust Ed25519 pairing and revocation

- Extend mirror-v1 protocol with control frames 10..17, RFC 8032 Ed25519 signing rules, and shared device_auth.json contract fixtures
- Add pairing broker, rate limiting, /v1/pairings and /v1/auth/* endpoints, and GRANT_REVOKED stream abortion to Go mirror-relay with zero new external dependencies
- Add Ed25519 device identity, multi-process atomic trust store, mirror device/pair/trust commands, silent challenge-exchange exec auth, online/offline revocation, and --auth-mode compatibility to DotRack.Plugin.Mirror
- Fix Windows process-tree disposal race on stream abort, add dual-target cross-process device-auth E2E tests, and update README and usage guide
```
