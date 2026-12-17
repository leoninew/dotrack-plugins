# Task / 任务：T01 - dotrack-singlefile-and-installers

最后修改时间: 2026-12-17 18:04:00

## Review status / 审查状态

Accepted

## Goal / 目标

在底座仓 `<workspace>/dotrack` 实现自包含单文件 `dotrack` 宿主二进制打包脚本、Linux/macOS/Windows 官方一键安装脚本与 GitHub Release 工作流更新，使用户无需安装 `.NET SDK` 或 `dotnet tool` 即可一行安装 `dotrack` 并动态加载外部 NuGet 插件。

## Scope & writable boundaries / 范围与可写边界

- 执行者：`Go中继开发（<internal-id>）`
- **严格可写边界**：仅写 `<workspace>/dotrack/scripts/publish-host-binaries.sh`、`<workspace>/dotrack/scripts/install.sh`、`<workspace>/dotrack/scripts/install.ps1`、`<workspace>/dotrack/.github/workflows/release.yml`、`<workspace>/dotrack/README.md` 与本任务文档。严禁触碰 `../dotrack/src/**`（除非发现单文件阻塞并先上报主责），严禁触碰当前仓 `plugins/**`、`relays/**`。

## Key requirements / 实施要点

1. **`../dotrack/scripts/publish-host-binaries.sh`**：
   - 支持 `--version <ver>`、`--output <dir>`、`--rid <rid>`（可多次传或逗号分隔；默认 6 平台 `linux-x64`、`linux-arm64`、`win-x64`、`win-arm64`、`osx-arm64`、`osx-x64`）；
   - 使用 `dotnet publish src/DotRack.Host/DotRack.Host.csproj -c Release -f net10.0 -r <rid> --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false -p:PackAsTool=false -p:DebugType=none -p:DebugSymbols=false -p:Version=<ver>`；
   - 打包为 `dotrack-<ver>-<rid>.tar.gz`（Unix）与 `dotrack-<ver>-<rid>.zip`（Windows），归档根目录直接含 `dotrack` / `dotrack.exe`；生成标准 `sha256sum` 格式 `checksums.txt` 并自检。
2. **`../dotrack/scripts/install.sh`**（POSIX `sh` 兼容，支持 `curl -fsSL ... | sh` 与 `sh -s -- [options]`）：
   - 支持 `--version <ver>`（默认调用 GitHub API `releases/latest` 获取最新 tag）、`--install-dir <dir>`（默认 `${DOTRACK_INSTALL_DIR:-$HOME/.local/bin}`）、`--base-url <url>`（默认 `https://github.com/leoninew/dotrack/releases/download/v<ver>`）、`--repo <owner/repo>`、`--with <pluginId>`（可重复，安装后调用 `dotrack plugin install`）、`--no-path-hint`；
   - 强制下载 `checksums.txt` 并校对 SHA-256（不匹配立即退出且清理临时目录）；原子安装并赋 `0755`。
3. **`../dotrack/scripts/install.ps1`**（Windows PowerShell 5.1+ & pwsh 7+，支持 `irm ... | iex` 以及本地传参调用）：
   - 支持 `-Version`、`-InstallDir`（默认 `$env:LOCALAPPDATA\Programs\DotRack\bin`）、`-BaseUrl`、`-Repo`、`-With`（`string[]`）、`-NoPathUpdate`；
   - 强制 `Get-FileHash -Algorithm SHA256` 校验 `checksums.txt`（篡改拒绝并清理临时文件）；解压原子安装 `dotrack.exe`，幂等追加用户级 `PATH` 并更新当前 `$env:PATH`。
4. **`../dotrack/.github/workflows/release.yml`**：
   - 保持 5 个 NuGet 包仅推送至 `nuget.org`（绝不放入 GitHub Release）；
   - 新增 6 平台并行 matrix job 构建自包含单文件归档，汇总生成 `checksums.txt` 后在 `Create GitHub Release` 中仅上传 6 个自包含单文件归档与 `checksums.txt`！
5. **`../dotrack/README.md`**：在快速上手顶部新增「一行安装 `dotrack`（免装 `.NET SDK`）」说明，并将 `dotnet tool install` 标为开发者可选方式。

## Acceptance checks / 验收标准

- Windows 本机实测：`bash scripts/publish-host-binaries.sh --version 0.0.2 --rid win-x64 --output ./artifacts/host-dist` 成功且 `checksums.txt` OK；
- 本地 HTTP Mock 实测 `install.ps1` 正常下载校验安装 + 篡改 SHA-256 拒绝，安装出的 `dotrack.exe --version` 在 `DOTNET_ROOT=""` 独立环境正常运行；
- Docker Linux 容器实测 `install.sh`（对 `linux-x64` 自包含单文件归档）正常校验安装 + 篡改哈希拒绝 + `dotrack --version` 正常运行；
- `../dotrack/.github/workflows/release.yml` YAML 语法正确，零 `.nupkg` 进入 GitHub Release。

## Execution & delivery log / 接收与交付记录

- **2026-12-17 18:37（接收）**：`Go中继开发（<internal-id>）` 接收任务 `T25`（分配编号 `O-T01-1`），开始在 `<workspace>/dotrack` 实现 6 平台自包含单文件宿主打包脚本、跨平台一行安装脚本（`install.sh` / `install.ps1`）、分渠道 `release.yml` 与 `README.md` 更新，并执行 Windows + Docker Linux 实测。
- **2026-12-17 18:42（交付）**：已完成全部 5 份目标文件与跨平台实测（严格隔离写入边界，`../dotrack/src/**` 零改动）：
  1. **`<workspace>/dotrack/scripts/publish-host-binaries.sh`**：
     - 支持 `--version`、`--output`、`--rid`（可重复或逗号分隔，默认 6 平台 `linux-x64`/`linux-arm64`/`win-x64`/`win-arm64`/`osx-arm64`/`osx-x64`）；
     - 使用 `dotnet publish -c Release -f net10.0 -r <rid> --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:InvariantGlobalization=true -p:PublishTrimmed=false -p:PackAsTool=false -p:DebugType=none -p:DebugSymbols=false`（保留完整 BCL 支持 ALC 动态加载插件，且 `-p:InvariantGlobalization=true` 确保在无 `libicu` 的极简 Linux 容器/裸机上零依赖运行）；
     - 归档根直接含 `dotrack`（`.tar.gz`，`0755`）/ `dotrack.exe`（`.zip`），自动生成标准 `sha256sum` 格式 `checksums.txt` 并自检。
  2. **`<workspace>/dotrack/scripts/install.sh`**：POSIX `sh` 兼容（`sh -n` 通过），支持 `curl -fsSL ... | sh` 与 `sh -s -- [options]`（`--version`/`--install-dir`/`--base-url`/`--repo`/`--with`/`--no-path-hint`），强制校对 `checksums.txt` SHA-256（篡改即报错并经 `trap` 清理临时文件），原子安装 `0755`。
  3. **`<workspace>/dotrack/scripts/install.ps1`**：兼容 Windows PowerShell 5.1+ 与 pwsh 7+，支持 `irm ... | iex` 与传参（`-Version`/`-InstallDir`/`-BaseUrl`/`-Repo`/`-With`/`-NoPathUpdate`），强制 `Get-FileHash -Algorithm SHA256` 校验 `checksums.txt`（篡改报错并清理临时目录），原子安装 `dotrack.exe` 并幂等更新用户 `PATH` 及当前会话 `$env:PATH`。
  4. **`<workspace>/dotrack/.github/workflows/release.yml`**：拆分为 `nuget-release`（5 个 NuGet 包仅推送 `nuget.org`）、`build-host-binaries`（6 平台并行 matrix + `linux-x64` 冒烟验证）与 `github-release`（汇总 `checksums.txt`、断言 0 个 `.nupkg`/`.snupkg` 后仅上传 6 平台单文件归档与 `checksums.txt` 至 GitHub Release）。
  5. **`<workspace>/dotrack/README.md`**：顶部新增「一行安装 `dotrack`（免装 `.NET SDK`）」（`install.sh` / `install.ps1` + `dotrack plugin install dotrack-mirror-plugin`），保留 `dotnet tool install -g DotRack.Host` 为开发者可选方式，同步更新 `scripts/` 导航。
  6. **实测证据**：
     - Git Bash 打包 `win-x64,linux-x64`：`dotrack-0.0.2-win-x64.zip`（~34.0 MB）与 `dotrack-0.0.2-linux-x64.tar.gz`（~34.0 MB）零警告构建成功，`checksums.txt` 2/2 OK；
     - Windows Loopback HTTP 实测 `install.ps1`：正常校验安装（SHA-256 `e5dd100e...`）→ `DOTNET_ROOT="" dotrack.exe --version` 输出 `DotRack (dotrack) 0.0.2 / net10.0 / .NET 10.0.16` → 篡改 `checksums.txt` 立即拒绝且未落盘；
     - Docker Linux（`golang:1.25`，Debian 13，**零 `.NET SDK` 且零 `libicu`**）实测 `install.sh`：`sh -n` 通过 → 正常校验安装（SHA-256 `7e9a4413...`）→ `DOTNET_ROOT="" /tmp/dotrack-bin/dotrack --version` 与 `doctor --skip-network --output json`（`healthy: true`, `12/12 PASS`）正常运行 → 篡改 `checksums.txt` 立即拒绝且未落盘；
     - `PyYAML` 校验 `../dotrack/.github/workflows/release.yml` 语法通过（`['nuget-release', 'build-host-binaries', 'github-release']`）。
