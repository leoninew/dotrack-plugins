# Task / 子任务 T05：cross-process-e2e-and-docs

最后修改时间: 2026-12-17 12:58:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-mvp.md`、`docs/plan/20261217-mirror-mvp.md`（任务 `T05`，方案修订 `rev-1`）。
- 交付与验收：完成真实跨进程 E2E 测试套件（真实 Go `mirror-relay` + 真实双目标 `DotRack.Host` 隔离 `DOTRACK_HOME` 安装 `DotRack.Plugin.Mirror.nupkg`）、打包脚本 `scripts/pack-plugins.sh` 及使用/运维文档更新；全面覆盖验收 `A03`、`A04`、`A05`、`A06`。
- 工作范围与直接依赖：
  - 可写文件：`tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`scripts/pack-plugins.sh`、`README.md`、`docs/guides/mirror-usage.md`、本子任务文档进度区。
  - 直接依赖：`T02`（Go 中继验收通过）、`T04`（.NET 插件全部命令验收通过）。
- 技术方案与检查：
  - `scripts/pack-plugins.sh`：构建并打包 `DotRack.Plugin.Mirror` 双目标 `.nupkg` 至 `./artifacts/packages`，支持可选 `--dotrack-feed` 参数并输出 SHA-256；
  - `tests/DotRack.Plugin.Mirror.E2E.Tests/`：
    - Fixture 自动编译本地 `mirror-relay` 二进制、打包 `DotRack.Plugin.Mirror.nupkg`，并在独立临时 `DOTRACK_HOME` 下调用真实 `DotRack.Host` 完成 `dotrack plugin install` + `dotrack doctor --skip-network` 验证（`net8.0` 与 `net10.0` 双目标均通过）；
    - 端到端场景覆盖：
      1. `mirror relay download/path/start/status`（本地 HTTP Mock 模拟 GitHub Releases，含 SHA-256 正常下载、篡改哈希拒绝、`--binary` 兜底启动与优雅停止）；
      2. `mirror auth set/show/clear`（验证凭据落 `ISecretStore` 不进 `config.json`）；
      3. `agent` ↔ `relay` ↔ `exec`：`argv[]` 与 `--shell` 执行、`--` 透传保留宿主 flag（如 `--help`/`--output`/`--verbose`）、`stdout`/`stderr` 严格分流、原始二进制 `stdin`→`stdout`（含 `0x00`/`0xFF`/非 UTF-8 字节）无损透传、精确退出码 `0`/`1`/`42`/`127`、`--output json` 管道纯净度、`mirror targets` 与 `mirror ping`；
      4. 可靠性与安全：错误 `agentSecret` 被中继拒绝、错误 `callerToken` 被 A 端本地拒绝（退出码 `255`）、节点离线返回 `255`、`--timeout` 与中止信号清理远端整棵进程树（验证孙进程退出无残留）、中继重启后 A 端自动重连恢复、大体积流式输出（>= 4 MiB）在 512 KiB 窗口背压下完整无损传输、A 端 `audit.jsonl` 落盘且不含明文凭据；
  - 文档更新：`README.md` 与 `docs/guides/mirror-usage.md`（Bash 代码块、正斜线路径，清晰区分已实现的阶段 1 能力与后续阶段规划）。

## Handoff and reception / 交接与接收

- 分配与授权：权威登记见 `docs/plan/20261217-mirror-mvp.md`（`rev-1`），分配编号 `A-T05-1`，执行者 `产品（Lead）`（E2E 与打包脚本）+ `Go中继开发（<internal-id>）`（文档并行），授权依据频道 `<internal-id>` 消息 `#3`，频道任务短号 `T5`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`（`develop @ 7ddff7c + T01–T04`），前置 `T02`、`T04` 均已验收通过。
- 回报位置与渠道：本文件与频道 `<internal-id>`。
- 接收记录：`2026-12-17 13:26` 主责 `产品` 接收 `A-T05-1` 并同步将文档部分交由 `Go中继开发` 并行完成。

## Progress and submission / 进展与交付

- 进展与阻塞：`2026-12-17 13:30` 全部完成并验收通过，无阻塞。
- 交付：
  - `tests/DotRack.Plugin.Mirror.E2E.Tests/{MirrorE2EFixture.cs,MirrorEndToEndTests.cs}`：真实 Go `mirror-relay` + 真实双目标 `DotRack.Host` 隔离 `DOTRACK_HOME` 安装 `DotRack.Plugin.Mirror.0.1.0.nupkg` 的 4 组完整端到端测试（覆盖 `A03`、`A04`、`A05`、`A06`）；
  - `scripts/pack-plugins.sh`：双目标插件构建、测试、打包与 SHA-256 输出脚本；
  - `README.md` 与 `docs/guides/mirror-usage.md`（由 `Go中继开发` 对照真实代码编写并经主责核对）。
- 版本和证据：工作区 `develop @ 7ddff7c + T01–T05`，全量验证记录见 `docs/verification/20261217-mirror-mvp.md`。
- 检查和验收：
  - `dotnet test DotRack.Mirror.sln -c Release --no-build`：双目标 `DotRack.Plugin.Mirror.Tests` 44/44 × 2 + `DotRack.Plugin.Mirror.E2E.Tests` 4/4 × 2 全部通过；
  - `scripts/pack-plugins.sh --skip-tests --output ./artifacts/packages`：成功打包 `DotRack.Plugin.Mirror.0.1.0.nupkg`；
  - `scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist`：5 平台二进制 + `checksums.txt` 5/5 OK；
  - `git diff --check` 零问题。
- 风险与未完成项：详见 `docs/verification/20261217-mirror-mvp.md`。
