# Intent / 意图：20261220-dotrack-portable-bundle

最后修改时间: 2026-12-20 11:55:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- `dotrack` 与 `dotrack-plugins` 已达到 `v0.1.0` 可用基线，但目标机器落地仍需安装 `.NET SDK` 或依赖多段 PowerShell/Bash/OBS 临时脚本，且反复运行引导脚本会重复下载几十 MB 安装包。
- 本期作为三期演进的 **第 1 期**（经 `<internal-id>` `messageSeq: 245`、`247`、`249`、`258` 拍板授权），聚焦建立**通用的绿色免安装二进制发行包能力**，同时 **100% 保留 `dotrack` 与插件的 NuGet 包生态**（面向未来多插件扩展）。
- 核心目标：用户从普通文件服务下载一个 `.zip` / `.tar.gz` 解压即可直接执行 `dotrack mirror ...`，**零 `.NET Runtime`、零 PowerShell、零复杂安装脚本、零重复下载**，且内置合理的非机密默认配置（如公网中继地址）。

## Scope / 范围

1. **`dotrack` 底座仓通用能力（`<workspace>/dotrack`，不硬编码任何插件名）**：
   - **随包默认配置层（`BundledDefault`）**：自动读取可执行文件同级 `<AppDir>/defaults/config.json`（若存在），优先级处于内置默认之上、用户 `<ConfigDir>/config.json` / Profile / 环境变量 / CLI 之下，且在 `dotrack config list` 中显示来源 `BundledDefault`；
   - **随包内置插件自动发现（`<AppDir>/bundled-plugins/<pluginId>/`）**：
     - 扁平单版本目录结构（每插件目录内直接含 `dotrack-plugin.json` 与完整 `dotrack/` 载荷，版本号由清单声明）；
     - 若人工误放同 ID 多份内置目录，按 SemVer 选最高版本加载并在 `stderr` / `dotrack doctor` 告警；
     - 用户通过 NuGet `dotrack plugin install <id>` 安装的版本**始终优先覆盖**同名内置插件，卸载用户版后自动回退内置版；只读内置版不可被 `plugin uninstall` 误删；
     - `dotrack plugin list` / `info` / `doctor` 清晰展示 `bundled` 状态，Stage 1 仍保持零 ALC 占位索引；
   - **防重复下载**：`scripts/install.sh` 与 `scripts/install.ps1` 增加同版本检测（新增 `--force` / `-Force` 显式覆盖），目标目录已存在同版本 `dotrack` 时直接跳过下载。
2. **`dotrack-plugins` 仓通用绿色包构建（`<workspace>/dotrack-plugins`）**：
   - 新增通用脚本 `scripts/build-bundle.sh`（支持 `--plugin` 可重复、5 平台 `win-x64`/`linux-x64`/`linux-arm64`/`osx-arm64`/`osx-x64`、自动生成并校验 `checksums.txt`），产出 `dotrack-plugin-mirror-bundle-<ver>-<rid>.{zip,tar.gz}`（保留完整 `dotrack/` 与 `dotrack-plugin.json` 以通过 SHA-256 完整性校验）。
3. **测试验收边界**：
   - 本期测试统一使用本地临时 `python -m http.server` 提供下载验证，**不上传 OBS、不推送远端**。

## Acceptance criteria / 验收标准

- A01：`dotrack` 底座新增 `BundledDefault` 配置层与 `bundled-plugins/` 只读内置插件发现（含多目录同 ID 选最高版本告警、用户 NuGet 安装覆盖与卸载回退、`plugin list/info/uninstall/doctor` 行为），双目标构建 0 Warning/0 Error，既有单测与新增单测全绿，原 NuGet 5 核心包打包无回归。
- A02：`scripts/build-bundle.sh` 产出多平台绿色包与 `checksums.txt`（SHA-256 校验通过），包内为扁平 `<AppDir>/dotrack[.exe]` + `<AppDir>/defaults/config.json` + `<AppDir>/bundled-plugins/dotrack-plugin-mirror/`（含完整 `dotrack/` 载荷与 `dotrack-plugin.json`）。
- A03：`../dotrack/scripts/install.sh` 与 `install.ps1` 在目标位置已装同版本且未传 `--force`/`-Force` 时跳过主机下载，传 `--force`/`-Force` 时正常覆盖安装。
- A04：通过本地 `python -m http.server` 启动文件服务，在 **Windows**（全新空 `DOTRACK_HOME` + `DOTNET_ROOT=""`）与 **Docker 无 `.NET SDK`/无 `libicu` 的 Linux 容器** 下载解压绿色包后，零脚本零 `plugin install` 直接运行 `dotrack --version`、`dotrack plugin list`（`[bundled]`）、`dotrack config list`（`BundledDefault`）、`dotrack mirror --help` 与 `dotrack doctor --skip-network` 全部通过；验证 NuGet 本地安装覆盖 `[enabled]` 与卸载自动回退 `[bundled]`。

## Workload and decomposition / 工作量与拆分

- `T01`（`底座开发`，`<workspace>/dotrack`）：实现 `BundledDefault` 配置层、`bundled-plugins/` 发现/覆盖/只读保护、双目标单测与刷新本地 SDK feed（`A01`）；
- `T02`（`Go中继开发`，与 `T01` 并行，零文件重叠）：编写 `dotrack-plugins/scripts/build-bundle.sh` 通用绿色包打包脚本 + 更新 `../dotrack/scripts/install.{sh,ps1}` 同版本跳过下载逻辑（`A02`、`A03`）；
- `T03`（`产品` Lead，依赖 `T01`、`T02`）：Diff 审查、打包 `win-x64` & `linux-x64` 绿色包、起本地 `python -m http.server` 完成 Windows + 无 SDK 裸 Linux 容器解压即用与 NuGet 覆盖回退实测、出具验收报告（`A01`–`A04`）。

## Questions and decisions / 未决问题与决定

- 已全部拍板确认（`<internal-id>` `messageSeq: 245`、`247`、`249`、`258`）：
  - `bundled-plugins/` 采用扁平单版本目录 `<pluginId>/dotrack-plugin.json`，同 ID 冲突选最高 SemVer 并告警；
  - 用户 NuGet 安装版始终优先覆盖内置版；
  - 绿色包默认 `defaults/config.json` 预置 `mirror:relayUrl = https://relay.example.com`；
  - 本期测试仅用本地 `python -m http.server`，不上传 OBS，本期末单独验证并提交。

## Risks and review / 风险与审查记录

- **SHA-256 完整性校验**：`dotrack-plugin.json` 的 `checksums` 涵盖包内 `dotrack/` 下全部目标框架文件（`net8.0` 与 `net10.0`），因此 `build-bundle.sh` 须完整保留解压后的 `dotrack/` 目录与 `dotrack-plugin.json`，严禁删减 `net8.0` 导致激活阶段 `integrity-check-failed`。
- **单文件 `AppContext.BaseDirectory` 行为**：需在 Windows 与无 SDK Linux 容器实测单文件发布后的 `AppContext.BaseDirectory` 解析，确保精确定位解压目录旁的 `defaults/` 与 `bundled-plugins/`。
