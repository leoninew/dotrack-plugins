# T02: .NET 插件默认文件流分片/窗口调优与双目标单测验证

- 任务状态：`done`
- 责任角色：`插件开发`
- 分配编号：`TR-T02-1`
- 对应计划：[20261220-mirror-transfer-resilience.md](../../plan/20261220-mirror-transfer-resilience.md)
- 严格可写范围：`plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**` 与本任务文档（严禁触碰 `protocol/**`、`relays/**`、`tests/Dotrack.Plugin.Mirror.E2E.Tests/**`、`docs/guides/**`、`README.md`）

## 目标与要求

1. **同步协议默认文件流常量**（对齐已更新的 `protocol/mirror-v1/fixtures/file_transfer.json`）：
   - `plugins/Dotrack.Plugin.Mirror/Protocol/MirrorProtocolConstants.cs`：
     - `DefaultFileChunkBytes = 65_536`（64 KiB）
     - `DefaultFileWindowBytes = 524_288`（512 KiB）
     - 保持 `MinFileChunkBytes = 65_536`、`MaxFileChunkBytes = 524_288`、`MinFileWindowBytes = 524_288`、`MaxFileWindowBytes = 4_194_304` 不变，更新 XML 文档注释。
2. **同步 CLI 帮助与选项注释**：
   - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorFileTransferCommands.cs`：`--chunk-size` 描述更新为 `default: 64k`，`--window-size` 描述更新为 `default: 512k`；
   - `plugins/Dotrack.Plugin.Mirror/Transfer/MirrorFileTransferRunner.cs`：`ChunkSize` / `WindowBytes` XML 注释同步更新为 `64 KiB` / `512 KiB`。
3. **验证并补充单元测试**（`tests/Dotrack.Plugin.Mirror.Tests/`）：
   - `ProtocolFixtureContractTests` 自动逐字节核验 `file_transfer.json` 全部常量与样本；
   - 在 `FileTransferEngineTests.cs` 补充/核对默认省略 `--chunk-size` 与 `--window-size` 时解析为 `65_536` / `524_288`（同时保留显式传入 `256k`、`2m`、`4m` 与越界拒绝测试）；
   - 保持静态红线 0 违规（无 `Console.`、无 `BuildServiceProvider`、无宿主内部包引用、零新增 NuGet 依赖）。

## 必跑验证命令

1. `dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`（`net8.0` & `net10.0` `0 Warning / 0 Error`）
2. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build`（双目标全量 PASS）
3. `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed`（验证打包成功）
4. 完成后将本文件补充「交付证据」并更新频道任务为 `done`，@产品 汇报验收。

## 交付证据

- 完成时间：2026-12-20（`插件开发` / `<internal-id>`，分配编号 `TR-T02-1`，频道任务 `T18`）
- 修改清单（严格限定 `plugins/Dotrack.Plugin.Mirror/**`、`tests/Dotrack.Plugin.Mirror.Tests/**` 与本任务文档）：
  - `plugins/Dotrack.Plugin.Mirror/Protocol/MirrorProtocolConstants.cs`：`DefaultFileChunkBytes = 65_536`（64 KiB）、`DefaultFileWindowBytes = 524_288`（512 KiB），同步 XML 注释；保持 Min/Max 上下限不变。
  - `plugins/Dotrack.Plugin.Mirror/Protocol/MirrorPayloads.cs`：同步 `FileOpenPayload.ChunkSize` / `WindowBytes` 默认值 XML 注释（`65536` / `524288`）。
  - `plugins/Dotrack.Plugin.Mirror/Commands/MirrorFileTransferCommands.cs`：更新 `--chunk-size`（`default: 64k`）与 `--window-size`（`default: 512k`）帮助文案。
  - `plugins/Dotrack.Plugin.Mirror/Transfer/MirrorFileTransferRunner.cs`：同步 `MirrorFileTransferOptions.ChunkSize` / `WindowBytes` XML 注释（`64 KiB` / `512 KiB`）。
  - `tests/Dotrack.Plugin.Mirror.Tests/FileTransferEngineTests.cs`：补充省略 `--chunk-size`/`--window-size` 及 `MirrorFileTransferOptions` 默认解析为 `65_536`/`524_288` 的断言，同时保留显式 `64k`/`256KiB`/`2m`/`4194304` 与越界 `16k`/`8m` 拒绝覆盖。
- 实测验证结果：
  - `dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"`：`Build succeeded. 0 Warning(s), 0 Error(s)`（`net8.0` & `net10.0`）。
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build`：
    - `net8.0`：`Passed! - Failed: 0, Passed: 129, Skipped: 0, Total: 129`（含 `ProtocolFixtureContractTests` 逐字节核验更新后的 `file_transfer.json`）
    - `net10.0`：`Passed! - Failed: 0, Passed: 129, Skipped: 0, Total: 129`
  - `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed`：零警告产出 `artifacts/packages/dotrack-plugin-mirror.0.2.1.nupkg`（SHA-256：`8ce009de8e74dc7ef87c80944f0efc483bce202bdc5f0cd930ec644de4a29130`）。
  - 静态红线扫描（`Console\.|BuildServiceProvider|Dotrack\.(Core|Plugins|Host)`）：**0 命中**，零新增 NuGet 依赖，未执行 `git commit`/`push`。
