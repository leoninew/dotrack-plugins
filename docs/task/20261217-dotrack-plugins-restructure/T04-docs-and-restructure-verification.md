# Task / 任务：T04 - docs-and-restructure-verification

最后修改时间: 2026-12-17 18:36:00

## Review status / 审查状态

Accepted

## Goal / 目标

更新 `AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md` 以准确反映 `dotrack-plugins` 多插件结构、`dotrack-mirror-plugin` 包名与分渠道 GitHub Actions 流水线；主责独立运行全量 Go + Docker `-race` + .NET 双目标单测/跨进程 E2E + 打包与静态门禁，出具 `docs/verification/20261217-dotrack-plugins-restructure.md` 验收报告。

## Scope & writable boundaries / 范围与可写边界

- 执行者：`产品（Lead）`（可协同 `Go中继开发` 更新文档）
- 范围：`AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md`、`docs/verification/20261217-dotrack-plugins-restructure.md`。

## Acceptance checks / 验收标准

- `DotRack.Plugins.sln` 双目标单测 + 12/12 × 2 跨进程 E2E 全绿；
- Go 本机 + Docker `-race` 6/6 全绿；
- `scripts/build-relay.sh` 5/5 OK、`scripts/pack-plugins.sh` 产出 `dotrack-mirror-plugin.0.1.0.nupkg`；
- 验收文档落盘并完成前置阶段收口，方可进入第 2 步 `20261217-one-line-onboarding`。

## Execution & delivery log / 接收与交付记录

- 已完成 `protocol/mirror-v1/fixtures/frames.json`、`SPEC.md`、`relays/mirror-relay/protocol/v1/frames.go`（`DefaultRelayRepo`/`DefaultRelayTagPrefix`）跨语言常量对齐；
- 已在 `.github/workflows/ci.yml` 与 `release-mirror-plugin.yml` 补齐 `DotRack.Host` E2E 预置步骤；
- 已更新 `AGENTS.md`、`README.md`、`docs/guides/mirror-usage.md`；
- 全量独立复验全绿（Go 6/6 + Docker `-race` 6/6、`.NET` `95/95 × 2` 单测 + `12/12 × 2` 跨进程 E2E、`build-relay.sh` 5/5 OK、`pack-plugins.sh` 产出 `dotrack-mirror-plugin.0.1.0.nupkg`），已生成 `docs/verification/20261217-dotrack-plugins-restructure.md`。
