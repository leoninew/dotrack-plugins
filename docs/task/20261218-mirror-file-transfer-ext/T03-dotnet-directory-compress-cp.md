# Task / 子任务 T03：dotnet-directory-compress-cp

最后修改时间: 2026-12-18 19:54:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-mirror-file-transfer-ext.md`、`docs/plan/20261218-mirror-file-transfer-ext.md`、`T03`、`rev1`
- 交付与验收：`.NET` 插件实现目录递归流式传输（`-R|--recursive`）、Tar Slip 与符号链接逃逸强防护、`--exclude`、流式压缩（`-z|--compress` / `--compress-force`）、`dotrack mirror cp` 语法糖与双目标单测（`A01`–`A05`）
- 工作范围与直接依赖：
  - 严格限定仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档；
  - 依赖 `T01` 产物 `protocol/mirror-v1/SPEC.md` §12.4 与 `protocol/mirror-v1/fixtures/file_transfer_ext.json`；
  - 硬红线：双目标 `net8.0;net10.0`、零新增第三方 NuGet 包（直接使用 BCL `System.Formats.Tar` + `System.IO.Compression`）、零静态 `Console.`、零 `BuildServiceProvider()`、零宿主内部包引用、不写测试不存在业务的反向断言。
- 技术方案与检查：
  1. `Protocol/`：扩展 `MirrorProtocolConstants`、`MirrorPayloads` 与 `ProtocolFixtureContractTests`（逐字节验证 `file_transfer_ext.json`）；
  2. `Transfer/` 流式目录归档与安全解包（如 `DirectoryArchiveStreamer.cs`、`TransferGlobMatcher.cs`、`MirrorCpPathParser.cs`）：
     - 发送端：扫描源目录应用 `--exclude` glob 过滤汇总 `fileCount`/`totalUncompressedBytes`，用 `System.Threading.Channels` + `TarWriter(TarFormat.Pax)` + 可选 `GZipStream` 边打包边流式写 `FILE_CHUNK`，同步计算未压缩 Tar 流 SHA-256（无全量临时 tar 文件）；
     - 接收端：边读 `FILE_CHUNK`（可选解密 + `GZipStream` 解压 + 同步计算未压缩 Tar 流 SHA-256）边经 `TarReader` 安全解包；严格防护 Tar Slip（拒绝绝对路径、Windows 盘符、NUL、含 `..` 段、`SymbolicLink`/`HardLink`/非常规条目、父目录 symlink 逃逸出目标根）；强制 `MaxDirectoryEntries` 与 `MaxFileSizeBytes` 上限；默认 `--overwrite=false` 时若目标目录内已存在同名文件立即返 `file_exists`；单文件先写同目录 `.part` 原子落盘并保留相对目录（含空目录）、UTC `mtime` 及 Unix 安全权限位；
  3. 单文件流式压缩（`-z|--compress` / `--compress-force`）：单文件支持 Gzip 流式压缩（自动跳过 `.zip`/`.gz`/`.tgz`/`.bz2`/`.xz`/`.zst`/`.7z`/`.nupkg`/`.jpg`/`.png`/`.mp4` 等已压缩后缀，除非 `--compress-force`）；启用压缩时 `resumeOffset = 0`，`FILE_DONE.sha256` 始终为未压缩原始文件 SHA-256；兼容 `--e2ee`（先压缩后加密）；
  4. CLI 命令与注册：`MirrorFileTransferCommandBase` 新增 `-R|--recursive`（**绝不用 `-r`，保留 `-r|--relay`**）、`-z|--compress`、`--compress-force`、`--exclude`（可重复）；新增 `dotrack mirror cp <source> <destination>`（`MirrorCpCommand`）并在 `MirrorPlugin.cs` 注册，正确区分 Windows 盘符（`C:\...`/`D:/...`）与 `<agentId>:<remotePath>`；更新 `TransferProgressReporter` 支持目录文件计数与压缩率展示（仍全部走 `stderr`、`--output json` `stdout` 纯净）；
  5. 双目标单测：覆盖 `file_transfer_ext.json` 契约、多级目录含空目录与 `--exclude` 上传/下载、Tar Slip 负向测试（绝对路径、`../`、Windows 盘符、符号链接条目、超 `MaxFileSizeBytes`）、目录 `--overwrite` 保护、单文件 `--compress`（含自动跳过不可压缩后缀、`--compress-force`、`--e2ee` 组合与压缩率验证）、`MirrorCpPathParser` 与 `cp` 命令路由；
  6. 双目标 `dotnet build DotRack.Plugins.sln -c Release`（0 Warning/0 Error）与 `dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release` 全绿。

## Handoff and reception / 交接与接收

- 分配与授权：`E-T03-1`，派发给 `插件开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 178`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（基线 `a3301a4` + `T01` 产物）
- 回报位置与渠道：回写本文件并在 Conflua 频道 `<internal-id>` 回报 `@产品`
- 接收记录：2026-12-18 `插件开发`（`<internal-id>`）已认领 `E-T03-1`（频道任务 `T38`），已核对 `SPEC.md` §12.4 与 `file_transfer_ext.json`，严格在可写范围内实施。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成（无阻塞）
- 交付：
  - **协议与策略扩展**：
    - `plugins/DotRack.Plugin.Mirror/Protocol/MirrorProtocolConstants.cs`：新增 `FileEntryTypeFile`/`FileEntryTypeDirectory`/`FileCompressionNone`/`FileCompressionGzip`/`MaxDirectoryExcludePatterns`（64）/`MaxDirectoryEntries`（100000）及大小写敏感校验辅助 `IsValidFileEntryType`/`IsValidFileCompression`；
    - `plugins/DotRack.Plugin.Mirror/Protocol/MirrorPayloads.cs`：向后兼容扩展 `FileOpenPayload`（`EntryType`/`Compression`/`FileCount`/`TotalUncompressedBytes`/`Excludes`）、`FileReadyPayload`（`EntryType`/`Compression`/`FileCount`/`TotalUncompressedBytes`）与 `FileDonePayload`（`FilesTransferred`/`WireBytesTransferred`）；
    - `plugins/DotRack.Plugin.Mirror/Policy/AgentPolicyEvaluator.cs`：校验 `entryType`/`compression` 枚举、`excludes.Count <= 64`、目录 `fileCount <= MaxDirectoryEntries` 及 `totalUncompressedBytes <= MaxFileSizeBytes`，新增 `GetEffectiveMaxFileSizeBytes`。
  - **流式目录归档、Tar Slip 防护、Glob 过滤与压缩**：
    - `plugins/DotRack.Plugin.Mirror/Transfer/TransferGlobMatcher.cs`：支持 `*`/`?`/`**`/目录末尾 `/` 及裸名/后缀模式（如 `.git`、`node_modules/**`、`*.tmp`、`build/`）；
    - `plugins/DotRack.Plugin.Mirror/Transfer/FileTransferHelpers.cs`：新增 20 种已压缩后缀智能跳过表（`IncompressibleExtensions`、`IsIncompressibleExtension`、`ResolveSingleFileCompression`）与 `ParseExcludePatterns`；
    - `plugins/DotRack.Plugin.Mirror/Transfer/DirectoryArchiveStreamer.cs`：纯 BCL（`System.Formats.Tar` + `System.IO.Compression.GZipStream` + `System.Threading.Channels`）流式 PAX Tar 打包/解包与单文件 Gzip 编解码，零全量临时 tar/gz 文件，同步计算未压缩 Tar 流/原始文件 SHA-256（含解包末尾 zero-block 排空保证字节级一致）；严格 Tar Slip 防护（拒绝对路径、Windows 盘符、NUL、`..`、`SymbolicLink`/`HardLink`/非常规条目、父目录 symlink 逃逸出目标根、超 `MaxDirectoryEntries`/`MaxFileSizeBytes`、默认 `--overwrite=false` 保护与单文件同目录 `.part` 原子落盘）。
  - **Agent/Client 引擎集成与 CLI 命令**：
    - `plugins/DotRack.Plugin.Mirror/Agent/AgentFileTransferHandler.cs`：接入目录上传/下载与单文件 Gzip 上传/下载，完整复用鉴权、策略、E2EE、滑动窗口背压、空闲超时、审计日志与在线撤销；
    - `plugins/DotRack.Plugin.Mirror/Transfer/MirrorFileTransferRunner.cs` & `TransferProgressReporter.cs`：支持 `Recursive`/`Compress`/`CompressForce`/`Excludes`、自动跳过已压缩单文件后缀保留 `--resume`、单文件/目录进度文件计数与 `(gzip, E2EE)` 展示（全走 `stderr`，`--output json` `stdout` 单条纯净 JSON）；
    - `plugins/DotRack.Plugin.Mirror/Transfer/MirrorCpPathParser.cs`、`Commands/MirrorFileTransferCommands.cs`、`Commands/MirrorCpCommand.cs`、`MirrorPlugin.cs`：新增 `-R|--recursive`（不冲突 `-r|--relay`）、`-z|--compress`、`--compress-force`、`--exclude` 及 `dotrack mirror cp <source> <destination>`（严格区分 Windows 盘符 `C:\`/`D:/`/`E:` 与 `<agentId>:<path>`）并完成 DI 注册。
  - **双目标契约与单元测试**：
    - `tests/DotRack.Plugin.Mirror.Tests/ProtocolFixtureContractTests.cs`：逐字节核验 `protocol/mirror-v1/fixtures/file_transfer_ext.json` 全部 6 项常量、有效/无效枚举与 4 条 JSON 样本；
    - `tests/DotRack.Plugin.Mirror.Tests/MirrorPluginRegistrationTests.cs`：新增 `MirrorCpCommand` 注册与 `-r`/`-R`/`-z` 短选项唯一性断言；
    - `tests/DotRack.Plugin.Mirror.Tests/FileTransferExtTests.cs`：覆盖多级目录（含空目录 + `--exclude` + Gzip + E2EE）双向传输、Tar Slip 6 类负向攻击与超 `MaxFileSizeBytes`、目录 `--overwrite` 保护、单文件大文本压缩 + `.zip` 自动跳过 + `--compress-force` + `--e2ee`、`MirrorCpPathParser` 与 `MirrorCpCommand` 端到端路由及进度渲染。
- 版本和证据：
  - 工作区基线：`develop @ a3301a4` + `T01` 产物，严格限定写入 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 与本任务文档；
  - 双目标构建：`dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"` → `0 Warning(s), 0 Error(s)`（`net8.0` & `net10.0`）；
  - 双目标单测：`dotnet test tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj -c Release --no-build` → `net8.0: 122/122 PASS`，`net10.0: 122/122 PASS`（0 Failed, 0 Skipped）；
  - 插件打包：`bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` → 成功产出 `artifacts/packages/dotrack-mirror-plugin.0.1.0.nupkg`（SHA-256: `2232d8c240eb318bce583775e96d32339a53878877679071f1eccc6ca65a03af`）；
  - 静态红线扫描：`plugins/DotRack.Plugin.Mirror/` 中 `Console.`、`BuildServiceProvider`、`DotRack.(Core|Plugins|Host)` 均 **0 命中**，零新增第三方 NuGet 包。
- 检查和验收：待 `@产品` 验收
- 风险与未完成项：无
