# Task / 子任务 T01：bundle-update-manager

最后修改时间: 2026-12-25 14:16:00

## Review status / 审查状态

Draft

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 总意图：`docs/intent/20261225-mirror-update.md`（`Draft`）
  - 总计划：`docs/plan/20261225-mirror-update.md`（`Draft`，修订 `r1`）
  - 对应频道任务：`T2`（父任务 `T1`）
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
     - 支持 `--version latest`（解析 GitHub Releases `/releases/latest` 的 `dotrack-plugin-mirror-v<ver>` 标签）与显式 SemVer；
     - 支持默认 GitHub Releases、自定义 `https://` `--source` / `mirror:updateBaseUrl`（仅在显式 `--allow-insecure-http` 时允许 `http://`）与本地离线 `--archive`（支持可选 `--sha256`）；
     - 复用 `RelayBinaryManager` 的 `checksums.txt` 解析与小写 SHA-256 比对契约；
     - 实现 Zip 与 `.tar.gz` 安全解压（拒绝 `..`、绝对路径、盘符前缀与符号链接逃逸）；
     - 抽象预检进程运行器接口，校验解压目录内新二进制执行 `--version` 与 `plugin list` 返回 `0` 且包含目标版本号。
  3. 编写纯内存单元测试覆盖：版本解析、`latest` 解析、RID 映射、自定义 `--source`、URL 协议拒明文、`checksums.txt` 匹配/失配/缺项、Zip/Tar Slip 拦截、预检成功与失败中止。
  4. 检查入口：
     - `dotnet build Dotrack.Plugins.sln -c Release`（0 警告 0 错误）
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`

## Delivery and evidence / 交付与验证证据

- 工作区与基线：待总计划获 `Accepted` 授权后启动实施并记录起始 commit。
- 实际变更与偏差：待实施。
- 检查结果：待实施。
- 风险与阻塞：无（待用户评审确认方案进入 Implementation 阶段）。
