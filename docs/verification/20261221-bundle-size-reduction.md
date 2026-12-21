# Verification / 验证：20261221-bundle-size-reduction

最后修改时间: 2026-12-21 17:02:00

## Review status / 审查状态

Accepted（主责 `产品` 复核并补测 Debian 12 容器通过，`用户` 于 `messageSeq: 38` 拍板分两步落地档位 A → 档位 B）

## Scope verified / 验证范围

- **意图与计划**：
  - [docs/intent/20261221-bundle-size-reduction.md](../intent/20261221-bundle-size-reduction.md)
  - [docs/plan/20261221-bundle-size-reduction.md](../plan/20261221-bundle-size-reduction.md)（`rev-2`，`Accepted`）
- **子任务与分配**：
  - `T01`（`alloc-bundle-t01-01`）：[T01-baseline-anatomy.md](../task/20261221-bundle-size-reduction/T01-baseline-anatomy.md)
  - `T02`（`alloc-bundle-t02-01`）：[T02-tier1-tier2-poc.md](../task/20261221-bundle-size-reduction/T02-tier1-tier2-poc.md)
- **执行基线与隔离边界**：
  - 执行工作区：`<workspace>/dotrack-plugins-bundle-size`（分支 `conflua/bundle-size`，基准 `develop` `c5c40d4`，未合并回 `develop`，工作树保持干净）
  - 参照宿主仓：`<workspace>/dotrack`（`develop` `64f976f`，全程只读，核验 `git status` 零修改）
  - 所有实验产物与可复现脚本均存放于 `<workspace>/dotrack-plugins-bundle-size/artifacts/size-audit/`（`.gitignore` 忽略目录）
  - 工具链：`.NET SDK 10.0.403`（`net10.0` Runtime `10.0.14`）、`Go 1.25.8`、`Python 3.12.12`、`gzip 1.x`、`xz`、`zstd`

---

## 1. A01：0.2.3 基线便携包字节级构成拆解（T01）

### 1.1 总包与单文件宿主基线

按 `dotrack/scripts/publish-host-binaries.sh` 与 `scripts/build-bundle.sh` 现行参数（`Dotrack.Host 0.0.3` + `dotrack-plugin-mirror 0.2.3`）本地复现构建：

| 目标平台 | 基线归档格式 | 归档大小 | 解压总占用 | 单文件宿主 `dotrack(.exe)` | 宿主内部 `singlefilehost` 原生体+表头（未压） | 宿主内部 207 个托管 DLL（内部 zlib 后） | `bundled-plugins/`（未压 / DEFLATE-9） |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `win-x64` | `.zip` (DEFLATE-9) | `40,176,438 B` (**38.32 MiB**) | `52,712,611 B` (**50.27 MiB**) | `39,540,740 B` (37.71 MiB) | `10,003,277 B` (9.54 MiB) | `29,494,879 B` (28.13 MiB) | `13,171,741 B` (12.56 MiB) / `6,178,957 B` (5.89 MiB) |
| `linux-x64` | `.tar.gz` (gzip-9) | `40,129,351 B` (**38.27 MiB**) | `54,371,654 B` (**51.85 MiB**) | `41,199,783 B` (39.29 MiB) | `11,986,229 B` (11.43 MiB) | `29,170,431 B` (27.82 MiB) | `13,171,741 B` (12.56 MiB) / `6,178,957 B` (5.89 MiB) |

> **关键解剖结论**：
> 1. .NET 10 SingleFile v6.0 的 `singlefilehost` 静态链接了 CoreCLR/JIT/hostfxr 等核心运行库（自动剥离了非单文件发布中的 `mscordaccore`、`mscordbi`、`DiaSymReader`、`createdump` 等诊断二进制），其原生可执行体仅 `9.54 MiB`（`win-x64`）/ `11.43 MiB`（`linux-x64`）未压缩，外层 DEFLATE-9 后约 `4.3–4.7 MiB`。
> 2. 宿主压缩体积的真正大头是 **207 个托管程序集**（未压缩 `64.83 MiB` / `63.29 MiB`，内部逐文件 zlib 后 `28.13 MiB` / `27.82 MiB`），其中 **187 个 .NET BCL 程序集占 93.8%**。
> 3. 便携包插件目录 `bundled-plugins/dotrack-plugin-mirror/` 占总归档压缩体积的 **15.4%（5.89 MiB）**，其中两份 `BouncyCastle.Cryptography.dll` 独占 **13.0%（4.98 MiB 压缩 / 9.83 MiB 未压缩）**。

### 1.2 宿主内部组件占比（`PublishSingleFile=false` 参照构建，226 文件）

| 分类 | 文件数 | `win-x64` 未压缩（占比） | `win-x64` DEFLATE-9（占比） | `linux-x64` 未压缩（占比） | `linux-x64` DEFLATE-9（占比） |
| --- | ---: | ---: | ---: | ---: | ---: |
| BCL 托管程序集 | 187 | `63,797,752 B` (60.84 MiB, **74.7%**) | `27,828,587 B` (26.54 MiB, **74.1%**) | `62,177,312 B` (59.30 MiB, **71.1%**) | `27,519,877 B` (26.24 MiB, **73.1%**) |
| .NET Runtime Native（含诊断库*） | 17 | `17,394,050 B` (16.59 MiB, 20.4%) | `8,086,208 B` (7.71 MiB, 21.5%) | `21,046,666 B` (20.07 MiB, 24.1%) | `8,464,394 B` (8.07 MiB, 22.5%) |
| `NuGet.*` + `Newtonsoft.Json` | 7 | `3,058,904 B` (2.92 MiB, **3.6%**) | `1,142,111 B` (1.09 MiB, **3.0%**) | `3,058,904 B` (2.92 MiB, **3.5%**) | `1,142,111 B` (1.09 MiB, **3.0%**) |
| 其他宿主依赖（`System.CommandLine` + `Microsoft.Extensions.*`） | 9 | `604,568 B` (0.58 MiB, 0.7%) | `287,438 B` (0.27 MiB, 0.8%) | `604,568 B` (0.58 MiB, 0.7%) | `287,438 B` (0.27 MiB, 0.8%) |
| `Dotrack.*` 自身（`Host`/`Core`/`Plugins`/`Abstractions`） | 4 | `521,728 B` (0.50 MiB, **0.6%**) | `207,855 B` (0.20 MiB, **0.6%**) | `521,728 B` (0.50 MiB, **0.6%**) | `207,855 B` (0.20 MiB, **0.6%**) |
| 元数据 JSON（`deps`/`runtimeconfig`） | 2 | `44,019 B` (0.04 MiB, 0.1%) | `4,671 B` (0.00 MiB, 0.0%) | `44,506 B` (0.04 MiB, 0.1%) | `4,695 B` (0.00 MiB, 0.0%) |
| **合计** | **226** | **`85,421,021 B` (81.46 MiB)** | **`37,556,870 B` (35.82 MiB)** | **`87,453,684 B` (83.40 MiB)** | **`37,626,370 B` (35.88 MiB)** |

*\*注：`NuGet.*` + `Newtonsoft.Json` 全部 7 个 DLL 压缩后合计仅 **`1.09 MiB`**（`NuGet.Protocol.dll` 380 KiB、`NuGet.Packaging.dll` 268 KiB、`Newtonsoft.Json.dll` 263 KiB 等），不是体积瓶颈，无需为省 1 MiB 阉割便携包内置 `plugin install` 能力。*

### 1.3 BCL 托管程序集 Top 20（`win-x64` / `linux-x64`）

| # | 程序集 | `win-x64` 未压缩 | `win-x64` DEFLATE-9 | `linux-x64` 未压缩 | `linux-x64` DEFLATE-9 |
| ---: | --- | ---: | ---: | ---: | ---: |
| 1 | `System.Private.CoreLib.dll` | 16,033,616 B (15.29 MiB) | 6,580,822 B | 15,577,896 B (14.86 MiB) | 6,440,402 B |
| 2 | `System.Private.Xml.dll` | 7,788,328 B (7.43 MiB) | 3,425,313 B | 7,904,552 B (7.54 MiB) | 3,496,603 B |
| 3 | `System.Linq.Expressions.dll` | 3,639,080 B (3.47 MiB) | 1,212,070 B | 3,724,072 B (3.55 MiB) | 1,215,551 B |
| 4 | `System.Data.Common.dll` | 2,770,768 B (2.64 MiB) | 1,273,203 B | 2,802,984 B (2.67 MiB) | 1,299,669 B |
| 5 | `System.Security.Cryptography.dll` | 2,549,544 B (2.43 MiB) | 1,080,197 B | 2,653,992 B (2.53 MiB) | 1,105,971 B |
| 6 | `System.Private.DataContractSerialization.dll` | 2,062,120 B (1.97 MiB) | 890,492 B | 2,071,336 B (1.98 MiB) | 902,041 B |
| 7 | `System.Text.Json.dll` | 1,890,088 B (1.80 MiB) | 794,255 B | 1,882,960 B (1.80 MiB) | 803,345 B |
| 8 | `System.Net.Http.dll` | 1,746,728 B (1.67 MiB) | 810,812 B | 1,726,800 B (1.65 MiB) | 805,810 B |
| 9 | `System.Linq.AsyncEnumerable.dll` | 1,292,112 B (1.23 MiB) | 462,943 B | 1,328,936 B (1.27 MiB) | 487,875 B |
| 10 | `Microsoft.VisualBasic.Core.dll` | 1,193,768 B (1.14 MiB) | 568,837 B | 1,166,120 B (1.11 MiB) | 559,312 B |
| 11 | `System.Reflection.Metadata.dll` | 1,156,904 B (1.10 MiB) | 500,301 B | 1,148,240 B (1.10 MiB) | 501,120 B |
| 12 | `System.Text.RegularExpressions.dll` | 1,034,024 B (0.99 MiB) | 493,875 B | 1,036,584 B (0.99 MiB) | 502,387 B |
| 13 | `Microsoft.CSharp.dll` | 980,816 B (0.94 MiB) | 475,170 B | 796,456 B (0.76 MiB) | 398,921 B |
| 14 | `System.Collections.Immutable.dll` | 976,680 B (0.93 MiB) | 420,177 B | 984,360 B (0.94 MiB) | 424,905 B |
| 15 | `System.Text.Encoding.CodePages.dll` | 861,992 B (0.82 MiB) | 584,369 B | 852,264 B (0.81 MiB) | 586,568 B |
| 16 | `System.Linq.Parallel.dll` | 775,976 B (0.74 MiB) | 319,519 B | 775,976 B (0.74 MiB) | 321,564 B |
| 17 | `System.ComponentModel.TypeConverter.dll` | 767,824 B (0.73 MiB) | 342,937 B | 760,104 B (0.72 MiB) | 346,640 B |
| 18 | `System.Linq.dll` | 698,152 B (0.67 MiB) | 303,418 B | 696,616 B (0.66 MiB) | 305,944 B |
| 19 | `System.Net.Security.dll` | 665,424 B (0.63 MiB) | 306,568 B | 828,752 B (0.79 MiB) | 374,012 B |
| 20 | `System.Transactions.Local.dll` / `System.Net.Sockets.dll`* | 640,808 B (0.61 MiB) | 258,115 B | 603,984 B (0.58 MiB) | 290,003 B |

*\*注：`win-x64` 第 20 位为 `System.Transactions.Local.dll`（`640,808 B`），`linux-x64` 第 20 位为 `System.Net.Sockets.dll`（`603,984 B`）。*

### 1.4 便携包内置插件 `bundled-plugins/dotrack-plugin-mirror/` 明细

| 相对路径 | 未压缩字节 | DEFLATE-9 字节 | 说明 |
| --- | ---: | ---: | --- |
| `dotrack/net10.0/BouncyCastle.Cryptography.dll` | `5,155,728 B` (4.92 MiB) | `2,608,966 B` (2.49 MiB) | **仅使用了 Ed25519 + X25519 两个算法** |
| `dotrack/net10.0/Dotrack.Plugin.Mirror.dll` | `1,179,136 B` (1.12 MiB) | `377,912 B` (0.36 MiB) | 插件业务本体 |
| `dotrack/net10.0/Dotrack.Plugin.Mirror.pdb` | `245,052 B` (0.23 MiB) | `101,164 B` (0.10 MiB) | 调试符号（便携包生产分发可省） |
| `dotrack/net10.0/Dotrack.Plugin.Mirror.{deps,runtimeconfig}.json` | `5,960 B` | `1,481 B` | 运行元数据 |
| **`dotrack/net10.0/` 小计** | **`6,585,876 B` (6.28 MiB)** | **`3,089,523 B` (2.95 MiB)** | `net10.0` 宿主实际加载 |
| `dotrack/net8.0/BouncyCastle.Cryptography.dll` | `5,155,728 B` (4.92 MiB) | `2,608,966 B` (2.49 MiB) | **便携包内 100% 冗余** |
| `dotrack/net8.0/Dotrack.Plugin.Mirror.{dll,pdb,json}` | `1,428,887 B` (1.36 MiB) | `479,934 B` (0.46 MiB) | **便携包内 100% 冗余** |
| **`dotrack/net8.0/` 小计** | **`6,584,615 B` (6.28 MiB)** | **`3,088,900 B` (2.95 MiB)** | 仅 NuGet.org `.nupkg` 供 `net8.0` 全局工具使用 |
| `dotrack-plugin.json` | `1,250 B` | `534 B` | 插件清单与 SHA-256 校验和 |
| **插件目录合计** | **`13,171,741 B` (12.56 MiB)** | **`6,178,957 B` (5.89 MiB)** | 占总包压缩体积 **15.4%** |

---

## 2. A02：Tier 1 与 Tier 2 PoC 实测数据与冒烟结果（T02）

### 2.1 实验 1A（单 TFM `net10.0` 便携包插件 + 可选去 `.pdb`）

- **校验兼容性核查与改造点**：
  - `Dotrack.Plugins.Manifest.PayloadChecksumCalculator.VerifyDirectoryIntegrity` 会遍历 `dotrack-plugin.json` 中 `targets` 的全部 TFM 验证入口 DLL SHA-256，并对 `dotrack/` 下所有文件按相对路径 Ordinal 升序拼接 `"{rel}\n{sha256}\n"` 重算聚合 `checksum.filesHash`；`ManifestValidator` 仅要求 `targets.Count >= 1`。
  - 因此在 `scripts/build-bundle.sh` 组装便携包阶段：**① 仅复制 `dotrack/net10.0/`（不复制 `net8.0/`）；② 从便携包内 `dotrack-plugin.json` 移除 `targets.net8.0`；③ 按同算法重算 `checksum.filesHash` 写回**。**无需改动 `Dotrack.Host 0.0.3` 任何一行代码**，NuGet.org 发布的 `.nupkg` 依然保持 `net8.0 + net10.0` 双 TFM。
- **实测结果**：
  - 移除 `net8.0/`（保留 `net10.0` pdb）：`win-x64 .zip` 从 `38.32 MiB` → **`35.37 MiB`**（省 `2.95 MiB` / `-7.7%`），解压从 `50.27 MiB` → `43.99 MiB`（省 `6.28 MiB`）；`linux-x64 .tar.gz` 从 `38.27 MiB` → **`35.32 MiB`**（省 `2.95 MiB`）。
  - 叠加移除便携包内 `Dotrack.Plugin.Mirror.pdb`：`win-x64 .zip` → **`35.27 MiB`**（省 `3.05 MiB`），`linux-x64 .tar.gz` → **`35.22 MiB`**（省 `3.05 MiB`）。
  - 零宿主改动实测冒烟（直接运行未改动基线 `Dotrack.Host 0.0.3`）：`--version`、`plugin list --output json`、`doctor --output json`（**15/15 PASS**，明确输出 `Plugin 'dotrack-plugin-mirror' (0.2.3, Bundled) is healthy and passed SHA-256 integrity checks.`）、`mirror --help` 全部通过。

### 2.2 实验 1B（`EnableCompressionInSingleFile` × 压缩算法 × 冷热启动对比）

| 组合（以 `win-x64` / `linux-x64` 实测） | 宿主单文件 | 解压总占用 | `.zip` (-9) | `.tar.gz` (-9) | `.tar.xz` (-6) | `.tar.zst` (-19) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **基线** (`Comp=true` + 双 TFM) `win-x64` | 37.71 MiB | 50.27 MiB | **38.32 MiB** | 38.31 MiB | 33.73 MiB | 34.18 MiB |
| **基线** (`Comp=true` + 双 TFM) `linux-x64` | 39.29 MiB | 51.85 MiB | 38.27 MiB | **38.27 MiB** | 33.66 MiB | 34.17 MiB |
| `Comp=false` + 双 TFM `win-x64` | 74.76 MiB | 87.32 MiB | 37.97 MiB | 38.06 MiB | **26.45 MiB** | **28.68 MiB** |
| `Comp=false` + 双 TFM `linux-x64` | 74.77 MiB | 87.33 MiB | 37.91 MiB | 37.99 MiB | **26.43 MiB** | **28.74 MiB** |
| `Comp=true` + 单 TFM(无pdb) `win-x64` | 37.71 MiB | 43.76 MiB | 35.27 MiB | 35.27 MiB | 33.56 MiB | 33.98 MiB |
| `Comp=false` + 单 TFM(无pdb) `win-x64` | 74.76 MiB | 80.81 MiB | 34.93 MiB | 35.00 MiB | **26.31 MiB** | **28.48 MiB** |
| `Comp=true` + **Tier 1 全集** `win-x64` | 37.71 MiB | **38.90 MiB** | **32.81 MiB** | 32.80 MiB | 31.56 MiB | 31.87 MiB |
| `Comp=true` + **Tier 1 全集** `linux-x64` | 39.29 MiB | **40.48 MiB** | 32.76 MiB | **32.75 MiB** | 31.49 MiB | 31.86 MiB |
| `Comp=false` + **Tier 1 全集** `win-x64` | 74.76 MiB | 75.95 MiB | 32.46 MiB | 32.54 MiB | **24.27 MiB** | **26.37 MiB** |
| `Comp=false` + **Tier 1 全集** `linux-x64` | 74.77 MiB | 75.96 MiB | 32.40 MiB | 32.48 MiB | **24.29 MiB** | **26.43 MiB** |

**`win-x64` 启动耗时实测（同机，隔离 `DOTNET_BUNDLE_EXTRACT_BASE_DIR`）**：

| 宿主模式 | `--version` 冷启动（3 次中位数） | `--version` 热启动（10 次中位数 / 均值） | `mirror --help` 热启动（10 次中位数 / 均值） | 解压后磁盘占用 |
| --- | ---: | ---: | ---: | ---: |
| `EnableCompressionInSingleFile=true` | `293.6 ms` | `264.9 ms` / `443.7 ms` | `388.4 ms` / `423.1 ms` | `38.90 MiB`（Tier 1） |
| `EnableCompressionInSingleFile=false` | **`172.6 ms`** (-41%) | **`168.1 ms`** (-37%) / `170.3 ms` | **`215.4 ms`** (-45%) / `224.5 ms` | `75.95 MiB`（+37.05 MiB） |

> **1B 核心结论**：
> - 若外层维持 `.zip` / `.tar.gz`，关闭内部压缩仅省 **`0.35 MiB`** 却多占 **`+37 MiB`** 磁盘，**不划算**；
> - 若 Linux/macOS 分发提供 `.tar.zst` 或 `.tar.xz`，关闭内部压缩可消除双重压缩并释放跨程序集大词典红利，让**完全不裁剪宿主的 Tier 1 全集**下载体积直降到 **`26.4 MiB`（`.tar.zst`） / `24.3 MiB`（`.tar.xz`）**（比基线省 **11.9–14.0 MiB / -31%–37%**），同时每次 CLI 调用还快 **37%–45%**！代价是解压后磁盘占用升至 `~76 MiB` 及需客户端具备 `zstd`/`xz` 解压支持（主流 Linux/macOS `tar` 已内置 `xz`，Windows 可继续默认 `.zip`）。

### 2.3 实验 1C（替代 `BouncyCastle.Cryptography` 的轻量 Ed25519 + X25519 评估）

源码核查确认：整个 `Dotrack.Plugin.Mirror` 仅在 `Ed25519DeviceCrypto.cs` 与 `MirrorE2eeSession.cs` 调用了 `BouncyCastle` 的 6 个类（`Ed25519PrivateKeyParameters` / `Ed25519PublicKeyParameters` / `Ed25519Signer` / `X25519PrivateKeyParameters` / `X25519PublicKeyParameters` / `X25519Agreement`）；AES-256-GCM、HKDF-SHA256、SHA-256 均已使用 .NET 原生 `System.Security.Cryptography`。经核实，**.NET 10 原生 BCL 仍未提供独立的 `Ed25519` 与 `X25519` API**（X25519 正在 .NET 11 规划追踪中）。

五种候选方案精确实测对比：

| 方案 | 许可证 | 纯托管零原生库 | 实际二进制体积（未压 / DEFLATE-9） | 相对现状单份节省（压缩） | 安全审计与协议一致性结论 |
| --- | --- | :---: | ---: | ---: | --- |
| **现状**：完整 `BouncyCastle.Cryptography 2.7.0` | MIT | 是 | `5,155,728 B` (4.92 MiB) / `2,608,966 B` (2.49 MiB) | 0（基线） | 行业最高权威审计基准 |
| **1C-1（强烈推荐）**：**ILLink 定向裁剪官方 `BouncyCastle.Cryptography 2.7.0`**（以 `Dotrack.Plugin.Mirror.dll` 为根） | **MIT** | **是** | **`61,952 B` (60.5 KiB) / `26,796 B` (26.2 KiB)** | **`-2.46 MiB` (-99.0%)** | **100% 沿用 BouncyCastle 2.7.0 官方实现、零密码学源码改动！实跑全量 `Dotrack.Plugin.Mirror.Tests` 133/133 通过（含全部 8 份跨语言 RFC 8032 / RFC 7748 夹具）及真实 E2EE 端到端冒烟通过** |
| **1C-2**：`Chaos.NaCl.Standard 1.0.0`（或 `NetSparkleUpdater.Chaos.NaCl`） | MIT | 是 | `172,032 B` (168 KiB) / `91,784 B` (89.6 KiB) | `-2.40 MiB` (-96.4%) | 基于 DJB ref10，社区常用但无正式第三方审计；`Chaos.NaCl.Standard` 2018 年停更，且需专门审计验证 RFC 8032 canonical S（防签名延展性）与 RFC 7748 全零低阶点检查 |
| **1C-3**：`Rebex.Elliptic.Ed25519` + `Rebex.Elliptic.Curve25519` (1.2.1) | Apache-2.0 | 是 | `205,920 B` (201 KiB) / `108,228 B` (105.7 KiB) | `-2.38 MiB` (-95.8%) | 两个独立包，底层仍基于 CodesInChaos/Hans Wolff 实现，体积反而是 1C-1 的 3.3 倍 |
| **1C-4**：`NSec.Cryptography 25.4.0` + `libsodium 1.0.20.1` | MIT / ISC | **否** | 托管 `107,520 B` + 11 平台原生 `5,307,736 B` / `2,548,424 B` | 多 RID `.nupkg` 下反增；单 RID 仍含 344–829 KiB 原生库 | 安全性最高，但**违背插件纯托管跨平台单一 `.nupkg` 契约**，且在 musl/glibc 异构容器存在原生库兼容风险 |

> **1C 突破性结论**：**方案 1C-1（ILLink 定向裁剪官方 `BouncyCastle.Cryptography 2.7.0`）在体积（仅 60.5 KiB！）、安全审计声誉（100% 官方 BouncyCastle 2.7.0 字节码）、零业务代码改动三个维度全面胜出**。将其叠加进 Tier 1A（单 TFM + 去 pdb）后，整个 `bundled-plugins/dotrack-plugin-mirror/` 从 **`12.56 MiB` 未压 / `5.89 MiB` 压缩** 降至 **`1.19 MiB` 未压 / `~0.40 MiB` 压缩**，插件目录瘦身高达 **93%**！

---

### 2.4 实验 2A / 2B / 2C / 2D（`PublishTrimmed=true` + `TrimMode=partial` PoC 与 E2E 冒烟实测）

#### 编译期前置发现（Trim Warnings）
在 `Dotrack.Host` 上启用 `PublishTrimmed=true` + `TrimMode=partial` 时：
1. `<workspace>/dotrack` 开启了 `TreatWarningsAsErrors=true`，会直接因 IL2xxx 告警中断编译；PoC 中通过 `-p:TreatWarningsAsErrors=false -p:SuppressTrimAnalysisWarnings=false` 完整捕获到 **`55` 条唯一 IL2xxx 告警**：
   - `IL2026`（`RequiresUnreferencedCode`）：**46 条**（主要为 `JsonSerializer.Serialize/Deserialize` 反射序列化、`Assembly.GetExportedTypes`、`PluginLoadContext`/`AssemblyLoadContext.LoadFromAssemblyPath`、`DataAnnotations`）
   - `IL2070`：4 条（`CommandRegistry` 反射扫描命令属性与方法）
   - `IL2072`：4 条（`CommandEngine` / `IsolatedPluginRuntime` `Activator.CreateInstance`）
   - `IL2104`：1 条（`Newtonsoft.Json.dll`）
2. **.NET 10 SDK 关键陷阱**：开启 `PublishTrimmed=true` 时，SDK 默认将 `JsonSerializerIsReflectionEnabledByDefault` 置为 `false`，必须显式传 `-p:JsonSerializerIsReflectionEnabledByDefault=true`（或将宿主与插件全量迁移到 `JsonSerializerContext`），否则运行期 JSON 序列化全部失败。
3. 附加测试表明，在 `TrimMode=partial` 下额外关闭 `DebuggerSupport`/`EventSourceSupport`/`HttpActivityPropagationSupport`/`MetadataUpdaterSupport`/`MetricsSupport` 对压缩包体积影响 `< 20 字节`（几乎为零），主要收益已由 ILLink 裁剪 BCL 完成。

#### 4 组 Tier 2 PoC 体积与全链路 8 步跨进程 E2E 冒烟实测

（所有 Tier 2 变体均搭配 Tier 1 瘦身插件 `1.19 MiB`；冒烟测试在 `win-x64` 启动真实 Go `mirror-relay.exe` 并依次执行 8 步：`--version`、`plugin list`、`doctor`、`mirror up`、`mirror join`、`mirror exec (E2EE)`、`mirror push -R -z`、`mirror pull -R -z`）

| 实验变体 | 裁剪策略说明 | `win-x64` / `linux-x64` `.zip`/`.tar.gz` (`Comp=true`) | `win-x64` / `linux-x64` `.tar.xz` (`Comp=false`) | `win-x64` / `linux-x64` `.tar.zst` (`Comp=false`) | `win-x64` 解压体积 (`Comp=true`) | `win-x64` 8 步跨进程 E2E 冒烟结果 |
| --- | --- | ---: | ---: | ---: | ---: | --- |
| **Tier 1 全集（对照）** | 未裁剪宿主 + 单 TFM + 60.5 KiB BC | `32.81` / `32.75 MiB` | `24.27` / `24.29 MiB` | `26.37` / `26.43 MiB` | `38.90 MiB` | **8/8 PASS**（E2EE exec exit=7，`push -R -z` 174,592→2,214 B，SHA-256 一致） |
| **2A-Naive** | 裸 `TrimMode=partial`（裁掉 110 个 BCL DLL） | `9.64` / `9.90 MiB` | `7.10` / `7.37 MiB` | `7.79` / `8.10 MiB` | `15.56 MiB` | **FAIL（第 4 步）**：`--version`/`plugin list`/`doctor` PASS；`mirror up` 激活插件即报 `MissingMethodException` 降级（`System.Net.WebSockets.Client`、`System.Formats.Tar` 被移除，`System.Security.Cryptography` 被裁去 87.6%） |
| **2B-Rooted** | 手工 `TrimmerRootAssembly` 保留 23 个 Mirror 核心 BCL | `10.37` / `10.61 MiB` | `7.63` / `7.88 MiB` | `8.38` / `8.66 MiB` | `16.29 MiB` | **FAIL（第 4 步）**：仍在 `MirrorPlugin.Configure` 激活阶段报 `MissingMethodException` 降级（`Microsoft.Extensions.DependencyInjection` / `CoreLib` 方法被裁） |
| **2C-Rooted** | 手工保留 38 个程序集（含 `Dotrack.*`、`System.CommandLine`、`Microsoft.Extensions.*`、`CoreLib` + 23 个 BCL） | `11.01` / `11.22 MiB` | `8.07` / `8.28 MiB` | `8.89` / `9.15 MiB` | `16.95 MiB` | **FAIL（第 4 步深层）**：成功激活插件进入 `mirror up`，但在 `MirrorRelayEndpoint.BuildSubpathUri` 报 `MissingMethodException`（漏了 `System.Private.Uri.dll` 的 `UriBuilder`）——实证手工维护 BCL 白名单不可持续 |
| **2D-CoTrimmed** | **宿主与 `Dotrack.Plugin.Mirror.dll` 编译期联合 `TrimMode=partial` 裁剪**（ILLink 自动追踪宿主+Mirror 完整可达图） | **`10.13`** / **`10.40 MiB`** (**-73.6%** / **-72.8%**) | **`7.46`** / **`7.72 MiB`** (**-80.5%** / **-79.8%**) | **`8.18`** / **`8.49 MiB`** (**-78.7%** / **-77.8%**) | **`16.06 MiB`** (**-68.1%**) | **8/8 PASS**（`--version`/`plugin list`/`doctor`/`up`/`join`/`exec(E2EE)`/`push -R -z`(174,592→2,211 B)/`pull -R -z` 全部全绿！） |

> **Tier 2 启动耗时与兼容边界实测**：
> - `2D-CoTrimmed`（`win-x64`）`--version` 冷/热启动中位数约 `441.8 ms` / `441.4 ms`（对比基线 `293.6 ms` / `264.9 ms` 慢约 `~150–175 ms`，因为开启 `PublishTrimmed` 默认关闭了 .NET 运行时 ReadyToRun 预编译镜像；但相对在 1–2 MiB/s 公网下载时节省的 `14–28 秒`，0.17 秒启动差异完全可接受）。
> - **核心兼容性红线**：`2D-CoTrimmed` 宿主仅保留 `Dotrack.Host` + `Dotrack.Plugin.Mirror` 的静态可达 BCL 子图（约裁去一半以上 BCL 方法）。用户若在 `2D-CoTrimmed` 便携包上事后运行 `dotrack plugin install <任意未知第三方插件>`，只要该第三方插件调用到未保留的 BCL（如 `System.Data`、`System.Private.Xml`、`System.Formats.Asn1`、`Microsoft.CSharp` 等），就会在运行期抛出 `MissingMethodException` / `FileNotFoundException`！

---

## 3. Tier 3 远期架构极限对比（桌面分析）

以本仓真实资产为实证基线（`Dotrack.Plugin.Mirror` C# 插件源码 **93 文件 / 33,346 LOC**；`dotrack-plugin-mirror-relay` Go 中继 **28 文件 / 12,620 LOC**，本机 `go build -ldflags="-s -w"` 实测单二进制 **`7,406,592 B` = 7.06 MiB raw / `3,032,614 B` = 2.89 MiB deflate-9**）：

| 路线 | 预估压缩体积 / 解压体积 | 启动耗时 | 研发与维护成本 | 架构与生态风险 | 适用场景判断 |
| --- | --- | --- | --- | --- | --- |
| **3A：NativeAOT 独立无插件 `dotrack-mirror`** | `~3.5–5.5 MiB` / `~8–13 MiB` | `< 30 ms` | **高**：需将 `Dotrack.Core` + `Mirror`（33,346 LOC）全部反射 `JsonSerializer`（46+ 处）、DI、`System.CommandLine` 改造为 AOT-safe，且需在多平台原生编译机（含 C++ 链接器）分别构建 | **彻底放弃动态插件加载能力**（NativeAOT 不支持动态 `AssemblyLoadContext`），与 Dotrack 平台化定位背道而驰；相比 Tier 2D（7.5–10.1 MiB）仅多省 3–5 MiB，投入产出比低 | **不推荐** |
| **3B：纯 Go 极简被控端 Agent**（仅含 `up` + 隧道 + E2EE + 策略 + 文件传输） | **`~3–4 MiB`** / `~7–9 MiB` | `< 15 ms` | **极高（持续双栈成本）**：需用 Go 重写 `Mirror` 核心被控端能力（估算 12,000–18,000 LOC），今后每次协议、策略、文件传输、服务管理演进都要 C# + Go 双向同步测试与发布 | 存在长期**双栈行为漂移风险**（路径规则、策略语义、错误码、审计日志、退出码），但可原生跑在 `scratch`/`alpine`（零 glibc、`< 15 MiB` 内存） | **仅作为远期备选**；除非出现明确 `< 5 MiB` / 无 glibc / 极低内存嵌入式边缘刚需，否则不立项 |

---

## 4. A03：收益 vs 风险/动态插件兼容性权衡矩阵与落地推荐

### 4.1 全档位综合决策矩阵

| 档位 | 具体措施 | `win-x64` 下载体积 (变化) | `linux-x64` 下载体积 (变化) | 解压后占用 (`win-x64`) | 动态第三方插件兼容度 | 宿主仓库改动量 | 密码学与运行期风险 |
| --- | --- | ---: | ---: | ---: | --- | --- | --- |
| **基线 0.2.3** | 现状（双 TFM + 完整 BC + `PublishTrimmed=false`） | `38.32 MiB` (`.zip`) | `38.27 MiB` (`.tar.gz`) | `50.27 MiB` | **100% 完整** | 无 | 零（基线） |
| **档位 A（推荐立即落地 · 标准版）** | **Tier 1A**（便携包仅保留 `net10.0` 并重算 `filesHash` + 去 `.pdb`）+ **Tier 1C-1**（ILLink 裁剪官方 `BouncyCastle 2.7.0` 至 60.5 KiB） | **`32.81 MiB`** (`.zip`, **-14.4% / -5.51 MiB**) | **`32.75 MiB`** (`.tar.gz`, **-14.4% / -5.52 MiB**) | **`38.90 MiB`** (-22.6%) | **100% 完整**（宿主零裁剪、全量 BCL 保留） | **零改动**（仅 `dotrack-plugins` 构建脚本） | **极低**：100% 沿用官方 BouncyCastle 2.7.0，133/133 单测 + 8/8 E2E 全绿 |
| **档位 A+（推荐配合容器场景）** | 档位 A + **Tier 1B**（Linux/macOS 增发 `Comp=false` + `.tar.zst` / `.tar.xz` 资产） | `32.46 MiB` (`.zip`) / `26.37 MiB` (`.tar.zst`) / **`24.27 MiB`** (`.tar.xz`, **-36.7%**) | `26.43 MiB` (`.tar.zst`, **-31.0%**) / **`24.29 MiB`** (`.tar.xz`, **-36.5%**) | `75.95 MiB` (+25.7 MiB) | **100% 完整**（且热启动提速 37%–45%） | 仅构建参数开关（`EnableCompressionInSingleFile=false`） | **极低**：唯需接受解压体积增至 76 MiB，且在 GitHub Release 并行保留 `.tar.gz` 兼容老环境 |
| **档位 B（推荐作为轻量专版分流）** | 档位 A + **Tier 2D**（宿主与 `Dotrack.Plugin.Mirror` 编译期联合 `TrimMode=partial` 裁剪，单列 `lite` 专版产物） | **`10.13 MiB`** (`.zip`, **-73.6%**) / `8.18 MiB` (`.tar.zst`) / **`7.46 MiB`** (`.tar.xz`, **-80.5%**) | **`10.40 MiB`** (`.tar.gz`, **-72.8%**) / `8.49 MiB` (`.tar.zst`) / **`7.72 MiB`** (`.tar.xz`, **-79.8%**) | **`16.06 MiB`** (-68.1%, `Comp=true`) | **仅保证内置 Mirror 插件**（安装未知第三方插件有高概率缺 BCL 方法；且启动略增 ~170 ms） | 轻度（支持构建期传入联合裁剪 targets 及 `JsonSerializerIsReflectionEnabledByDefault=true`） | **中（可控）**：须把全量 17 项 E2E 测试作为 `lite` 包发布前必过门禁，并在 README/Release 明确声明 `lite` 专版定位 |
| **档位 C（不推荐近期投入）** | Tier 3（NativeAOT 或 纯 Go 极简 Agent） | `~3–5 MiB` | `~3–4 MiB` | `~7–12 MiB` | **0%**（彻底脱离插件平台） | 重写 / 全量 AOT 改造 | **高**：双栈维护或放弃插件架构 |

### 4.2 推荐落地路径（供用户拍板）

1. **阶段 1（零风险、零宿主改动，建议立即批准实施 —— 档位 A）**：
   - 在 `dotrack-plugins` 中落地 **Tier 1A（单 TFM `net10.0` + 去 `.pdb` + 重算 `dotrack-plugin.json` `filesHash`）** 与 **Tier 1C-1（ILLink 裁剪官方 `BouncyCastle.Cryptography 2.7.0` 仅用于便携包或独立插件 payload 验证）**。
   - **收益**：在 100% 保持现行 `.zip`/`.tar.gz` 格式、零改动 `Dotrack.Host 0.0.3`、100% 兼容任意第三方插件的前提下，把便携包从 **38.3 MiB → 32.8 MiB（-5.5 MiB）**，解压占用从 **50.3 MiB → 38.9 MiB（-11.4 MiB）**。
2. **阶段 2（如需把公网拉取压到 10 MiB 以内，建议二选一或组合 —— 档位 B / 档位 A+）**：
   - **若希望“10 MiB 级极速下载”供 K8s Pod / 低带宽被控机快速上线 Mirror**：增发一套命名清晰的 **`dotrack-plugin-mirror-lite-<ver>-<rid>.{zip,tar.gz,tar.xz}`**（档位 B，Tier 2D 联合裁剪），**`.zip`/`.tar.gz` 仅 `10.1–10.4 MiB`**（`.tar.xz` 仅 **`7.5–7.7 MiB`**，解压仅 `16 MiB`），同时保留标准版（档位 A）给需要动态安装多插件的完整用户；并以全量 E2E 测试门禁保护 `lite` 构建。
   - **若坚持只维护单一通用包、绝不牺牲任何第三方插件 BCL 兼容性**：采用 **档位 A+**，为 Linux/macOS 增发 `EnableCompressionInSingleFile=false` 的 `.tar.xz`（**`24.3 MiB`**）或 `.tar.zst`（**`26.4 MiB`**）归档，既省 ~31%–37% 下载带宽、又提升 ~40% CLI 热启动速度。
3. **阶段 3（暂缓 —— 档位 C）**：
   - 暂不启动 NativeAOT 或纯 Go 被控端重写；档位 B 已将便携包压至 **7.5–10.4 MiB**，已覆盖绝大多数公网低带宽（1–2 MiB/s 下仅需 4–9 秒）与容器上线场景。

---

## 5. 可复现脚本与证据索引

以下所有脚本与原始 JSON 数据保留在执行工作区 `<workspace>/dotrack-plugins-bundle-size/artifacts/size-audit/` 中供复核（工作树无未跟踪污染）：

- `artifacts/size-audit/analyze_baseline.py` → `baseline-anatomy.json`（T01 基线拆解）
- `artifacts/size-audit/run_tier1a_1b.py` → `tier1a-1b-results.json`（Tier 1A 单 TFM 冒烟 + 1B 多格式矩阵与冷热启动基准）
- `artifacts/size-audit/tier1c/bc-trim-real/BcTrimReal.csproj`（Tier 1C-1 官方 BouncyCastle 2.7.0 ILLink 裁剪验证，61,952 B，全量 133/133 单元测试通过）
- `artifacts/size-audit/analyze_tier2a.py` → `tier2a-anatomy.json`、`tier2/trim-partial-comp-win-x64.log`（Tier 2A 55 条 IL2xxx warnings 与 BCL 裁剪差异分析）
- `artifacts/size-audit/run_tier2_bundle_and_smoke.py` → `tier2-results.json`（Tier 1 全集 & 2A/2B 体积矩阵与 8 步跨进程 E2E 冒烟）
- `artifacts/size-audit/run_tier2c_verify.py` → `tier2c-results.json`（Tier 2C 38 个手工根验证）
- `artifacts/size-audit/tier2/mirror-cotrim.targets` + `tier2d-results.json`（Tier 2D 联合裁剪 8/8 跨进程 E2E 全绿实测）

---

## 6. 主责复核补充验证与决策收口

- **真实 Debian 12 Linux 容器补测（`teleport-agent-shell` 镜像）**：主责直接挂载 `artifacts/size-audit/tier2/stages/` 对 `linux-x64` 的 **Tier 1 全集（32.75 MiB）** 与 **Tier 2D 联合裁剪（10.40 MiB）** 实跑 `--version`、`plugin list`、`doctor --output json`（均 `15/15 PASS`，通过 SHA-256 完整性校验）、`mirror status --output json` 及 `mirror device init/show --allow-cleartext-fallback --output json`（使用 60.5 KiB ILLink 裁剪版 `BouncyCastle.Cryptography.dll` 真实生成 Ed25519 密钥对与指纹），全部通过。
- **`PluginLoadContext` 兼容性复核**：核查 `../dotrack/src/DotRack.Plugins/Loading/PluginLoadContext.cs` 确认仅 5 个共享契约程序集委派给 `Default` ALC，插件私有依赖（含 `Dotrack.Plugin.Mirror.dll` 与 `BouncyCastle.Cryptography.dll`）优先从插件目录 `.deps.json` 解析加载，因此 Tier 2D 联合裁剪不会锁死用户后续通过 `dotrack plugin install` 升级 Mirror 插件；正式落地 Tier 2D 时还可在单文件阶段剔除重复嵌入的插件 DLL 进一步瘦身约 `~0.4 MiB`。
- **用户拍板落地拆分（`messageSeq: 38`）**：
  1. **步骤 1（档位 A）**：见 [docs/intent/20261221-bundle-tier-a-slim.md](../intent/20261221-bundle-tier-a-slim.md) 与 [docs/plan/20261221-bundle-tier-a-slim.md](../plan/20261221-bundle-tier-a-slim.md)；
  2. **步骤 2（档位 B `lite` 专版）**：见 [docs/intent/20261221-bundle-tier-b-lite.md](../intent/20261221-bundle-tier-b-lite.md) 与 [docs/plan/20261221-bundle-tier-b-lite.md](../plan/20261221-bundle-tier-b-lite.md)。
