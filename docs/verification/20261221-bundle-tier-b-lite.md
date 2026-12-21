# Verification / 验证：20261221-bundle-tier-b-lite

最后修改时间: 2026-12-21 17:33:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- 意图与计划：[docs/intent/20261221-bundle-tier-b-lite.md](../intent/20261221-bundle-tier-b-lite.md)、[docs/plan/20261221-bundle-tier-b-lite.md](../plan/20261221-bundle-tier-b-lite.md)
- 频道任务：`T13`（`<internal-id>` / `alloc-tier-b-01`，执行者 `开发`，主责审查、规则纠偏与容器/全量 E2E 复验 `产品`）
- 实际修改范围（12 个文件，零改动 `../dotrack`）：
  - `scripts/slim-bundled-plugin.py`（新增 `build_cotrim_targets_xml` / `write_cotrim_targets` 及 `--emit-cotrim-targets`、`--exclude-from-single-file`）
  - `scripts/test_slim_bundled_plugin.py`（新增 3 项 `cotrim.targets` 生成与 CLI 校验单测；按 `testing-policy` 清理实现细节反向断言与尾部空行）
  - `scripts/build-bundle.sh`（新增 `--variant standard|lite`、`--variant lite` 与 `--host-dist` 冲突拦截、通过 `CustomAfterMicrosoftCommonTargets` 联合 `TrimMode=partial` 发布单文件宿主并开启 `--exclude-from-single-file` 避免重复打包插件 DLL；主责审查清理 `elif [[ -n "${HOST_DIST}" ]]` 内误粘贴的 18 行死代码）
  - `tests/Dotrack.Plugin.Mirror.E2E.Tests/MirrorE2EFixture.cs`（新增 `DOTRACK_E2E_PORTABLE_BIN` 按需便携二进制集成验证开关，未设置时 100% 沿用默认行为）
  - `.github/workflows/release-mirror-plugin.yml`（6 平台矩阵同时构建 `standard` + `lite` 共 12 份归档并汇总至统一 `checksums.txt`；按用户反馈与 `testing-policy` 红线移除冗余 `Setup Go`、重复 E2E 及静态/反向文件断言，仅保留 `linux-x64` 双变体正向运行期冒烟）
  - `README.md`、`AGENTS.md`、`docs/guides/mirror-usage.md`、`agent-plugins/dotrack-mirror/skills/dotrack-mirror/SKILL.md`（`17,843` B ≤ `24,000` B）
  - `docs/intent/20261221-bundle-tier-b-lite.md`、`docs/plan/20261221-bundle-tier-b-lite.md` 与本验证文档

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | 主责独立构建 `bash scripts/build-bundle.sh --variant lite --plugin dotrack-plugin-mirror --rid win-x64,linux-x64 --skip-tests`：`dotrack-plugin-mirror-lite-0.2.3-win-x64.zip` = **`10,252,603 B` (`9.78 MiB`)**（较基线 `38.32 MiB` 缩减 **-74.5%**，解压 `15.72 MiB`），`dotrack-plugin-mirror-lite-0.2.3-linux-x64.tar.gz` = **`10,526,135 B` (`10.04 MiB`)**（较基线 `38.27 MiB` 缩减 **-73.8%**，解压 `17.63 MiB`）；`checksums.txt` 双包通过；`git -C ../dotrack status` 零修改。 |
| A02 | 通过 | 主责设置 `DOTRACK_E2E_PORTABLE_BIN` 指向解压后的 `9.78 MiB` `win-x64` `lite` 便携二进制运行全量 `Dotrack.Plugin.Mirror.E2E.Tests (net10.0)`：**18/18 PASS**（3m 30s，零删减断言，覆盖 `up`/`join`/`exec(E2EE)`/`push`/`pull`/`cp -R -z`/`jobs`/`hosts remove` 自撤销/`status`/`disconnect`/`--output json`）；默认非便携模式 `dotnet build`（零警告）与双目标单测 142/142 回归全绿。 |
| A03 | 通过 | 主责在真实 Debian 12 容器（`teleport-agent-shell` 镜像）实测 `10.04 MiB` `linux-x64` `lite` 便携包：`--version`、`plugin list`（`[bundled]`）、`doctor --skip-network --output json`（`"healthy": true`）、`mirror status --output json`（`"ok": true`）、`mirror device init --allow-cleartext-fallback --output json`（Ed25519 密钥与指纹生成成功）及 `mirror up --help` 全部通过。 |
| A04 | 通过 | `.github/workflows/release-mirror-plugin.yml`、文档与 `dotrack-mirror` skill 已同步更新并清晰区分标准版（`*-bundle-*`）与轻量专版（`*-lite-*`）；工作流按 `testing-policy` 保持仅做正向行为冒烟（无 `Setup Go` 重复 E2E、无反向/静态布局断言）；`python scripts/agent.py check` 派生清单零漂移、`pytest` **56/56 PASS**。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `git diff --check` & `bash -n scripts/build-bundle.sh` | **PASS** |
| `python scripts/agent.py check` & `uv run --with pytest python -m pytest scripts/test_slim_bundled_plugin.py scripts/test_agent.py -q` | **PASS**（派生清单零漂移，`SKILL.md` = `17,843` B，**56 passed**） |
| `bash scripts/build-bundle.sh --variant lite --plugin dotrack-plugin-mirror --rid win-x64,linux-x64 --skip-tests --output ./artifacts/lead-verify-tier-b` | **PASS**（`win-x64 .zip` **`9.78 MiB`**、`linux-x64 .tar.gz` **`10.04 MiB`**、`checksums.txt` OK） |
| `docker run --rm ... teleport-agent-shell`（Debian 12 实测 `linux-x64` `lite`） | **PASS**（`LINUX_TIER_B_LITE_SMOKE_PASS`） |
| `DOTRACK_E2E_PORTABLE_BIN=<win-x64-lite>/dotrack.exe dotnet test tests/Dotrack.Plugin.Mirror.E2E.Tests/Dotrack.Plugin.Mirror.E2E.Tests.csproj -f net10.0 -c Release --no-build` | **PASS**（**18/18**，3m 30s） |
| 默认非便携模式回归（`dotnet build Dotrack.Plugins.sln -c Release` + `Dotrack.Plugin.Mirror.Tests`） | **PASS**（0 Warning(s), 0 Error(s)；`net8.0` 142/142 + `net10.0` 142/142） |
| `git -C ../dotrack status --short` | **PASS**（零修改） |

## Risks and conclusion / 风险与结论

- **结论**：档位 B（`A01`–`A04`）全部通过主责独立实测与 `testing-policy` 合规审查，批准作为步骤 2 阶段性提交收口 `T13`。
- **兼容边界说明**：`lite` 专版按 `Dotrack.Host + dotrack-plugin-mirror` 联合可达子图裁剪 BCL，仅承诺支持内置 `dotrack-plugin-mirror` 及其升级；需要动态安装任意第三方插件的用户请使用同版标准便携包（`dotrack-plugin-mirror-bundle-*`，`~32.8 MiB`）。
