# Intent / 意图：20261226-embedded-script-templates

最后修改时间: 2026-12-26 20:25:00

## Review status / 审查状态

Accepted

## Background and goal / 背景与目标

- **背景**：当前 `Dotrack.Plugin.Mirror` 插件中，自升级脚本（PowerShell `.ps1`、POSIX `.sh`）、Windows Task Scheduler `.xml`、后台服务定义（`.cmd` / `.service` / `.plist` / `.xml`）以及快捷方式/别名垫片（`dm` / `dm.cmd`）均在 C# 源码中通过 `StringBuilder.Append` 或字符串 `+` 逐行拼接。这类内联拼接缺乏原生语法高亮与静态校验能力，审阅 diff 困难，且容易隐藏目标脚本语言语法错误（如此前实机暴露的 Windows PowerShell 5.1 `$LASTEXITCODE:` 解析问题）。
- **目标**：将插件内全部脚本文本与 XML/服务配置模板提取为真实后缀文件（`.ps1` / `.sh` / `.xml` / `.cmd` / `.service` / `.plist`），通过 `<EmbeddedResource>` 内嵌编译进 `Dotrack.Plugin.Mirror.dll`，统一由零依赖的单趟模板渲染器 `EmbeddedTemplateRenderer` 读取、归一化换行并替换占位符。
- **行为契约**：本轮为纯结构与可维护性重构，**零外部行为变更、零 CLI/JSON 契约变更、零部署布局变更**；`.nupkg` 与裁剪便携包不引入外部散落模板文件。

## Scope and boundaries / 范围与边界

- **范围内**：
  - 新建通用嵌入式资源加载与渲染器 `plugins/Dotrack.Plugin.Mirror/Templates/EmbeddedTemplateRenderer.cs`；
  - 在 `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj` 声明 `<EmbeddedResource>` 内嵌规则；
  - 将以下全部模块的内联脚本/配置模板抽离至对应 `Templates/` 目录：
    - `Update/`：`MirrorSelfUpdater.cs`、`LegacyRemoteUpdateScriptBuilder.cs`（`.ps1` / `.xml` / `.sh`）；
    - `Service/`：`AgentServiceManager.cs`（`.xml` / `.cmd` / `.service` / `.plist`）；
    - `Shortcuts/`：`MirrorShortcutManager.cs`（`shortcut.cmd` / `shortcut.sh`）；
    - `Aliases/`：`AliasStore.cs`（`alias-shim.cmd` / `alias-shim.sh`）；
  - 补充纯内存单元测试，验证资源加载、单趟防二次替换、缺键 Fail-Fast、CRLF/LF 强制归一化与零未替换占位符；
  - 在验收阶段执行 Windows PowerShell 5.1（`powershell.exe`）与 PowerShell 7.x（`pwsh.exe`）双 AST 解析校验及 POSIX `sh -n` 静态语法检查。
- **范围外**：
  - 不改动业务流程、CLI 参数、错误码、JSON Schema 或 `mirror-v1` 协议与 Go 中继代码；
  - 不改变插件版本号（保持 `0.2.8`），不引入第三方模板引擎依赖；
  - 仍不执行未授权的 Git Tag 或 `git push`。

## Acceptance criteria / 验收标准

- **A01（统一内嵌与渲染器契约）**：`Dotrack.Plugin.Mirror.csproj` 声明嵌入式资源并成功编入双目标 `net8.0;net10.0` DLL；`EmbeddedTemplateRenderer` 实现资源缓存读取、单趟正则 `{{KEY}}` 替换（绝不对已替换值做二次展开）、缺失占位符立即抛异常，以及严格按模板目标平台归一化行尾（Windows 模板强制 `CRLF`，Unix 模板强制纯 `LF`，不受 Git `core.autocrlf` 影响）。
- **A02（`Update/` 模板完整迁移与输出等价）**：`MirrorSelfUpdater.cs` 与 `LegacyRemoteUpdateScriptBuilder.cs` 全部 10 份脚本/XML 模板迁移至 `Update/Templates/`（共享 `windows-update-task.xml`），消除逐行 `StringBuilder` 脚本拼接；现有全部 `MirrorSelfUpdaterTests` 与 `RemoteUpdateOrchestratorTests` 原样通过，且所有渲染后 Windows `.ps1` 通过真实 PowerShell 5.1 与 PowerShell 7.x AST 解析零错误，所有 POSIX `.sh` 通过 `sh -n` 语法零错误。
- **A03（`Service/`、`Shortcuts/`、`Aliases/` 模板完整迁移与输出等价）**：`AgentServiceManager.cs`、`MirrorShortcutManager.cs`、`AliasStore.cs` 全部 8 份服务与垫片模板迁移至各自 `Templates/` 目录；现有全部 `ServiceAndShortcutsTests`、`AliasAndRunTests` 与其余单测原样通过，严格保持 Windows `CRLF` / Unix 纯 `LF` 与原有转义安全边界。
- **A04（打包、裁剪与全量门禁无回归）**：`dotnet build Dotrack.Plugins.sln -c Release`（`net8.0;net10.0`）`0 Warning(s), 0 Error(s)`，全量非集成与集成测试通过，`scripts/pack-plugins.sh` 打包 `.nupkg` 正常且 `slim-bundled-plugin.py` 裁剪构建便携包后资源内嵌在 DLL 内可用，Go 中继门禁、`python scripts/agent.py check` 与 `git diff --check` 全绿。

## Open questions and splitting / 未决问题与拆分判断

- **未决问题**：无（用户已明确授权按 Flow 记录任务并由 Lead 推进全插件统一改造）。
- **拆分判断**：按模块边界清晰拆分为 2 个串行实施子任务（`T01` 底座渲染器 + `Update/` 模板 → `T02` `Service/`/`Shortcuts/`/`Aliases/` 模板）与 1 个独立验收任务（`@验收` Diff 审查 + 全量门禁 + PS 5.1/7.x & `sh -n` 校验）。
