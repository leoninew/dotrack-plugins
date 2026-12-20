# Plan / 计划：20261220-dotrack-portable-bundle

最后修改时间: 2026-12-20 11:55:00

## Review status / 审查状态

Accepted

## Intent basis / 意图依据

- 意图文档：[docs/intent/20261220-dotrack-portable-bundle.md](../intent/20261220-dotrack-portable-bundle.md)（`Accepted`，`<internal-id>` `messageSeq: 258` 拍板授权）
- 覆盖验收编号：`A01`–`A04`
- 基线版本：`dotrack` `v0.1.0`（`44942bc`）、`dotrack-plugins` `v0.1.0`（`10b3d29`）

## Technical decisions / 技术设计与决策

1. **随包默认配置层（`Dotrack.Core`）**：
   - 在 `LayeredConfigurationLoader.Load` 新增可选参数 `string? bundledDefaultsDirectory = null`（默认为 `null` 不改变现有单测行为）；在 `DotrackHostBuilder` 新增可选 `UseBundledDefaultsDirectory(string? directory)`，未显式设置时默认传 `Path.Combine(AppContext.BaseDirectory, "defaults")`；
   - 若 `<bundledDefaultsDirectory>/config.json` 存在，在 `Layer 1: Default` 与 `Layer 2: BaseConfig` 之间加载并写入来源 `BundledDefault`；非法 JSON 抛出明确的 `ConfigurationFileException`；不存在则静默跳过。
2. **随包内置插件只读发现（`Dotrack.Plugins` + `Dotrack.Host`）**：
   - `PluginInstallKind` 新增 `Bundled = 2`；
   - `PluginHostOptions` 新增 `string? BundledPluginsDirectory { get; set; }`（在 `DotrackApplication.CreateHostBuilder` 未显式指定时默认 `Path.Combine(AppContext.BaseDirectory, "bundled-plugins")`）；
   - 新增 `BundledPluginDiscovery`（位于 `Dotrack.Plugins.Registry`）：
     - 扫描 `<BundledPluginsDirectory>/*/dotrack-plugin.json`（仅一级子目录），解析清单并校验基础字段；
     - 同一 `id`（忽略大小写）存在多个目录时，按 SemVer 降序选最高版本，并收集 `DuplicateWarnings` 供 `stderr` / `DoctorRunner` 告警；
     - 构造只读 `PluginRegistryEntry`（`InstallKind = PluginInstallKind.Bundled`、`Enabled = true`、`Source = "bundled"`）；损坏清单构造成 `Status = PluginStatus.Degraded` 且不写入 `<DataDir>/plugins.json`。
   - **合并视图（用户安装优先）**：
     - 在 `PluginRegistryStore`（或配套合并助手）提供 `LoadEffectiveRegistry(IHostPaths paths, string? bundledPluginsDirectory)`：加载 `<DataDir>/plugins.json` 的全部用户条目后，仅补充尚未存在于用户注册表中的 `Bundled` 条目；
     - `FileCommandIndexProvider` / `IsolatedPluginRuntime`：Stage 1 合并用户索引与内置插件顶层命令（保持零 ALC 加载）；Stage 2 激活时若目标条目为 `Bundled`，验证清单与 SHA-256 完整性（`dotrack/` 过滤器）后拉起 `PluginLoadContext`，激活失败时仅对当前调用注册 degraded 占位并输出诊断，**严禁将内置插件写入 `<DataDir>/plugins.json`**；
     - `LocalPluginManager`：
       - `List` / `GetInfo` 返回合并视图（含 `Bundled` 条目，标记 `Bundled` 状态）；
       - `Install` / `Link` 安装**相同 `id`** 时允许直接安装为用户覆盖版（覆盖同名内置版）；安装**不同 `id`** 时仍校验顶层命令不与已启用的内置插件冲突；
       - `Uninstall` / `Enable` / `Disable` / `Unlink` 仅作用于用户注册表：若目标仅以只读 `Bundled` 形式存在，抛出清晰的 `PluginRegistryException` 提示不可卸载/修改只读内置插件（可用 `dotrack plugin install <id>` 安装用户覆盖版）；卸载用户覆盖版后自动回退到内置版。
     - `DoctorRunner`：`PluginsIntegrityDoctorCheck` 同时校验内置插件完整性并报告重复 ID 告警；`EnvironmentAndPathsDoctorCheck` 可展示检测到的 `bundled-plugins` / `defaults` 路径。
3. **通用绿色二进制包脚本（`dotrack-plugins/scripts/build-bundle.sh`）**：
   - 支持 `--plugin <name>`（可重复，默认 `dotrack-plugin-mirror`）、`--version <semver>`（默认 `0.1.0`）、`--host-version <semver>`（默认 `0.0.2`）、`--dotrack-repo <dir>`（默认 `../dotrack`）、`--rid <csv>`（默认 `win-x64,linux-x64,linux-arm64,osx-arm64,osx-x64`）、`--default-relay <url>`（默认 `https://relay.example.com`）、`--output <dir>`（默认 `./artifacts/bundle-dist`）、`--skip-tests`；
   - 完整保留 `.nupkg` 内的 `dotrack-plugin.json` 与 `dotrack/` 全部文件至 `bundled-plugins/<packageId>/`，写入 `defaults/config.json`，打包为 `dotrack-plugin-mirror-bundle-<ver>-<rid>.{zip,tar.gz}`（多插件时可传 `--bundle-name` 自定义包名前缀）并生成自检 `checksums.txt`。
4. **安装脚本防重复下载（`../dotrack/scripts/install.{sh,ps1}`）**：
   - `install.sh` 新增 `--force`，`install.ps1` 新增 `-Force`；
   - 安装主机前检测目标路径已存在 `dotrack[.exe]` 时执行 `dotrack --version` 解析版本号；若与目标版本一致且未传 `--force`/`-Force`，直接输出提示并跳过主机下载（如传了 `--with <plugin>`，先通过 `dotrack plugin list` 检查该插件是否已为启用/内置状态，已就绪则不重复下载安装）。

## Implementation steps / 实施步骤

1. **`T01`（`底座开发`）∥ `T02`（`Go中继开发`）并行实施**（严格文件隔离，零重叠）：
   - `T01` 负责 `<workspace>/dotrack/{src,tests}/**` 并刷新 `<workspace>/dotrack-plugins/artifacts/dotrack-feed`；
   - `T02` 负责 `<workspace>/dotrack-plugins/scripts/build-bundle.sh` 与 `<workspace>/dotrack/scripts/install.{sh,ps1}`。
2. **`T03`（`产品` Lead，依赖 `T01`、`T02`）**：
   - 审查双仓 `git diff`；
   - 运行 `scripts/build-bundle.sh --rid win-x64,linux-x64 --skip-tests`；
   - 用本地 `python -m http.server` 启动临时下载服务，完成 Windows 与无 `.NET SDK`/无 `libicu` 的 Docker Linux 容器裸机解压运行与 NuGet 覆盖回退实测；
   - 停掉临时 `http.server`，落盘 `docs/verification/20261220-dotrack-portable-bundle.md`，向用户汇报并按授权提交第 1 期改动。

## Tasks and coordination / 子任务与协调

- 方案修订、权威协调根与主责：`rev1`、`<workspace>/dotrack-plugins`（基线 `10b3d29`）与 `<workspace>/dotrack`（基线 `44942bc`）、主责 `产品`（`<internal-id>`）
- 阶段授权：`<internal-id>` `messageSeq: 258`

| ID | 任务文档 | 写入范围与直接前置 | 预期交付与验收归属 |
| --- | --- | --- | --- |
| T01 | `docs/task/20261220-dotrack-portable-bundle/T01-dotrack-bundled-config-and-plugins.md` | `../dotrack/{src,tests}/**`、本任务文档；无前置 | `BundledDefault` + `bundled-plugins/` 发现与 NuGet 覆盖回退 + 全量单测 + 本地 feed（`A01`） |
| T02 | `docs/task/20261220-dotrack-portable-bundle/T02-bundle-build-script-and-skip-redownload.md` | `scripts/build-bundle.sh`、`../dotrack/scripts/install.{sh,ps1}`、本任务文档；无前置 | 通用绿色包打包脚本 + 安装脚本同版本跳过下载与测试（`A02`、`A03`） |
| T03 | `docs/task/20261220-dotrack-portable-bundle/T03-http-server-bare-e2e-and-verify.md` | `docs/**`；前置 `T01`、`T02` | Diff 审查、`python -m http.server` Windows + 裸 Linux 解压即用实测与验收报告（`A01`–`A04`） |

- 集成顺序与责任：（`T01` ∥ `T02`）→ `T03`。
- 频道任务状态动态维护于 Conflua 频道 `<internal-id>` 任务板。

## Checks and review / 检查与审查记录

- `dotrack`：`dotnet build Dotrack.sln -c Release`（0 Warning/0 Error）+ `dotnet test Dotrack.sln -c Release --no-build`；
- `dotrack-plugins`：`bash -n scripts/build-bundle.sh`、`sh -n ../dotrack/scripts/install.sh`、PowerShell 语法检查 `install.ps1`；
- 裸机实测：`python -m http.server` 下载 `win-x64.zip` & `linux-x64.tar.gz`，Windows 与 Docker `debian:bookworm-slim`（或 `golang:1.25` 无 `.NET SDK`）验证解压即用与 NuGet 覆盖回退。
