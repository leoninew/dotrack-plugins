# Verification / 验收：20261220-dotrack-portable-bundle

最后修改时间: 2026-12-20 12:06:00

## Scope and baseline / 验收范围与基线

- **总意图**：[docs/intent/20261220-dotrack-portable-bundle.md](../intent/20261220-dotrack-portable-bundle.md)（`Accepted`）
- **总计划**：[docs/plan/20261220-dotrack-portable-bundle.md](../plan/20261220-dotrack-portable-bundle.md)（`rev1`）
- **基线版本**：`<workspace>/dotrack` `develop` @ `44942bc`（`v0.1.0`）、`<workspace>/dotrack-plugins` `develop` @ `10b3d29`（`v0.1.0`）
- **阶段交付任务**：
  - `T01`（频道 `T50` / `P1-T01-1`，`底座开发`）：`dotrack` 随包默认配置（`BundledDefault`）与 `bundled-plugins/<pluginId>/` 扁平只读自动发现、用户 NuGet 覆盖与回退、全量双目标单测及本地 `0.0.2` NuGet feed 刷新
  - `T02`（频道 `T51` / `P1-T02-1`，`Go中继开发`）：通用绿色二进制发行包打包脚本 `scripts/build-bundle.sh` 及 `../dotrack/scripts/install.{sh,ps1}` 同版本/已就绪插件防重复下载与 `--force`/`-Force`
  - `T03`（频道 `T53` / `P1-T03-1`，`产品` Lead）：合流审查双仓 `git diff`、修正 `../dotrack/scripts/publish-host-binaries.sh` 中 `-p:InvariantGlobalization=true` 实现零 `libicu` 裸 Linux 运行、构建 `win-x64`/`linux-x64` 便携包并通过本地临时 `python -m http.server` 完成双端裸机实测

## Acceptance matrix / 验收标准核对（A01–A04）

| 编号 | 验收标准 | 结果 | 真实核验证据 |
| --- | --- | --- | --- |
| `A01` | `dotrack` 底座无硬编码插件名、零新增第三方 NuGet 依赖，保留全部 5 个核心 NuGet 包与 `HostApiVersion 0.2`；支持 `defaults/config.json`（`BundledDefault`）与 `bundled-plugins/<pluginId>/` 扁平只读发现、同 ID 最高 SemVer 告警、用户 NuGet 覆盖与卸载回退 | **PASS** | `git diff -- *.csproj Directory.Packages.props` 零变动；`git grep -in mirror -- src/` 仅 1 处既有文档注释，零业务硬编码；`dotnet build Dotrack.sln -c Release` `0 Warning / 0 Error`；`dotnet test Dotrack.sln -c Release --no-build` **510/510 PASS**（`net8.0` + `net10.0`，含新增 `BundledDefault` 2 组与 `BundledPluginsTests` 4 组）；5 个核心 `.nupkg` 刷新至 `artifacts/dotrack-feed` 且 `Dotrack.Plugins.sln` 244/244 单测零警告通过 |
| `A02` | `scripts/build-bundle.sh` 通用支持 `--plugin`（可重复）/ `--rid` / `--default-relay` / `--bundle-name` / `--output`，产出含完整 `dotrack/{net8.0,net10.0}` 与 `defaults/config.json`、零 NuGet 包装元数据的 `.zip`/`.tar.gz` 及 `checksums.txt` | **PASS** | `bash -n scripts/build-bundle.sh` 通过（纯 LF）；实测 `scripts/build-bundle.sh --rid win-x64,linux-x64 --skip-tests` 零错产出 `dotrack-plugin-mirror-bundle-0.1.0-win-x64.zip`（40,059,210 字节，13 项，SHA-256 `a571248c7c2856190cc9cc263fc43c2b5bb1a9b7c6f10cb07399975567b9f729`）与 `dotrack-plugin-mirror-bundle-0.1.0-linux-x64.tar.gz`（SHA-256 `b4ae4d516ad4dd0f649c233f53b3dcd03232bcf0ad92dcef9bfca77b9958e44c`，`dotrack` 保持 `-rwxr-xr-x`），`checksums.txt` 2/2 OK；零 `.nuspec`/`_rels`/`[Content_Types].xml` 泄露 |
| `A03` | `install.sh` / `install.ps1` 支持同版本零 HTTP 请求跳过下载、已就绪插件跳过重装及 `--force`/`-Force` 强制重下 | **PASS** | `sh -n install.sh` 与 PowerShell AST 解析通过；本地临时 `python -m http.server` 实测 Windows `install.ps1` 与 Docker `golang:1.25` `install.sh`：首次 2 GET 安装 `0.0.2` → 二次运行 **0 GET** 跳过 → `--force`/`-Force` 2 GET 覆盖 → `--with`/`-With dotrack-plugin-mirror` 已就绪零重复下载 |
| `A04` | 通过本地临时 `python -m http.server` 在 Windows 与无 `.NET SDK`/无 `libicu` 的 Docker Linux 裸机解压即用（零 runtime、零 PowerShell、零 `plugin install`），不污染 `<DataDir>/plugins.json`，完成只读卸载保护、NuGet 覆盖/回退与配置覆盖/回退，测后关闭临时服务且未上传 OBS | **PASS** | **Windows 裸机**（干净 `DOTRACK_HOME`，`DOTNET_ROOT=""`）：HTTP 下载 + SHA-256 校验 + 解压直接执行 `dotrack.exe --version`（`0.0.2`）、`plugin list`（`[bundled]` / JSON `"installKind": "bundled"`，确认未生成 `plugins.json`）、`config list --output json`（`mirror:relayUrl` 来源 `BundledDefault`）、`mirror --help`（Stage 2 ALC 激活 + SHA-256 通过）、`doctor --skip-network --output json`（`healthy: true`, `15/15 PASS`）；`plugin uninstall` 拒绝删除只读内置包（exit `1`）；`plugin install <local.nupkg>` 覆盖为 `"installed"`；再次 `plugin uninstall` 自动回退 `"bundled"`；`config set`/`unset` 覆盖与回退 `BundledDefault` 全通过。<br>**Docker Linux 裸机**（`golang:1.25` Debian 13，`dotnet: not installed`，`libicu: not installed`，**未设 `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT`**）：HTTP 下载 + `sha256sum -c` + `tar -xzf` 验证 `./dotrack` `-rwxr-xr-x`、`--version`、`plugin list`（`[bundled]`，无 `plugins.json`）、`config list --output json`（`BundledDefault`）、`mirror --help`、`doctor --skip-network --output json`（`healthy: true`）与 `plugin uninstall` 只读保护拒绝全通过。测试结束已关闭 `http.server` 并清理全部临时目录 |

## Lead review findings and fixes / 合流审查发现与处理

1. **Linux 极简容器无 `libicu` 兼容修正**：`T02` 实测发现 `<workspace>/dotrack/scripts/publish-host-binaries.sh:203` 为 `-p:InvariantGlobalization=false`，会导致无 `libicu` 容器（如 `golang:1.25`）必须手动设置 `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`。Lead 在 `T03` 修正为 `-p:InvariantGlobalization=true`，并在无 `libicu`、无任何额外环境变量的 `golang:1.25` 容器中复测全部命令通过。
2. **工作区与构建边界确认**：未触碰用户本地未跟踪文件 `tmp-readme.md`；未上传 OBS、未推送远端仓库。

## Verdict / 结论

- **验收结论**：**通过（Accepted）**，`A01`–`A04` 全部满足，批准按第 1 期独立批次分别提交 `dotrack` 与 `dotrack-plugins` 工作区变更，并进入第 2 期（`20261220-mirror-multihost-and-join-token`）。
