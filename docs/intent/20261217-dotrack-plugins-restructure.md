# Intent / 意图：dotrack-plugins-restructure

最后修改时间: 2026-12-17 18:26:00

## Review status / 审查状态

Accepted

## Goal / 目标

遵循用户补充要求（消息 `#93`–`#94`：**目录无需移动**、**NuGet SDK 包与可执行文件同时分发**），将当前仓库正式收敛为多官方插件仓库 **`dotrack-plugins`** 契约，并将首个插件 `mirror` 的 NuGet 包标识更名为 **`dotrack-mirror-plugin`**，同步补齐分渠道发布的 GitHub Actions CI/Release 流水线（插件 `.nupkg` 仅发布至 `nuget.org`，原生中继二进制仅发布至 GitHub Releases），作为第 2 步「一行安装与配置」的前置基线完成。

## Scenarios and boundaries / 场景与边界

- **纳入范围**：
  - **保持现有多插件平级目录不移动**：保留 `plugins/DotRack.Plugin.Mirror/`、`relays/mirror-relay/`、`protocol/mirror-v1/`、`tests/DotRack.Plugin.Mirror.Tests/`、`tests/DotRack.Plugin.Mirror.E2E.Tests/` 原目录路径（不破坏 Orbit 构建上下文与历史路径），后续新增官方插件继续平级扩展；仅将根解决方案更名为 `DotRack.Plugins.sln`。
  - **插件 NuGet 包更名**：`plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj` 设置 `<PackageId>dotrack-mirror-plugin</PackageId>`、`<AssemblyName>DotRack.Plugin.Mirror</AssemblyName>`、`<RepositoryUrl>https://github.com/leoninew/dotrack-plugins</RepositoryUrl>`，并打包 `plugins/DotRack.Plugin.Mirror/README.md`；保持 C# 命名空间与顶层命令 `dotrack mirror` 不变。
  - **中继 Go module 与 GitHub Releases 组件级 Tag 解耦**：
    - `relays/mirror-relay/go.mod` 模块路径更名为 `github.com/leoninew/dotrack-plugins/relays/mirror-relay`；
    - `MirrorProtocolConstants.DefaultRelayRepo` 更名为 `"leoninew/dotrack-plugins"`，新增 `DefaultRelayTagPrefix = "mirror-relay-v"`，默认中继下载基址改为 `https://github.com/leoninew/dotrack-plugins/releases/download/mirror-relay-v<version>`（URL 安全且不与其他插件二进制冲突）。
  - **构建脚本与 GitHub Actions 流水线**：
    - 更新 `scripts/pack-plugins.sh`（指向 `DotRack.Plugins.sln`，自动扫描 `plugins/*/*.csproj`，支持 `--plugin <name>`）；
    - 新增 `.github/workflows/ci.yml`（Go `vet` + `-race`、.NET 双目标单测与跨进程 E2E）、`.github/workflows/release-mirror-plugin.yml`（`dotrack-mirror-plugin-v*` → 仅推 `nuget.org`，不放 GitHub Release）、`.github/workflows/release-mirror-relay.yml`（`mirror-relay-v*` → 仅上传 5 平台二进制 + `checksums.txt` 至 GitHub Release）。
  - 更新 `AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md`，确保全量 Go / .NET 双目标单测、真实跨进程 E2E 与打包全绿。
- **明确不做（Non-Goals）**：
  - 不移动现有 `plugins/`、`relays/`、`protocol/`、`tests/` 目录及本地工作目录；
  - 不变更 `mirror-v1` 线缆协议字节格式与既有运行时行为；
  - 不在本前置阶段实现 `dotrack` 单文件安装器或 `mirror setup` 一行配置（留至第 2 步 `20261217-one-line-onboarding`）；
  - 不擅自执行 `git commit`/`git push` 或变更线上 Orbit 配置。

## Acceptance criteria / 验收标准

- **R01（根解决方案与不移目录约束）**：保留原有 `plugins/DotRack.Plugin.Mirror/`、`relays/mirror-relay/`、`protocol/mirror-v1/`、`tests/` 目录路径零移动，根解决方案切换为 `DotRack.Plugins.sln`。
- **R02（`dotrack-mirror-plugin` 包与中继下载契约）**：`scripts/pack-plugins.sh` 产出 `dotrack-mirror-plugin.0.1.0.nupkg`（内含 `dotrack-plugin.json` ID 为 `dotrack-mirror-plugin` 与 `README.md`）；`MirrorProtocolConstants.DefaultRelayRepo == "leoninew/dotrack-plugins"`、`RelayBinaryManager` 默认解析 `https://github.com/leoninew/dotrack-plugins/releases/download/mirror-relay-v<version>`；真实 `DotRack.Host` 安装 `dotrack-mirror-plugin` 后 `doctor` 健康且全部功能正常。
- **R03（Go 中继与流水线）**：`relays/mirror-relay/go.mod` 模块路径已更新为 `github.com/leoninew/dotrack-plugins/relays/mirror-relay` 且仍仅依赖 `github.com/coder/websocket v1.8.15`；Go 本机与 Docker `golang:1.25` `-race` 6/6 包 PASS；`scripts/build-relay.sh` 5 平台校验和 5/5 OK；`.github/workflows/{ci,release-mirror-plugin,release-mirror-relay}.yml` 职责严格分流且 YAML 语法有效。
- **R04（全量门禁与文档同步）**：`dotnet build DotRack.Plugins.sln -c Release` 0 警告 0 错误，`dotnet test DotRack.Plugins.sln -c Release --no-build` 双目标（`net8.0` & `net10.0`）单测 94/94 × 2 与跨进程 E2E 12/12 × 2 全部 PASS；静态红线 0 命中；`AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md` 同步更新并输出验收报告 `docs/verification/20261217-dotrack-plugins-restructure.md`。
