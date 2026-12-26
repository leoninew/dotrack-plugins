# Verification / 验证：20261226-embedded-script-templates

最后修改时间: 2026-12-26 20:36:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- **意图与计划基线**：
  - 意图文档：[docs/intent/20261226-embedded-script-templates.md](../intent/20261226-embedded-script-templates.md)（`Accepted`）
  - 实施计划：[docs/plan/20261226-embedded-script-templates.md](../plan/20261226-embedded-script-templates.md)（`Accepted`）
  - 工作目录与基线：`D:/SourceCodes/mywork/dotrack-plugins`（分支 `develop`，基线 commit `7642cd0` 之上全部未提交变更）
- **子任务交付与集成审查**：
  - **[T01: `template-renderer-and-update-templates`](../task/20261226-embedded-script-templates/T01-template-renderer-and-update-templates.md)**：
    - `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj`：声明 `Update\Templates\**\*`、`Service\Templates\**\*`、`Shortcuts\Templates\**\*`、`Aliases\Templates\**\*` 四组 `<EmbeddedResource>`。
    - `plugins/Dotrack.Plugin.Mirror/Templates/EmbeddedTemplateRenderer.cs`（新建）：实现 `ConcurrentDictionary` 原始资源缓存、UTF-8 BOM 剥离、单趟 `[GeneratedRegex(@"\{\{(?<key>[A-Z0-9_]+)\}\}")] ` 防二次展开替换、缺键立即抛 `InvalidOperationException` 及渲染前后全量行尾归一化（`TemplateLineEnding.CrLf` / `TemplateLineEnding.Lf`）。
    - `plugins/Dotrack.Plugin.Mirror/Update/Templates/`（10 份内嵌模板）：`windows-self-update.ps1`、`windows-update-task.xml`（由 `MirrorSelfUpdater` 与 `LegacyRemoteUpdateScriptBuilder` 共享）、`macos-launchd-restart.sh`、`linux-systemd-restart.sh`、`unix-detached-restart.sh`、`posix-detached-launcher.sh`、`legacy-windows-update.ps1`、`legacy-windows-restart.ps1`、`legacy-posix-update.sh`、`legacy-posix-restart.sh`。
    - 重构 `MirrorSelfUpdater.cs` 与 `LegacyRemoteUpdateScriptBuilder.cs` 全面切换至 `EmbeddedTemplateRenderer.Render` / `LoadRaw`，完整保留 `PsEscape`/`ShQuote`/`XmlEscape`、PowerShell 5.1 & 7.x 兼容（`$PSNativeCommandUseErrorActionPreference = $false` 与 `${preCode}:` 语法）、`run-agent-*.cmd` 路径兜底及 POSIX 软链三层 `realpath` 解析与同目录防护。
  - **[T02: `service-shortcut-alias-templates`](../task/20261226-embedded-script-templates/T02-service-shortcut-alias-templates.md)**：
    - `plugins/Dotrack.Plugin.Mirror/Service/Templates/`（4 份）：`windows-agent-task.xml`、`windows-agent-launcher.cmd`、`linux-agent.service`、`macos-agent.plist`，重构 `Service/AgentServiceManager.cs` 全部 4 个渲染方法，完整保留 `XmlEscape`、`EscapeCmdDoubleQuoted`、`EscapeCmdEnvValue`、`FormatCmdArg`、`EscapeSystemdValue`。
    - `plugins/Dotrack.Plugin.Mirror/Shortcuts/Templates/`（2 份）：`shortcut.cmd`、`shortcut.sh`，重构 `Shortcuts/MirrorShortcutManager.cs`。
    - `plugins/Dotrack.Plugin.Mirror/Aliases/Templates/`（2 份）：`alias-shim.cmd`、`alias-shim.sh`，重构 `Aliases/AliasStore.cs`。
  - **测试核对**：新增 `tests/Dotrack.Plugin.Mirror.Tests/EmbeddedTemplateRendererTests.cs`（6 组纯内存用例）；确认 `git diff 7642cd0 -- tests/` 为空，**零既有测试文件或断言被修改或弱化**。
- **硬约束核验**：双目标 `net8.0;net10.0`、`<VersionPrefix>` 保持 `0.2.8`、零新增第三方依赖、零宿主内部依赖、零 `BuildServiceProvider()`、零静态 `Console`、零硬编码私服地址、零明文密钥落盘；18 份模板均无 BOM 且以标准换行结尾；未改动 `mirror-v1` 协议与 Go 中继代码。

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | `Dotrack.Plugin.Mirror.csproj` 声明 4 组 `<EmbeddedResource>`；核查打包产物 `dotrack-plugin-mirror.0.2.8.nupkg` 内 `net8.0` 与 `net10.0` 两份 `Dotrack.Plugin.Mirror.dll` 均精确内嵌全部 18 份清单资源且 `.nupkg` 零散落外部模板文件；`EmbeddedTemplateRendererTests`（双目标全绿）验证资源缓存加载、缺资源/缺键 Fail-Fast、单趟防二次展开及注入值含 `\r\n` 时强制归一化（无 `\r\r\n` 或 POSIX `\r`）。 |
| A02 | 通过 | `MirrorSelfUpdater.cs` 与 `LegacyRemoteUpdateScriptBuilder.cs` 全部 10 份模板迁移至 `Update/Templates/`；既有 `MirrorSelfUpdaterTests`、`RemoteUpdateOrchestratorTests` 与 `EmbeddedTemplateRendererTests` 零改动原样全绿；实跑渲染后全部 3 份 `.ps1` 通过真实 **Windows PowerShell `5.1.26100.10248`** 与 **PowerShell `7.6.11`（`pwsh.exe`）** 双 AST 解析零错误，全部 6 份 `Update/` POSIX `.sh`（含 macOS/Linux 变体共 8 份输出）通过 Git Bash `sh -n` 零错误，`windows-update-task.xml`（本机与旧版两种变体）通过严格 XML 解析。 |
| A03 | 通过 | `AgentServiceManager.cs`、`MirrorShortcutManager.cs`、`AliasStore.cs` 全部 8 份模板迁移至 `Service/Templates/`、`Shortcuts/Templates/`、`Aliases/Templates/`；既有 `ServiceAndShortcutsTests`、`AliasAndRunTests` 零改动原样全绿；实跑 `shortcut.sh` 与 `alias-shim.sh` 通过 Git Bash `sh -n` 零错误，`windows-agent-task.xml`（有/无 `<UserId>`）与 `macos-agent.plist` 通过严格 XML 解析；Windows 输出严格 `CRLF`、Unix 输出严格纯 `LF`，既有转义安全边界完全保留。 |
| A04 | 通过 | 全量 7 项质量门禁实跑全绿：`dotnet build Dotrack.Plugins.sln -c Release`（`net8.0;net10.0`）`0 Warning(s), 0 Error(s)`；纯单测 `225/225 × 2` 与集成测试 `14/14 × 2` 全部通过；Git Bash `scripts/pack-plugins.sh` 打包 `dotrack-plugin-mirror.0.2.8.nupkg` 通过且双 TFM DLL 均内嵌 18/18 资源；Go 中继 `go vet` + `go test` 6 包全绿；`python scripts/agent.py check` 零漂移；SpecFlow 文档相对 Markdown 链接 0 断链；`git diff --check` 退出码 `0`。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `dotnet build Dotrack.Plugins.sln -c Release` | **PASS**（`0 Warning(s), 0 Error(s)`，双目标 `net8.0;net10.0`，耗时 `1.95s`） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"` | **PASS**（`net8.0` `225/225`、`net10.0` `225/225`，`0 Failed / 0 Skipped`） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"` | **PASS**（`net8.0` `14/14`、`net10.0` `14/14`，`0 Failed / 0 Skipped`） |
| 渲染后 PowerShell 5.1（`powershell.exe` `5.1.26100.10248`）& PowerShell 7.x（`pwsh.exe` `7.6.11`）双 AST 校验 | **PASS**（`windows-self-update.ps1` `1193 tokens`、`legacy-windows-update.ps1` `1447 tokens`、`legacy-windows-restart.ps1` `435 tokens`，双引擎均 `0` 语法错误） |
| 渲染后 POSIX 脚本 Git Bash `sh -n` 静态语法校验 | **PASS**（全部 8 份 POSIX `.sh` 模板、共 10 份渲染变体含 macOS/Linux 分支，全部零错误且零 `\r`） |
| 渲染后 XML 严格解析校验（`XmlReader` + `XDocument.Load`） | **PASS**（`windows-update-task.xml` [self/legacy]、`windows-agent-task.xml` [with/without UserId]、`macos-agent.plist`，共 5 份渲染输出全部合法） |
| `scripts/pack-plugins.sh --output ./artifacts/packages`（Git Bash 执行 + `.nupkg` 资源清单核验） | **PASS**（生成 `dotrack-plugin-mirror.0.2.8.nupkg`，SHA-256 `388b58d9619d1e45c915dbf0baef1c2e3dfc18439b0fa432b47a5483c7f9c80c`；`net8.0`/`net10.0` DLL 各含 18 份嵌入式模板资源，`.nupkg` 零散落外部模板；验证后已清理 `./artifacts/packages`） |
| `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)` | **PASS**（6 个包全部 `ok`） |
| `python scripts/agent.py check` + SpecFlow 相对 Markdown 链接校验 + `git diff --check` | **PASS**（`agent.py check` 退出码 `0` 零漂移；5 份 SpecFlow 文档全部相对链接 0 断链；`git diff --check` 退出码 `0`） |

## Risks and conclusion / 风险与结论

- **验收结论**：`20261226-embedded-script-templates`（`T01` + `T02`）已完整将全插件 18 份脚本/XML/服务/垫片模板迁入 `<EmbeddedResource>` 内嵌 DLL，零既有行为变更、零既有测试修改、全部 7 项门禁与双引擎真实语法校验全绿，全面达成 `A01`–`A04`，**正式验收通过**；当前工作区保持未提交状态，等待用户确认是否提交（`/conflua:commit`）。
- **本机未实跑项与剩余说明**：
  1. **`slim-bundled-plugin.py` / `build-bundle.sh` 整包裁剪实跑**：本机未拉取宿主发布归档执行完整 6 平台便携包打包，但已核验 `slim-bundled-plugin.py` 仅针对 `BouncyCastle.Cryptography.dll` 执行 ILLink 裁剪、不会触碰 `Dotrack.Plugin.Mirror.dll` 及其清单资源，且 `.nupkg` 双 TFM DLL 内嵌资源已实核完整；后续触发 Release/便携包构建流水线时将自动覆盖整包验证。
  2. **Go 中继 `-race`**：本机 Windows 默认 `CGO_ENABLED=0` 仅运行 `go test -count=1 ./...`（本轮未修改任何 Go 代码），推送后由 CI Linux 作业覆盖 `-race`。
