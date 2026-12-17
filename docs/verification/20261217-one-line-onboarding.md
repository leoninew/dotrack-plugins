# Verification / 验证：one-line-onboarding

最后修改时间: 2026-12-17 18:56:00

## Review status / 审查状态

Accepted

## Scope and baseline / 验证范围与基线

- 意图文档：`docs/intent/20261217-one-line-onboarding.md`（状态：`Accepted`，依据频道 `<internal-id>` 消息 `#93`–`#94` 授权，前置阶段 `20261217-dotrack-plugins-restructure` 已先验收通过）。
- 总计划文档：`docs/plan/20261217-one-line-onboarding.md`（方案修订：`rev-1`，状态：`Accepted`）。
- 子任务交付：`T01`–`T03` 全部完成并通过主责真实 diff 审查、缺陷修复与独立复测（频道 `<internal-id>` 任务 `T25`–`T27` 全部 `done`）。
- 验证基线：
  - 底座仓 `<workspace>/dotrack`（`develop @ 2b01ec5` + 自包含单文件打包/一键安装器/Release 流水线）；
  - 插件仓 `<workspace>/dotrack-mirror`（远程 `leoninew/dotrack-plugins.git`，`develop @ 8bd5454` + 前置阶段重构 + `mirror setup` 一行配置）；
  - 工具链：`.NET SDK 8.0.428` / `10.0.405`、`Go 1.25.12`、`Python 3.13.11`、Docker `golang:1.25`（Debian 13，零 `.NET SDK` 且零 `libicu`）。

## Acceptance verification / 验收核对（O01–O04）

| 验收编号 | 验收要求摘要 | 核对结果 | 实测证据 |
| --- | --- | --- | --- |
| **O01** | 底座仓 6 平台自包含单文件宿主打包、`install.sh`/`install.ps1` 强校验安装器，与 `release.yml` 双渠道同时分发（NuGet 5 包推 `nuget.org`、6 平台单文件二进制 + `checksums.txt` 进 GitHub Release） | **PASS** | `../dotrack/scripts/publish-host-binaries.sh --version 0.0.2 --rid win-x64,linux-x64` 产出 `dotrack-0.0.2-win-x64.zip`（33.98 MB）与 `dotrack-0.0.2-linux-x64.tar.gz`（33.96 MB，GNU tar `--mode=0755`），`checksums.txt` 2/2 OK；本地 HTTP Mock 实测 `install.ps1`（Windows）与 `install.sh`（Docker Debian 13）均通过 SHA-256 正常安装 + 篡改拒绝；`../dotrack/.github/workflows/release.yml` PyYAML 校验通过 |
| **O02** | 自包含单文件 `dotrack` 在零 `.NET SDK` 环境下安装运行 `dotrack-mirror-plugin` 且 `doctor` 健康 | **PASS** | Windows（清空 `DOTNET_ROOT` 与 `dotnet` PATH）与 Docker Debian 13（零 `.NET SDK`、零 `libicu`，`tar -xzf` 解压即 `-rwxr-xr-x`）双端实测自包含单文件 `dotrack`：`plugin install dotrack-mirror-plugin.0.1.0.nupkg` 成功（`status: healthy`, `commands: ["mirror"]`）、`doctor --skip-network` **12/12 PASS**、动态加载执行 `mirror device init/show` 与 `mirror setup agent` 全通过 |
| **O03** | 一行配置被控机/控制机（`mirror setup agent`/`client`，别名 `init`）、多 Profile 零机密落盘、自动配对钉扎+PING 与无参 `agent`/`exec`（默认防 MITM `--e2ee`） | **PASS** | `SetupAndProfileSettingsTests`（双目标单测）与跨进程 E2E `MirrorOneLineOnboardingE2ETests.OneLineSetupAgentAndClient_ZeroArgAgentAndExecWithDefaultE2ee_WorkEndToEnd`（`net8.0` & `net10.0`）全通过：验证 `setup agent` → 无参 `mirror agent` → `init client` 自动配对钉扎+PING → 幂等复跑 + `--api-token-stdin` 零明文落盘 → 无参 `mirror exec -- <cmd>` 自动启用防 MITM `--e2ee` 满足 `--require-e2ee` → `--no-e2ee` 覆盖被拒 → 零参 `mirror targets` 自动鉴权；同步修复了 E2E 暴露的 `MirrorPingCommand`/`MirrorPairCommand` 多 `public` 构造函数 DI 歧义并固化单测守卫 |
| **O04** | 两仓全量门禁、静态红线扫描与文档同步 | **PASS** | 插件仓 `DotRack.Plugins.sln` 编译 0 警告，双目标单测 **101/101 × 2 PASS**，真实跨进程 E2E **13/13 × 2 PASS**；Go 本机 6/6 & Docker `-race` 6/6 PASS；底座仓 `../dotrack/DotRack.sln` 双目标 **249/249 × 2 PASS**；`dotrack-mirror-plugin.0.1.0.nupkg` 零警告打包；两仓 `README.md` 与 `docs/guides/mirror-usage.md` 已更新为三步一行主路径；静态红线 0 命中，两仓 `git diff --check` 0 错误 |

## Command execution log / 实际执行命令与结果

1. **底座仓自包含单文件宿主打包与无 `.NET` 双端实测**：
   ```bash
   (cd ../dotrack && bash scripts/publish-host-binaries.sh --version 0.0.2 --rid win-x64,linux-x64 --output ./artifacts/host-dist)
   ```
   结果：**PASS**（`dotrack-0.0.2-win-x64.zip`、`dotrack-0.0.2-linux-x64.tar.gz`、`checksums.txt` 2/2 OK）。
   - Windows（`DOTNET_ROOT=""`、`DOTNET_MULTILEVEL_LOOKUP="0"`、移除 `dotnet` PATH）自包含 `dotrack.exe` 安装 `dotrack-mirror-plugin.0.1.0.nupkg` → `doctor` 12/12 PASS + `mirror device init/show` PASS；
   - Docker `golang:1.25`（Debian 13，零 `.NET SDK` 且零 `libicu`）解压即 `-rwxr-xr-x` → `plugin install` + `doctor` healthy + `mirror setup agent --skip-probe` PASS；
   - 本地 loopback HTTP Mock 实测 `install.ps1` 与 `install.sh` 正常安装 + 篡改哈希拒绝均 PASS。

2. **插件仓全量双目标构建、单测、跨进程 E2E 与打包**：
   ```bash
   dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources="<workspace>/dotrack-mirror/artifacts/dotrack-feed"
   dotnet test DotRack.Plugins.sln -c Release --no-build --verbosity normal
   bash scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed
   ```
   结果：**PASS**
   - 编译：`0 Warning(s), 0 Error(s)`；
   - `DotRack.Plugin.Mirror.Tests`：`net8.0` **101/101 PASS**，`net10.0` **101/101 PASS**；
   - `DotRack.Plugin.Mirror.E2E.Tests`：`net8.0` **13/13 PASS**（1.55 min），`net10.0` **13/13 PASS**（1.72 min）；
   - 打包产物：`artifacts/packages/dotrack-mirror-plugin.0.1.0.nupkg`（SHA-256 `d952d7a2635da50536d6ec8256641c303a93fdbee93314c116b145bbf1be3ad6`）。

3. **底座仓全量回归测试**：
   ```bash
   dotnet test ../dotrack/DotRack.sln -c Release
   ```
   结果：**PASS**（`net8.0` & `net10.0` 全部 **249/249 × 2 PASS**：`Abstractions` 58、`Core` 113、`Plugins` 58、`Host` 20）。

4. **静态红线与卫生检查**：
   - `plugins/DotRack.Plugin.Mirror/**/*.cs` 静态红线扫描：**0 命中**；
   - `git diff --check`（插件仓与底座仓）：**0 错误**。

## Risks and environment notes / 风险与环境说明

- **未在实机直接测试的外部平台**：macOS（`osx-arm64`/`osx-x64`）与 `linux-arm64`/`win-arm64` 实机运行及真实 GitHub Releases 公网拉取待推送 Tag 触发 GitHub Actions 后在云端实跑；Windows `win-x64` 与无 SDK/无 `libicu` 的 Linux `linux-x64` 已在本机与容器完整实测。
- **发布顺序依赖**：需先在 `leoninew/dotrack` 推送 `v0.0.2`（同步发布 `DotRack.Sdk 0.0.2` 等 5 包至 `nuget.org` 与 6 平台单文件宿主至 GitHub Release），再在 `leoninew/dotrack-plugins` 推送 `dotrack-mirror-plugin-v0.1.0`（推 `nuget.org`）与 `mirror-relay-v0.1.0`（发 GitHub Release）。
- 两仓改动均保留在本地工作区，未擅自执行 `git commit` / `git push` 或线上发布。

## Suggested commit messages / 建议提交信息

### 1. 底座仓 `<workspace>/dotrack`
```text
feat(release): publish self-contained host binaries and one-line installers

- Remove NuGet packages from GitHub Release uploads while keeping NuGet.org publishing intact
- Add 6-platform self-contained single-file DotRack.Host build script with InvariantGlobalization and preserved BCL for dynamic ALC plugins
- Add SHA-256 verified install.sh and install.ps1 one-line installers with optional plugin bootstrapping
- Update release workflow and README to distribute SDK NuGet packages and host executables in parallel
```

### 2. 插件仓 `<workspace>/dotrack-mirror`（`leoninew/dotrack-plugins`）
```text
feat(plugins): align dotrack-plugins packaging and add one-line mirror setup

- Rename root solution to DotRack.Plugins.sln, package mirror plugin as dotrack-mirror-plugin with embedded README, and update Go module and relay defaults to leoninew/dotrack-plugins
- Add split-channel GitHub Actions workflows for CI, NuGet-only plugin releases, and GitHub-Release-only mirror-relay binaries
- Add multi-profile atomic non-secret mirror settings and one-line setup agent/client commands with default anti-MITM E2EE
- Expand dual-target unit and cross-process E2E suites and update documentation for three-step one-line onboarding
```
