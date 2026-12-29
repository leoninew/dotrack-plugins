[English](AGENTS.md) | 简体中文

# Dotrack Plugins 仓库开发与代理约定

## 仓库定位与可扩展布局

`dotrack-plugins` 是基于 `Dotrack` 平台底座（`v0.0.4` / `HostApiVersion 0.2`，双 LTS：`net8.0` 与 `net10.0`）的官方多插件仓库，首批承载「命令行镜像（`mirror`）」插件（NuGet 包标识 `dotrack-plugin-mirror`，当前版本 `0.2.9`）及其配套的轻量 Go 多平台中继服务（`dotrack-plugin-mirror-relay`），并保持平级可扩展与**逐 `.csproj` 独立版本化**结构，支持在同一仓库持续新增与独立发版更多 Dotrack 官方插件。

目录结构（保持原目录不移动）：
- `.github/workflows/`：CI 与发布工作流（插件 `.nupkg` 推送至 `nuget.org` 并同步附加到 GitHub Releases `dotrack-plugin-mirror-v*`，同时发布 6 平台内置 `dotrack` 压缩包；不制作中继二进制与容器镜像发布流水线）
- `agent.json`、`agent-plugins/`、`.agents/`、`.claude-plugin/`：Agent 无关本地技能插件清单（`agent.json` 为单一事实源）、插件源码（`agent-plugins/dotrack-mirror`）与各端派生市场索引；变更后须通过 `python scripts/agent.py check` 校验
- `docs/`：分阶段 SpecFlow 文档（`intent/`、`plan/`、`task/`、`verification/`）、发布说明（`releases/`）与双语使用手册（`usage/`）
- `protocol/mirror-v1/`：跨语言二进制帧协议规范与 JSON/二进制契约测试夹具（Go 中继与 .NET 插件共用）
- `relays/dotrack-plugin-mirror-relay/`：独立 Go module 中继服务（`github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay`，多平台单二进制 + 多架构 Dockerfile）
- `plugins/`：Dotrack 插件工程集合（首个插件 `plugins/Dotrack.Plugin.Mirror/`，NuGet `PackageId=dotrack-plugin-mirror`，各插件自身 `.csproj` 独立声明 `<VersionPrefix>`，根 `Directory.Build.props` 不定义 `<VersionPrefix>`）
- `tests/`：.NET 单元测试与 Go 中继 + .NET 插件真实跨进程 E2E 集成测试
- `scripts/`：Agent 资产派生与校验引擎（`agent.py`）、多平台中继构建与 SHA-256 生成（`build-relay.sh`）、多插件打包（`pack-plugins.sh`，支持 `--plugin`）、内置插件瘦身与联合裁剪目标生成器（`slim-bundled-plugin.py`：单 TFM `net10.0` + 去 `.pdb` + ILLink 定向裁剪 `BouncyCastle.Cryptography.dll` + 重算 `filesHash` + 联合裁剪 `cotrim.targets` 生成）及 6 平台自包含压缩包构建（`build-bundle.sh`，默认联合裁剪并产出 `dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}`，`--default-relay` 默认为空仅写入 `allowCleartextSecretFallback: true`，提供 `--keep-all-tfms` / `--keep-pdb` / `--no-trim-deps`）
- `Dotrack.Plugins.sln`：多插件根解决方案

## 架构硬约束

- **遵守 Dotrack 平台契约**：
  - 所有插件项目双目标支持 `net8.0;net10.0`，通过 `Dotrack.Sdk`（`0.0.4+`）自动打包，并在各自 `.csproj` 中独立声明 `<VersionPrefix>`（严禁在根 `Directory.Build.props` 重新引入全局 `<VersionPrefix>`），严禁引用宿主内部包（`Dotrack.Core`/`Plugins`/`Host`）；
  - 严禁在 `IDotrackPlugin.Configure` 阶段调用 `BuildServiceProvider()`；
  - 必须通过 `ICommandContext.Streams`（`ICommandStreams`）访问 `stdin` 及原始二进制 `stdout`/`stderr`，禁止硬编码静态 `Console` 导致不可测试；
  - 机密凭据（`device-private-key`、`device-grant-token:*`、`relay-api-token`）严禁明文写入 `config.json` 或插件配置 JSON，统一通过 `ICommandContext.Secrets`（`ISecretStore`）或环境变量管理；
  - 严格遵循 `stdout` 业务输出与 `stderr` 日志/诊断分离，支持 `--output text|json` 与精准退出码传播。
- **禁止硬编码私域基础设施**：
  - 严禁在代码、测试、脚本或文档中硬编码私人中继地址、真实服务器 IP、个人主机名或私有下载镜像域名；中继地址由用户通过 `dotrack config set mirror:relayUrl <url> --base`、`dotrack mirror up -r <url>` 或 `DOTRACK_MIRROR__RELAYURL` 显式配置。
- **跨语言协议一致性**：Go 中继与 .NET 插件必须共享 `protocol/mirror-v1/fixtures/` 夹具并同时在 `go test` 与 `dotnet test` 中通过双向编解码契约测试。
- **Go 中继轻量化与安全**：
  - 最小第三方依赖（仅需 `github.com/coder/websocket`）；
  - 控制帧（`streamId == 0`：心跳、鉴权、取消、配对、撤销、任务控制）严格抢占数据帧，带单流滑动窗口背压防 OOM，单调 `generation` 替换旧连接；
  - 中继 `agents.json` Schema v2 仅存 Ed25519 公钥与指纹（不做 v1/对称 `agentSecret` 兼容），公网模式强制 TLS 或 `trusted-proxy`，仅局域网/本地测试允许显式 `--allow-insecure-http`。
- **发布契约**：
  - 推送标签 `dotrack-plugin-mirror-v*` 触发 `release-mirror-plugin.yml`；
  - `dotrack-plugin-mirror.<ver>.nupkg` 在配置凭据时发布至 `nuget.org`，并同步附加到 GitHub Releases `dotrack-plugin-mirror-v*`（纳入 `checksums.txt` 统一校验）；
  - 6 平台内置 `dotrack` 压缩包（`dotrack-plugin-mirror-<ver>-<rid>.{zip,tar.gz}` 共 6 个归档）与 `dotrack-plugin-mirror.<ver>.nupkg`、`checksums.txt` 一并发布至 GitHub Releases `dotrack-plugin-mirror-v*`；
  - GitHub Actions 流水线不制作 Go 中继二进制与容器镜像资产。

## 本地联调说明（新版本 `Dotrack.Sdk` 未发布至 NuGet.org 前）

```bash
bash ../dotrack/scripts/pack-release.sh --skip-tests --output ./artifacts/dotrack-feed
dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="$(pwd)/artifacts/dotrack-feed"
```

## 文档约定

- 文档中的命令示例统一使用 Bash 语法和 `bash` 代码块；Windows 路径使用正斜线。
- 面向用户的文档同步维护中英双语；严格区分已实现与计划中能力，所有代码与协议变更须同步维护测试与文档。
