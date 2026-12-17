# Verification / 验证：mirror-unified-identity

最后修改时间: 2026-12-17 17:32:00

## Review status / 审查状态

Accepted

## Scope and baseline / 验证范围与基线

- 意图文档：`docs/intent/20261217-mirror-unified-identity.md`（状态：`Accepted`，依据频道 `<internal-id>` 消息 `#74`–`#75` 授权，明确不做 `agentSecret` / `agents.json v1` / 无签名 E2EE 向前兼容）。
- 总计划文档：`docs/plan/20261217-mirror-unified-identity.md`（方案修订：`rev-1`，状态：`Accepted`）。
- 子任务交付：`T01`–`T05` 全部完成并通过主责真实 diff 审查与独立复测（频道 `<internal-id>` 任务 `T16`–`T20` 全部 `done`）。
- 验证基线：`develop @ 786dd44`（阶段 1–3 + `Dockerfile.cn` + 流水线 `STDIN_DATA(FIN)` 竞态修复）+ 阶段 4 完整工作区改动；本机工具链 `.NET SDK 8.0.428` / `10.0.405`、`Go 1.25.12`、`Python 3.13.11`、Docker `golang:1.25`、本地 `DotRack 0.0.2` feed（`./artifacts/dotrack-feed`）与真实 `DotRack.Host` 双目标产物。

## Acceptance verification / 验收核对（D01–D05）

| 验收编号 | 验收要求摘要 | 核对结果 | 实测证据 |
| --- | --- | --- | --- |
| **D01** | 跨语言 `mirror-v1` 统一 Ed25519 身份协议（`AUTH_CHALLENGE (6)`、`AUTH_RESPONSE (7)`、纯 Ed25519 `AUTH_HELLO`、HTTP API 签名头、配对 Agent 钉扎与 E2EE 防 MITM 签名）及共享夹具逐字节一致 | **PASS** | `protocol/mirror-v1/SPEC.md`、更新后的 `frames.json`/`device_auth.json`/`stage3.json` 与新增 `unified_identity.json`（RFC 8032 Vector 2 确定性公钥、指纹、`tunnelAuth`/`relayApiAuth`/`e2eeHandshakeAuth` 3 套签名及 6 条控制帧样本）；Go `protocol/v1` 与 .NET `ProtocolFixtureContractTests`（`net8.0` + `net10.0`）逐字节核验全通过（含篡改签名与错钥钉扎负向测试） |
| **D02** | Go 中继纯 Ed25519 隧道握手、Schema v2 `agents.json`（拒绝 v1）、`GET /v1/agents*` Bearer + Ed25519 签名双模鉴权、`PAIR_DECISION` 核验透传与 CLI 公钥管理（零新增外部依赖） | **PASS** | `relays/mirror-relay/go.mod` 外部依赖仍仅 `github.com/coder/websocket v1.8.15`；Windows `go vet`/`go test` 6/6 包 PASS + Docker `golang:1.25` `go test -race -count=1 ./...` 6/6 包 PASS（0 data race，覆盖 Linux `0600` 权限）；生产代码 0 处 `AgentSecret`/`SecretHash`/`VerifyAnyActiveSecret` 残留 |
| **D03** | .NET 零配置 `mirror agent`（`-a` 可选默认规范化 `hostname`、自动 Ed25519 身份初始化）、彻底移除 `agent-secret` / `DOTRACK_MIRROR_AGENT_SECRET`、`targets`/`caps` 自动 Ed25519 签名 | **PASS** | `Stage4UnifiedIdentityTests`、`CredentialAndAuthTests`、`AgentExecutionTests` 与跨进程 E2E `ZeroConfigHostnameAgent_SchemaV2Store_SignedApiDiscovery_AndStrictAllowlistLifecycle_WorkEndToEnd`（双目标）全通过：零配置无 `-a` 无密钥直接上线并生成 Schema v2 `agents.json`；`mirror auth set agent-secret` 返回用法错误 `2`；无 `--api-token` 下已注册节点自动签名通过 `targets`/`caps`，未注册或已撤销节点返 `255`（`unauthorized`） |
| **D04** | 配对持久化钉扎 Agent 公钥三元组至 `paired-targets.json`；`mirror exec --e2ee` 强制校验 Agent Ed25519 握手签名与钉扎公钥防中继 MITM | **PASS** | `Stage4UnifiedIdentityTests`、`MirrorDeviceAuthE2ETests` 与跨进程 E2E `E2eeAntiMitm_PinnedAgentKeySucceeds_AndAgentKeySwapAbortsWithE2eeHandshakeFailed`（双目标）全通过：配对输出与 `paired-targets.json` 精确匹配 Agent 的 `deviceId`/`publicKey`/`fingerprint`；合法签名 `--e2ee` 执行成功；远端更换 Ed25519 密钥（模拟中继 MITM/顶替）后客户端立即以 `255` + `e2ee_handshake_failed` 中止且零输出泄露 |
| **D05** | 全量双目标（`net8.0` & `net10.0`）单测与真实跨进程 E2E 全绿、文档同步清理、静态红线扫描零违规、双目标打包与 5 平台中继构建通过 | **PASS** | `DotRack.Plugin.Mirror.Tests` 94/94 × 2 PASS；`DotRack.Plugin.Mirror.E2E.Tests` 12/12 × 2 PASS（阶段 1 4 组 + 阶段 2 3 组 + 阶段 3 3 组 + 阶段 4 2 组全绿）；`README.md` 与 `docs/guides/mirror-usage.md` 已同步更新并清理旧 `agent-secret` 引导；5 平台 `build-relay.sh` 校验和 5/5 OK；`pack-plugins.sh` 0 警告打包；静态红线扫描 0 命中，`git diff --check` 0 错误 |

## Command execution log / 实际执行命令与结果

1. **Go 静态检查与单元测试（Windows 本机 `go1.25.12`）**：
   ```bash
   cd relays/mirror-relay && go vet ./... && go test -count=1 ./...
   ```
   结果：**PASS**（6/6 包全部通过：`cmd/mirror-relay`、`internal/config`、`internal/pairing`、`internal/registry`、`internal/server`、`protocol/v1`）。

2. **Go 竞态检测与 Unix `0600` 权限校验（Linux 容器 `golang:1.25`）**：
   ```bash
   docker run --rm -v "<workspace>/dotrack-mirror:/work" -w /work/relays/mirror-relay golang:1.25 go test -race -count=1 ./...
   ```
   结果：**PASS**（6/6 包全部通过，0 data race）。

3. **5 平台中继构建与 SHA-256 校验和自检（Git Bash）**：
   ```bash
   bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
   ```
   结果：**PASS**（`linux-amd64`、`linux-arm64`、`windows-amd64.exe`、`darwin-arm64`、`darwin-amd64` 5/5 `sha256sum -c checksums.txt` OK）。

4. **.NET 双目标构建与全量单元 + 真实跨进程 E2E 测试（`net8.0` & `net10.0`）**：
   ```bash
   dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"
   dotnet test DotRack.Mirror.sln -c Release --no-build --verbosity normal
   ```
   结果：**PASS**
   - 编译：`0 Warning(s), 0 Error(s)`；
   - `DotRack.Plugin.Mirror.Tests`：`net8.0` **94/94 passed**，`net10.0` **94/94 passed**；
   - `DotRack.Plugin.Mirror.E2E.Tests`：`net8.0` **12/12 passed**（1.31 min），`net10.0` **12/12 passed**（1.41 min）。

5. **插件双目标打包脚本（Git Bash）**：
   ```bash
   bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed
   ```
   结果：**PASS**（0 Warning(s), 0 Error(s)），产出 `artifacts/packages/DotRack.Plugin.Mirror.0.1.0.nupkg`（SHA-256 `740d5de553c74a45c048138bf2a306823391d2cb1a247dff72d90d8f48fabbb4`）。

6. **架构红线、废弃凭据清理与工作区卫生检查**：
   - 递归扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs` 匹配 `Console\.|BuildServiceProvider|DotRack\.(Core|Plugins|Host)|agent-secret|DOTRACK_MIRROR_AGENT_SECRET|AgentSecret`：**0 命中**；
   - 递归扫描 `relays/mirror-relay/**/*.go`（非测试文件）匹配 `AgentSecret|SecretHash|VerifyAnyActiveSecret|agentSecret|secretHash`：**0 命中**；
   - `git diff --check`：**0 错误**。

## Risks and environment notes / 风险、迁移与环境说明

- **破坏性升级（不做 `agents.json v1` / `agentSecret` 向前兼容）**：
  - 既有托管环境（如 Orbit 服务 `dotrack-mirror-relay` 挂载卷 `dotrack-mirror-relay-data:/var/lib/mirror-relay/agents.json`）在升级到阶段 4 镜像前，必须**清理或重置旧版 Schema v1 的 `agents.json`**（否则新中继启动会按契约报错 `unsupported agents store schema version: got 1, want 2`）；
  - 升级后各端直接更新 `DotRack.Plugin.Mirror.0.1.0.nupkg` 并重启 `dotrack mirror agent`（零配置自动绑定本机 Ed25519 公钥），随后客户端重新执行一次 `dotrack mirror pair` 以钉扎 Agent 公钥即可开启防中继 MITM 的 `--e2ee`。
- **本地 `DotRack 0.0.2` Feed**：在 `DotRack.Sdk 0.0.2` 发布至 NuGet.org 前，仍需通过 `./artifacts/dotrack-feed`（`RestoreAdditionalProjectSources`）构建打包。
- **未直接实测的外部环境**：GitHub Releases 公网真实下载与原生 macOS/Linux 桌面密钥环未在本 Windows 宿主机实测；Linux 竞态与 `0600` 权限已在 `golang:1.25` 容器内验证。

## Suggested commit message / 建议提交信息

（按约定未擅自执行 `git commit`/`git push`，待用户确认后提交）

```text
feat(mirror)!: unify agent and client authentication on Ed25519 device identity with E2EE MITM protection

- Extend mirror-v1 protocol with AUTH_CHALLENGE (6) / AUTH_RESPONSE (7), Ed25519 HTTP API signing headers, pairing agent key pinning, mandatory Agent Ed25519 signatures on EXEC_STARTED.e2ee, and RFC 8032 Vector 2 unified_identity.json fixtures
- Upgrade Go mirror-relay to Schema v2 public-key-only agents.json (rejecting v1), 3-step Ed25519 tunnel handshake, dual-mode Bearer/Ed25519 /v1/agents* auth, pairing key verification, and key-based agent CLI
- Upgrade DotRack.Plugin.Mirror to zero-config hostname-default mirror agent using persistent Ed25519 identity, remove agent-secret and DOTRACK_MIRROR_AGENT_SECRET, pin agent keys on pair, enforce anti-MITM E2EE handshake verification, and sign targets/caps requests automatically
- Upgrade full dual-target unit and real cross-process E2E suites (net8.0 & net10.0) and refresh README and usage guide
```
