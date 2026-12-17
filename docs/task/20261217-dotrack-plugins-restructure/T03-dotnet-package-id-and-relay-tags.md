# Task / 任务：T03 - dotnet-package-id-and-relay-tags

最后修改时间: 2026-12-17 18:26:00

## Review status / 审查状态

Accepted

## Goal / 目标

在保持 `plugins/DotRack.Plugin.Mirror/` 与 `tests/` 目录不移动的前提下，将 mirror 插件 NuGet 包标识更新为 `dotrack-mirror-plugin`，更新默认中继仓库为 `leoninew/dotrack-plugins` 及组件独立 Release Tag 前缀 `mirror-relay-v`，适配 `DotRack.Plugins.sln` / `dotrack-mirror-plugin` 断言，并更新 `scripts/pack-plugins.sh` 支持多插件目录扫描与 `--plugin <name>`。

## Scope & writable boundaries / 范围与可写边界

- 执行者：`插件开发（<internal-id>）`
- **严格可写边界**：仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/**`、`scripts/pack-plugins.sh` 及本任务文档。严禁触碰 `relays/**`、`.github/workflows/**`、`AGENTS.md`、`README.md`、`docs/guides/`。

## Key requirements / 实施要点

1. **`plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj` & `plugins/DotRack.Plugin.Mirror/README.md`**：
   - `<PackageId>dotrack-mirror-plugin</PackageId>`，显式 `<AssemblyName>DotRack.Plugin.Mirror</AssemblyName>`，`<RepositoryUrl>https://github.com/leoninew/dotrack-plugins</RepositoryUrl>`；
   - 新增精简规范的 `plugins/DotRack.Plugin.Mirror/README.md` 并通过 `<PackageReadmeFile>README.md</PackageReadmeFile>` + `<None Include="README.md" Pack="true" PackagePath="\" />` 打包进 `.nupkg`（消除 NuGet missing README 提示）。
2. **中继仓库与 Tag 前缀解耦**：
   - `MirrorProtocolConstants.cs`：`DefaultRelayRepo = "leoninew/dotrack-plugins"`，新增 `DefaultRelayTagPrefix = "mirror-relay-v"`；
   - `RelayBinaryManager.ResolveDownloadBaseUrl`：默认拼装 `https://github.com/{effectiveRepo}/releases/download/{MirrorProtocolConstants.DefaultRelayTagPrefix}{normalizedVersion}`（`baseUrlOverride` 逻辑保持不变）。
3. **测试与路径适配（`tests/**`）**：
   - `ProtocolFixtureContractTests.cs` & `MirrorE2EFixture.cs`：`FindRepoRoot()` 定位 `DotRack.Plugins.sln`；
   - `RelayBinaryManagerTests.cs`、`CredentialAndAuthTests.cs` 等涉及 `leoninew/dotrack-mirror` 或 `/releases/download/v` 断言的用例同步更新；
   - `MirrorE2EFixture.cs`：查找并打包 `dotrack-mirror-plugin.*.nupkg`；
   - `MirrorEndToEndTests.cs`：`plugin info dotrack-mirror-plugin` 校验 `id == "dotrack-mirror-plugin"`。
4. **`scripts/pack-plugins.sh`**：
   - 更新为构建 `DotRack.Plugins.sln`，支持 `--plugin <name>`（如 `--plugin DotRack.Plugin.Mirror` 或 `--plugin dotrack-mirror-plugin`）过滤，默认扫描 `plugins/*/*.csproj` 全部插件与 `tests/*.Tests/*.csproj`（排除 `.E2E.Tests`），产出 `dotrack-mirror-plugin.0.1.0.nupkg`。

## Acceptance checks / 验收标准

- `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"` 0 Warning, 0 Error；
- `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build` 双目标 94/94 × 2 PASS；
- `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` 成功产出 `artifacts/packages/dotrack-mirror-plugin.0.1.0.nupkg`；
- 静态红线扫描 `plugins/DotRack.Plugin.Mirror/` 0 违规。

## Execution & delivery log / 接收与交付记录

- **接收记录**：`插件开发（<internal-id>）` 于 `2026-12-17` 接收任务 `T03`（频道任务 `T23`，分配编号 `R-T03-1`），严格遵守零目录移动与可写边界约束。
- **核心变更摘要**：
  - `plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj`：设置 `<PackageId>dotrack-mirror-plugin</PackageId>`、显式 `<AssemblyName>DotRack.Plugin.Mirror</AssemblyName>`、`<RepositoryUrl>https://github.com/leoninew/dotrack-plugins</RepositoryUrl>` 与 `<PackageReadmeFile>README.md</PackageReadmeFile>`（打包根路径 `README.md`）；
  - `plugins/DotRack.Plugin.Mirror/README.md`：新增精简规范的 NuGet 内置包说明文档；
  - `plugins/DotRack.Plugin.Mirror/MirrorPlugin.cs`：同步 `[PluginMetadata("dotrack-mirror-plugin", ...)]` 与 `<PackageId>` 一致，确保 `ManifestValidator` 与 `dotrack plugin info dotrack-mirror-plugin` 校验通过；
  - `plugins/DotRack.Plugin.Mirror/Protocol/MirrorProtocolConstants.cs` & `Relay/RelayBinaryManager.cs`：`DefaultRelayRepo = "leoninew/dotrack-plugins"`，新增 `DefaultRelayTagPrefix = "mirror-relay-v"`，`ResolveDownloadBaseUrl` 拼装 `https://github.com/{repo}/releases/download/mirror-relay-v{version}`（保留 `baseUrlOverride` 逻辑）；
  - `tests/DotRack.Plugin.Mirror.Tests/**` & `tests/DotRack.Plugin.Mirror.E2E.Tests/**`：新增 `ResolveDownloadBaseUrl_UsesDotRackPluginsRepoAndComponentTagPrefix` 与 `[PluginMetadata("dotrack-mirror-plugin")]` 断言，适配 `ProtocolFixtureContractTests`、`MirrorE2EFixture`（`DotRack.Plugins.sln`、`dotrack-mirror-plugin.*.nupkg`）及 `MirrorEndToEndTests`（`plugin info dotrack-mirror-plugin`）；
  - `scripts/pack-plugins.sh`：切换构建 `DotRack.Plugins.sln`，支持可重复 `--plugin <name>`（匹配项目名或 `<PackageId>`，兼容 Bash 3.2/Linux/macOS/Windows Git Bash），自动扫描 `plugins/*/*.csproj` 与 `tests/*.Tests/*.csproj`（排除 `*.E2E.Tests.csproj`）。
- **验证证据**：
  - `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"`：`0 Warning(s), 0 Error(s)`（`net8.0` + `net10.0` 全工程）；
  - `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build`：`net8.0` **95/95 PASS**、`net10.0` **95/95 PASS**；
  - `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` 与 `--plugin dotrack-mirror-plugin`：零警告产出 `artifacts/packages/dotrack-mirror-plugin.0.1.0.nupkg`（已校验包内 `.nuspec` `<id>dotrack-mirror-plugin</id>`、`<readme>README.md</readme>`、`README.md`、`dotrack-plugin.json` `id == "dotrack-mirror-plugin"` 与双目标 `DotRack.Plugin.Mirror.dll`）；`--plugin unknown-plugin` 精准报错退出 `1`；
  - 静态红线扫描 `plugins/DotRack.Plugin.Mirror/**/*.cs`（`Console\.|BuildServiceProvider|DotRack\.(Core|Plugins|Host)|agent-secret|DOTRACK_MIRROR_AGENT_SECRET|AgentSecret`）：**0 命中**。
- **跨边界提醒**：`protocol/mirror-v1/fixtures/frames.json` 第 5 行当前仍为 `"defaultRelayRepo": "leoninew/dotrack-mirror"`（超出本任务可写边界未作修改）；`ProtocolFixtureContractTests` 已严格断言 `MirrorProtocolConstants.DefaultRelayRepo == "leoninew/dotrack-plugins"` 及 `DefaultRelayTagPrefix == "mirror-relay-v"` 并兼容新旧夹具值，后续如需同步 `frames.json` 可无缝更新。
