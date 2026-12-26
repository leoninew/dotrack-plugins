# Plan / 计划：20261226-embedded-script-templates

最后修改时间: 2026-12-26 20:25:00

## Review status / 审查状态

Accepted

## Architecture and technical decisions / 技术方案与关键决策

1. **嵌入式资源布局（零外部散落文件）**：
   - 在 `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj` 增加：
     ```xml
     <ItemGroup>
       <EmbeddedResource Include="Update\Templates\**\*" />
       <EmbeddedResource Include="Service\Templates\**\*" />
       <EmbeddedResource Include="Shortcuts\Templates\**\*" />
       <EmbeddedResource Include="Aliases\Templates\**\*" />
     </ItemGroup>
     ```
   - 所有模板文件编译进 `Dotrack.Plugin.Mirror.dll` 清单资源（逻辑名 `Dotrack.Plugin.Mirror.<Subdir>.Templates.<FileName>`），双目标 `net8.0;net10.0` 通用，不受 `slim-bundled-plugin.py`（仅裁剪 `BouncyCastle.Cryptography.dll`）与 `PublishTrimmed` 影响。
2. **零依赖单趟渲染器 `EmbeddedTemplateRenderer`**：
   - 位于 `plugins/Dotrack.Plugin.Mirror/Templates/EmbeddedTemplateRenderer.cs`；
   - 提供 `LoadRaw(string relativeResourcePath)`、`Render(string relativeResourcePath, IReadOnlyDictionary<string, string> tokens, TemplateLineEnding lineEnding)` 与 `ListEmbeddedTemplates()`；
   - 使用 `[GeneratedRegex(@"\{\{(?<key>[A-Z0-9_]+)\}\}", RegexOptions.CultureInvariant)]` 执行**单趟正则替换**：
     - 避免顺序 `string.Replace` 导致的二次展开注入（即值内含 `{{...}}` 不会被再次替换）；
     - 模板中任一 `{{KEY}}` 若未提供对应键，立即抛 `InvalidOperationException`（Fail-Fast）；
   - 渲染前统一折叠 `\r\n`/`\r` 为 `\n`，渲染后按 `TemplateLineEnding.CrLf` 或 `TemplateLineEnding.Lf` 输出目标换行符，彻底免疫 Git `core.autocrlf` 影响；
   - 语境转义（`PsEscape`、`ShQuote`、`XmlEscape`、`EscapeCmdDoubleQuoted`、`EscapeSystemdValue`）保留在各领域调用方，避免渲染器与平台转义语义耦合。
3. **可选段落与动态块处理**：
   - 模板中的条件段落（如 Windows Task XML 的 `<UserId>`、`<WorkingDirectory>`，或 POSIX 脚本的 `DOTRACK_HOME` 导出、平台分支、环境变量行）通过专用块占位符（如 `{{USER_ID_BLOCK}}`、`{{WORKING_DIRECTORY_BLOCK}}`、`{{ENV_LINES}}`）注入，确保空块不留多余空行、格式与重构前保持等价。

## File scope and steps / 文件范围与步骤

- **基线 commit**：`7642cd0`（`develop` 分支，工作区干净）。
- **依赖顺序**：`T01`（底座渲染器 + `.csproj` 资源声明 + `Update/Templates/*` + 渲染器基础单测）→ `T02`（`Service/Templates/*` + `Shortcuts/Templates/*` + `Aliases/Templates/*` + 补齐模板覆盖单测）→ 独立验收（Diff 审查 + 全量门禁 + PowerShell 5.1/7.x & `sh -n` 静态核验 + `docs/verification/20261226-embedded-script-templates.md`）。

## Sub-tasks / 子任务拆解

| 子任务 ID | 文档路径 | 直接前置依赖 | 可写文件边界 | 集成责任 |
| --- | --- | --- | --- | --- |
| T01 | [T01-template-renderer-and-update-templates.md](../task/20261226-embedded-script-templates/T01-template-renderer-and-update-templates.md) | 无 | `Dotrack.Plugin.Mirror.csproj`、`Templates/EmbeddedTemplateRenderer.cs`、`Update/Templates/*`、`Update/MirrorSelfUpdater.cs`、`Update/LegacyRemoteUpdateScriptBuilder.cs`、`tests/.../EmbeddedTemplateRendererTests.cs` | 交付渲染器底座、`Update/` 全部 10 份内嵌模板及单测 |
| T02 | [T02-service-shortcut-alias-templates.md](../task/20261226-embedded-script-templates/T02-service-shortcut-alias-templates.md) | T01 | `Service/Templates/*`、`Service/AgentServiceManager.cs`、`Shortcuts/Templates/*`、`Shortcuts/MirrorShortcutManager.cs`、`Aliases/Templates/*`、`Aliases/AliasStore.cs`、`tests/.../EmbeddedTemplateRendererTests.cs` | 迁移剩余 8 份服务/快捷方式/别名模板并补齐单测 |

## Checks and rollback / 检查入口与风险回退

- **必跑质量门禁**：
  1. `dotnet build Dotrack.Plugins.sln -c Release`（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0`）
  2. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`
  3. `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category=Integration"`
  4. 渲染全部 Windows `.ps1` 经真实 `powershell.exe`（5.1）与 `pwsh.exe`（7.x）AST 解析零错误；渲染全部 POSIX `.sh` 经 Git Bash `sh -n` 语法零错误
  5. `scripts/pack-plugins.sh --output ./artifacts/packages`（Git Bash）打包核验
  6. `(cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -count=1 ./...)`
  7. `python scripts/agent.py check` + `git diff --check` + 变更文档相对 Markdown 链接无断链
- **风险与回退**：
  - 风险：资源名拼写错误或换行符/缩进微差导致既有字符串断言失败 → 通过单趟缺键 Fail-Fast + 全量既有测试（219 单测 + 14 集成测试）立即捕获；
  - 回退：全部变更限定在单一插件项目内且未改任何外部契约，必要时可一键 `git revert` 单个提交恢复。
