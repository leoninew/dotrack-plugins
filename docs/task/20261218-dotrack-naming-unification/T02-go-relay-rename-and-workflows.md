# Task / 子任务 T02：go-relay-rename-and-workflows

最后修改时间: 2026-12-18 21:39:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261218-dotrack-naming-unification.md`、`docs/plan/20261218-dotrack-naming-unification.md`、`T02`、`rev1`
- 交付与验收：Go 中继目录/模块/二进制/容器/Workflow 全面统一至 `dotrack-plugin-mirror-relay` 与 `dotrack-plugin-mirror`（`A02`）
- 工作范围与直接依赖：
  - 仅允许修改 `relays/**`（`git mv relays/mirror-relay relays/dotrack-plugin-mirror-relay`）、`scripts/build-relay.sh`、`.github/workflows/*.yml` 与本任务文档；
  - 严禁触碰 `plugins/`、`tests/`、`DotRack.Plugins.sln`、`scripts/pack-plugins.sh` 或引导脚本；
  - `go.mod` 零新增第三方依赖（仍仅 `github.com/coder/websocket`）。
- 技术方案与检查：
  1. `git mv relays/mirror-relay relays/dotrack-plugin-mirror-relay` 及 `git mv relays/dotrack-plugin-mirror-relay/cmd/mirror-relay relays/dotrack-plugin-mirror-relay/cmd/dotrack-plugin-mirror-relay`；
  2. 更新 `go.mod` 为 `module github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay` 与全部 `.go` 内部 import 路径；CLI usage/version 显示名更新为 `dotrack-plugin-mirror-relay`；
  3. 更新 `Dockerfile`、`Dockerfile.cn`：构建 `./cmd/dotrack-plugin-mirror-relay`、容器内二进制与 `ENTRYPOINT` 改为 `/usr/local/bin/dotrack-plugin-mirror-relay`；
  4. 更新 `scripts/build-relay.sh`：构建目录 `relays/dotrack-plugin-mirror-relay`、入口 `./cmd/dotrack-plugin-mirror-relay`、5 平台产物名 `dotrack-plugin-mirror-relay-<ver>-{linux-amd64,linux-arm64,windows-amd64.exe,darwin-arm64,darwin-amd64}` + `checksums.txt`；
  5. 更新 3 份 GitHub Workflow：
     - `.github/workflows/ci.yml`：Go 路径改为 `relays/dotrack-plugin-mirror-relay`、`.NET` 方案与包名同步为 `Dotrack.Plugins.sln`、`Dotrack.Host`、`Dotrack.Sdk`、`dotrack-plugin-mirror`；
     - `.github/workflows/release-mirror-plugin.yml`：监听 Tag `dotrack-plugin-mirror-v*`，构建 `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj`，打包并仅推 `dotrack-plugin-mirror.<ver>.nupkg` 至 `nuget.org`，校验文件统一命名为 **`checksums.txt`**（替代 `SHA256SUMS.txt`），同步更新 `Dotrack.Plugins.sln` / `Dotrack.Host` / `Dotrack.Sdk`；
     - `.github/workflows/release-mirror-relay.yml`：监听 Tag `dotrack-plugin-mirror-relay-v*`，工作目录 `relays/dotrack-plugin-mirror-relay`，校验并上传 5 平台 `dotrack-plugin-mirror-relay-<ver>-*` + `checksums.txt` 至 GitHub Release；
  6. 验证：`go vet ./...` + Windows `go test -count=1 ./...` + Docker `golang:1.25` `go test -race -count=1 ./...` 6/6 全绿、`scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist` 5/5 OK、3 份 YAML `yaml.safe_load` 校验通过。

## Handoff and reception / 交接与接收

- 分配与授权：`N-T02-1`，派发给 `Go中继开发`（`<internal-id>`），依据 `<internal-id>` `messageSeq: 197`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（分支 `develop`，基线 `71cf23d`）
- 回报位置与渠道：回写本文件并在 Conflua 频道 `<internal-id>` 回报 `@产品`
- 接收记录：2026-12-18 21:35，`Go中继开发（<internal-id>）` 接收 `N-T02-1`（频道任务 `T41`），基线 `develop @ 71cf23d`，开始执行 `relays/mirror-relay` → `relays/dotrack-plugin-mirror-relay` 迁移、`Dockerfile*`/`scripts/build-relay.sh` 更新与 3 份 GitHub Actions workflow 同步。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部迁移、脚本与 Workflow 同步及全量跨平台验证，无阻塞，待产品验收。
- 交付：
  - **目录与 Go module 迁移**：通过 `git mv` 将 `relays/mirror-relay` 迁至 `relays/dotrack-plugin-mirror-relay`，将 `cmd/mirror-relay` 迁至 `cmd/dotrack-plugin-mirror-relay`；`go.mod` 更新为 `module github.com/leoninew/dotrack-plugins/relays/dotrack-plugin-mirror-relay`（零新增外部依赖，仍仅 `github.com/coder/websocket v1.8.15`），同步更新全部 20 个 `.go` 内部 import 路径（0 处残留 `relays/mirror-relay`）；
  - **CLI 与日志展示名统一**：`cmd/dotrack-plugin-mirror-relay/main.go`（及 `main_test.go`）、`internal/config/config.go`、`internal/server/server.go`、`internal/pairing/handlers.go` 展示名统一为 `dotrack-plugin-mirror-relay` 与 `Dotrack CLI`（保留全部子命令、flags、协议常量/错误码与 `MIRROR_RELAY_*` 环境变量不变；启动日志 `dotrack-plugin-mirror-relay listening` 同时兼容 `mirror-relay listening` 子串匹配）；
  - **Dockerfile 与 5 平台打包脚本**：`relays/dotrack-plugin-mirror-relay/Dockerfile`、`Dockerfile.cn` 改为构建 `./cmd/dotrack-plugin-mirror-relay`、二进制与 `ENTRYPOINT` 为 `/usr/local/bin/dotrack-plugin-mirror-relay`、运行目录 `/var/lib/dotrack-plugin-mirror-relay`；`scripts/build-relay.sh` 改为产出 `dotrack-plugin-mirror-relay-<ver>-{linux-amd64,linux-arm64,windows-amd64.exe,darwin-arm64,darwin-amd64}` 与 `checksums.txt`；
  - **3 份 GitHub Actions Workflow 同步**：
    - `.github/workflows/ci.yml`：同步 `relays/dotrack-plugin-mirror-relay`、`Dotrack.Plugins.sln`、`Dotrack.Host`、`Dotrack.Sdk`、`Dotrack Plugins CI`；
    - `.github/workflows/release-mirror-plugin.yml`：Tag 改为 `dotrack-plugin-mirror-v*`，打包 `plugins/Dotrack.Plugin.Mirror/Dotrack.Plugin.Mirror.csproj` 产出 `dotrack-plugin-mirror.<ver>.nupkg` 并仅推 `nuget.org`，校验文件统一为 `checksums.txt`（替代 `SHA256SUMS.txt`），同步 `Dotrack.Plugins.sln`/`Dotrack.Host`/`Dotrack.Sdk`；
    - `.github/workflows/release-mirror-relay.yml`：Tag 改为 `dotrack-plugin-mirror-relay-v*`，工作目录 `relays/dotrack-plugin-mirror-relay`，校验并仅上传 5 平台 `dotrack-plugin-mirror-relay-<ver>-*` + `checksums.txt` 至 GitHub Release。
- 版本和证据：
  - 工作区 `<workspace>/dotrack-plugins`（基线 `develop @ 71cf23d`，严格隔离在 `relays/**`、`scripts/build-relay.sh`、`.github/workflows/*.yml` 与本任务文档，未提交）；
  - 范围残留扫描：`relays/mirror-relay`、`DotRack`、`dotrack-mirror-plugin`、`SHA256SUMS.txt` 均为 0 处残留。
- 检查和验收：
  - Windows `cd relays/dotrack-plugin-mirror-relay && go vet ./...` -> PASS（0 警告）；
  - Windows `go test -count=1 ./...` -> 6/6 包全部 PASS；
  - Docker `golang:1.25` `go vet ./... && go test -race -count=1 ./...` -> 6/6 包全部 PASS（0 data race）；
  - Git Bash `scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist` -> 5 平台二进制 + `checksums.txt` 生成且 `sha256sum -c checksums.txt` 5/5 OK；实测 `dotrack-plugin-mirror-relay-0.1.0-windows-amd64.exe version` 输出 `dotrack-plugin-mirror-relay 0.1.0 (...)`；
  - `uv run --with pyyaml python -c "yaml.safe_load(...)"` 校验 3 份 `.github/workflows/*.yml` 全部 PASS。
- 风险与未完成项：无
