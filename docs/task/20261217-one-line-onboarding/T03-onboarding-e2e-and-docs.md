# Task / 任务：T03 - onboarding-e2e-and-docs

最后修改时间: 2026-12-17 18:56:00

## Review status / 审查状态

Accepted

## Goal / 目标

完成「三步一行」端到端跨进程 E2E 与自包含单文件 `dotrack` 无 `.NET` 环境加载 `dotrack-mirror-plugin` 实测，更新 `README.md` 与 `docs/guides/mirror-usage.md`，执行全量门禁检查并输出 `docs/verification/20261217-one-line-onboarding.md`。

## Scope & writable boundaries / 范围与可写边界

- 执行者：`产品（Lead）`
- 范围：`tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorOneLineOnboardingE2ETests.cs`、`README.md`、`docs/guides/mirror-usage.md`、`docs/verification/20261217-one-line-onboarding.md`。

## Acceptance checks / 验收标准

- 跨进程 E2E `MirrorOneLineOnboardingE2ETests` 在 `net8.0` & `net10.0` 双目标 PASS：真实 Go 中继 + `setup agent` → 无参 `mirror agent` → `setup client`（自动配对+钉扎+PING）→ 无参 `mirror exec -- <cmd>`（自动走防 MITM `--e2ee`）→ `mirror targets` 自动 Ed25519 签名；
- 本机实测自包含单文件 `dotrack.exe`（在清空 `DOTNET_ROOT` 的独立环境）通过 `dotrack plugin install dotrack-mirror-plugin.0.1.0.nupkg` 安装插件、`dotrack doctor --skip-network` 健康并执行 `dotrack mirror` 命令；
- 全量 Go + Docker `-race` + .NET 双目标单元与 E2E + 打包门禁全绿，验收报告落盘。

## Execution & delivery log / 接收与交付记录

- 已新增 `MirrorOneLineOnboardingE2ETests.cs`，并借跨进程实测定位并修复 `MirrorPingCommand`/`MirrorPairCommand` 多 `public` 构造函数 DI 歧义（兼容构造函数改为 `internal`，并在 `MirrorPluginRegistrationTests` 新增全命令 DI 唯一构造守卫）；
- 已在 `../dotrack/scripts/publish-host-binaries.sh` 加固 GNU tar `--mode=0755`，实测 Windows（零 `DOTNET_ROOT`）与 Docker Debian 13（零 `.NET SDK` 且零 `libicu`）双端自包含单文件 `dotrack` 安装并运行 `dotrack-mirror-plugin` 全通过；
- 全量门禁全绿：`DotRack.Plugins.sln` 0 警告、单测 `101/101 × 2`、跨进程 E2E `13/13 × 2`；底座仓 `../dotrack/DotRack.sln` `249/249 × 2`；`dotrack-mirror-plugin.0.1.0.nupkg` 零警告打包；已更新 `README.md`、`docs/guides/mirror-usage.md` 并输出 `docs/verification/20261217-one-line-onboarding.md`。
