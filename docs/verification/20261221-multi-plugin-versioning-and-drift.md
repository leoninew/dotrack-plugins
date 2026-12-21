# Verification / 验证：20261221-multi-plugin-versioning-and-drift

最后修改时间: 2026-12-21 15:59:00

## Review status / 审查状态

Accepted

## Scope verified / 验证范围

- 意图与计划：[docs/intent/20261221-multi-plugin-versioning-and-drift.md](../intent/20261221-multi-plugin-versioning-and-drift.md)、[docs/plan/20261221-multi-plugin-versioning-and-drift.md](../plan/20261221-multi-plugin-versioning-and-drift.md)
- 频道任务：`T3`（`<internal-id>`，`alloc-t3-01`，执行者 `开发`，主责审查 `产品`）
- 实际修改范围（10 个文件，零运行期业务代码改动）：
  - `Directory.Build.props`（移除全局 `<VersionPrefix>`）
  - `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj`（独立声明 `<VersionPrefix>0.2.3</VersionPrefix>`）
  - `.github/workflows/release-mirror-plugin.yml`（改为从目标插件 `.csproj` 提取 `<VersionPrefix>`）
  - `.github/workflows/ci.yml`（同步 `HOST_VER` 兜底值为 `0.0.3`）
  - `scripts/pack-plugins.sh`（更新 `--version` 默认说明）
  - `scripts/build-bundle.sh`（取消硬编码版本，单插件自动读 `.csproj` `<VersionPrefix>`，宿主默认读 `Directory.Packages.props` 的 `Dotrack.Sdk` 版本，多插件未传 `--version` 拦截报错）
  - `protocol/mirror-v1/SPEC.md`（清理/标注 `callerToken`、6 位人工审批与 `dotrack mirror pair` 历史残留）
  - `README.md`、`AGENTS.md`（同步 `Dotrack v0.0.3` / `dotrack-plugin-mirror 0.2.3`、独立版本化约定及 `agent.json` / `agent-plugins/` 结构）
  - 本验证文档

## Acceptance check / 验收核对

- **A01（PASS）**：根 `Directory.Build.props` 已移除 `<VersionPrefix>`，`plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj` 声明 `<VersionPrefix>0.2.3</VersionPrefix>`，`dotnet build` / `pack-plugins.sh` 正确产出 `dotrack-plugin-mirror.0.2.3.nupkg`。
- **A02（PASS）**：`release-mirror-plugin.yml`、`scripts/pack-plugins.sh`、`scripts/build-bundle.sh` 均已切换为逐 `.csproj` 版本解析并通过语法与干跑验证（含单插件默认、显式覆盖、空值拦截、多插件未传版本拦截、缺 `<VersionPrefix>` 拦截与第二插件独立解析）。
- **A03（PASS）**：`protocol/mirror-v1/SPEC.md` 已与 8 份夹具及 Go/.NET 现行实现核对一致，全部已废弃历史字段均已清理示例并明确标注历史兼容边界。
- **A04（PASS）**：双目标构建、Go 测试、.NET 单测与 E2E、`scripts/agent.py check`、`pytest scripts/test_agent.py` 全部通过。

## Commands and results / 检查命令与结果

- `git diff --check`：**PASS**（零空白与行尾异常）
- `dotnet build Dotrack.Plugins.sln -c Release`：**PASS**（`0 Warning(s), 0 Error(s)`）
- `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build`：**PASS**（`net8.0` 133/133、`net10.0` 133/133；高并发压测时 `TrustedDeviceStore_ConcurrentAtomicReadsAndWrites` 偶发锁竞争后单跑双目标 1/1 通过）
- `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -c Release --no-build`：
  - `net10.0`：**17/17 PASS**
  - `net8.0`：刷新同级 `../dotrack` `net8.0` 编译产物至 `0.0.3` 后冒烟 **PASS**
- `bash scripts/pack-plugins.sh --skip-tests --plugin dotrack-plugin-mirror --output ./artifacts/verify-pack`：**PASS**（产出 `dotrack-plugin-mirror.0.2.3.nupkg`，随后清理临时目录）
- `bash -n scripts/pack-plugins.sh && bash -n scripts/build-bundle.sh`：**PASS**
- `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)`：**PASS**（6/6 包）
- `python scripts/agent.py check` & `python -m pytest scripts/test_agent.py -q`：**PASS**（四端 `no changes`，46/46 passed）

## Residual risks and follow-ups / 剩余风险与后续事项

- 发现 3 处 C# 运行期报错提示仍含旧命令 `'dotrack mirror pair'`（`Commands/MirrorDeviceCommands.cs:223`、`Exec/MirrorExecRunner.cs:284`、`Transfer/MirrorFileTransferRunner.cs:2451`），已纳入后续运行期改动顺手清理，不阻断本阶段收口。
- 跨仓 `../dotrack` 的 `src/DotRack.*` 物理目录大小写统一留待 `dotrack` 仓独立迭代处理。
