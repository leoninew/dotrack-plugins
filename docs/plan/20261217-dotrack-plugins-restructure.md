# Plan / 计划：dotrack-plugins-restructure

最后修改时间: 2026-12-17 18:36:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：`docs/intent/20261217-dotrack-plugins-restructure.md`（状态：`Accepted`，依据频道 `<internal-id>` 消息 `#93`–`#94` 授权：**目录无需移动**、作为第 2 步 `20261217-one-line-onboarding` 的前置阶段优先完成）。
- 验收标准覆盖：`R01`、`R02`、`R03`、`R04`。
- 基线提交：`develop @ 8bd5454`（远程已指向 `leoninew/dotrack-plugins.git`）。

## Technical decisions / 技术设计与决策

1. **保持原平级多插件目录零移动 + `DotRack.Plugins.sln`**：
   - `DotRack.Mirror.sln` → `DotRack.Plugins.sln`；
   - 保持 `plugins/DotRack.Plugin.Mirror/`、`relays/mirror-relay/`、`protocol/mirror-v1/`、`tests/DotRack.Plugin.Mirror.Tests/`、`tests/DotRack.Plugin.Mirror.E2E.Tests/` 不移动（后续新增官方插件平级新增于 `plugins/`、`tests/` 等目录，Orbit `working_dir=relays/mirror-relay` 保持零破坏）。
2. **`dotrack-mirror-plugin` NuGet 包标识与中继 Tag 规范**：
   - `plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj`：`<PackageId>dotrack-mirror-plugin</PackageId>`、`<AssemblyName>DotRack.Plugin.Mirror</AssemblyName>`、`<PackageReadmeFile>README.md</PackageReadmeFile>`（新增 `plugins/DotRack.Plugin.Mirror/README.md` 打包入包根）、`<RepositoryUrl>https://github.com/leoninew/dotrack-plugins</RepositoryUrl>`；
   - `MirrorProtocolConstants`：`DefaultRelayRepo = "leoninew/dotrack-plugins"`、`DefaultRelayTagPrefix = "mirror-relay-v"`；
   - `RelayBinaryManager.ResolveDownloadBaseUrl` 默认生成 `https://github.com/{effectiveRepo}/releases/download/{DefaultRelayTagPrefix}{normalizedVersion}`（`baseUrlOverride` 逻辑不变）。
3. **Go 中继与 GitHub Actions 分渠道流水线**：
   - `relays/mirror-relay/go.mod`：`module github.com/leoninew/dotrack-plugins/relays/mirror-relay`，同步替换所有内部 Go `import` 路径（夹具相对路径 `../../../../protocol/mirror-v1/fixtures` 保持不变）；
   - `.github/workflows/ci.yml`：Go `vet` + `-race`（`relays/mirror-relay`）+ .NET 8/10 双目标构建、单测、跨进程 E2E 与打包验证（支持可选仓库变量 `DOTRACK_SDK_FEED`）；
   - `.github/workflows/release-mirror-plugin.yml`：监听 `dotrack-mirror-plugin-v*`（及 `workflow_dispatch`），构建打包 `dotrack-mirror-plugin.<version>.nupkg` 并**仅推送至 `nuget.org`**（`NuGet/login@v1` OIDC `vars.NUGET_USER` 或 `secrets.NUGET_API_KEY`），绝不附加到 GitHub Release；
   - `.github/workflows/release-mirror-relay.yml`：监听 `mirror-relay-v*`（及 `workflow_dispatch`），运行 Go `vet` + `-race` 后调用 `scripts/build-relay.sh` 构建 5 平台中继二进制与 `checksums.txt`，仅上传至 GitHub Release `mirror-relay-v<version>`。

## Implementation steps / 实施步骤

1. **`T01`（已完成）**：将 `DotRack.Mirror.sln` 更名为 `DotRack.Plugins.sln`，保留原有目录零移动。
2. **`T02` 与 `T03` 并行**：
   - `T02`（`Go中继开发`）：更新 `relays/mirror-relay/` 模块路径与内部导入、新建 `.github/workflows/{ci,release-mirror-plugin,release-mirror-relay}.yml`，完成 Go 本机 + Docker `-race` + 5 平台构建自验。
   - `T03`（`插件开发`）：更新 `plugins/DotRack.Plugin.Mirror/DotRack.Plugin.Mirror.csproj`（`dotrack-mirror-plugin` + `README.md`）、`MirrorProtocolConstants`、`RelayBinaryManager`、`tests/DotRack.Plugin.Mirror.Tests/**`、`tests/DotRack.Plugin.Mirror.E2E.Tests/**`（`DotRack.Plugins.sln` / `dotrack-mirror-plugin`）及 `scripts/pack-plugins.sh`，完成双目标单测与打包自验。
3. **`T04`（主责收口）**：更新 `AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md`，独立运行全量 Go + Docker `-race` + .NET 双目标单测与跨进程 E2E + 打包 + 红线检查，出具 `docs/verification/20261217-dotrack-plugins-restructure.md`。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-2`（依据消息 `#94` 保持原目录零移动）、`<workspace>/dotrack-mirror`、主责 `产品（<internal-id>）`（频道 `<internal-id>`）。

| ID | 频道任务 | 执行状态 | 执行者 | 可写边界与验收归属 |
| --- | --- | --- | --- | --- |
| T01 | `T21` | accepted | 产品（Lead） | `DotRack.Plugins.sln` 更名，原目录零移动（`R01`） |
| T02 | `T22` | accepted | Go中继开发（`<internal-id>`） | `relays/mirror-relay/**`、`.github/workflows/**`（`R03`） |
| T03 | `T23` | accepted | 插件开发（`<internal-id>`） | `plugins/DotRack.Plugin.Mirror/**`、`tests/**`、`scripts/pack-plugins.sh`（`R02`） |
| T04 | `T24` | accepted | 产品（Lead） | `AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md`、`docs/verification/20261217-dotrack-plugins-restructure.md`（`R04`） |

## Checks and review / 检查与审查记录

- Go：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` + Docker `golang:1.25` `go test -race -count=1 ./...`；
- .NET：`dotnet build DotRack.Plugins.sln -c Release`（0 警告）、`dotnet test DotRack.Plugins.sln -c Release --no-build`（双目标单测 94/94 × 2 + 跨进程 E2E 12/12 × 2）；
- 打包：`scripts/build-relay.sh`（5/5 OK）、`scripts/pack-plugins.sh`（产出 `dotrack-mirror-plugin.0.1.0.nupkg`）；
- 静态红线与 `git diff --check`。
