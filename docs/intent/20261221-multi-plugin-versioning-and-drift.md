# Intent / 意图：20261221-multi-plugin-versioning-and-drift

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- **场景与问题**：
  1. **多插件仓库单一全局版本号耦合**：当前根部 `Directory.Build.props` 硬编码了 `<VersionPrefix>0.2.3</VersionPrefix>`，且 `.github/workflows/release-mirror-plugin.yml`（L89）直接从根 `Directory.Build.props` 读取 `<VersionPrefix>` 核验标签、`scripts/build-bundle.sh`（L11）硬编码了默认 `VERSION="0.2.3"`。虽然目前仅有 `Dotrack.Plugin.Mirror` 一个插件，但一旦仓库新增第二个官方插件，各插件独立迭代与发版将立即产生版本耦合冲突。
  2. **规范文档与源码细节轻微漂移**：
     - `protocol/mirror-v1/SPEC.md` 经 `mirror-compat-cleanup` 收口后，仍残留早期 `callerToken`、6 位人工确认码审批流程（§4.4、§7.3、§11.2）以及已移除命令 `dotrack mirror pair`（§10.3）；
     - 跨仓 `dotrack` 源码下物理目录名仍保留旧大小写 `src/DotRack.*`（`.csproj` 已改为 `Dotrack.*`），且 `scripts/build-bundle.sh` / `publish-host-binaries.sh` 引用路径依赖大小写约定，在 Linux 大小写敏感文件系统上存在隐患；
     - `README.md` / `AGENTS.md` 部分版本描述仍停留在 `v0.0.2` / `0.1.0` 示例。
- **预期目标**：
  1. 提前将插件版本号（`<VersionPrefix>`）与发布级元数据（如作者/包说明/标签等）从根 `Directory.Build.props` 下沉至各插件独立 `.csproj`（首个落地 `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj`），同步升级发布工作流与打包脚本按目标插件 `.csproj` 读取版本号；
  2. 清理 `protocol/mirror-v1/SPEC.md`、`README.md`、`AGENTS.md` 等文档中已淘汰的历史契约与版本号漂移，保证“文档 = 当前代码真相”；
  3. 明确并固化跨仓 `dotrack` 协调项（物理目录大小写统一与 `HostApiVersion` 随破坏性接口变更递增纪律，另在 `dotrack` 仓择机落地）。
- **明确边界（已确认不做）**：
  - 按用户明确决策：当前处于开发早期，默认以打包文件（绿色便携包）分发，**不做**旧包（`dotrack-mirror-plugin` / `0.0.2`）兼容兜底，也不在 `doctor` 中追加 `PATH` 冲突探测逻辑。

## Scope / 范围

- **本轮纳入（`dotrack-plugins` 仓内）**：
  - `Directory.Build.props`：移除根部 `<VersionPrefix>`，仅保留公共编译选项、分析器级别、`Deterministic` 与测试项目公共属性；
  - `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj`：承接 `<VersionPrefix>0.2.3</VersionPrefix>` 等插件级发布元数据；
  - `.github/workflows/release-mirror-plugin.yml`、`scripts/pack-plugins.sh`、`scripts/build-bundle.sh`：改为从目标插件 `.csproj` 解析默认 `<VersionPrefix>`（`build-bundle.sh` 单插件时自动读取该插件 `.csproj` 的 `<VersionPrefix>`，取消脚本内硬编码默认版本）；
  - `protocol/mirror-v1/SPEC.md`：移除或明确标注已废弃的 `callerToken`、6 位人工审批与 `mirror pair` 残留，确保与 `0.2.3` 实际代码及夹具 100% 对齐；
  - `README.md`、`AGENTS.md`：刷新过时的 `0.0.2` / `0.1.0` 示例说明，并补录 `agent.json` / `agent-plugins/` 目录说明。
- **本轮不包含（登记为跨仓待办）**：
  - `dotrack` 底座仓物理目录 `src/DotRack.*` 重命名为 `src/Dotrack.*` 及 `HostApiVersion` 演进规则（属相邻仓库，待单独授权推进）；
  - 任何运行期协议、CLI 行为或功能变更。

## Acceptance criteria / 验收标准

- A01：根 `Directory.Build.props` 不再包含 `<VersionPrefix>`；`plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj` 声明独立 `<VersionPrefix>`，`dotnet build` / `dotnet pack` 产出版本与 `.csproj` 一致。
- A02：`scripts/pack-plugins.sh`、`scripts/build-bundle.sh` 与 `.github/workflows/release-mirror-plugin.yml` 均从目标插件 `.csproj` 解析版本并通过校验，脚本内无硬编码的旧版本号默认值；多插件并存时可按 `--plugin` 各自独立打包发版互不干扰。
- A03：`protocol/mirror-v1/SPEC.md` 全文无已废弃的 `callerToken` / `dotrack mirror pair` / 6 位人工审批现行描述残留，与 8 份 `fixtures/*.json` 及 Go/.NET 实现完全一致。
- A04：Go `go test -race`、.NET 双目标（`net8.0` + `net10.0`）单测与 E2E、`python scripts/agent.py check` 与 `pytest scripts/test_agent.py` 全部通过。

## Workload and decomposition / 工作量与拆分

- **不拆分子任务的理由**：本任务全部为工程配置、打包脚本与文档治理，改动面集中且零运行期逻辑变更，使用单一计划即可清晰推进与一次性审查交付。

## Questions and decisions / 未决问题与决定

- **已确认决策（频道 `<internal-id>` `messageSeq: 19`）**：
  - 采纳将版本号与发布元数据下沉至各插件 `.csproj`；
  - 采纳治理规范文档与源码细节小漂移；
  - 明确不增加 `PATH` / 旧包自动探测与历史兼容兜底。
- **测试项目版本**：`tests/*.csproj` 设为 `IsPackable=false`，不需要独立 `<VersionPrefix>`，移出根 `Directory.Build.props` 后不会影响测试编译与运行。

## Risks and review / 风险与审查记录

- **风险**：
  1. `protocol/mirror-v1/fixtures/*.json` 中若有历史夹具字段（如旧样本 JSON）被现有契约测试断言读取，清理 `SPEC.md` 时须同步对照 Go 与 .NET 夹具测试，确保不破坏既有契约测试；
  2. `release-mirror-plugin.yml` 的版本提取正则改动后，需在本地用 Bash 干跑验证标签匹配与不匹配两种分支。
- **审查与授权来源**：源自 Conflua 频道 `<internal-id>` `messageSeq: 19`（`用户`），当前状态 `Draft`。
