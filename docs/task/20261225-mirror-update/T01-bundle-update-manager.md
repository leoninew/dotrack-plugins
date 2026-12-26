# Task / 子任务 T01：bundle-update-manager

最后修改时间: 2026-12-26 18:28:00

## Review status / 审查状态

Accepted

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 总意图：`docs/intent/20261225-mirror-update.md`（`Accepted`）
  - 总计划：`docs/plan/20261225-mirror-update.md`（`Accepted`，修订 `r2`）
  - 对应阶段：第一阶段（本机自升级闭环）
- **交付目标与验收**：
  - 新增下载源解析、归档校验、安全解压与暂存二进制预检组件 `MirrorBundleUpdateManager`（接口 `IMirrorBundleUpdateManager` + 默认实现 + 强类型异常与模型），对应验收标准 **`A01`** 与 **`A02`（`--check` 部分）**。
- **可写范围与前置依赖**：
  - 前置依赖：无（本任务为实施 DAG 起点）。
  - 可写生产文件边界：
    - `plugins/Dotrack.Plugin.Mirror/Update/MirrorUpdateModels.cs`（新建：请求/结果/元数据/异常模型，供 T02/T03/T04 消费）
    - `plugins/Dotrack.Plugin.Mirror/Update/MirrorBundleUpdateManager.cs`（新建：版本解析、RID 推断、在线下载与 `checksums.txt` SHA-256 强制校验、Zip/Tar.Gz 防穿越解压、新二进制 `--version` + `plugin list` 预检）
    - `plugins/Dotrack.Plugin.Mirror/Protocol/MirrorErrorCodes.cs`（仅追加更新相关错误码常量，不改动既有常量）
  - 可写测试文件边界：
    - `tests/Dotrack.Plugin.Mirror.Tests/MirrorBundleUpdateManagerTests.cs`（新建：纯内存 `InMemoryHttpMessageHandler` 单元测试，零真实 TCP 端口）
  - 共享约束：遵循 `Dotrack` 平台契约（双目标 `net8.0;net10.0`、零编译警告、严禁硬编码私服地址）。
- **实施步骤与检查入口**：
  1. 定义 `MirrorUpdateModels.cs` 与 `MirrorErrorCodes` 新增常量（`update_source_invalid`、`update_precheck_failed`、`foreground_agent_running`、`update_rollback_failed` 等）。
  2. 实现 `IMirrorBundleUpdateManager` / `MirrorBundleUpdateManager`：
     - 支持 `--version latest`：GitHub 源通过 `GET https://api.github.com/repos/<owner>/<repo>/releases?per_page=30` 筛选非草稿/非预发布且 `tag_name` 以 `dotrack-plugin-mirror-v` 开头的最高 SemVer（避免多插件仓中 `/releases/latest` 误命中其他插件或中继标签），API 限流时才降级检查 `/releases/latest` 重定向并核对前缀；
     - 支持自定义 `https://` `--source` / `mirror:updateBaseUrl`（仅在显式 `--allow-insecure-http` 时允许 `http://`）：显式 `--version <ver>` 优先探测 `<baseUrl>/dotrack-plugin-mirror-v<ver>/checksums.txt`，404 时回退扁平 `<baseUrl>/checksums.txt`；`--version latest` 优先探测 `<baseUrl>/latest.json`（`{"version":"..."}`），404 时回退从扁平 `<baseUrl>/checksums.txt` 提取 `dotrack-plugin-mirror-<ver>-<rid>` 最高 SemVer；
     - 支持本地离线 `--archive`（`.zip` / `.tar.gz` / `.nupkg`，支持可选 `--sha256`）；
     - 复用 `RelayChecksumParser` 的 `checksums.txt` 解析与常量时间小写 SHA-256 比对契约；
     - 实现 Zip 与 `.tar.gz` 安全解压（拒绝 `..`、绝对路径、盘符前缀与硬链/符号链接逃逸，处理 tar Unix 权限位）；
     - 抽象预检进程运行器接口，在**隔离临时 `DOTRACK_HOME`** 下校验解压目录内新二进制执行 `--version` 与 `plugin list --output json`（返回 `0` 且含目标 `dotrack-plugin-mirror` 版本与健康状态）。
  3. 编写纯内存单元测试覆盖：版本解析、多插件仓混合 Releases 的 `latest` 过滤、自定义 `--source`（分版本目录 / 扁平 `checksums.txt` / `latest.json`）、RID 映射、URL 协议拒明文、`checksums.txt` 匹配/失配/缺项、Zip/Tar Slip 与符号链接逃逸拦截、隔离 `DOTRACK_HOME` 预检成功与失败中止。
  4. 检查入口：
     - `dotnet build Dotrack.Plugins.sln -c Release`（0 警告 0 错误）
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`

## Delivery and evidence / 交付与验证证据

- 工作区与基线：`D:/SourceCodes/mywork/dotrack-plugins`（分支 `develop`，基线 `452158a`）。
- 实际变更与偏差：
  - 新建 `plugins/Dotrack.Plugin.Mirror/Update/MirrorUpdateModels.cs`（`MirrorUpdateConstants`、`MirrorSemVer`、请求/结果/安装与状态机模型）
  - 新建 `plugins/Dotrack.Plugin.Mirror/Update/MirrorBundleUpdateManager.cs`（多插件仓 GitHub Releases 前缀筛选 + 限流回退、自定义 `--source` 布局契约、强制 `checksums.txt` SHA-256 校验、Zip/Tar Slip 防护、失败自动清理暂存目录、隔离 `DOTRACK_HOME` 预检含大小写无关 JSON 与 `enabled=false` 拦截）
  - 修改 `plugins/Dotrack.Plugin.Mirror/Protocol/MirrorErrorCodes.cs`（追加 12 个更新错误码常量）
  - 新建 `tests/Dotrack.Plugin.Mirror.Tests/MirrorBundleUpdateManagerTests.cs`（45 项纯内存单测）
- 检查结果：
  - `dotnet build Dotrack.Plugins.sln -c Release`：通过（`0 Warning(s), 0 Error(s)`，`net8.0;net10.0` 双目标）
  - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~MirrorBundleUpdateManagerTests"`：通过（`net8.0` 45/45、`net10.0` 45/45）
  - 全量非集成单测：通过（`net8.0` 192/192、`net10.0` 192/192）
- 风险与阻塞：无（`T2` 已由主责审查并验收通过）。
