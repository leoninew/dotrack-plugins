[English](CONTRIBUTING.md) | 简体中文

# 参与 Dotrack Plugins 贡献

感谢你对 **Dotrack Plugins** 的关注与贡献！

## 开发环境要求

- [.NET 8 与 .NET 10 LTS SDK](https://dotnet.microsoft.com/download)（插件双目标支持 `net8.0;net10.0`）。
- [Go 1.25+](https://go.dev/dl/)（用于 `relays/dotrack-plugin-mirror-relay`）。
- Python 3.10+（用于 `scripts/slim-bundled-plugin.py` 与 `scripts/agent.py`）。
- Git 与 Bash（Windows 下可使用 Git Bash）。

## 仓库规范

开始改动前请先阅读：
- [AGENTS.zh-CN.md](AGENTS.zh-CN.md) — 多插件结构、逐 `.csproj` 独立版本化与架构硬约束。
- [protocol/mirror-v1/SPEC.zh-CN.md](protocol/mirror-v1/SPEC.zh-CN.md) — Go 中继与 .NET 插件共享的跨语言二进制帧协议规范。

核心红线：
- 严禁在根 `Directory.Build.props` 中引入全局 `<VersionPrefix>`，各插件必须在自身 `.csproj` 中独立维护版本。
- 插件仅依赖 `Dotrack.Sdk` / `Dotrack.Abstractions`，严禁引用宿主内部包（`Dotrack.Core`/`Plugins`/`Host`）。
- 统一通过 `ICommandContext.Streams` 访问标准流、通过 `ICommandContext.Secrets` 存取敏感凭据，禁止硬编码静态 `Console` 或明文落盘私钥/令牌。
- 保持 `relays/dotrack-plugin-mirror-relay` 极简依赖；修改协议时必须同步更新 `protocol/mirror-v1/fixtures/` 并保证 Go 与 .NET 双向测试同时通过。
- 严禁在代码、测试、脚本或文档中硬编码私人域名、IP、真实主机名或密钥凭据。

## 提交流程

1. Fork 本仓库并基于默认开发分支 **`develop`** 拉出特性/修复分支。
2. 编写改动并补齐对应的单元测试或跨进程 E2E 测试。
3. 提交 Pull Request 前请在本地运行全量验证：
   ```bash
   # Go 中继
   (cd relays/dotrack-plugin-mirror-relay && go vet ./... && go test -race -count=1 ./...)

   # .NET 解决方案（net8.0 + net10.0 双目标）
   dotnet build Dotrack.Plugins.sln -c Release
   dotnet test Dotrack.Plugins.sln -c Release --no-build

   # 若改动了 agent.json 或 agent-plugins/
   python scripts/agent.py check
   ```
4. 涉及命令、参数或行为变更时，请同步更新中英双语文档。
5. 向 `develop` 分支发起 Pull Request 并按模板填写说明。

## 提交信息规范

遵循 Conventional Commits（如 `feat(mirror): ...`、`fix(relay): ...`、`docs(usage): ...`）。

## 行为准则

本项目遵守 [Contributor Covenant 行为准则](CODE_OF_CONDUCT.md)。
