# Plan / 计划：20261218-dotrack-naming-unification

最后修改时间: 2026-12-18 21:35:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261218-dotrack-naming-unification.md](../intent/20261218-dotrack-naming-unification.md)（`Accepted`，`<internal-id>` `messageSeq: 193`、`195`、`197`）
- 覆盖验收编号：`A01`–`A04`

## Technical decisions / 技术设计与决策

1. **Windows 大小写精确重命名**：所有 `DotRack*` → `Dotrack*` 的目录与文件更名统一通过两步 `git mv`（`old -> old.__rename_tmp__ -> new`）执行，保证 Git 索引与 NTFS 大小写完全一致。
2. **双仓并行解耦**：
   - `T01`（`<workspace>/dotrack`）与 `T02`（`<workspace>/dotrack-plugins/relays/` + `scripts/build-relay.sh` + `.github/workflows/`）零文件重叠，立即并行推进；
   - `T01` 完成并重新产出 `<workspace>/dotrack-plugins/artifacts/dotrack-feed/Dotrack.*.0.0.2.nupkg` 后，立即派发 `T03`（`plugins/`、`tests/`、`scripts/pack-plugins.sh`、`scripts/dotrack-plugin-mirror-*.{bat,sh}`、文档）。
3. **中继与协议兼容**：
   - 协议线格式（`dotrack-mirror-v1:*`、`X-Mirror-*`、帧号、JSON 字段、夹具）与配置键（`mirror:*`）、SecretStore scope（`dotrack.mirror`）保持稳定不变；仅 `SPEC.md` §8 的默认资产名/Tag 前缀更新为 `dotrack-plugin-mirror-relay`。
4. **线上 Orbit & OBS 平滑切换**：
   - 使用 `pomelo-orbit-mcp` 为 `relay.example.com` 创建 DNS 与 HTTPS 路由并部署新镜像 `dotrack-plugin-mirror-relay:...`；
   - OBS 同步上传 `Dotrack 0.0.2` 新 5 平台宿主、`dotrack-plugin-mirror.0.1.0.nupkg` 与 `dotrack-plugin-mirror-*.{bat,sh}`，清理旧命名对象，确保零历史命名残留。

## Implementation steps / 实施步骤

1. **`T01`（Lead）∥ `T02`（`Go中继开发`）并行**：
   - `T01` 完成 `<workspace>/dotrack` 全量更名、测试、打包本地 `0.0.2` NuGet feed（清空旧 `DotRack.*.nupkg` 写入新 `Dotrack.*.nupkg`）及 5 平台单文件宿主归档；
   - `T02` 完成 `relays/mirror-relay` → `relays/dotrack-plugin-mirror-relay` 迁移、`scripts/build-relay.sh`、`Dockerfile`/`Dockerfile.cn` 与 3 份 `.github/workflows/*.yml` 更新与验证。
2. **`T03`（`插件开发`，依赖 `T01`）**：基于新 `Dotrack.Sdk 0.0.2` feed 完成 `Dotrack.Plugins.sln`、`plugins/Dotrack.Plugin.Mirror/`、`tests/Dotrack.Plugin.Mirror.*`、`scripts/pack-plugins.sh`、`scripts/dotrack-plugin-mirror-*.{bat,sh}`、`SPEC.md` §8、`AGENTS.md`/`README.md`/`docs/guides/mirror-usage.md` 全量更名与双目标单测。
3. **`T04`（Lead，依赖 `T02`、`T03`）**：运行 Go `-race` + `.NET` 双目标单测 + 17/17 × 2 跨进程真实 E2E，配置 Orbit 域名 `relay.example.com` 并上线容器，刷新 OBS 懒人包与 Obsidian 文档，出具验收报告。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev1`、`<workspace>/dotrack-plugins`（基线 `71cf23d`）及 `<workspace>/dotrack`（基线 `bc376f8`）、主责 `产品`（`<internal-id>`）
- 阶段授权：`<internal-id>` `messageSeq: 197`

| ID | 任务文档 | 直接前置任务与版本要求 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261218-dotrack-naming-unification/T01-dotrack-core-rename-and-feed.md` | 无（`dotrack` 基线 `bc376f8`） | `dotrack` 仓全量 `DotRack`→`Dotrack`、单测通过、本地 `0.0.2` feed + 5 平台单文件归档（`A01`） |
| T02 | `docs/task/20261218-dotrack-naming-unification/T02-go-relay-rename-and-workflows.md` | 无（`dotrack-plugins` 基线 `71cf23d`） | `relays/dotrack-plugin-mirror-relay/`、`build-relay.sh`、`Dockerfile*`、`.github/workflows/*.yml` 与 `-race` 验收（`A02`） |
| T03 | `docs/task/20261218-dotrack-naming-unification/T03-dotnet-plugin-and-scripts-rename.md` | `T01`（新 `Dotrack.Sdk 0.0.2` feed） | `Dotrack.Plugins.sln`、`Dotrack.Plugin.Mirror`、`dotrack-plugin-mirror`、`scripts/dotrack-plugin-mirror-*`、文档与双目标单测（`A03`） |
| T04 | `docs/task/20261218-dotrack-naming-unification/T04-e2e-orbit-obs-obsidian-and-verify.md` | `T02`、`T03` | 全量双目标 E2E、Orbit `relay.example.com`、OBS 与 Obsidian 刷新及验收报告（`A01`–`A04`） |

| ID | 执行状态 | 执行者 | 分配编号 | 工作基线或交付位置 | 审查结论或阻塞 |
| --- | --- | --- | --- | --- | --- |
| T01 | accepted | 产品（Lead） | `N-T01-1` | `<workspace>/dotrack`（498/498 PASS，0 `DotRack` 残留）+ `artifacts/dotrack-feed` | 已完成并验绿 |
| T02 | accepted | Go中继开发 | `N-T02-1` | `relays/dotrack-plugin-mirror-relay/**`、`scripts/build-relay.sh`、`.github/workflows/*.yml`（6/6 PASS） | 已审查验收通过（`go.mod` 零新增依赖） |
| T03 | accepted | 插件开发 | `N-T03-1` | `Dotrack.Plugins.sln`、`Dotrack.Plugin.Mirror`、`dotrack-plugin-mirror`、4 份脚本与文档（122/122 × 2 全绿） | 已审查验收通过（0 `DotRack` 残留、0 Warning） |
| T04 | accepted | 产品（Lead） | `N-T04-1` | 全量 E2E、Orbit 新域名、OBS 与 Obsidian 刷新及验收报告 | 已完成并验绿（17/17 × 2 E2E、HTTPS 200 OK、OBS 14 对象与 Obsidian 同步完成） |

- 集成顺序与责任：（`T01` ∥ `T02`）→ `T03` → `T04`。
- 分配历史：
  - `2026-12-18 21:35`：`T01`（`N-T01-1`，`产品`）启动，`T02`（`N-T02-1`）派发给 `Go中继开发`（依据 `messageSeq: 197`）。

## Checks and review / 检查与审查记录

- 双仓均执行 `git ls-files` 核验零 `DotRack` 路径残留；
- Go `go vet` + Docker `go test -race` + `scripts/build-relay.sh` 5/5 OK；
- `dotrack` 与 `dotrack-plugins` 双目标 `dotnet build`（0 Warning/0 Error）+ 全量单测 + 17/17 × 2 跨进程 E2E；
- Orbit `https://relay.example.com/healthz` 200 OK；OBS 全量对象 200 OK + SHA-256 校验通过。
