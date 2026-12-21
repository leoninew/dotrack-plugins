# Verification / 验证：20261221-bundle-tier-a-slim

最后修改时间: 2026-12-21 17:14:00

## Review status / 审查状态

Accepted

## Scope and integration / 范围与集成

- 意图与计划：[docs/intent/20261221-bundle-tier-a-slim.md](../intent/20261221-bundle-tier-a-slim.md)、[docs/plan/20261221-bundle-tier-a-slim.md](../plan/20261221-bundle-tier-a-slim.md)
- 频道任务：`T12`（`<internal-id>` / `alloc-tier-a-01`，执行者 `开发`，主责审查与容器补测 `产品`）
- 实际修改范围（8 个文件，零改动 `../dotrack`，NuGet `.nupkg` 维持双 TFM 与未裁剪官方依赖）：
  - `scripts/slim-bundled-plugin.py`（新增，纯 Python 标准库：单 TFM `net10.0` 裁剪、去 `*.pdb`、纯 `HintPath` 离线 ILLink 定向裁剪 `BouncyCastle.Cryptography.dll` 至 `61,952 B`、校验入口程序集 SHA-256 未变并重算 `checksum.filesHash`）
  - `scripts/test_slim_bundled_plugin.py`（新增，7 项 pytest 单元测试）
  - `scripts/build-bundle.sh`（Step 2 接入 `scripts/slim-bundled-plugin.py`，新增 `--keep-all-tfms` / `--keep-pdb` / `--no-trim-deps`）
  - `.github/workflows/release-mirror-plugin.yml`（强化 `linux-x64` 冒烟：断言无 `net8.0`/`.pdb`、`BouncyCastle.Cryptography.dll` `< 150 KiB` 及 `mirror device init` Ed25519 实测）
  - `README.md`、`AGENTS.md`、`docs/guides/mirror-usage.md`、`docs/plan/20261221-bundle-tier-a-slim.md` 与本验证文档

## Acceptance results / 验收结果

| 验收 ID | 结果 | 证据或未满足原因 |
| --- | --- | --- |
| A01 | 通过 | 主责独立运行 `bash scripts/build-bundle.sh --plugin dotrack-plugin-mirror --rid win-x64,linux-x64 --skip-tests`：`dotrack-plugin-mirror-bundle-0.2.3-win-x64.zip` = **`34,428,997 B` (`32.83 MiB`)**（基线 `38.32 MiB`，**-5.49 MiB / -14.3%**），`dotrack-plugin-mirror-bundle-0.2.3-linux-x64.tar.gz` = **`34,369,396 B` (`32.78 MiB`)**（基线 `38.27 MiB`，**-5.49 MiB / -14.3%**）；解压体积较基线降低 `11.32 MiB`（`50.27 → 38.95 MiB`）；`checksums.txt` 双包验证通过。 |
| A02 | 通过 | 便携包内 `bundled-plugins/dotrack-plugin-mirror/` 仅含 `dotrack/net10.0/`（无 `dotrack/net8.0/`、无 `*.pdb`），`BouncyCastle.Cryptography.dll` 从 `5,155,728 B` 精简至 **`61,952 B`（60.5 KiB，-98.8%）**；`dotrack-plugin.json` `targets` 收缩为 `net10.0` 且 `filesHash=e9bef39f0342e24316c5e0a54859237ea798308d902f594531ff538a5dcc2909` 与实际目录 100% 匹配。 |
| A03 | 通过 | 裁剪版 `BouncyCastle.Cryptography.dll`（`61,952 B`）覆盖运行全量 `Dotrack.Plugin.Mirror.Tests (net10.0)` **142/142 PASS**（含全部 8 份跨语言 RFC 8032/7748 夹具与阶段 3 `SymmetricUnbindTests`）；`win-x64` 本机与主责 Debian 12 容器（`teleport-agent-shell` 镜像）实测 `--version`、`plugin list`、`doctor --skip-network --output json`（`"healthy": true`）、`mirror device init --allow-cleartext-fallback --output json`（真实生成 Ed25519 密钥与指纹）全部通过。 |
| A04 | 通过 | `scripts/pack-plugins.sh` 产出的 `dotrack-plugin-mirror.0.2.3.nupkg` 仍完整保留 `net8.0 + net10.0` 双 TFM、未裁剪 `5,155,728 B` `BouncyCastle.Cryptography.dll` 与 `.pdb`；`build-bundle.sh` 保留 `--keep-all-tfms` / `--keep-pdb` / `--no-trim-deps` 并通过 `bash -n` 与 7 项 Python 单测；`../dotrack` `git status` 零修改。 |

## Check results / 检查结果

| 命令或检查 | 实际结果或未运行原因 |
| --- | --- |
| `git diff --check` | **PASS**（零空白与行尾异常） |
| `bash -n scripts/build-bundle.sh` | **PASS** |
| `uv run --with pytest python -m pytest scripts/test_slim_bundled_plugin.py scripts/test_agent.py -q` | **PASS**（**53 passed** in 3.84s） |
| `bash scripts/build-bundle.sh --plugin dotrack-plugin-mirror --rid win-x64,linux-x64 --skip-tests --output ./artifacts/lead-verify-tier-a` | **PASS**（`win-x64 .zip` `32.83 MiB`、`linux-x64 .tar.gz` `32.78 MiB`、`BC=61,952 B`、`checksums.txt` OK） |
| 裁剪版 `BouncyCastle.Cryptography.dll` 覆盖测试 `Dotrack.Plugin.Mirror.Tests (net10.0)` | **PASS**（**142/142**，7s） |
| `docker run --rm ... teleport-agent-shell`（Debian 12 实测 `linux-x64` 便携包） | **PASS**（`BC_SIZE=61952`、无 `net8.0`/`.pdb`、`DOCTOR_HEALTHY=true`、Ed25519 `device init` 成功、`mirror up --help` 核验通过） |
| `git -C ../dotrack status --short` | **PASS**（零修改） |

## Risks and conclusion / 风险与结论

- **结论**：档位 A（`A01`–`A04`）全部验证通过，零宿主改动、零生态风险，批准阶段性提交并进入步骤 2（`20261221-bundle-tier-b-lite`）。
- **无阻断风险**：纯 `HintPath` 离线 ILLink 方案无需在 CI `build-portable-bundles` 额外拉取 `Dotrack.Sdk`，具备离线确定性（实测与 `ProjectReference` PoC 产物 SHA-256 逐字节一致）。
