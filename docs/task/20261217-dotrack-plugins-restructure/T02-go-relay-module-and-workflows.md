# Task / 任务：T02 - go-relay-module-and-workflows

最后修改时间: 2026-12-17 18:26:00

## Review status / 审查状态

Accepted

## Goal / 目标

在保持 `relays/mirror-relay/` 目录不移动的前提下，将 Go module 路径更名为 `github.com/leoninew/dotrack-plugins/relays/mirror-relay`，并新增 `dotrack-plugins` 分渠道发布的 GitHub Actions 流水线（`ci.yml`、`release-mirror-plugin.yml`、`release-mirror-relay.yml`）。

## Scope & writable boundaries / 范围与可写边界

- 执行者：`Go中继开发（<internal-id>）`
- **严格可写边界**：仅写 `relays/mirror-relay/**`、`.github/workflows/**` 及本任务文档。严禁触碰 `plugins/**`、`tests/**`、`scripts/pack-plugins.sh`。

## Key requirements / 实施要点

1. **Go 中继模块更名（零新增外部依赖，目录不动）**：
   - `relays/mirror-relay/go.mod`：`module github.com/leoninew/dotrack-plugins/relays/mirror-relay`（外部依赖仍仅 `github.com/coder/websocket v1.8.15`）；
   - 同步替换 `relays/mirror-relay/**/*.go` 中全部旧 import 路径 `github.com/leoninew/dotrack-mirror/relays/mirror-relay`；
   - 核对 `relays/mirror-relay/Dockerfile` 与 `Dockerfile.cn` 无旧仓库硬编码。
2. **`.github/workflows/`（三份独立工作流）**：
   - `ci.yml`：在 `push`/`pull_request`（`main`/`develop`）与 `workflow_dispatch` 上运行：
     - Go job（`ubuntu-latest`）：`cd relays/mirror-relay && go vet ./... && go test -race -count=1 ./...`；
     - .NET + E2E job（`ubuntu-latest` / `windows-latest` / `macos-latest`）：安装 .NET 8/10 + Go 1.24+ + Python 3，构建并运行 `DotRack.Plugins.sln` 单元与跨进程 E2E 测试（支持可选 `vars.DOTRACK_SDK_FEED` 附加源），并调用 `scripts/pack-plugins.sh --skip-tests` 验证零警告打包；
   - `release-mirror-plugin.yml`：监听 tag `dotrack-mirror-plugin-v*` 与 `workflow_dispatch`（含 `version`/`publish_nuget`），打包 `dotrack-mirror-plugin.<ver>.nupkg` 并**仅推送 `nuget.org`**（复用 `NuGet/login@v1` OIDC `vars.NUGET_USER` 或 `secrets.NUGET_API_KEY`），上传 Actions artifact，**绝不把 `.nupkg` 放进 GitHub Release**；
   - `release-mirror-relay.yml`：监听 tag `mirror-relay-v*` 与 `workflow_dispatch`（含 `version`），先运行 Go `go vet` + `go test -race`，再调用 `bash scripts/build-relay.sh --version <ver> --output ./artifacts/relay-dist`，仅将 5 平台 `mirror-relay-*` 二进制与 `checksums.txt` 上传至 GitHub Release `mirror-relay-v<ver>`。

## Acceptance checks / 验收标准

- `cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` 6/6 PASS；
- Docker `golang:1.25` `go test -race -count=1 ./...` 6/6 PASS（0 race）；
- `bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist` 5 平台 `checksums.txt` 5/5 OK；
- 3 份 workflow YAML 语法校验通过，`.nupkg` 绝不进入 GitHub Release。

## Execution & delivery log / 接收与交付记录

- **2026-12-17 18:27（接收）**：`Go中继开发（<internal-id>）` 接收任务 `T22`（分配编号 `R-T02-1`），基线 `develop @ 8bd5454 + DotRack.Plugins.sln`，开始更新 `relays/mirror-relay/**` 模块路径并编写 `.github/workflows/{ci,release-mirror-plugin,release-mirror-relay}.yml`。
- **2026-12-17 18:29（交付）**：已完成全部改动与验证（严格隔离于 `relays/mirror-relay/**`、`.github/workflows/**` 与本任务文档，保持原目录零移动，零新增外部依赖）：
  1. **Go 中继模块路径迁移**：
     - `relays/mirror-relay/go.mod` 更新为 `module github.com/leoninew/dotrack-plugins/relays/mirror-relay`（仍仅依赖 `github.com/coder/websocket v1.8.15`）；
     - 同步替换 `relays/mirror-relay/**/*.go` 全部 19 处内部 import 路径，保留协议线缆前缀 `dotrack-mirror-v1:*` 与夹具相对路径不变；
     - 核查 `relays/mirror-relay/Dockerfile` 与 `Dockerfile.cn` 无旧仓库名硬编码。
  2. **新增 3 份分渠道 GitHub Actions 流水线**：
     - `.github/workflows/ci.yml`：Go `vet` + `-race`（`ubuntu-latest`）与 .NET 8/10 + Go + Python 3 跨平台（`ubuntu-latest` / `windows-latest` / `macos-latest`）构建 `DotRack.Plugins.sln`、全量单测与跨进程 E2E 及 `scripts/pack-plugins.sh --skip-tests` 校验（支持可选 `vars.DOTRACK_SDK_FEED`）；
     - `.github/workflows/release-mirror-plugin.yml`：监听 `dotrack-mirror-plugin-v*` 与 `workflow_dispatch`（`version`/`publish_nuget`），打包 `dotrack-mirror-plugin.<ver>.nupkg` 并**仅推送 `nuget.org`**（`NuGet/login@v1` OIDC `vars.NUGET_USER` 或 `secrets.NUGET_API_KEY`，仅授予 `contents: read` + `id-token: write`），同步归档 Actions artifact，绝不附加至 GitHub Release；
     - `.github/workflows/release-mirror-relay.yml`：监听 `mirror-relay-v*` 与 `workflow_dispatch`（`version`/`create_release`），运行 Go `vet` + `-race` 后执行 `bash scripts/build-relay.sh`，校验仅存在 5 平台中继二进制与 `checksums.txt`（断言 0 个 `.nupkg`）并上传至 GitHub Release `mirror-relay-v<ver>`。
  3. **验收检查结果**：
     - Windows：`cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` → **6/6 包 PASS**；
     - Docker `golang:1.25`：`go vet ./... && go test -race -count=1 ./...` → **6/6 包 PASS（0 race）**；
     - Git Bash：`scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist` → **5 平台产物与 `checksums.txt` 5/5 OK**；
     - YAML 语法校验（`PyYAML` `yaml.safe_load`）：3/3 份 workflow 全部通过；
     - 静态检索：`relays/mirror-relay/` 中 `github.com/leoninew/dotrack-mirror` 0 命中。
