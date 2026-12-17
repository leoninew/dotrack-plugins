# Task / 子任务 T01：solution-and-protocol-v1

最后修改时间: 2026-12-17 12:58:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261217-mirror-mvp.md`、`docs/plan/20261217-mirror-mvp.md`（任务 `T01`，方案修订 `rev-1`）。
- 交付与验收：交付 `.NET` 多插件解决方案骨架与跨语言 `mirror-v1` 协议权威规范及共享测试夹具；支撑验收 `A01`。
- 工作范围与直接依赖：
  - 可写文件：`DotRack.Mirror.sln`、`plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj`、`tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj`、`tests/DotRack.Plugin.Mirror.E2E.Tests/DotRack.Plugin.Mirror.E2E.Tests.csproj`、`protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/frames.json`。
  - 直接依赖：无（基线 `develop @ 7ddff7c`，本地 feed `./artifacts/dotrack-feed` 已就绪）。
- 技术方案与检查：
  - 编写完整 `protocol/mirror-v1/SPEC.md` 锁定帧头、帧类型、载荷 JSON schema、流控、错误码、退出码、HTTP/WS 端点与中继产物命名规范；
  - 编写 `protocol/mirror-v1/fixtures/frames.json` 涵盖全部 14 种帧类型、确切的大端 wire hex 字节串、二进制载荷样本及非法帧边界样本；
  - 创建最小可编译通过的双目标 `.sln` 与三个 `.csproj` 占位，验证 `dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources=...` 零警告通过。

## Handoff and reception / 交接与接收

- 分配与授权：权威登记见 `docs/plan/20261217-mirror-mvp.md`，分配编号 `A-T01-1`，执行者 `产品（Lead）`，授权依据频道 `<internal-id>` 消息 `#3`。
- 工作区、基线和前置版本：`<workspace>/dotrack-mirror`，`develop @ 7ddff7c`，本地 `DotRack 0.0.2` feed 已打包至 `./artifacts/dotrack-feed`。
- 回报位置与渠道：本文件与频道 `<internal-id>`。
- 接收记录：`2026-12-17 12:58` 主责 `产品` 接收 `A-T01-1` 并核对基线完成，立即实施。

## Progress and submission / 进展与交付

- 进展与阻塞：`2026-12-17 13:01` 完成全部协议规范、共享测试夹具与双目标解决方案骨架，无阻塞。
- 交付：`DotRack.Mirror.sln`、`Directory.Build.props`（`.Tests` 关闭 `DotRackEnablePluginPackaging` 防止 `DotRack.Sdk` `buildTransitive` 误扫描测试程序集）、`plugins/DotRack.Plugin.Mirror/{DotRack.Plugin.Mirror.csproj,MirrorPlugin.cs}`、`tests/DotRack.Plugin.Mirror.Tests/DotRack.Plugin.Mirror.Tests.csproj`、`tests/DotRack.Plugin.Mirror.E2E.Tests/DotRack.Plugin.Mirror.E2E.Tests.csproj`、`protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/frames.json`。
- 版本和证据：工作区 `develop @ 7ddff7c + T01`；本地 `DotRack 0.0.2` feed 已打包至 `./artifacts/dotrack-feed`。
- 检查和验收：
  - Python 数学核验 `protocol/mirror-v1/fixtures/frames.json`：`FIXTURES_OK: 12 json, 6 binary, 6 invalid`（大端帧头、wire hex、`agentIdPattern` 全通过）；
  - `dotnet build DotRack.Mirror.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"`：`0 Warning(s), 0 Error(s)`（`net8.0` + `net10.0`）；
  - `dotnet pack plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj -c Release -o ./artifacts/packages -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"`：成功产出 `DotRack.Plugin.Mirror.0.1.0.nupkg`。
- 风险与未完成项：无。
