# Plan / 计划：20261221-multi-plugin-versioning-and-drift

最后修改时间: 2026-12-21 15:40:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261221-multi-plugin-versioning-and-drift.md](../intent/20261221-multi-plugin-versioning-and-drift.md)
- 已确认范围：多插件逐 `.csproj` 独立版本化、CI/打包脚本同步、规范文档与源码漂移清理。
- 覆盖验收编号：`A01`–`A04`。

## Technical decisions / 技术设计与决策

1. **逐插件独立版本与发布元数据**：
   - `Directory.Build.props` 删除 `<VersionPrefix>`（保留公共 `LangVersion`、`Nullable`、`TreatWarningsAsErrors`、`Deterministic`、`Authors`、`Copyright`、`PackageLicenseExpression`、`RepositoryType`、`InternalsVisibleTo`）；
   - `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj` 显式声明 `<VersionPrefix>0.2.3</VersionPrefix>`；
   - `.github/workflows/release-mirror-plugin.yml`（L89）：改为从 `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj` 读取 `<VersionPrefix>`（不再读根 `Directory.Build.props`），后续新增其他插件工作流时同理各自读自身 `.csproj`；
   - `scripts/pack-plugins.sh`：更新帮助说明（默认读取各插件自身 `.csproj` `<VersionPrefix>`），`--version` 仍可显式覆盖；
   - `scripts/build-bundle.sh`：去掉硬编码 `VERSION="0.2.3"` 与 `HOST_VERSION="0.0.3"`——单插件未传 `--version` 时自动从目标插件 `.csproj` 提取 `<VersionPrefix>`（多插件打包未传 `--version` 时要求显式传 `--version`）；未传 `--host-version` 时自动从 `Directory.Packages.props` 的 `Dotrack.Sdk` 版本读取，避免每次发版多处手改漂移。
2. **规范与仓库文档漂移治理**：
   - `protocol/mirror-v1/SPEC.md`：逐节核对 `Go protocol/v1` 与 `.NET Protocol/` 现行实现，清理或归档已删除的 `callerToken`、`mirror pair`、6 位人工审批流程描述；如协议保留字段出于跨版本线格式兼容仍存在于 JSON struct，明确标注为“历史预留/已废弃，现行客户端不发送”；
   - `README.md` 与 `AGENTS.md`：刷新 `Dotrack v0.0.3` / `dotrack-plugin-mirror 0.2.3` 基线说明，同步补充 `agent.json`、`agent-plugins/`、`scripts/agent.py` 目录结构与独立版本化约定。
3. **跨仓协调项（只记录、不在本轮改 `../dotrack`）**：
   - 在验证报告与待办中明确 `dotrack` 仓两项低优先级整洁项：① `src/DotRack.*` 目录大小写对齐 `Dotrack.*`；② 今后 `Dotrack.Abstractions` 破坏性签名变更必须递增 `HostApiVersion`。

## Implementation steps / 实施步骤

1. **版本下沉**：修改 `Directory.Build.props` 与 `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj`，验证 `dotnet build` / `dotnet pack` 产出 `dotrack-plugin-mirror.0.2.3.nupkg`。
2. **脚本与工作流同步**：更新 `scripts/pack-plugins.sh`、`scripts/build-bundle.sh` 与 `.github/workflows/release-mirror-plugin.yml` 的版本解析逻辑，并在本地干跑校验单插件自动推导、显式 `--version` 覆盖与不匹配拦截。
3. **规范与文档清理**：逐节核对并修订 `protocol/mirror-v1/SPEC.md`、`README.md`、`AGENTS.md`。
4. **全量验证**：执行 Go/C# 构建测试、协议夹具测试与 `scripts/agent.py check`，输出验证报告。

## Tasks and coordination / 子任务与协调

- 本任务范围聚焦、无跨成员并行需求，采用单一计划直接实施，不拆分子任务。
- 方案修订、权威协调根与主责：`rev-1`，权威根 `<workspace>/dotrack-plugins`，主责 `产品`。
- 阶段授权：当前为 `Draft`，待用户审批后实施。

## Checks and review / 检查与审查记录

- **检查入口**：
  - `dotnet build Dotrack.Plugins.sln -c Release && dotnet test Dotrack.Plugins.sln -c Release --no-build`
  - `bash scripts/pack-plugins.sh --skip-tests --plugin dotrack-plugin-mirror --output ./artifacts/verify-pack`
  - `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)`
  - `python scripts/agent.py check`
- **当前状态**：`Draft`。
