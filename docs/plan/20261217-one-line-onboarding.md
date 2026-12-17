# Plan / 计划：one-line-onboarding

最后修改时间: 2026-12-17 18:56:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：`docs/intent/20261217-one-line-onboarding.md`（状态：`Accepted`，依据频道 `<internal-id>` 消息 `#93` 授权）。
- 前置依赖：必须在 `20261217-dotrack-plugins-restructure` 全量验收通过后启动实施。
- 验收标准覆盖：`O01`、`O02`、`O03`、`O04`。

## Technical decisions / 技术设计与决策

### 1. 底座仓 `leoninew/dotrack`：自包含单文件宿主 + 一键安装脚本
- **构建脚本 `../dotrack/scripts/publish-host-binaries.sh`**：
  - 支持 `--version <ver>`、`--output <dir>`、`--rid <rid>`（默认全量 6 平台 `linux-x64`、`linux-arm64`、`win-x64`、`win-arm64`、`osx-arm64`、`osx-x64`，支持单 RID 快速构建供本机实测与 GitHub Actions matrix 并行）；
  - 发布参数：`dotnet publish src/DotRack.Host/DotRack.Host.csproj -c Release -f net10.0 -r <rid> --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false -p:PackAsTool=false -p:DebugType=none -p:DebugSymbols=false -p:Version=<ver>`；
  - 产物命名：`dotrack-<ver>-<rid>.tar.gz`（Unix）与 `dotrack-<ver>-<rid>.zip`（Windows），并生成标准 `sha256sum` 格式 `checksums.txt`。
- **一键安装脚本**：
  - `../dotrack/scripts/install.sh`（POSIX sh/bash）：检测 `uname -s`/`uname -m` 映射 RID，解析最新版本（GitHub API `releases/latest` 或显式 `--version`），下载 `checksums.txt` 与对应 `.tar.gz`/`.zip` 强校验 SHA-256，解压原子安装到 `${DOTRACK_INSTALL_DIR:-$HOME/.local/bin}/dotrack`，可选 `--with <plugin>` 调用 `dotrack plugin install <plugin>`；支持 `--base-url` 覆盖下载基址供国内镜像或本地 Mock 测试；
  - `../dotrack/scripts/install.ps1`（PowerShell 5.1+ / pwsh 7+）：检测 `x64`/`arm64`，下载 `.zip` 与 `checksums.txt` 用 `Get-FileHash -Algorithm SHA256` 强校验，解压原子安装到 `$env:LOCALAPPDATA\Programs\DotRack\bin\dotrack.exe`（可 `-InstallDir` 覆盖），幂等追加用户级 `PATH` 并更新当前 `$env:PATH`，支持 `-Version`、`-BaseUrl`、`-With`、`-NoPathUpdate`。
- **`../dotrack/.github/workflows/release.yml`**：
  - 保留 `release` job 打包验证并仅推 5 个 NuGet 包至 `nuget.org`；
  - 新增 `publish-host-binaries` matrix job（`ubuntu-latest` 构建 `linux-x64`/`linux-arm64`，`windows-latest` 构建 `win-x64`/`win-arm64`，`macos-latest` 构建 `osx-arm64`/`osx-x64`），汇总生成单一 `checksums.txt` 并仅上传 6 个自包含单文件归档 + `checksums.txt` 到 `leoninew/dotrack` GitHub Release！

### 2. 插件仓 `plugins/DotRack.Plugin.Mirror/`：插件多 Profile 配置 + 一行 `setup agent` / `setup client`
- **多 Profile 持久化设置 `Configuration/MirrorProfileSettingsStore.cs`**：
  - 路径：`<DataDir>/mirror/profiles/<sanitizedActiveProfile>.json`（复用 `AtomicJsonFileStore` 原子写 + 跨进程锁，仅存非机密字段：`relayUrl`、`defaultTarget`、`agentId`、`workDir`、`tags`、`exposeTools`、`requireE2ee`、`defaultE2ee`、`authMode`、`allowCleartextSecretFallback`、`relayRepo`、`relayBaseUrl`、`relayVersion`）；
  - `MirrorSettings.FromContext(ICommandContext context)` 按 `Host IConfiguration`（`dotrack config set` / 环境变量）> `MirrorProfileSettingsStore`（`mirror setup` 落盘）> 默认值 合并（保留 `FromConfiguration(IConfiguration)` 兼容既有单测）。
- **命令组 `Commands/MirrorSetupCommands.cs`（`[Command("setup", Aliases = ["init"])]`）**：
  - **`dotrack mirror setup agent`**：
    - 选项：`-r|--relay`（必填或取已有配置）、`-a|--agent-id`（可选，缺省规范化本机 hostname）、`--label`、`--workdir`、`--auth-mode`、`--tag`、`--expose`、`--require-e2ee`、`--allow-cleartext-fallback`、`--skip-probe`、`--start`、`--policy-file`、`--allow`、`--deny`、`--allow-cwd`、`--no-shell`、`--allow-env`、`--timeout`；
    - 流程：校验参数 → 原子写入 Profile 设置 → `DeviceIdentityStore.EnsureInitialized` → 探测 `/healthz`（除非 `--skip-probe`）→ 输出结果（含 `agentId`、`deviceId`、`publicKey`、`fingerprint`、推荐控制机命令 `dotrack mirror setup client -r <url> -t <agentId>`）→ 若 `--start` 则无缝调用 `MirrorAgentRunner.RunAsync` 直接上线。
  - **`dotrack mirror setup client`**：
    - 选项：`-r|--relay`（必填或取已有配置）、`-t|--target`（可选，缺省取已有配置）、`--label`、`--e2ee`（默认 `true` 或可选布尔 `--e2ee` / `--no-e2ee`：默认开启 `defaultE2ee=true`？审慎权衡：保持显式 `--e2ee` 存入 `defaultE2ee=true`、`--no-e2ee` 显式关闭，若用户在 `setup client` 未指定则默认启用 `defaultE2ee=true` 还是保持明文？其实阶段 4 配对已自动钉扎 Agent 公钥，**默认 `defaultE2ee=true`** 让用户配置完直接 `dotrack mirror exec -- <cmd>` 自动享受防 MITM 加密，同时 `--no-e2ee` 可按需关闭，`mirror exec --no-e2ee` 可单次关闭！）、`--api-token-stdin`、`--allow-cleartext-fallback`、`--skip-probe`、`--no-pair`、`--force-pair`、`--timeout`；
    - 流程：校验参数 → 原子写入 Profile 设置 → 可选经 `ICommandStreams.StandardInput` 写入 `relay-api-token` 到 `ISecretStore` → `DeviceIdentityStore.EnsureInitialized` → 探测 `/healthz`（除非 `--skip-probe`）→ 当提供了目标且未 `--no-pair` 时，若尚未配对或指定 `--force-pair`，复用共享配对执行器走 6 位码配对并钉扎 Agent 公钥，随后复用共享 `PING` 探针验证端到端连通 → 输出纯净 `text|json` 摘要与下一步 `dotrack mirror exec -- <cmd>` 提示。
- **全量命令消费 `MirrorSettings.FromContext(context)`**：
  - `MirrorAgentCommand`：从 `MirrorSettings` 继承 `RelayUrl`、`AgentId`、`WorkDir`、`Tags`、`ExposeTools`、`RequireE2ee`、`AuthMode`、`AllowCleartextSecretFallback`（显式 CLI 选项始终优先）；
  - `MirrorExecCommand`：从 `MirrorSettings` 继承 `RelayUrl`、`DefaultTarget`、`DefaultE2ee`（新增 `--no-e2ee` 覆盖 `defaultE2ee`；`--detach` 时不自动启用 `defaultE2ee`，显式同时传 `--e2ee --detach` 仍返 `2`）；
  - `MirrorPairCommand`、`MirrorTargetsCommand`、`MirrorCapabilitiesCommand`、`MirrorPingCommand`、`MirrorJobsCommands`、`MirrorRunCommand`、`MirrorRelayCommands` 统一切换至 `MirrorSettings.FromContext(context)`。

## Implementation steps / 实施步骤

1. **前置门禁**：确认 `20261217-dotrack-plugins-restructure` 验收全绿。
2. **`T01` 与 `T02` 并行**：
   - `T01`（`Go中继开发`）：在 `<workspace>/dotrack` 实现 `scripts/publish-host-binaries.sh`、`scripts/install.sh`、`scripts/install.ps1`、更新 `.github/workflows/release.yml` 与 `../dotrack/README.md`，实测构建自包含单文件 `dotrack.exe` 并通过本地 HTTP Mock 实测 `install.ps1` 与 `install.sh`（Linux Docker 容器）。
   - `T02`（`插件开发`）：在 `plugins/DotRack.Plugin.Mirror/` 实现 `MirrorProfileSettingsStore`、`MirrorSettings.FromContext`、`MirrorSetupCommands`（`setup agent` / `setup client`，别名 `init`）、复用配对与探测逻辑、更新全量命令与双目标单元测试。
3. **`T03`（主责集成实测与收口）**：
   - 新增跨进程 E2E `MirrorOneLineOnboardingE2ETests.cs`（一行 `setup agent` → 一行 `setup client` → 无参 `mirror agent` + 无参 `mirror exec -- <cmd>` 走默认防 MITM `--e2ee` 闭环）；
   - 本机实测用自包含单文件 `dotrack.exe`（清空 `DOTNET_ROOT`）一行安装 `dotrack-mirror-plugin.0.1.0.nupkg` 并运行 `doctor` + `mirror` 命令；
   - 更新 `README.md` 与 `docs/guides/mirror-usage.md`，执行全量门禁并出具 `docs/verification/20261217-one-line-onboarding.md`。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev-1`、`<workspace>/dotrack-mirror`（联动底座仓 `<workspace>/dotrack`）、主责 `产品（<internal-id>）`。

| ID | 任务文档 | 直接前置 | 可写边界与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261217-one-line-onboarding/T01-dotrack-singlefile-and-installers.md` | 前置阶段 `T04` 验收 | 仅写 `<workspace>/dotrack/{scripts/publish-host-binaries.sh,scripts/install.sh,scripts/install.ps1,.github/workflows/release.yml,README.md}` 及本任务文档（`O01`、`O02`） |
| T02 | `docs/task/20261217-one-line-onboarding/T02-mirror-setup-agent-and-client.md` | 前置阶段 `T04` 验收 | 仅写 `plugins/DotRack.Plugin.Mirror/**`、`tests/DotRack.Plugin.Mirror.Tests/**` 及本任务文档（`O03`） |
| T03 | `docs/task/20261217-one-line-onboarding/T03-onboarding-e2e-and-docs.md` | `T01`、`T02` | `tests/DotRack.Plugin.Mirror.E2E.Tests/**`、`README.md`、`docs/guides/mirror-usage.md`、`docs/verification/20261217-one-line-onboarding.md`（`O02`、`O03`、`O04`） |

## Checks and review / 检查与审查记录

- 底座仓 `../dotrack`：自包含单文件 `win-x64` 构建 + `install.ps1`/`install.sh`（含篡改哈希拒绝）实测 + 自包含 `dotrack.exe` 安装运行 `dotrack-mirror-plugin` 实测；
- 插件仓：`DotRack.Plugins.sln` 双目标编译 0 警告、全量单测 + 跨进程 E2E 全绿、Go + Docker `-race` 6/6 全绿、打包与红线 0 违规。
