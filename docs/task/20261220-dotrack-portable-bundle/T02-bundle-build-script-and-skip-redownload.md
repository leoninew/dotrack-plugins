# Task / 子任务 T02：bundle-build-script-and-skip-redownload

最后修改时间: 2026-12-20 11:59:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261220-dotrack-portable-bundle.md`、`docs/plan/20261220-dotrack-portable-bundle.md`（`rev1`）
- 交付与验收：新增通用绿色二进制发行包打包脚本 `scripts/build-bundle.sh`，并为 `../dotrack/scripts/install.{sh,ps1}` 增加已安装同版本跳过下载逻辑，满足 `A02`、`A03`
- 工作范围与直接依赖：仅写 `<workspace>/dotrack-plugins/scripts/build-bundle.sh`、`<workspace>/dotrack/scripts/install.sh`、`<workspace>/dotrack/scripts/install.ps1` 与本任务文档；**严禁修改 `../dotrack/{src,tests}/**`**（归 `T01`）与 `dotrack-plugins/plugins/**`
- 技术方案与检查：
  1. **通用绿色二进制包脚本 `scripts/build-bundle.sh`**（Bash 3.2+ 兼容，纯 LF）：
     - 选项：`--plugin <name>`（可重复，默认 `dotrack-plugin-mirror`）、`--bundle-name <name>`（单插件默认 `<packageId>-bundle`，多插件默认 `dotrack-bundle`）、`--version <semver>`（默认 `0.1.0`）、`--host-version <semver>`（默认 `0.0.2`）、`--dotrack-repo <dir>`（默认 `../dotrack`）、`--rid <csv>`（默认 `win-x64,linux-x64,linux-arm64,osx-arm64,osx-x64`）、`--default-relay <url>`（默认 `https://relay.example.com`，传 `""` 跳过写入 `defaults/config.json`）、`--output <dir>`（默认 `./artifacts/bundle-dist`）、`--skip-tests`；
     - 组装扁平绿色包目录 `<bundleName>-<version>-<rid>/`：
       - 根目录：`dotrack.exe`（Windows）或 `dotrack`（Unix `0755`）；
       - `defaults/config.json`（当 `--default-relay` 非空时写入 `{"mirror":{"relayUrl":"<url>"}}`，纯非机密）；
       - `bundled-plugins/<packageId>/`：完整解包 `.nupkg` 中的 `dotrack-plugin.json` 与 `dotrack/` 全部子目录（**严禁删减 `net8.0`/`net10.0`，保障清单 SHA-256 完整性校验通过**），不包含 `.nuspec`/`[Content_Types].xml`/`_rels`/`package` 等 NuGet 包装元数据；
     - Windows 打 `.zip`，Linux/macOS 打 `.tar.gz`，在输出目录生成并自检 `checksums.txt`（`sha256sum -c`）。
  2. **安装脚本同版本防重复下载（`../dotrack/scripts/install.sh` & `install.ps1`）**：
     - `install.sh` 增加 `--force`、`install.ps1` 增加 `-Force`；
     - 下载主机前检查目标路径 `$INSTALL_DIR/dotrack[.exe]` 是否已存在且 `--version` 输出匹配目标版本（如 `Dotrack (dotrack) <ver>`）：已匹配且未传 `--force`/`-Force` 时跳过下载与解压并明确提示；
     - 若传了 `--with <plugin>` 且 `dotrack plugin list` 中已存在该插件（`[enabled]` 或 `[bundled]`）且未传 `--force`/`-Force`，直接跳过重复安装；
     - 用本地 `python -m http.server` 在 Windows 与 Docker Linux 实测首次下载 + 二次跳过下载 + `--force` 强制重下！
  3. **必跑验证**：
     - Git Bash `bash -n scripts/build-bundle.sh` 与 `sh -n ../dotrack/scripts/install.sh` 均返回 `0`（纯 LF）；
     - PowerShell 语法解析 `../dotrack/scripts/install.ps1` 无错；
     - 实测 `bash scripts/build-bundle.sh --rid win-x64,linux-x64 --skip-tests` 产出两个归档与 `checksums.txt`（2/2 OK）并检查归档内目录树符合扁平契约；
     - 实测 `install.ps1` 与 `install.sh` 对本地 `python -m http.server` 首次下载 + 二次跳过零下载。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `P1-T02-1`，执行者 `Go中继开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 258`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（`10b3d29`）与 `<workspace>/dotrack`（`44942bc`）
- 回报位置与渠道：本任务文档「进展与交付」节及 Conflua 频道 `<internal-id>`（`message_publish` @ `产品`）
- 接收记录：2026-12-20 11:54，`Go中继开发（<internal-id>）` 接收 `P1-T02-1`（频道任务 `T51`），基线 `dotrack-plugins @ 10b3d29` + `dotrack @ 44942bc`，开始编写 `scripts/build-bundle.sh` 并为 `../dotrack/scripts/install.{sh,ps1}` 补齐同版本跳过与 `--force`/`-Force` 防重复下载逻辑。

## Progress and submission / 进展与交付

- 进展与阻塞：已完成全部脚本实现与 Windows + Docker Linux 实测验证，无阻塞，待产品验收。
- 交付：
  - `<workspace>/dotrack-plugins/scripts/build-bundle.sh`（Bash 3.2+ 兼容，纯 LF）：
    - 支持 `--plugin`（可重复，默认 `dotrack-plugin-mirror`）、`--bundle-name`（单插件默认 `<packageId>-bundle`，多插件默认 `dotrack-bundle`）、`--version`（默认 `0.1.0`）、`--host-version`（默认 `0.0.2`）、`--dotrack-repo`（默认 `../dotrack`）、`--rid`（可重复/逗号分隔，默认 `win-x64,linux-x64,linux-arm64,osx-arm64,osx-x64`）、`--default-relay`（默认 `https://relay.example.com`，传 `""` 跳过写入 `defaults/config.json`）、`--output`（默认 `./artifacts/bundle-dist`）、`--skip-tests`；
    - 复用 `scripts/pack-plugins.sh` 与 `../dotrack/scripts/publish-host-binaries.sh`，组装扁平目录 `<bundleName>-<ver>-<rid>/`：包含 `dotrack.exe` / `dotrack`（在跨平台打 `.tar.gz` 时通过 Python `tarfile` 强制保证 `0755` 可执行位与普通文件 `0644`）、`defaults/config.json`（仅非机密 `{"mirror":{"relayUrl":"..."}}`）与 `bundled-plugins/<packageId>/`（完整保留 `dotrack-plugin.json` 及 `dotrack/net8.0/`、`dotrack/net10.0/` 全部文件，剔除 `.nuspec`/`[Content_Types].xml`/`_rels`/`package`）；
    - Windows 打 `.zip`，Linux/macOS 打 `.tar.gz`，在输出目录生成并 `sha256sum -c` 自检 `checksums.txt`。
  - `<workspace>/dotrack/scripts/install.sh`（POSIX `sh`，纯 LF）：新增 `--force`（及 `DOTRACK_FORCE`）；下载前校验已有 `$INSTALL_DIR/dotrack --version` 首个版本字段，与目标版本一致且未传 `--force` 时零 HTTP GET 跳过下载并清晰提示；处理 `--with <plugin>` 前校验 `dotrack plugin list`，目标插件已呈 `[enabled]` 或 `[bundled]` 且未传 `--force` 时跳过重复安装。
  - `<workspace>/dotrack/scripts/install.ps1`（PowerShell 5.1+ / pwsh 7+）：新增 `-Force`（及 `DOTRACK_FORCE`）；下载前校验已有 `dotrack.exe --version`，版本匹配且未传 `-Force` 时零 HTTP GET 跳过下载并提示；处理 `-With` 时检查 `dotrack plugin list` 中 `[enabled]`/`[bundled]` 状态跳过重复安装。
- 版本和证据：
  - 工作区严格隔离：`dotrack-plugins` 仅新增 `scripts/build-bundle.sh` 与更新本任务文档；`dotrack` 仅修改 `scripts/install.sh` 与 `scripts/install.ps1`（未提交、未推送、未上传 OBS）。
- 检查和验收：
  - 纯 LF 检查：`build-bundle.sh` 与 `install.sh` 均 0 个 `\r` 字节；
  - 语法检查：`bash -n scripts/build-bundle.sh`（rc=0）、`sh -n ../dotrack/scripts/install.sh`（rc=0）、PowerShell AST 解析 `../dotrack/scripts/install.ps1`（`PS1_PARSE_OK`）；
  - 打包实测：`bash scripts/build-bundle.sh --rid win-x64,linux-x64 --skip-tests` 产出 `dotrack-plugin-mirror-bundle-0.1.0-win-x64.zip`（13 项）与 `dotrack-plugin-mirror-bundle-0.1.0-linux-x64.tar.gz`（20 项，`dotrack` 权限 `0o755`），`checksums.txt` 2/2 OK；归档内含 `dotrack[.exe]`、`defaults/config.json`、`bundled-plugins/dotrack-plugin-mirror/dotrack-plugin.json` 与完整 `dotrack/{net8.0,net10.0}/*`，0 个 NuGet 包装元数据文件；
  - 临时 `python -m http.server` 防重复下载实测（测完已关闭服务并清理临时目录）：
    - Windows `install.ps1`（`DOTNET_ROOT=""`）：首次安装 2 次 HTTP GET + `dotrack.exe --version` 输出 `Dotrack (dotrack) 0.0.2` → 二次同版本 **0 次 HTTP GET** 跳过 → `-Force` 2 次 HTTP GET 正常覆盖 → `-With dotrack-plugin-mirror` 跳过主机与已安装插件（0 次 HTTP GET）；
    - Docker Linux `golang:1.25`（无 `.NET SDK`，`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`）`install.sh`：首次安装 2 次 HTTP GET + `dotrack --version` 输出 `Dotrack (dotrack) 0.0.2` → 二次同版本 **0 次 HTTP GET** 跳过 → `--force` 2 次 HTTP GET 正常覆盖 → `--with dotrack-plugin-mirror` 跳过主机与已安装插件（0 次 HTTP GET）。
- 风险与未完成项：
  - 供 `T03` 注意的联动发现：`../dotrack/scripts/publish-host-binaries.sh:203` 当前传 `-p:InvariantGlobalization=false`（不在 `T02` 写范围内），因此在无 `libicu` 的极简 Linux 容器（如 `golang:1.25`）直接执行 `dotrack` 若未设 `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` 会报缺失 `libicu`；`T03` 裸机验收时可结合 `T01` 决定是否将其切回 `InvariantGlobalization=true` 或保留 `libicu` 前置说明。
