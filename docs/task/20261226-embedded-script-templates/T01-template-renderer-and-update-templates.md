# Task / 子任务 T01：template-renderer-and-update-templates

最后修改时间: 2026-12-26 20:30:00

## Review status / 审查状态

Accepted

## Scope and plan / 范围与方案

- **关联文档**：
  - 意图：`docs/intent/20261226-embedded-script-templates.md`（`Accepted`）
  - 总计划：`docs/plan/20261226-embedded-script-templates.md`（`Accepted`）
  - 对应验收标准：**`A01`**、**`A02`**
- **直接前置依赖**：无（起始基线 commit `7642cd0`）。
- **可写文件边界**：
  - `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj`（追加 4 组 `Templates\**\*` `<EmbeddedResource>` 声明）
  - `plugins/Dotrack.Plugin.Mirror/Templates/EmbeddedTemplateRenderer.cs`（新建）
  - `plugins/Dotrack.Plugin.Mirror/Update/Templates/`（新建 10 份模板文件）：
    - `windows-self-update.ps1`
    - `windows-update-task.xml`（供 `MirrorSelfUpdater.RenderWindowsUpdaterTaskXml` 与 `LegacyRemoteUpdateScriptBuilder.BuildWindowsTaskXml` 共享）
    - `macos-launchd-restart.sh`
    - `linux-systemd-restart.sh`
    - `unix-detached-restart.sh`
    - `posix-detached-launcher.sh`
    - `legacy-windows-update.ps1`
    - `legacy-windows-restart.ps1`
    - `legacy-posix-update.sh`
    - `legacy-posix-restart.sh`
  - `plugins/Dotrack.Plugin.Mirror/Update/MirrorSelfUpdater.cs`
  - `plugins/Dotrack.Plugin.Mirror/Update/LegacyRemoteUpdateScriptBuilder.cs`
  - `tests/Dotrack.Plugin.Mirror.Tests/EmbeddedTemplateRendererTests.cs`（新建，纯内存单测）
- **实施要点与约束**：
  1. `EmbeddedTemplateRenderer` 必须使用单趟正则替换 `{{KEY}}`（防止替换值中含 `{{...}}` 被二次展开）、缺键抛 `InvalidOperationException`、强制归一化 `CRLF`/`LF`；
  2. `MirrorSelfUpdater.cs` 与 `LegacyRemoteUpdateScriptBuilder.cs` 保持对外与 `internal` 方法签名、转义逻辑与渲染结果行为完全等价（PowerShell 5.1 & 7.x 双兼容、POSIX 纯 LF）；
  3. 严禁修改既有测试预期或放宽安全守卫；
  4. 必跑检查：`dotnet build Dotrack.Plugins.sln -c Release`、`dotnet test ... --filter "Category!=Integration"`、渲染后全部 `.ps1` 过 `powershell.exe` 5.1 & `pwsh.exe` 7.x AST 校验、全部 `.sh` 过 Git Bash `sh -n` 语法校验。

## Delivery and evidence / 交付与验证证据

- 工作区与基线：工作区 `D:/SourceCodes/mywork/dotrack-plugins`，分支 `develop`，起始基线 commit `7642cd0`。
- 实际变更与偏差：
  - `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj`：新增 4 组 `Templates\**\*` `<EmbeddedResource>` 声明；
  - `plugins/Dotrack.Plugin.Mirror/Templates/EmbeddedTemplateRenderer.cs`（新建）：实现资源缓存、BOM 剥离、单趟正则替换、缺键 Fail-Fast 与全量 `NormalizeToLf` 后 `CrLf`/`Lf` 行尾归一化；
  - `plugins/Dotrack.Plugin.Mirror/Update/Templates/`（新建 10 份模板）：`windows-self-update.ps1`、`windows-update-task.xml`、`macos-launchd-restart.sh`、`linux-systemd-restart.sh`、`unix-detached-restart.sh`、`posix-detached-launcher.sh`、`legacy-windows-update.ps1`、`legacy-windows-restart.ps1`、`legacy-posix-update.sh`、`legacy-posix-restart.sh`；
  - `plugins/Dotrack.Plugin.Mirror/Update/MirrorSelfUpdater.cs` 与 `LegacyRemoteUpdateScriptBuilder.cs`：全面切换为 `EmbeddedTemplateRenderer.Render` / `LoadRaw`，零外部行为变更；
  - `tests/Dotrack.Plugin.Mirror.Tests/EmbeddedTemplateRendererTests.cs`（新建）：覆盖资源清单、缺资源、单趟防二次替换、缺键 Fail-Fast、CRLF/LF 归一化与全部 10 份模板零残留占位符。
- 检查结果：
  - `dotnet build Dotrack.Plugins.sln -c Release`：通过（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0`）；
  - `dotnet test ... --filter "Category!=Integration"`：通过（`net8.0`: 223/223，`net10.0`: 223/223）；
  - PowerShell 5.1 & 7.x 双 AST 解析（3 份 `.ps1`）、XML 解析（`windows-update-task.xml`）与 Git Bash `sh -n`（6 份 `.sh`）均零错误。
- 风险与阻塞：无，已进入 `T02`。
