# Task / 子任务 T01：dotrack-bundled-config-and-plugins

最后修改时间: 2026-12-20 12:01:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261220-dotrack-portable-bundle.md`、`docs/plan/20261220-dotrack-portable-bundle.md`（`rev1`）
- 交付与验收：在 `<workspace>/dotrack` 实现通用随包默认配置（`<AppDir>/defaults/config.json`）与随包内置插件只读自动发现（`<AppDir>/bundled-plugins/<pluginId>/`），完整保留 NuGet 插件体系且确保用户安装版优先覆盖内置版，满足 `A01`
- 工作范围与直接依赖：仅写 `<workspace>/dotrack/src/**`、`<workspace>/dotrack/tests/**` 与本任务文档；**严禁修改 `../dotrack/scripts/install.{sh,ps1}`**（归 `T02`）及 `dotrack-plugins/plugins/**`；零新增第三方 NuGet 依赖，不破坏 `HostApiVersion 0.2`
- 技术方案与检查：
  1. **随包默认配置（`Dotrack.Core`）**：
     - `LayeredConfigurationLoader.Load` 支持可选 `string? bundledDefaultsDirectory = null`：若 `<dir>/config.json` 存在，注入 `BundledDefault` 层（位于 `Default` 与 `BaseConfig` 之间），可被 `<ConfigDir>/config.json`、Profile、环境变量、CLI 逐级覆盖；
     - `DotrackHostBuilder` 新增 `UseBundledDefaultsDirectory(string? directory)`（未显式设置时默认 `Path.Combine(AppContext.BaseDirectory, "defaults")`，测试中传空或隔离目录避免污染）。
  2. **随包内置插件只读发现（`Dotrack.Plugins` + `Dotrack.Host`）**：
     - `PluginInstallKind` 增加 `Bundled = 2`；`PluginHostOptions` 增加 `string? BundledPluginsDirectory { get; set; }`（`DotrackApplication.CreateHostBuilder` 默认 `Path.Combine(AppContext.BaseDirectory, "bundled-plugins")`）；
     - 新增 `BundledPluginDiscovery`：仅扫描一级子目录 `<BundledPluginsDirectory>/*/dotrack-plugin.json`，按清单校验 `id`/`version`/`hostApiVersion`；遇到同 `id` 多个目录时按 SemVer 选最高版本并记录重复告警；损坏清单标记 `Degraded` 且不写入 `plugins.json`；
     - 合并视图：`plugins.json` 用户条目（`Installed`/`Linked`）始终优先覆盖同 `id` 的 `Bundled` 条目；Stage 1 占位路由与 Stage 2 按需激活（`dotrack/` 过滤器做 SHA-256 校验）均支持 `Bundled` 插件，且永不把只读内置插件持久化进 `<DataDir>/plugins.json`；
     - `LocalPluginManager`：`List`/`GetInfo` 返回合并视图；`Install`/`Link` 允许覆盖同 `id` 内置版并拦截不同 `id` 顶层命令冲突；`Uninstall`/`Enable`/`Disable`/`Unlink` 对仅内置插件返回清晰报错并保护只读文件，卸载用户覆盖版后自动回退内置版；
     - `PluginListCommand` 对启用的内置插件显示 `[bundled]`；`PluginInfoCommand`、`DoctorRunner`（含重复 ID 告警与完整性检查）同步适配。
  3. **必跑验证与产出**：
     - `dotnet build Dotrack.sln -c Release`（0 Warning/0 Error）；
     - `dotnet test Dotrack.sln -c Release --no-build`（既有 498 项全绿 + 新增覆盖上述全部场景的双目标单测全绿）；
     - 执行 `bash scripts/pack-release.sh --skip-tests --output <workspace>/dotrack-plugins/artifacts/dotrack-feed` 刷新本地 5 个 NuGet 包。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `P1-T01-1`，执行者 `底座开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 258`
- 工作区、基线和前置版本：`<workspace>/dotrack`（`develop` @ `44942bc`）
- 回报位置与渠道：本任务文档「进展与交付」节及 Conflua 频道 `<internal-id>`（`message_publish` @ `产品`）
- 接收记录：`底座开发`（`<internal-id>`）于 `2026-12-20 11:53` 接收 `P1-T01-1`，并将频道任务 `T50` 设为 `in_progress`

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部编码、双目标单测验证与本地 `0.0.2` NuGet feed 刷新，无阻塞，提交 `@产品` 验收（未执行 `git commit`/`push`）。
- 交付：
  1. **随包默认配置（`Dotrack.Core`）**：
     - `LayeredConfigurationLoader.Load` 新增可选参数 `string? bundledDefaultsDirectory = null` 与常量 `BundledConfigFileName = "config.json"`、`BundledDefaultSource = "BundledDefault"`；加载优先级为 `Default` < `BundledDefault` < `BaseConfig` < `Profile:<name>` < `Environment:<var>` < `CommandLine`；`activeProfile` 支持 `BundledDefault` 兜底且被 `BaseConfig` 覆盖；不存在静默跳过，损坏 JSON 抛 `ConfigurationFileException`；
     - `DotrackHostBuilder` 新增 `UseBundledDefaultsDirectory(string? directory)`（未显式设置时默认 `Path.Combine(AppContext.BaseDirectory, "defaults")`，传 `null`/空白可禁用）；`BuildDoctorFallbackConfigurationSnapshot` 同步容错读取合法随包默认配置。
  2. **随包内置插件只读发现（`Dotrack.Plugins` + `Dotrack.Host`）**：
     - `PluginInstallKind` 新增 `Bundled = 2`；`PluginHostOptions` 新增 `string? BundledPluginsDirectory { get; set; }`（`DotrackApplication.CreateHostBuilder` 在 `pluginOptions == null` 时默认 `Path.Combine(AppContext.BaseDirectory, "bundled-plugins")`）；
     - 新增 `src/Dotrack.Plugins/Registry/BundledPluginDiscovery.cs`：仅扫描一级子目录 `<BundledPluginsDirectory>/*/dotrack-plugin.json`（扁平单版本），校验清单与可选 `hostApiVersion`；同 `id` 多目录按健康状态与 SemVer（`NuGetVersion` + `VersionComparer.Default`）选最高版本并收集 `DuplicateWarnings`；损坏清单标 `Degraded` 且永不写入 `<DataDir>/plugins.json`；
     - 合并视图：`PluginRegistryStore` 新增 `LoadEffectiveRegistry` / `LoadEffectiveRegistryWithWarnings`；`FileCommandIndexProvider`、`IsolatedPluginRuntime`、`LocalPluginManager` 均保持 `<DataDir>/plugins.json` 用户条目（`Installed`/`Linked`，含禁用/降级）始终优先覆盖同 `id` 内置条目；Stage 1 零 ALC 加载且输出重复 ID 告警至 `stderr`；Stage 2 按需激活 `Bundled` 插件并按 `dotrack/` 过滤器执行 SHA-256 校验（失败不持久化到 `plugins.json`）；
     - `LocalPluginManager`：`Install`/`Link` 同 `id` 平滑覆盖内置版，不同 `id` 拦截与启用内置插件的顶层命令冲突；`Uninstall`/`Enable`/`Disable`/`Unlink` 对仅内置插件抛清晰 `PluginRegistryException` 且不删只读文件（对应 CLI 命令捕获并返回 `ExitCodes.RuntimeError` 与清晰 `stderr`）；卸载用户覆盖版后自动回退内置版；
     - `PluginListCommand` 文本模式对启用的内置插件显示 `[bundled]`；JSON 模式复用全局 `OutputWriterFactory` 的 camelCase `JsonStringEnumConverter` 输出 `"installKind": "bundled"`（与既有 `"installed"`/`"linked"` 保持契约一致）；`PluginInfoCommand`、`DoctorRunner`（`EnvironmentAndPathsDoctorCheck`、`PluginsIntegrityDoctorCheck` 含重复 ID `Warn` 与损坏/篡改 `Fail`、`CommandIndexDoctorCheck` 仅以用户插件校验 `command-index.json` 漂移并补充冲突检查）已同步适配；
     - 零新增第三方 NuGet 包，`HostApiVersion 0.2` 保持不变，无任何硬编码插件名（`mirror` 零命中），未触碰 `../dotrack/scripts/install.{sh,ps1}` 与 `dotrack-plugins/plugins/**`。
  3. **新增双目标单测**：
     - `tests/Dotrack.Core.Tests/Configuration/LayeredConfigurationTests.cs`：新增 `BundledDefault` 优先级/缺失/损坏/`activeProfile` 兜底及 `UseBundledDefaultsDirectory` 启用与禁用 2 项测试；
     - `tests/Dotrack.Plugins.Tests/Registry/BundledPluginsTests.cs`：新增扁平发现 + Stage 1 零 ALC + Stage 2 执行 + 不写 `plugins.json` + `[bundled]`/JSON 输出、同 ID 多版本取最高 SemVer 与 `stderr`/`doctor` 告警、损坏清单与篡改 SHA-256 隔离、用户覆盖 + 异 ID 冲突拦截 + 禁用保持遮蔽 + 卸载回退 + 只读 `PluginRegistryException` 保护 4 项端到端测试。
- 版本和证据：
  - 基线 `<workspace>/dotrack` `develop` @ `44942bc`（工作区仅含 `src/**` 与 `tests/**` 改动，未提交；并行存在的 `scripts/install.{sh,ps1}` 修改属 `T02` 未动）；
  - 修改 20 个既有文件 + 新增 2 个文件（`BundledPluginDiscovery.cs`、`BundledPluginsTests.cs`），`git diff --stat src/ tests/`：`20 files changed, 733 insertions(+), 103 deletions(-)`；
  - 刷新后的本地 5 个 `.nupkg` 与 3 个 `.snupkg`（`<workspace>/dotrack-plugins/artifacts/dotrack-feed`）：
    - `Dotrack.Abstractions.0.0.2.nupkg`：`7b1fe3f455d4a2f3705ecdcbaeb3ea9cce22226c88751fbf67ef301863208698`
    - `Dotrack.Core.0.0.2.nupkg`：`d3458088ca0a1ebcd98c587a39b8a28f93db4bf20576a09fdbc395f28ce7de09`
    - `Dotrack.Host.0.0.2.nupkg`：`97d17f44bf5b409f02d86453dfb6769c7e062697c5e7f00f6fa71ff11e553092`
    - `Dotrack.Plugins.0.0.2.nupkg`：`b36835d8bc255a40be2f212e077899c441771954da1be376310dbafbf2d81fbf`
    - `Dotrack.Sdk.0.0.2.nupkg`：`a51229a73dd2185a93f656b115c33fdc35f4431ac87f8febeed4f33f50858eea`
- 检查和验收：
  - `dotnet build <workspace>/dotrack/Dotrack.sln -c Release`：`0 Warning(s) / 0 Error(s)`（`net8.0` + `net10.0`）；
  - `dotnet test <workspace>/dotrack/Dotrack.sln -c Release --no-build`：全套 510 项双目标测试通过（既有 498 + 新增 12：Abstractions `58×2`、Core `115×2`、Plugins `62×2`、Host `20×2`）。备注：首轮并行测试时 `Dotrack.Host.Tests (net8.0)` 中 `SamplesAndDxE2ETests`（2 项）遇到 `NU5026`（`bin/Release/net10.0/*.pdb` 缺失），重建后复跑 `SamplesAndDxE2ETests (net8.0)` 2/2 通过；
  - `pack-release.sh --skip-tests --output <workspace>/dotrack-plugins/artifacts/dotrack-feed`（通过 Git Bash 执行）：成功产出 5 个 `.nupkg` + 3 个 `.snupkg`（`0 Warning(s) / 0 Error(s)`）。
- 风险与未完成项：
  - `PluginListCommand` / `PluginInfoCommand` 的 JSON `installKind` 按仓库既有 `OutputWriterFactory` 全局 `JsonStringEnumConverter(JsonNamingPolicy.CamelCase)` 输出 `"bundled"`（与 `"installed"` / `"linked"` 保持一致，未单独破例改为 PascalCase `"Bundled"`）；如 `T02`/`T03` 有字符串比对请忽略大小写或匹配 `"bundled"`；
  - 并发下若其他脚本在 `dotnet test` 运行期间对 `Dotrack.sln` 执行清理或无 pdb 构建，可能影响 `SamplesAndDxE2ETests` 的 `dotnet pack --no-build`。
