# Task / 子任务 T05：device-auth-e2e-and-docs

最后修改时间: 2026-12-17 13:58:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-device-auth.md`、`docs/plan/20261217-mirror-device-auth.md`（任务 `T05`，方案修订 `rev-1`）。
- 交付与验收：新增阶段 2 真实跨进程双目标 E2E 测试（`device init/show/rotate` → `pair` + `trust approve <code>` → 免确认连续 `exec` 含 Agent 重启免重配 → 在线即时撤销中断在途命令 + 离线撤销重启仍拒绝 → `callerToken` 向后兼容回归 + `dotrack doctor --skip-network` 健康校验），更新 `README.md` 与 `docs/guides/mirror-usage.md`，完成全量验证并输出 `docs/verification/20261217-mirror-device-auth.md`；归属验收 `B03`、`B04`、`B05`、`B06`。
- 工作范围与直接依赖：写 `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/mirror-usage.md`、`docs/verification/20261217-mirror-device-auth.md`；依赖 `T02`、`T04`（均已验收）。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `B-T05-1`（对应频道任务 `T10`，`<internal-id>`）；主责 `产品` 负责 `tests/DotRack.Plugin.Mirror.E2E.Tests/**` 与全量验收报告，`Go中继开发（<internal-id>）` 并行负责更新 `README.md` 与 `docs/guides/mirror-usage.md`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 8cd31bc + Stage 2 T01..T04` 已验收）。
- 回报位置与渠道：本文件与频道 `<internal-id>`。
- 接收记录：2026-12-17 13:58 主责已启动 `T05` 并派发文档更新给 `Go中继开发`。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成并通过全量验收（无阻塞）。
- 交付：
  - `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorDeviceAuthE2ETests.cs`：新增 3 组阶段 2 真实跨进程 E2E（覆盖 `mirror device init/show/rotate` + `ISecretStore` 隔离 + `dotrack doctor --skip-network`、首次 6 位确认码配对 + 多次静默 `exec` + Agent 重启免重配 + 配对拒绝 + 密钥轮换即时失效、在线撤销即时中止活跃命令并清理孙进程 + 多设备隔离 + 离线撤销重启仍拒绝 + `audit.jsonl` 字段与零泄露）。
  - `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorE2EFixture.cs` & `MirrorEndToEndTests.cs`：统一至 `[Collection("MirrorE2E")]` 共享夹具并增加跨进程打包锁消除双目标并行测试 `.nuspec` 竞态。
  - `plugins/DotRack.Plugin.Mirror/Agent/RemoteProcessExecutor.cs`：修复由跨进程 E2E 暴露的 Windows 在线撤销/中断进程树释放竞态（`DetachProcess()` + 先杀进程树再取消 I/O 泵）。
  - `README.md` & `docs/guides/mirror-usage.md`（由 `Go中继开发` 并行交付并经主责逐项核验）：补齐阶段 2 零信任设备认证、配对、撤销、`--auth-mode` 矩阵、中继新配置/端点与审计字段文档。
  - `docs/verification/20261217-mirror-device-auth.md`：阶段 2 完整验收报告（状态 `Accepted`）。
- 版本和证据：
  - Go `go vet ./... && go test -count=1 ./...`（Windows 6/6 PASS）+ Docker `golang:1.25` `go test -race -count=1 ./...`（6/6 PASS）；
  - `scripts/build-relay.sh --version 0.1.0`（5 平台 + `checksums.txt` 5/5 OK）；
  - `dotnet build DotRack.Mirror.sln -c Release`（0 Warning, 0 Error）+ `dotnet test DotRack.Mirror.sln -c Release --no-build`（单测 `net8.0` 54/54、`net10.0` 54/54；跨进程 E2E `net8.0` 7/7、`net10.0` 7/7）；
  - `scripts/pack-plugins.sh --skip-tests`（产出 `DotRack.Plugin.Mirror.0.1.0.nupkg`，内置双目标 `BouncyCastle.Cryptography.dll`）；
  - 静态架构红线扫描 0 命中，`git diff --check` 0 错误。
- 检查和验收：**Accepted（2026-12-17 14:10）**，详见 `docs/verification/20261217-mirror-device-auth.md`。
- 风险与未完成项：外部未实测环境（公网 GitHub Releases、多架构 Docker 推送、原生 Linux/macOS 密钥环）已在验收报告如实披露；未擅自执行 `git commit`/`git push`。
