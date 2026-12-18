# Intent / 意图：20261218-dotrack-naming-unification

最后修改时间: 2026-12-18 21:35:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- 经过多阶段迭代，`dotrack` 底座仓与 `dotrack-plugins` 插件仓在品牌大小写、NuGet `PackageId`、中继二进制与镜像前缀、脚本与 OBS 路径上存在历史分叉（`DotRack` vs `dotrack`、`dotrack-mirror-plugin` vs `DotRack.Plugin.Mirror`、`mirror-relay` vs `dotrack-mirror-relay`、`SHA256SUMS.txt` vs `checksums.txt`）。
- 本轮按用户已拍板（`<internal-id>` `messageSeq: 193`、`195`、`197`）的双风格规则执行全栈命名统一：
  - **品牌 / .NET 代码与程序集层**：`Dotrack`（小写 `r`），插件代码层 `Dotrack.Plugin.<Name>`；
  - **CLI / 分发包 / 二进制 / Tag / 镜像 / 脚本 / 路径层**：`dotrack`（全小写），插件分发层 `dotrack-plugin-<name>`，伴生服务 `dotrack-plugin-<name>-<service>`。

## Scope / 范围

- **底座仓（`<workspace>/dotrack`）**：
  - 全局更名 `DotRack` → `Dotrack`（`Dotrack.sln`、`Dotrack.{Abstractions,Core,Plugins,Host,Sdk}`、`Dotrack.Samples.MinimalPlugin`、`Dotrack.*.Tests`、`Dotrack.TestPlugins.*`、接口与 MSBuild 属性 `IDotrackPlugin` / `Dotrack*`、Windows 默认安装目录 `%LOCALAPPDATA%\Programs\Dotrack\bin`、脚本/Workflow/文档）；
  - 全量验证并重打本地 `0.0.2` NuGet feed 与 5 平台自包含单文件宿主归档。
- **插件仓（`<workspace>/dotrack-plugins`）**：
  - Go 中继目录与模块整体迁至 `relays/dotrack-plugin-mirror-relay/`（`module github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay`、`cmd/dotrack-plugin-mirror-relay`），5 平台二进制名 `dotrack-plugin-mirror-relay-<ver>-<os>-<arch>` + `checksums.txt`，Tag `dotrack-plugin-mirror-relay-v*`，Docker 镜像与容器内二进制 `dotrack-plugin-mirror-relay`；
  - `.NET` 插件工程与测试更名为 `Dotrack.Plugins.sln`、`plugins/Dotrack.Plugin.Mirror/`、`tests/Dotrack.Plugin.Mirror.{Tests,E2E.Tests}/`；NuGet `PackageId` 与 manifest `id` 统一为 `dotrack-plugin-mirror`，Tag `dotrack-plugin-mirror-v*`，CI 校验文件统一 `checksums.txt`；
  - 引导脚本更名为 `scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}`，内置默认中继 `https://relay.example.com` 与 `%LOCALAPPDATA%\Programs\Dotrack\bin`；
  - 保持简洁运行时契约不变：`dotrack mirror` 子命令、`mirror:*` 配置键、`dotrack.mirror` SecretStore 作用域、`dotrack-mirror-v1:*` 协议域前缀与 `X-Mirror-*` HTTP 头。
- **线上 Orbit、OBS 与 Obsidian**：
  - Orbit 新增/切换自定义域名 `relay.example.com` 并上线最新 `dotrack-plugin-mirror-relay` 镜像；
  - 刷新华为云 OBS 产物路径至 `releases/dotrack/plugins/dotrack-plugin-mirror/0.1.0/` 与 `releases/dotrack/scripts/dotrack-plugin-mirror-*.{bat,sh}`（清理旧名对象）并重签 7 天下载链接；
  - 整理 Obsidian 文档至 `<docs-archive>/dotrack/dotrack-plugin-mirror/`（保留 `dotrack/README.md` 总览）。

## Acceptance criteria / 验收标准

- A01：`dotrack` 底座仓零 `DotRack` 代码/路径残留（Windows NTFS 两步 `git mv` 保障 Git 索引大小写精确），全量构建测试通过并产出全新 `Dotrack.*.0.0.2.nupkg` feed 与 5 平台单文件归档。
- A02：`relays/dotrack-plugin-mirror-relay/` 独立 Go module 零新增外部依赖，`go vet` + Docker `go test -race` 6/6 全绿，`scripts/build-relay.sh` 产出 5 平台 `dotrack-plugin-mirror-relay-*` + `checksums.txt` 5/5 校验通过，3 份 GitHub Workflow 语法合法且使用新 Tag/校验文件名。
- A03：`Dotrack.Plugins.sln` 双目标（`net8.0`/`net10.0`）0 Warning/0 Error，单测 122/122 × 2 与真实跨进程 E2E 17/17 × 2 全绿，`scripts/pack-plugins.sh` 产出 `dotrack-plugin-mirror.0.1.0.nupkg`；引导脚本名、默认域名与语法全检通过。
- A04：Orbit `https://relay.example.com/healthz` 返回 `200 OK`；OBS 新命名对象全量上传、旧名对象清理、7 天链接 HTTPS 200 + SHA-256 核验通过；Obsidian 文档更新到位。

## Workload and decomposition / 工作量与拆分

- `T01`（主责 Lead）：`dotrack` 底座仓全局 `DotRack` → `Dotrack` 更名、全量测试与重打 `0.0.2` feed 及 5 平台宿主归档；
- `T02`（`Go中继开发`，与 `T01` 并行）：`relays/dotrack-plugin-mirror-relay/` 迁移更名、`scripts/build-relay.sh`、`Dockerfile*`、`.github/workflows/*.yml` 与 `go test -race`；
- `T03`（`插件开发`，依赖 `T01` 的新 `Dotrack.Sdk 0.0.2` feed）：`Dotrack.Plugins.sln`、`plugins/Dotrack.Plugin.Mirror/`、`tests/Dotrack.Plugin.Mirror.*`、`scripts/pack-plugins.sh`、`scripts/dotrack-plugin-mirror-*.{bat,sh}`、`protocol/mirror-v1/SPEC.md` §8 及文档更新；
- `T04`（主责 Lead，依赖 `T02`、`T03`）：全量跨进程 E2E、Orbit `relay.example.com` 路由与部署、OBS 刷新、Obsidian 整理与验收报告。

## Questions and decisions / 未决问题与决定

- 用户已于 `<internal-id>` `messageSeq: 193`、`195`、`197` 全部确认：
  - `dotrack` 底座仓同步执行 `DotRack` → `Dotrack` 全局更名；
  - 插件代码层 `Dotrack.Plugin.<Name>`，包与分发层 `dotrack-plugin-<name>`；
  - 中继目录、Go module、二进制、Tag 与镜像统一为 `dotrack-plugin-mirror-relay`；
  - 引导脚本、OBS 与 Obsidian 路径统一为 `dotrack-plugin-mirror-...`；
  - 线上 Orbit 域名统一为 `relay.example.com`。

## Risks and review / 风险与审查记录

- **Windows NTFS 大小写陷阱**：仅修改大小写的重命名必须经两步 `git mv`（`A -> A.__tmp__ -> B`），并在完成后用 `git ls-files` 核验零 `DotRack` 路径残留，确保 Linux CI 不发生路径找不到错误。
- **外部 NuGet 依赖**：在 `Dotrack.Sdk 0.0.2` 推送至 `nuget.org` 前，通过本地 `artifacts/dotrack-feed` 完成双仓联调与全量 E2E 验证。
