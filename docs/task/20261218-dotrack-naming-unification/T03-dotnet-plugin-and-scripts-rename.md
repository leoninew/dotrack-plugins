# Task / 子任务 T03：dotnet-plugin-and-scripts-rename

最后修改时间: 2026-12-18 21:35:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-dotrack-naming-unification.md`、`docs/plan/20261218-dotrack-naming-unification.md`、`T03`、`rev1`
- 交付与验收：插件仓 `.NET` 工程/命名空间/包 ID/中继默认下载名/打包脚本/引导脚本/文档全面统一为 `Dotrack`、`Dotrack.Plugin.Mirror`、`dotrack-plugin-mirror`、`dotrack-plugin-mirror-relay`（`A03`）
- 工作范围与直接依赖：
  - 仅修改 `DotRack.Plugins.sln` → `Dotrack.Plugins.sln`、`plugins/**`、`tests/**`、`Directory.Build.props`、`Directory.Packages.props`、`scripts/pack-plugins.sh`、`scripts/dotrack-mirror-*.{bat,sh}` → `scripts/dotrack-plugin-mirror-*.{bat,sh}`、`protocol/mirror-v1/SPEC.md` §8、`AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md` 及本任务文档；
  - 直接依赖 `T01` 产出的本地 `Dotrack.*.0.0.2.nupkg` feed（`artifacts/dotrack-feed`）；严禁触碰 `relays/`、`.github/workflows/`、`scripts/build-relay.sh`。
- 关键注意：Windows NTFS 下对 `DotRack` → `Dotrack` 的大小写更名必须通过两步 `git mv` 完成，并用 `git ls-files` 验证零 `DotRack` 路径残留。

## Handoff and reception / 交接与接收

- 分配与授权：`N-T03-1`，派发给 `插件开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 197`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（基线 `71cf23d` + `T01` 新 `Dotrack.*.0.0.2.nupkg` 本地 feed `artifacts/dotrack-feed`）
- 回报位置与渠道：回写本文件并在 Conflua 频道 `<internal-id>` 回报 `@产品`
- 接收记录：2026-12-18 `插件开发`（`<internal-id>`）已认领 `N-T03-1`（频道任务 `T42`），严格在可写范围内实施两步 `git mv` 更名、包 ID/资产名/脚本/文档同步与双目标验证。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成（无阻塞）
- 交付：
  - **两步 `git mv` 解决方案、工程与脚本更名（Windows NTFS 精确大小写）**：
    - `DotRack.Plugins.sln` → `Dotrack.Plugins.sln`
    - `plugins/DotRack.Plugin.Mirror/` → `plugins/Dotrack.Plugin.Mirror/`（含 `Dotrack.Plugin.Mirror.csproj`）
    - `tests/DotRack.Plugin.Mirror.Tests/` → `tests/Dotrack.Plugin.Mirror.Tests/`（含 `Dotrack.Plugin.Mirror.Tests.csproj`）
    - `tests/DotRack.Plugin.Mirror.E2E.Tests/` → `tests/Dotrack.Plugin.Mirror.E2E.Tests/`（含 `Dotrack.Plugin.Mirror.E2E.Tests.csproj`）
    - `scripts/dotrack-mirror-{agent,client}.{bat,sh}` → `scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}`
  - **全量命名空间、底座契约、PackageId 与中继产物名统一**：
    - `Directory.Build.props`（`Authors=Dotrack`、`DotrackEnablePluginPackaging`）、`Directory.Packages.props`（`Dotrack.Sdk` / `Dotrack.Abstractions` `0.0.2`）及全部 108 份 `.sln`/`.props`/`.csproj`/`.cs` 文件统一为 `Dotrack`、`IDotrackPlugin`、`Dotrack.Abstractions.*`、`Dotrack.Plugin.Mirror.*`；
    - `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj`、`MirrorPlugin.cs`、`README.md`：`PackageId=dotrack-plugin-mirror`、`AssemblyName=Dotrack.Plugin.Mirror`、`[PluginMetadata("dotrack-plugin-mirror", DisplayName = "Dotrack Mirror", ...)]`、`DotrackPluginDisplayName`/`DotrackHostApiVersion`/`DotrackMinHostVersion`；
    - `MirrorProtocolConstants.cs` & `RelayPlatform.cs`：`DefaultRelayTagPrefix = "dotrack-plugin-mirror-relay-v"`，默认下载资产名更新为 `dotrack-plugin-mirror-relay-{version}-{os}-{arch}[.exe]`；
    - `tests/Dotrack.Plugin.Mirror.Tests/`（`MirrorPluginRegistrationTests`、`ProtocolFixtureContractTests`、`RelayBinaryManagerTests` 等；同时加固 `FileTransferEngineTests` 共享 `AuditLogWriter` 消除并行刷新竞态）与 `tests/Dotrack.Plugin.Mirror.E2E.Tests/`（`MirrorE2EFixture.cs` 与 `MirrorEndToEndTests.cs` 适配 `Dotrack.Plugins.sln`、`Dotrack.Host.*.nupkg`、`dotrack-plugin-mirror.*.nupkg`、`relays/dotrack-plugin-mirror-relay`、`./cmd/dotrack-plugin-mirror-relay`、`dotrack-plugin-mirror-relay listening`、`plugin info dotrack-plugin-mirror`）。
  - **脚本与文档同步**：
    - `scripts/pack-plugins.sh` 切换至 `Dotrack.Plugins.sln`；
    - 4 份引导脚本 `scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}` 统一内置默认中继 `https://relay.example.com`、默认插件 `dotrack-plugin-mirror`、Windows 默认目录 `%LOCALAPPDATA%\Programs\Dotrack\bin`（保持 `.sh` 纯 LF 且 `bash -n` 全部通过，`.bat` 纯 CRLF）；
    - 同步更新 `protocol/mirror-v1/SPEC.md` §8、`AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md`（未改动历史阶段文档、未触碰 `relays/`、`.github/workflows/`、`scripts/build-relay.sh`）。
- 版本和证据：
  - `git ls-files plugins tests scripts Dotrack.Plugins.sln`：`DotRack` 路径残留 **0** 处；全范围旧命名内容残留 **0** 处；
  - `bash -n`（`pack-plugins.sh` / `dotrack-plugin-mirror-agent.sh` / `dotrack-plugin-mirror-client.sh`）：全部 `EXIT 0`（纯 LF）；两份 `.bat` 纯 CRLF；
  - 双目标构建：`dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"` → **`0 Warning(s), 0 Error(s)`**（`net8.0` & `net10.0` 全 3 工程）；
  - 双目标单测：`dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build` → **`net8.0: 122/122 PASS`**、**`net10.0: 122/122 PASS`**（0 Failed, 0 Skipped）；
  - 插件打包：`bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` → 成功产出 `artifacts/packages/dotrack-plugin-mirror.0.1.0.nupkg`（SHA-256: `dad398dadab0e7e65ffd8cc6f6f56154babd3367db810703bea1eeba872a0d76`），解包核验 `dotrack-plugin-mirror.nuspec` 含 `<id>dotrack-plugin-mirror</id>` 且 `dotrack-plugin.json` 及 `dotrack/{net8.0,net10.0}/Dotrack.Plugin.Mirror.dll` 完整就绪；
  - 静态红线扫描：`plugins/Dotrack.Plugin.Mirror/` 中 `Console.`、`BuildServiceProvider`、`Dot[Rr]ack.(Core|Plugins|Host)` 均 **0 命中**。
- 检查和验收：待 `@产品` 验收
- 风险与未完成项：无
