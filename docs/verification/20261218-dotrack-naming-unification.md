# Verification / 验证：20261218-dotrack-naming-unification

最后修改时间: 2026-12-18 21:52:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- **意图与计划对齐**：严格按 [docs/intent/20261218-dotrack-naming-unification.md](../intent/20261218-dotrack-naming-unification.md) 与 [docs/plan/20261218-dotrack-naming-unification.md](../plan/20261218-dotrack-naming-unification.md)（`rev1`）完成 `<workspace>/dotrack`、`<workspace>/dotrack-plugins`、Orbit 线上中继、华为云 OBS 懒人包与 Obsidian 文档的全栈命名统一（`Dotrack` / `Dotrack.Plugin.<Name>` 与 `dotrack` / `dotrack-plugin-<name>` / `dotrack-plugin-<name>-<service>`）。
- **子任务交付与集成核对**：
  - `T01`（`N-T01-1`，`产品` / `accepted`）：`<workspace>/dotrack`（基线 `bc376f8`）两步 `git mv` 全局 `DotRack` → `Dotrack`，9 个目录与 253 个文本文件同步完成，498/498 单测全绿，重新打包 `artifacts/dotrack-feed/Dotrack.*.0.0.2.nupkg` 及 5 平台自包含单文件归档。
  - `T02`（`N-T02-1`，`Go中继开发` / `accepted`）：`relays/mirror-relay` → `relays/dotrack-plugin-mirror-relay/`（`go.mod` 零新增外部依赖）、`Dockerfile*`、`scripts/build-relay.sh`、3 份 `.github/workflows/*.yml`（Tag `dotrack-plugin-mirror-v*` / `dotrack-plugin-mirror-relay-v*`，校验文件统一 `checksums.txt`），`go vet` + Docker `-race` 6/6 全绿。
  - `T03`（`N-T03-1`，`插件开发` / `accepted`）：基于 `T01` 产出 feed 完成 `Dotrack.Plugins.sln`、`plugins/Dotrack.Plugin.Mirror/`、`tests/Dotrack.Plugin.Mirror.{Tests,E2E.Tests}/`、`scripts/pack-plugins.sh`、`scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}`、`SPEC.md` §8、`AGENTS.md`/`README.md`/`docs/guides/mirror-usage.md` 全量更名，双目标 0 Warning/0 Error、122/122 × 2 单测全绿。
  - `T04`（`N-T04-1`，`产品` / `accepted`）：完成双仓残留与 `git diff --check` 复核、双目标 17/17 × 2 跨进程真实 E2E、Orbit `relay.example.com` 镜像上线与 HTTPS 证书签发验证、华为云 OBS 14 个新命名产物上传与 7 天链接校验、Obsidian `dotrack/dotrack-plugin-mirror/` 重组与旧根文档清理。
- **范围说明**：
  - 按 `hwcloud-cli` 删除安全约束，OBS 上 5 个旧命名对象（`dotrack-mirror-plugin.0.1.0.nupkg` 与 `dotrack-mirror-{agent,client}.{bat,sh}`）以及 Orbit 旧过渡路由（`relay-legacy.example.com`）保留至用户明确授权后执行删除/停用；
  - 双仓代码改动暂未 `git commit` / `git push`，待用户授权后按 `/best-practices:dev-commit` 执行。

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | `<workspace>/dotrack` 中 `git ls-files` 与 `git grep DotRack` 均为 0 命中；`dotnet build Dotrack.sln -c Release` 0 Warning/0 Error；`dotnet test Dotrack.sln -c Release --no-build` 498/498 PASS（`net8.0` & `net10.0`）；产出全新 `Dotrack.{Abstractions,Core,Plugins,Host,Sdk}.0.0.2.nupkg` 与 5 平台单文件宿主归档（实测 `dotrack.exe --version` 输出 `Dotrack (dotrack) 0.0.2`）。 |
| A02 | 通过 | `relays/dotrack-plugin-mirror-relay/go.mod` 仅依赖 `github.com/coder/websocket v1.8.15`；Windows `go vet` + `go test` 与 Docker `golang:1.25` `go test -race` 均 6/6 包 PASS（0 race）；`scripts/build-relay.sh` 产出 5 平台 `dotrack-plugin-mirror-relay-0.1.0-*` 且 `checksums.txt` 5/5 OK；3 份 Workflow YAML 解析通过并使用新 Tag 与 `checksums.txt`。 |
| A03 | 通过 | `<workspace>/dotrack-plugins` 中 `git ls-files` 含 `DotRack`、`relays/mirror-relay`、`scripts/dotrack-mirror-` 均 0 命中；`dotnet build Dotrack.Plugins.sln -c Release` 0 Warning/0 Error；单元测试 `net8.0` 122/122 PASS + `net10.0` 122/122 PASS；跨进程真实 E2E `net8.0` 17/17 PASS + `net10.0` 17/17 PASS；`scripts/pack-plugins.sh` 零警告产出 `dotrack-plugin-mirror.0.1.0.nupkg`（SHA-256 `7a968397b324b455052686500a809f841b048d817843920a73989cde04894c0d`）；4 份引导脚本（`.sh` LF + `bash -n` 0 退出，`.bat` CRLF）内置默认中继 `https://relay.example.com`。 |
| A04 | 通过（旧对象待授权清理） | Orbit `https://relay.example.com/healthz` 返回 `HTTP 200 OK`（`{"status":"ok","mode":"trusted_proxy","version":"0.1.0","onlineAgents":0}`，Let's Encrypt `YR2` 有效证书至 `2027-03-18`）；OBS 14 个新命名对象全部上传且 7 天签名链接 HTTPS 200 OK、`dotrack-plugin-mirror.0.1.0.nupkg` SHA-256 逐字节一致；Obsidian 已重组为 `dotrack/README.md` + `dotrack/dotrack-plugin-mirror/{README.md,懒人包.md,操作手册.md}` 并移除根目录 2 份旧文件。旧名 OBS 对象（5 个）与旧 Orbit 路由待用户确认后清理。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `dotrack`: `git ls-files` / `git grep DotRack` / `git diff --check` | PASS（0 路径残留，0 内容残留，0 空白错误） |
| `dotrack`: `dotnet build Dotrack.sln -c Release && dotnet test Dotrack.sln -c Release --no-build` | PASS（0 Warning/0 Error，498/498 PASS） |
| `dotrack-plugins`: `git ls-files`（`DotRack`/`relays/mirror-relay`/`scripts/dotrack-mirror-`）& `git diff --check` | PASS（0 路径残留，0 空白错误） |
| `relays/dotrack-plugin-mirror-relay`: `go vet ./... && go test -count=1 ./...`（Windows） | PASS（6/6 包 PASS） |
| `relays/dotrack-plugin-mirror-relay`: Docker `golang:1.25` `go vet ./... && go test -race -count=1 ./...` | PASS（6/6 包 PASS，0 data race） |
| `bash scripts/build-relay.sh --version 0.1.0 --output ./artifacts/relay-dist` | PASS（5 平台二进制生成，`checksums.txt` 5/5 OK） |
| `dotnet build Dotrack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-plugins/artifacts/dotrack-feed"` | PASS（0 Warning/0 Error，`net8.0` & `net10.0`） |
| `bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` | PASS（产出 `dotrack-plugin-mirror.0.1.0.nupkg`，`6,141,017 B`，SHA-256 `7a968397b324b455052686500a809f841b048d817843920a73989cde04894c0d`） |
| `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build` | PASS（`net8.0` 122/122、`net10.0` 122/122） |
| `dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -c Release --no-build` | PASS（`net8.0` 17/17、`net10.0` 17/17，真实 `Dotrack.Host` + `dotrack-plugin-mirror` + `dotrack-plugin-mirror-relay` 跨进程联调） |
| `docker build -f relays/dotrack-plugin-mirror-relay/Dockerfile.cn -t dotrack-plugin-mirror-relay:20261218-214200 .` & Orbit `docker compose up -d --force-recreate` | PASS（镜像构建成功，容器运行 `dotrack-plugin-mirror-relay 0.1.0`） |
| `GET https://relay.example.com/healthz` + TLS 证书核验 | PASS（`HTTP 200 OK`，Let's Encrypt 证书 `CN=relay.example.com`，有效期至 `2027-03-18`） |
| OBS `<object-storage-bucket>` 14 个统一命名对象上传、7 天签名与 HTTPS 200 / SHA-256 核验 | PASS（7 份脚本 HTTPS 200 OK，`dotrack-plugin-mirror.0.1.0.nupkg` SHA-256 精确匹配） |
| Obsidian `<docs-archive>/dotrack/` 目录重组 | PASS（仅留 `README.md` 与 `dotrack-plugin-mirror/{README.md,懒人包.md,操作手册.md}`） |

## Risks and conclusion / 风险与结论

- **结论**：全栈命名统一（`20261218-dotrack-naming-unification`）全部代码、构建、双目标单测与跨进程 E2E、Orbit HTTPS 服务、OBS 懒人包与 Obsidian 文档均已验证通过，达到收口验收标准。
- **待用户确认事项**：
  1. 是否立即按 `/best-practices:dev-commit` 对 `<workspace>/dotrack` 与 `<workspace>/dotrack-plugins` 两个仓库分别创建规范提交（以及是否推送）；
  2. 是否授权删除 OBS 上 5 个旧命名对象（`releases/dotrack/plugins/dotrack-mirror-plugin/0.1.0/dotrack-mirror-plugin.0.1.0.nupkg` 及 `releases/dotrack/scripts/dotrack-mirror-{agent,client}.{bat,sh}`），以及是否停用 Orbit 旧域名路由 `relay-legacy.example.com`（当前保留作过渡兼容）。
