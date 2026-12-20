# Task / 子任务 T02：docs-refresh

最后修改时间: 2026-12-20 12:38:00

## Review status / 审查状态

Accepted

## Parent and scope / 父任务与范围

- 总意图与权威总计划：`docs/intent/20261220-mirror-service-and-shortcuts.md`、`docs/plan/20261220-mirror-service-and-shortcuts.md`（`rev1`）
- 交付与验收：更新 `README.md` 与 `docs/guides/mirror-usage.md`，清晰呈现「绿色便携包开箱即用」与「NuGet 插件生态」双渠道，以及第 1–3 期落地的完整日常工作流（`up`/`join`/`hosts`/`use`/`cp`/`service`/`shortcut`/`dm`/`status`/`disconnect`），满足 `A03`
- 工作范围与直接依赖：仅写 `<workspace>/dotrack-plugins/README.md`、`<workspace>/dotrack-plugins/docs/guides/mirror-usage.md` 与本任务文档；**严禁修改 `plugins/**`、`tests/**`、`relays/**`、`scripts/**` 与 `../dotrack/**`**
- 技术方案与检查：
  1. 遵守仓库文档约定：命令示例统一使用 Bash 语法与 `bash` 代码块（Windows 路径用正斜线），不写虚构功能，严格对齐第 1–3 期已实现与本期规格：
     - 双渠道安装：绿色便携包（`scripts/build-bundle.sh` 产出，解压即用、内置 `defaults/config.json` 与 `bundled-plugins/dotrack-plugin-mirror/`、用户 NuGet 安装优先覆盖、卸载自动回退）与传统 `dotrack plugin install dotrack-plugin-mirror` NuGet 通道；
     - 极简配对流程（A 机 → B 机 3 步闭环）：
       1. 被控机 A：`dotrack mirror up`（或 `dotrack mirror up --background` 后台常驻），输出自包含 `dmj1_...`（15 分钟有效；前台按 `i`+Enter 热签发、重复运行 `up` 智能复用不抢占隧道）；
       2. 控制机 B：`dotrack mirror join <dmj1_...> --as win`（一步配对、指纹钉扎、自动 E2EE 与 `PING`）；
       3. 控制机 B 执行与传文件：`dotrack mirror exec -- whoami`、`dotrack mirror cp ./file.txt win:file.txt`；
     - 一控多多机管理：`dotrack mirror hosts`（`ls`、`--probe`）、`dotrack mirror use <alias>`、`dotrack mirror hosts rename/remove`、`-t <alias>` 跨中继自动路由；
     - 后台服务与快捷方式：`dotrack mirror service <install|uninstall|start|stop|status|logs>`（Windows 用户级 `schtasks` / Linux `systemd --user` / macOS `launchd`）、短别名 `dotrack m` / `dotrack m x -- <cmd>`、`dotrack mirror shortcut install` 生成 `dm`（`dm hostname`、`dm @win hostname`、`dm cp ./a win:a`）；
     - 观测与双向断开（未来可视化契约）：`dotrack mirror status`、`dotrack mirror disconnect --stream|--device [--revoke]|--agent|--host`、`--events-json` 与 `<DataDir>/mirror/runtime-state.json`（零机密、`"schemaVersion": 1`）；
     - 明确保留既有 `setup agent|client`、`invite --list|--clear`、`pair`、`trust` 高级运维命令索引。
  2. **必跑核对**：核对所有命令名、选项名、文件路径与第 1–3 期规格文档 100% 一致，无旧命名（`DotRack`/`dotrack-mirror-plugin`）残留。

## Handoff and reception / 交接与接收

- 分配与授权：分配编号 `P3-T02-1`，执行者 `底座开发`（`<internal-id>`），授权依据 `<internal-id>` `messageSeq: 258`
- 工作区、基线和前置版本：`<workspace>/dotrack-plugins`（`develop` @ `717846e`）
- 回报位置与渠道：本任务文档「进展与交付」节及 Conflua 频道 `<internal-id>`（`message_publish` @ `产品`）
- 接收记录：`底座开发`（`<internal-id>`）于 `2026-12-20 12:33` 接收 `P3-T02-1`，并将频道任务 `T58` 设为 `in_progress`

## Progress and submission / 进展与交付

- 进展与阻塞：已完成 `README.md` 与 `docs/guides/mirror-usage.md` 全面刷新及校验，无阻塞，提交 `@产品` 验收（未执行 `git commit`/`push`）。
- 交付：
  1. **`README.md`**：
     - 清晰呈现双渠道安装：**渠道 A 绿色便携包**（`scripts/build-bundle.sh`、内置自包含 `dotrack` + 零 `libicu` + `defaults/config.json` `BundledDefault` 层 + `bundled-plugins/dotrack-plugin-mirror/` `[bundled]` 只读插件、NuGet 覆盖与卸载回退）与 **渠道 B NuGet 插件生态**（`install.{sh,ps1}` 同版本/已就绪插件跳过下载与 `--force`/`-Force` + `dotrack plugin install dotrack-plugin-mirror`）；
     - 刷新三步极简上手（`up [--background|-d]` → `join <dmj1_...> --as win` → `exec`/`cp` + `shortcut install`/`dm`）；
     - 更新全量命令概览、构建与打包入口、发布渠道说明（明确绿色便携包当前为本地按需打包）及第 1–3 期 SpecFlow 文档导航与演进路线。
  2. **`docs/guides/mirror-usage.md`**：
     - 重组第 1 节：双渠道安装（§1.1）、三步极简配对 `up`/`join`/`exec`/`cp`（§1.2，含 `--background`/`-d`、智能复用、`i`/`s`/`q` 热键、`--events-json`、stdin `-` / `DOTRACK_MIRROR_JOIN_TOKEN`、指纹钉扎校验）、一控多多机管理与跨中继自动路由及 6 级配置解析优先级（§1.3）、三平台免管理员用户级后台服务 `mirror service`（§1.4）、短别名 `m`/`x` 与跨平台 `dm`/`dm.cmd` 快捷垫片 `mirror shortcut`（§1.5）、UI-Ready 控制面 `status`/`disconnect`/`--events-json`/`runtime-state.json`/`control-commands.json`（§1.6）、高级兼容命令 `setup`/`invite`（§1.7）与网络/标识符约束（§1.8）；
     - 同步 §2 默认目标提示、§9.1 `join_token` 夹具说明及 §9.2 `scripts/build-bundle.sh` 打包命令；完整保留既有统一 Ed25519、策略/E2EE/后台任务、生产三模式、凭据安全、退出码与文件/目录传输章节。
- 版本和证据：
  - 基线 `<workspace>/dotrack-plugins` `develop` @ `717846e`（未提交）；
  - 严格隔离仅修改 `README.md`、`docs/guides/mirror-usage.md` 与本任务文档（`git diff --stat README.md docs/guides/mirror-usage.md`：`2 files changed, 272 insertions(+), 96 deletions(-)`）；未触碰 `plugins/**`、`tests/**`、`relays/**`、`scripts/**` 与 `../dotrack/**`。
- 检查和验收：
  - 旧命名扫描（`DotRack` / `dotrack-mirror-plugin`，区分大小写）：`0` 命中；
  - 代码块围栏平衡检查：`README.md` 10 个（5 对），`docs/guides/mirror-usage.md` 82 个（41 对），全部为 `bash`/`text`/`json`/`nginx`/`caddy`；
  - `README.md` 全部 37 个相对 Markdown 链接校验：37/37 全部存在（`OK`）；
  - 与 `plugins/Dotrack.Plugin.Mirror/Commands/`（`up`/`join`/`hosts`/`use`/`status`/`disconnect`/`cp`）、`ControlPlaneModels.cs`、`MirrorSettings.cs`、`scripts/build-bundle.sh` 及第 1–3 期 SpecFlow 文档逐项核对一致。
- 风险与未完成项：
  - 第 3 期 `T01`（`service`/`up --background`/`m`/`x`/`shortcut`）由 `插件开发` 并行实现中，待 `T03` 合流验收时一并核对 `mirror service`/`mirror shortcut` 最终 CLI 文案与本手册一致性；
  - 第 3 期验收报告（`docs/verification/20261220-mirror-service-and-shortcuts.md`）待 `T03` 产出后可补入 `README.md` 文档导航。
