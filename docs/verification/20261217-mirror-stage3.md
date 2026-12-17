# Verification / 验证：mirror-stage3

最后修改时间: 2026-12-17 15:00:00

## Review status / 审查状态

Accepted

## Scope and baseline / 验证范围与基线

- 意图文档：`docs/intent/20261217-mirror-stage3.md`（状态：`Accepted`）
- 总计划文档：`docs/plan/20261217-mirror-stage3.md`（方案修订：`rev-1`，状态：`Accepted`）
- 子任务交付：`T01`–`T05` 全部完成并通过主责真实 diff 审查与独立复测（频道 `<internal-id>` 任务 `T11`–`T15` 全部 `done`）。
- 验证基线：`develop @ 0992bca`（阶段 1 `mirror-mvp` + 阶段 2 `mirror-device-auth`）+ 阶段 3 完整工作区改动；本机工具链 `.NET SDK 8.0.428` / `10.0.405`、`Go 1.25.12`、`Python 3.13.11`、Docker `golang:1.25`、本地 `DotRack 0.0.2` feed（`./artifacts/dotrack-feed`）与真实 `DotRack.Host` 双目标产物。

## Acceptance verification / 验收核对（C01–C06）

| 验收编号 | 验收要求摘要 | 核对结果 | 实测证据 |
| --- | --- | --- | --- |
| **C01** | 跨语言 `mirror-v1` 阶段 3 协议（`FlagEncrypted`、`18..19` 控制帧、4 种新错误码、能力载荷）与 RFC 7748 X25519 + HKDF-SHA256 + AES-256-GCM 共享夹具逐字节一致 | **PASS** | `protocol/mirror-v1/SPEC.md`、`fixtures/frames.json`（24 帧类型 / 24 错误码）与 `fixtures/stage3.json`（RFC 7748 Test Vector 1 共享密钥 `4a5d9d5ba4ce2de1728e3bf480350f25e07e21c947d19e3376f09b3c1e161742`、双向 HKDF 密钥/IV、4 条加密帧 wire 样本与 3 条控制/能力样本）；Go `protocol/v1` 与 .NET `ProtocolFixtureContractTests`（`net8.0` + `net10.0`）逐字节核验全通过 |
| **C02** | Go 中继能力查询（`GET /v1/agents?tag=`、`GET /v1/agents/{agentId}`）、任务控制代理（`POST /v1/jobs` + `JOB_CONTROL` 控制 RPC）与加密帧盲透传（零新增外部依赖） | **PASS** | `relays/mirror-relay/go.mod` 外部依赖仍仅 `github.com/coder/websocket v1.8.15`；Windows `go vet`/`go test` 6/6 包 PASS + Docker `golang:1.25` `go test -race -count=1 ./...` 6/6 包 PASS（0 race），覆盖标签过滤、单节点详情、`POST /v1/jobs` 限流与错误映射、零凭据日志泄露与 `FlagEncrypted` 盲透传 |
| **C03** | 远端策略引擎（白名单/黑名单/目录沙箱/禁 shell/危险环境变量拦截/按设备策略）与节点能力发现（`targets --tag` / `capabilities`） | **PASS** | `Stage3PolicyE2eeAliasTests`、`Stage3IntegrationTests` 与跨进程 E2E `PolicyEnforcement_AndCapabilityDiscovery_WorkEndToEnd`（双目标）全通过：验证 `targets --tag GPU` 与 `caps <agent>` 准确返回标签/策略/已探测工具；白名单命令成功，非法命令、`..` CWD 越权、`--shell` 与 `PATH` 覆盖均返 `255`（`policy_denied`）并在 `audit.jsonl` 记录 `policyReason` 且零凭据泄露 |
| **C04** | 可选端到端载荷加密（X25519 + HKDF-SHA256 + AES-256-GCM、`--e2ee` / `--require-e2ee`）与篡改/重放/降级防护 | **PASS** | `ProtocolFixtureContractTests` + `Stage3PolicyE2eeAliasTests` + `Stage3IntegrationTests`（篡改密文、伪造 `FlagFin`、重放 `seq`、明文降级、低阶全零点均拒绝）与跨进程 E2E `EndToEndEncryption_RequireE2ee_BinaryStdinStdout_AndLargeStream_WorkEndToEnd`（双目标）全通过：`--require-e2ee` 拒明文（`255`, `e2ee_required`），`--e2ee --raw` 通过真实 Go 中继完成原始二进制 `stdin`→`stdout` 与 1 MiB 多分片加密流（SHA-256 逐字节一致） |
| **C05** | 本地命令映射（`mirror alias` / `mirror run` / `export-shims`）与后台异步任务（`--detach` / `mirror jobs`）及进程树清理 | **PASS** | `Stage3PolicyE2eeAliasTests` + `Stage3IntegrationTests` 与跨进程 E2E `Aliases_Shims_AndDetachedJobs_LifecycleAndCancelTree_WorkEndToEnd`（双目标）全通过：覆盖 `alias set/list/show/remove/export-shims`（生成 POSIX sh 与 Windows `.cmd`）与 `mirror run`（经 E2EE 透传参数）；`--detach --e2ee` 互斥返 `2`；`--detach` 短任务 `status`/`logs`/`list` 完整闭环，长任务 `jobs cancel` 彻底终止远端孙进程无孤儿残留，不存在任务返 `255`（`job_not_found`） |
| **C06** | 全量阶段 1/2/3 零回归、零新增包双目标无警告打包与 `dotrack doctor --skip-network` 健康 | **PASS** | 双目标 `DotRack.Plugin.Mirror.Tests` 80/80 × 2 PASS；`DotRack.Plugin.Mirror.E2E.Tests`（阶段 1 4 组 + 阶段 2 3 组 + 阶段 3 3 组共 10 组真实跨进程 E2E）10/10 × 2 PASS；`scripts/pack-plugins.sh` 无警告打包 `DotRack.Plugin.Mirror.0.1.0.nupkg`；递归静态红线扫描 0 命中，`git diff --check` 0 错误 |

## Command execution log / 实际执行命令与结果

1. **Go 静态检查与单元测试（Windows 本机 `go1.25.12`）**：
   ```bash
   cd relays/mirror-relay && go vet ./... && go test -count=1 ./...
   ```
   结果：**PASS**（6/6 包全部通过）。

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

4. **.NET 双目标构建与全量单元 + 阶段 1/2/3 跨进程 E2E 测试（`net8.0` & `net10.0`）**：
   ```bash
   dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"
   dotnet test DotRack.Mirror.sln -c Release --no-build
   ```
   结果：**PASS**
   - 编译：`0 Warning(s), 0 Error(s)`；
   - `DotRack.Plugin.Mirror.Tests`：`net8.0` **80/80 passed**，`net10.0` **80/80 passed**；
   - `DotRack.Plugin.Mirror.E2E.Tests`：`net8.0` **10/10 passed**（57 s），`net10.0` **10/10 passed**（1 m 4 s）。

5. **插件双目标打包脚本**：
   ```bash
   bash scripts/pack-plugins.sh --skip-tests --output ./artifacts/packages
   ```
   结果：**PASS**，产出 `DotRack.Plugin.Mirror.0.1.0.nupkg`（SHA-256 `159d02de560700626008cbec02c9e618d29883115cb5ef4ae001454c98184b25`）。

6. **架构红线与工作区卫生检查**：
   - 递归扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs` 匹配 `Console\.|BuildServiceProvider|DotRack\.(Core|Plugins|Host)`：**0 命中**；
   - `git diff --check`：**0 错误**。

## Risks and environment notes / 风险与环境说明

- **本地 `DotRack 0.0.2` Feed**：在 `DotRack.Sdk 0.0.2` 发布至 NuGet.org 前，仍需通过 `./artifacts/dotrack-feed`（`RestoreAdditionalProjectSources`）构建打包。
- **未直接实测的外部环境**：
  - GitHub Releases 公网真实下载、多架构 `docker buildx` 镜像推送与原生 Linux/macOS 实机终端（含导出 POSIX sh 垫片的真机可执行性、原生桌面密钥环）未在本 Windows 宿主机实测；Go 竞态检测与 Unix `0600` 权限已在 Linux `golang:1.25` 容器内实测，POSIX sh / Windows `.cmd` 垫片生成与内容已在双目标单测及跨进程 E2E 中核验。

## Suggested commit message / 建议提交信息

（按约定未擅自执行 `git commit`/`git push`，待用户确认后提交）

```text
feat(mirror): implement stage 3 policy, capabilities, aliases, E2EE, and detached jobs

- Extend mirror-v1 protocol with FlagEncrypted, JOB_CONTROL frames 18..19, capability payloads, and RFC 7748 X25519+HKDF+AES-256-GCM fixtures
- Add tag-filtered agent listing, single-agent capability endpoint, and /v1/jobs control proxy to Go mirror-relay with zero new external dependencies
- Add agent policy allowlist/sandbox engine, capability discovery commands, local aliases/shims, X25519+AES-256-GCM stream E2EE, and detached job manager to DotRack.Plugin.Mirror
- Add dual-target unit and real cross-process Stage 3 E2E tests along with updated README and operations guide
```
