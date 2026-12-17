# Task / 任务：T05 - unified-identity-e2e-and-docs

最后修改时间: 2026-12-17 17:32:00

## Review status / 审查状态

Accepted

## Goal / 目标

完成阶段 4（`mirror-unified-identity`）的双目标真实跨进程 E2E 集成测试升级（Go `mirror-relay` + .NET `DotRack.Host` 双目标全链路）、更新 `README.md` 与 `docs/guides/mirror-usage.md`，执行全量门禁检查并输出 `docs/verification/20261217-mirror-unified-identity.md`。

## Scope & writable boundaries / 范围与可写边界

- 主责（`产品`）：`tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`docs/verification/20261217-mirror-unified-identity.md`、全量门禁与打包复验。
- 协作者（`Go中继开发`）：`README.md` 与 `docs/guides/mirror-usage.md`（彻底清理过时的 `agent-secret` 流程，更新为零配置 `dotrack mirror agent`、中继公钥管理 `mirror-relay agent add/rotate --device-id --public-key`、HTTP 设备签名鉴权与 E2EE 防 MITM 钉扎说明）。

## Acceptance checks / 验收标准

- Go：`go vet ./...`、`go test -count=1 ./...`、Docker `golang:1.25` `go test -race -count=1 ./...` 6/6 PASS；
- .NET：`dotnet build` 0 警告、`dotnet test DotRack.Mirror.sln -c Release --no-build`（`net8.0` & `net10.0` 全量单测 + 真实跨进程 E2E 全绿）；
- 打包：`scripts/build-relay.sh` 5 平台 `checksums.txt` 5/5 OK、`scripts/pack-plugins.sh` 成功；
- 静态红线扫描：`Console.`、`BuildServiceProvider`、`DotRack.Core/Plugins/Host`、`agent-secret`、`DOTRACK_MIRROR_AGENT_SECRET` 均 0 命中。

## Execution & delivery log / 接收与交付记录

- **文档部分（`Go中继开发` 交付，主责逐行 diff 审查并微调表述）**：完成 `README.md` 与 `docs/guides/mirror-usage.md` 阶段 4 更新，彻底移除旧 `agent-secret`/`--secret` 操作示例。
- **跨进程 E2E 升级（`产品` 交付）**：更新 `MirrorE2EFixture.cs`（新增 `RunRelayCliAsync`）、`MirrorEndToEndTests.cs`、`MirrorDeviceAuthE2ETests.cs`、`MirrorStage3E2ETests.cs` 并新增 `MirrorUnifiedIdentityE2ETests.cs`（覆盖零配置默认 hostname 上线、拒绝 Schema v1、Ed25519 签名查 `targets`/`caps`、`--auto-register=false` 与 `agent add/rotate/revoke` 全周期、以及配对钉扎 + Agent 换钥触发 `e2ee_handshake_failed` 防 MITM）。
- **全量门禁实测全部 PASS**：
  - Go 本机 `go vet`/`go test` 6/6 PASS + Docker `golang:1.25` `go test -race` 6/6 PASS；
  - `DotRack.Mirror.sln` `Release` 编译 `0 Warning(s), 0 Error(s)`；
  - `DotRack.Plugin.Mirror.Tests`：`net8.0` 94/94 PASS、`net10.0` 94/94 PASS；
  - `DotRack.Plugin.Mirror.E2E.Tests`：`net8.0` 12/12 PASS、`net10.0` 12/12 PASS；
  - `scripts/build-relay.sh` 5/5 校验和 OK、`scripts/pack-plugins.sh` 成功打包；静态红线扫描 0 命中，`git diff --check` 0 错误；
  - 已生成阶段 4 验收报告 `docs/verification/20261217-mirror-unified-identity.md`。
