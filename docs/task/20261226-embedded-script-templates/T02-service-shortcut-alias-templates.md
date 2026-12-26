# Task / 子任务 T02：service-shortcut-alias-templates

最后修改时间: 2026-12-26 20:33:00

## Review status / 审查状态

Accepted

## Scope and plan / 范围与方案

- **关联文档**：
  - 意图：`docs/intent/20261226-embedded-script-templates.md`（`Accepted`）
  - 总计划：`docs/plan/20261226-embedded-script-templates.md`（`Accepted`）
  - 对应验收标准：**`A03`**
- **直接前置依赖**：`T01`（依赖 `EmbeddedTemplateRenderer` 与 `.csproj` `<EmbeddedResource>` 声明）。
- **可写文件边界**：
  - `plugins/Dotrack.Plugin.Mirror/Service/Templates/`（新建 4 份模板文件）：
    - `windows-agent-task.xml`
    - `windows-agent-launcher.cmd`
    - `linux-agent.service`
    - `macos-agent.plist`
  - `plugins/Dotrack.Plugin.Mirror/Service/AgentServiceManager.cs`
  - `plugins/Dotrack.Plugin.Mirror/Shortcuts/Templates/`（新建 2 份模板文件）：
    - `shortcut.cmd`
    - `shortcut.sh`
  - `plugins/Dotrack.Plugin.Mirror/Shortcuts/MirrorShortcutManager.cs`
  - `plugins/Dotrack.Plugin.Mirror/Aliases/Templates/`（新建 2 份模板文件）：
    - `alias-shim.cmd`
    - `alias-shim.sh`
  - `plugins/Dotrack.Plugin.Mirror/Aliases/AliasStore.cs`
  - `tests/Dotrack.Plugin.Mirror.Tests/EmbeddedTemplateRendererTests.cs`（补充覆盖 `Service`/`Shortcuts`/`Aliases` 全部 8 份模板）
- **实施要点与约束**：
  1. 严格复用 `EmbeddedTemplateRenderer.Render(...)`，Windows 模板（`.xml`/`.cmd`）输出 `CRLF`，Unix 模板（`.service`/`.plist`/`.sh`）输出纯 `LF`；
  2. 完整保留既有转义函数（`XmlEscape`、`EscapeCmdDoubleQuoted`、`EscapeCmdEnvValue`、`FormatCmdArg`、`EscapeSystemdValue`、`ShQuote`），不改变生成的服务定义、快捷垫片与别名垫片内容；
  3. 严禁触碰 `T01` 已验收文件边界（仅扩展 `EmbeddedTemplateRendererTests.cs`）；
  4. 必跑检查：`dotnet build Dotrack.Plugins.sln -c Release`、`dotnet test ... --filter "Category!=Integration"`（`ServiceAndShortcutsTests`、`AliasAndRunTests`、`EmbeddedTemplateRendererTests` 全绿）及 `sh -n` 校验 `shortcut.sh`/`alias-shim.sh`。

## Delivery and evidence / 交付与验证证据

- 工作区与基线：工作区 `D:/SourceCodes/mywork/dotrack-plugins`，分支 `develop`，基于 `T01`（基线 commit `7642cd0`）。
- 实际变更与偏差：
  - `plugins/Dotrack.Plugin.Mirror/Service/Templates/`（新建 4 份模板）：`windows-agent-task.xml`、`windows-agent-launcher.cmd`、`linux-agent.service`、`macos-agent.plist`，并重构 `Service/AgentServiceManager.cs` 四个渲染方法；
  - `plugins/Dotrack.Plugin.Mirror/Shortcuts/Templates/`（新建 2 份模板）：`shortcut.cmd`、`shortcut.sh`，并重构 `Shortcuts/MirrorShortcutManager.cs`；
  - `plugins/Dotrack.Plugin.Mirror/Aliases/Templates/`（新建 2 份模板）：`alias-shim.cmd`、`alias-shim.sh`，并重构 `Aliases/AliasStore.cs`；
  - `tests/Dotrack.Plugin.Mirror.Tests/EmbeddedTemplateRendererTests.cs`：扩展为全插件 18 份嵌入式模板清单盘点、注入值 `\r\n` 归一化单测及 8 份服务/垫片模板渲染校验。
- 检查结果：
  - `dotnet build Dotrack.Plugins.sln -c Release`：通过（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0`）；
  - `dotnet test ... --filter "Category!=Integration"`：通过（`net8.0`: 225/225，`net10.0`: 225/225，既有 `ServiceAndShortcutsTests`、`AliasAndRunTests` 零改动断言全绿）；
  - Git Bash `sh -n`（`shortcut.sh`、`alias-shim.sh`）与 XML 解析（`windows-agent-task.xml`、`macos-agent.plist`）均零错误。
- 风险与阻塞：待独立验收（`T13`）完成全量门禁与验证报告沉淀。
