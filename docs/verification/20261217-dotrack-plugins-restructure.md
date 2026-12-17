# Verification / 验证：dotrack-plugins-restructure

最后修改时间: 2026-12-17 18:36:00

## Review status / 审查状态

Accepted

## Scope and baseline / 验证范围与基线

- 意图文档：`docs/intent/20261217-dotrack-plugins-restructure.md`（状态：`Accepted`，遵循消息 `#93`–`#94`：目录保持原位不移动、NuGet SDK 包与可执行文件分渠道同时分发）。
- 总计划文档：`docs/plan/20261217-dotrack-plugins-restructure.md`（方案修订：`rev-2`，状态：`Accepted`）。
- 子任务交付：`T01`–`T04` 全部完成并通过主责真实 diff 审查与独立复测（频道 `<internal-id>` 任务 `T21`–`T24` 全部 `done`）。
- 验证基线：`develop @ 8bd5454` + 阶段重构改动；本机工具链 `.NET SDK 8.0.428` / `10.0.405`、`Go 1.25.12`、`Python 3.13.11`、Docker `golang:1.25`、本地 `DotRack 0.0.2` feed（`./artifacts/dotrack-feed`）。

## Acceptance verification / 验收核对（R01–R04）

| 验收编号 | 验收要求摘要 | 核对结果 | 实测证据 |
| --- | --- | --- | --- |
| **R01** | 保持原有目录路径零移动，根解决方案切换为 `DotRack.Plugins.sln` | **PASS** | `plugins/DotRack.Plugin.Mirror/`、`relays/mirror-relay/`、`protocol/mirror-v1/`、`tests/` 全部保留原目录零移动，`DotRack.Mirror.sln` 已通过 `git mv` 切换为 `DotRack.Plugins.sln` |
| **R02** | `dotrack-mirror-plugin` 包标识、包内 `README.md`、默认仓库 `leoninew/dotrack-plugins` 与 `mirror-relay-v` Tag 前缀 | **PASS** | `scripts/pack-plugins.sh` 无警告产出 `dotrack-mirror-plugin.0.1.0.nupkg`（SHA-256 `a74be6ee8cae11e9a62895884c2a4c38e340266f886bc5e8bca32ebe31fcfa22`），解包核验 `.nuspec` `<id>dotrack-mirror-plugin</id>`、`README.md` 与 `dotrack-plugin.json` `id == "dotrack-mirror-plugin"`；`RelayBinaryManagerTests`、`ProtocolFixtureContractTests` 与 `MirrorEndToEndTests`（`dotrack plugin info dotrack-mirror-plugin` + `doctor` 健康）双目标全绿 |
| **R03** | Go 中继模块更名 `github.com/leoninew/dotrack-plugins/relays/mirror-relay` 与 3 份分渠道 GitHub Actions 流水线 | **PASS** | `go.mod` 仍仅依赖 `github.com/coder/websocket v1.8.15`；Go 本机 6/6 PASS、Docker `golang:1.25` `-race` 6/6 PASS（含跨语言 `frames.json` `defaultRelayRepo` 一致性核验）；`scripts/build-relay.sh` 5/5 OK；`.github/workflows/{ci,release-mirror-plugin,release-mirror-relay}.yml` PyYAML 3/3 校验通过且严格保证 `.nupkg` 仅推 `nuget.org`、中继二进制仅发 GitHub Release `mirror-relay-v*` |
| **R04** | 全量双目标门禁、静态红线扫描与文档同步 | **PASS** | `dotnet build DotRack.Plugins.sln -c Release` 0 Warning 0 Error；`DotRack.Plugin.Mirror.Tests` `net8.0` & `net10.0` 95/95 × 2 PASS；`DotRack.Plugin.Mirror.E2E.Tests` `net8.0` & `net10.0` 12/12 × 2 PASS；`AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md`、`protocol/mirror-v1/SPEC.md` 同步更新；静态红线 0 命中，`git diff --check` 0 错误 |

## Command execution log / 实际执行命令与结果

1. **Go 静态检查与单元测试（本机 + Docker `-race`）**：
   ```bash
   (cd relays/mirror-relay && go vet ./... && go test -count=1 ./...)
   docker run --rm -v "<workspace>/dotrack-mirror:/work" -w /work/relays/mirror-relay golang:1.25 go test -race -count=1 ./...
   ```
   结果：**PASS**（6/6 包本机与 Linux `-race` 全绿，0 data race）。
2. **5 平台中继构建与校验和自检**：
   ```bash
   bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist
   ```
   结果：**PASS**（5 平台二进制 + `checksums.txt` 5/5 OK）。
3. **.NET 双目标构建、全量单测与跨进程 E2E**：
   ```bash
   dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"
   dotnet test DotRack.Plugins.sln -c Release --no-build --verbosity normal
   ```
   结果：**PASS**（`0 Warning(s), 0 Error(s)`；单元测试 `net8.0` **95/95** & `net10.0` **95/95**；跨进程 E2E `net8.0` **12/12** & `net10.0` **12/12**）。
4. **插件打包与流水线/静态门禁**：
   ```bash
   bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed
   ```
   结果：**PASS**，产出 `artifacts/packages/dotrack-mirror-plugin.0.1.0.nupkg`（SHA-256 `a74be6ee8cae11e9a62895884c2a4c38e340266f886bc5e8bca32ebe31fcfa22`），3 份 `.github/workflows/*.yml` YAML 校验通过，`plugins/` 静态红线 0 命中，`git diff --check` 0 错误。

## Risks and environment notes / 风险与环境说明

- GitHub Actions 流水线需待 `leoninew/dotrack` 将 `v0.0.2`（含 `DotRack.Sdk 0.0.2` 与 `DotRack.Host 0.0.2`）发布至 `nuget.org` 后即可零配置运行（此前可通过仓库变量 `DOTRACK_SDK_FEED` 指定临时源）。
- 未擅自执行 `git commit`/`git push`，待第 2 步 `20261217-one-line-onboarding` 全部验收完成后一并由用户授权提交。
