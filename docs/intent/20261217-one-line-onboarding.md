# Intent / 意图：one-line-onboarding

最后修改时间: 2026-12-17 18:04:00

## Review status / 审查状态

Accepted

## Goal / 目标

在完成前置阶段 `20261217-dotrack-plugins-restructure`（`dotrack-plugins` 结构与 `dotrack-mirror-plugin`）之后，实现面向空白主机的极简「三步一行」零门槛上手能力，彻底摆脱“必须先装 `.NET SDK` / `dotnet tool`、逐条手敲配置与配对命令”的使用摩擦：

1. **一行安装 `dotrack`（免 `.NET SDK` / 免 `dotnet tool`）**：底座仓 `leoninew/dotrack` 通过 GitHub Releases 分发 6 平台自包含单文件 `dotrack` 原生二进制（Self-Contained Single-File，保留完整 CoreCLR + `AssemblyLoadContext` 动态插件加载能力）与官方 `install.sh` / `install.ps1` 一键安装脚本；
2. **一行安装 `mirror` 插件**：使用自包含单文件 `dotrack` 直接一行 `dotrack plugin install dotrack-mirror-plugin`（并支持安装脚本可选 `--with dotrack-mirror-plugin`），无需系统安装 `dotnet` 即可完成 NuGet 拉取与隔离加载；
3. **一行配置好被控机 / 控制机**：新增 `dotrack mirror setup agent` 与 `dotrack mirror setup client`（别名 `init`），通过插件级多 Profile 原子配置落盘 + 自动初始化 Ed25519 身份 + 连通探测 + 一体化配对钉扎，实现被控机/控制机各一条命令配置就绪、后续零冗余参数运行 `dotrack mirror agent` / `dotrack mirror exec -- <cmd>`。

## Scenarios and boundaries / 场景与边界

- **纳入范围**：
  - **底座仓（`<workspace>/dotrack`）**：
    - 新增 `scripts/publish-host-binaries.sh`：构建 6 平台（`linux-x64`、`linux-arm64`、`win-x64`、`win-arm64`、`osx-arm64`、`osx-x64`）自包含单文件 `dotrack` 归档（`PublishSingleFile=true`、`EnableCompressionInSingleFile=true`、`PublishTrimmed=false`）与标准 `checksums.txt`；
    - 更新 `.github/workflows/release.yml`：5 个 NuGet 包仅推 `nuget.org`（零 `.nupkg` 进 GitHub Release），并行构建 6 平台自包含单文件 `dotrack` 归档 + `checksums.txt` 发布至 GitHub Release；
    - 新增一键安装脚本 `scripts/install.sh`（Linux/macOS/Git Bash）与 `scripts/install.ps1`（Windows PowerShell）：强 SHA-256 校验、自动识别 OS/Arch、原子落盘与幂等配置 PATH，支持 `--version`、`--install-dir`、`--base-url`（镜像或离线测试源）与 `--with <plugin>`；
    - 更新 `../dotrack/README.md` 展示一行安装主路径。
  - **插件仓（`plugins/DotRack.Plugin.Mirror/`）**：
    - 新增插件级多 Profile 设置存储 `MirrorProfileSettingsStore`（`<DataDir>/mirror/profiles/<ActiveProfile>.json`，通过 `AtomicJsonFileStore` 原子写，严禁写入任何机密），`MirrorSettings.FromContext(ICommandContext)` 按 `CLI > Host IConfiguration > 插件 Profile 设置 > 默认值` 优先级解析；
    - 新增 `dotrack mirror setup agent`（别名 `init agent`）：一行写入被控机常用非机密默认项（`relayUrl`、`agentId` 缺省规范化 hostname、`workDir`、`tags`、`exposeTools`、`requireE2ee`、`authMode`、`allowCleartextSecretFallback`），初始化本机 Ed25519 身份，探测 `/healthz`（支持 `--skip-probe`），输出本机公钥摘要与可直接复制给控制机的一行配置命令，支持 `--start` 立即启动服务及 `--output text|json`；
    - 新增 `dotrack mirror setup client`（别名 `init client`）：一行写入控制机常用非机密默认项（`relayUrl`、`defaultTarget`、`defaultE2ee`、`allowCleartextSecretFallback`），可选 `--api-token-stdin` 安全入 `ISecretStore`，初始化本机 Ed25519 身份，探测 `/healthz`，当指定 `--target` 且未传 `--no-pair` 时自动发起 6 位码配对（已配对且未传 `--force-pair` 时跳过重复配对）并钉扎 Agent 公钥，完成后自动执行端到端 `PING` 校验，支持 `--output text|json`；
    - 全量 `mirror` 命令（`agent`/`exec`/`run`/`targets`/`capabilities`/`ping`/`pair`/`jobs`）统一消费 `MirrorSettings.FromContext(context)`，使配置后直接运行 `dotrack mirror agent` 或 `dotrack mirror exec -- <cmd>` 无需重复传 `-r`/`-t`/`--e2ee`。
  - 全量双目标单测、真实跨进程 E2E 与自包含单文件 `dotrack` 无 `.NET` 环境加载 `dotrack-mirror-plugin` 实测，更新两仓文档并出具验收报告。
- **明确不做（Non-Goals）**：
  - 不使用 NativeAOT 编译 `DotRack.Host`（NativeAOT 无法支持 `AssemblyLoadContext` 动态加载外部 `.NET` 插件）；
  - 不由插件直接写宿主内部 `config.json`（严格遵守 `DotRack.Abstractions` 契约，插件默认配置隔离于 `<DataDir>/mirror/profiles/`）；
  - 不修改系统级管理员服务注册（如无权写 `/etc/systemd/system` 或 Windows Service SCM），保持纯用户态零提权；
  - 不擅自执行 `git commit`/`git push` 或发布线上 GitHub Release / NuGet 包。

## Acceptance criteria / 验收标准

- **O01（自包含单文件宿主与一行安装脚本）**：`../dotrack/scripts/publish-host-binaries.sh` 可成功构建本机自包含单文件 `dotrack` 与 `checksums.txt`；本地 loopback HTTP Mock 实测 `install.ps1`（Windows）与 `install.sh`（Linux 容器或 Git Bash）完成 SHA-256 强校验（篡改拒绝）并安装可执行 `dotrack`；`../dotrack/.github/workflows/release.yml` 仅向 GitHub Release 上传 6 平台单文件归档与 `checksums.txt`（零 `.nupkg`）。
- **O02（无 `.NET` 依赖加载 `dotrack-mirror-plugin`）**：使用自包含单文件 `dotrack`（在清空 `DOTNET_ROOT` 的独立目录运行）一行安装 `dotrack-mirror-plugin.0.1.0.nupkg`，`dotrack doctor --skip-network` 健康，可正常执行 `dotrack mirror --help` 与 `dotrack mirror device init/show`。
- **O03（一行配置被控机与控制机）**：`dotrack mirror setup agent -r <url> ...` 与 `dotrack mirror setup client -r <url> -t <agent> ...` 在隔离 `DOTRACK_HOME` 下分别一条命令完成配置落盘（零机密写盘）、Ed25519 初始化、中继探测、配对钉扎与端到端 `PING`；配置完成后无参运行 `dotrack mirror agent` 与 `dotrack mirror exec -- <cmd>`（自动按 `defaultE2ee` 走签名 `--e2ee`）完全跑通，且 CLI 与 `dotrack config set` 仍严格优先于插件 Profile 设置。
- **O04（全量门禁与文档收口）**：`DotRack.Plugins.sln` 双目标单测与全部跨进程 E2E（含新增 `OneLineOnboarding` E2E）全绿、0 警告；`../dotrack` 单测与脚本校验通过；两仓 `README.md` 与 `docs/guides/mirror-usage.md` 更新为三步一行上手主路径；验收报告 `docs/verification/20261217-one-line-onboarding.md` 落盘。
