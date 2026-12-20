# Task / 任务：T02 删除历史引导脚本并同步仓库文档与使用手册

最后修改时间: 2026-12-20 13:26:00

## 元信息

- **批次**：`20261220-mirror-compat-cleanup`
- **负责人**：`底座开发`（`<internal-id>`）
- **工作仓库**：`<workspace>/dotrack-plugins`（基线 `6d55438`）
- **依赖**：无（与 `T01` 并行）
- **可写范围（严格隔离）**：
  - 删除：`scripts/dotrack-plugin-mirror-agent.bat`、`scripts/dotrack-plugin-mirror-agent.sh`、`scripts/dotrack-plugin-mirror-client.bat`、`scripts/dotrack-plugin-mirror-client.sh`
  - 更新：`README.md`、`docs/guides/mirror-usage.md`、`AGENTS.md`
  - 更新：`docs/task/20261220-mirror-compat-cleanup/T02-scripts-and-docs-cleanup.md`
- **禁止修改**：`plugins/**`、`tests/**`、`relays/**`、`protocol/**`、`scripts/build-bundle.sh`、`scripts/build-relay.sh`、`scripts/pack-plugins.sh`、`../dotrack/**`。
- **禁止执行**：`git commit`、`git push`、OBS 上传。

## 任务清单

### 1. 删除 4 份历史引导脚本
- 使用 `git rm`（或删除文件）移除以下 4 份旧脚本（其内部依赖即将移除的 `setup agent`/`setup client` 命令，已由绿色便携包 `scripts/build-bundle.sh` 全面替代）：
  - `scripts/dotrack-plugin-mirror-agent.bat`
  - `scripts/dotrack-plugin-mirror-agent.sh`
  - `scripts/dotrack-plugin-mirror-client.bat`
  - `scripts/dotrack-plugin-mirror-client.sh`

### 2. 同步更新 `README.md`、`docs/guides/mirror-usage.md`、`AGENTS.md`
逐篇核查并清理所有已删除命令/选项/脚本的说明，对齐最终极简产品模型：
1. **彻底移除已删除项引用**：
   - 严禁再推荐或列出 `dotrack mirror setup` / `setup agent` / `setup client` / `init`、`dotrack mirror invite`、`dotrack mirror agent`、`dotrack mirror pair`、`trust pending` / `trust approve` / `trust reject`、`caller-token`、`--auth-mode`、`--allow-no-caller-token`、`DOTRACK_MIRROR_CALLER_TOKEN`、`DOTRACK_MIRROR_JOIN_CODE`、`pending-pairings.json`、`pair-decisions.json` 及 `scripts/dotrack-plugin-mirror-{agent,client}.{bat,sh}`。
2. **准确呈现收口后的极简体验**：
   - **被控机唯一入口 `dotrack mirror up`（默认后台常驻 + 出码）**：
     - 首次运行：`dotrack mirror up`（自动后台启动并输出 15 分钟 `dmj1_...` 与可复制的 `dotrack mirror join <dmj1_...>` 命令，立即返回不占终端）；
     - 新增第二台控制机：再次执行 `dotrack mirror up`（检测运行中隧道，零中断复用并签发新 `dmj1_...`）；
     - 断开后重连且无需新口令：`dotrack mirror up --no-join-code`；
     - 接入码管理：`dotrack mirror up --list-codes`（查看未过期码元数据，零明文）与 `dotrack mirror up --clear-codes`（清空全部待用接入码）；
     - 调试/容器/无用户级服务管理器场景：`dotrack mirror up -f`（或 `--foreground`，支持 `i`/`s`/`q` 热键与 `--events-json`）；
     - 后台服务运维：`dotrack mirror service status|logs|stop|start|uninstall`（注明后台启动器内部执行 `dotrack --profile <profile> mirror up --foreground --no-join-code --skip-probe`）。
   - **控制机唯一配对入口 `dotrack mirror join`**：
     - `dotrack mirror join <dmj1_...> --as <alias>`（或 `echo <dmj1_...> | dotrack mirror join - --as <alias>`），唯一信任来源为 Ed25519 密钥对 + `dmj1_...` 口令与指纹钉扎；
     - 多机管理 `hosts` / `use` / `-t <alias>` / `cp <alias>:` 与 `dm` / `dm.cmd` 快捷垫片。
   - **极简安全与凭据说明**：
     - 全链路强制 Ed25519 设备鉴权（默认开启 E2EE），无静态 `callerToken`；
     - `dotrack mirror trust list|revoke` 管理已信任控制机；
     - `dotrack mirror auth set|show|clear relay-api-token` 仅用于可选的中继 HTTP 管理接口 Bearer 鉴权。
3. **`AGENTS.md` 同步**：
   - 目录结构中 `scripts/` 描述移除旧的 `dotrack-plugin-mirror-{agent,client}.{bat,sh}`，改为列出 `build-relay.sh`、`pack-plugins.sh`、`build-bundle.sh`；
   - 架构硬约束中机密凭据列表移除 `callerToken`（保留 `device-private-key`、`device-grant-token:*`、`relay-api-token`）。
4. **`README.md` 导航同步**：
   - 在文档索引/演进说明中确保所有相对 Markdown 链接有效，且可预留或指向本批次 `docs/intent/20261220-mirror-compat-cleanup.md` 与 `docs/plan/20261220-mirror-compat-cleanup.md`。

## 必跑自查（验收前实测并回写结果）

```bash
# 1. 确认 4 份旧脚本已删除，其余 3 份核心脚本完好
ls -la scripts/

# 2. 扫描残留旧命令/旧脚本/旧命名（目标：0 命中）
grep -rnE "mirror (setup|invite|pair|agent\b)|trust (pending|approve|reject)|caller-token|callerToken|--auth-mode|--allow-no-caller-token|dotrack-plugin-mirror-(agent|client)\.(bat|sh)|DotRack|dotrack-mirror-plugin" README.md docs/guides/mirror-usage.md AGENTS.md

# 3. 核查代码块围栏平衡与 README 相对链接全通
```

## 交付记录（由执行人回写）

- **状态**：已完成（待 `@产品` 验收；未执行 `git commit`/`git push`/OBS 上传）
- **负责人**：`底座开发`（`<internal-id>`），分配编号 `C-T02-1`，频道任务 `T15`（`<internal-id>`）
- **工作区基线**：`<workspace>/dotrack-plugins`（`6d55438`）
- **已删除文件（`git rm`）**：
  - `scripts/dotrack-plugin-mirror-agent.bat`
  - `scripts/dotrack-plugin-mirror-agent.sh`
  - `scripts/dotrack-plugin-mirror-client.bat`
  - `scripts/dotrack-plugin-mirror-client.sh`
- **已保留脚本**：`scripts/build-bundle.sh`、`scripts/build-relay.sh`、`scripts/pack-plugins.sh`（及 `.gitkeep`）完好未动。
- **已更新文档**：
  - `AGENTS.md`（`scripts/` 清单替换为 `build-relay.sh`/`pack-plugins.sh`/`build-bundle.sh`；机密凭据清单移除 `callerToken`）
  - `README.md`（全面同步收口后的 `mirror up` 默认后台常驻+出码、`-f|--foreground`、`--no-join-code`、`--list-codes`/`--clear-codes`、`mirror join <dmj1_...>`、`trust list|revoke`、`auth` 仅管理 `relay-api-token`；移除全部已删命令与旧脚本引用；导航补入 `20261220-mirror-compat-cleanup` 意图与计划链接）
  - `docs/guides/mirror-usage.md`（彻底清理旧 `setup`/`init`/`invite`/`agent`/`pair`/`trust pending|approve|reject`/`caller-token`/`--auth-mode`/`--allow-no-caller-token`/`DOTRACK_MIRROR_CALLER_TOKEN`/`DOTRACK_MIRROR_JOIN_CODE`/`--background` 及旧脚本引用，重写 §1.2、§1.4 启动器说明、§2、§3、§4.1/4.3/4.4/4.5、§7、§8.1/8.2 以对齐极简模型）
  - `git diff --stat README.md docs/guides/mirror-usage.md AGENTS.md`：`3 files changed, 88 insertions(+), 161 deletions(-)`
- **边界隔离**：仅操作上述授权文件，未触碰 `plugins/**`、`tests/**`、`relays/**`、`protocol/**`、`scripts/build-*.sh`、`scripts/pack-plugins.sh`、`../dotrack/**`。
- **必跑自查结果**：
  1. `scripts/` 内容：`.gitkeep`、`build-bundle.sh`、`build-relay.sh`、`pack-plugins.sh`（4 份旧脚本已移除）；
  2. 旧命令/选项/脚本/旧命名正则扫描（含 `mirror (setup|invite|pair|agent\b)`、`trust (pending|approve|reject)`、`caller-token`、`callerToken`、`--auth-mode`、`--allow-no-caller-token`、`DOTRACK_MIRROR_CALLER_TOKEN`、`DOTRACK_MIRROR_JOIN_CODE`、`pending-pairings.json`、`pair-decisions.json`、`--background`、`dotrack-plugin-mirror-(agent|client).(bat|sh)`、`DotRack`、`dotrack-mirror-plugin`）：**`0` 命中**；追加裸词扫描 `` `setup`|`invite`|`init`|`pair`|6 位确认码|K7M9-P2XQ|mirror init ``：**`0` 命中**；
  3. 代码块围栏平衡：`README.md` 10 个（5 对）、`docs/guides/mirror-usage.md` 72 个（36 对）、`AGENTS.md` 2 个（1 对），全部平衡且无非法围栏语言；
  4. `README.md` 全部相对 Markdown 链接检查：**`41/41 OK`（broken=0）**。
