# Task / 子任务 T03：remote-update-orchestrator

最后修改时间: 2026-12-26 18:28:00

## Review status / 审查状态

Draft（第二阶段，待第一阶段本机自升级闭环验收完成后推进）

## Scope and plan / 范围与方案

- **总意图与总计划**：
  - 总意图：`docs/intent/20261225-mirror-update.md`（`Accepted`）
  - 总计划：`docs/plan/20261225-mirror-update.md`（`Accepted`，修订 `r2`）
  - 对应阶段：第二阶段（远端单机与批量升级编排）
- **交付目标与验收**：
  - 实现控制机远端单机（`-t <alias|agentId>`）与批量主机（`--all [--tag] [--dry-run] [--concurrency]`）升级编排器 `RemoteUpdateOrchestrator`，对应验收标准 **`A05`**。
- **可写范围与前置依赖**：
  - 直接前置依赖：`T01`（`T2`，下载源/归档解析与校验）、`T02`（`T3`，三平台脱钩升级逻辑与 `update-state.json` 契约）。
  - 可写生产文件边界：
    - `plugins/Dotrack.Plugin.Mirror/Update/RemoteUpdateOrchestrator.cs`（新建：目标筛选、远端元数据探测、分发路径选择、新旧远端命令调度、升级后 `generation` 递增轮询与 `doctor` 复核、并发度限流）
    - `plugins/Dotrack.Plugin.Mirror/Update/LegacyRemoteUpdateScriptBuilder.cs`（新建：面向尚无 `mirror update` 子命令的旧版远端 Agent，生成经验证的 Windows/macOS/Linux 外部脱钩自升级脚本，由控制机 `mirror push` 分发并触发）
  - 可写测试文件边界：
    - `tests/Dotrack.Plugin.Mirror.Tests/RemoteUpdateOrchestratorTests.cs`（新建：基于内存桩模拟 `IClientControlPlane` / `MirrorExecRunner` / `MirrorFileTransferRunner` 的单元测试；注意在编排层使用静默缓冲 `ICommandContext` 适配器，避免内部探测/推送输出污染外层 `--output json` 标准输出）
  - 共享约束：不得阻塞于单个离线主机导致整批失败（每台主机独立记录 `status: updated | skipped | failed | dry_run`）；中继分发并发度默认 `2`（范围 `1–8`），防止多台同时推 10 MiB 大包触发 `transfer_timeout`；对启用了 `--allow` / `--no-shell` / `allowedTransferRoots` 策略限制的远端主机返回清晰的 `policy_denied` / `path_denied` 可操作诊断。
- **实施步骤与检查入口**：
  1. 实现目标解析与预检：
     - `-t <selector>` 解析单机，`--all` 结合可选 `--tag` 从 `IClientControlPlane.ListHosts` 读取清册并先并发 `ProbeHostsAsync` 筛选在线目标（离线主机在结果中明确标为 `skipped_offline` 或按策略报告，不阻塞在线主机）。
     - 在每台在线主机上单次远程探测：OS/Arch（映射 RID）、当前宿主版本、当前插件版本、安装形态（`[bundled]` / `[enabled]`）、服务托管态、升级前 `generation` 与是否已支持 `mirror update` 子命令。
     - 目标版本已一致且未传 `--force` 时标记 `skipped_up_to_date`；`--dry-run` 时返回完整计划而不做写操作。
  2. 实现双路分发：
     - 当传入 `--source`（或远端可直连 GitHub Releases）且未传本地 `--archive` 时，优先指示远端直接从源站下载并校验 `checksums.txt` SHA-256；
     - 远端直拉失败或用户显式传本地 `--archive` 时，自动在控制机准备对应 RID 归档并经 `mirror push --overwrite` 推送至远端临时目录。
  3. 实现执行与旧版远端兼容：
     - 远端已内置 `mirror update`：直接执行 `dotrack mirror update --local --archive <remote-path> --output json`；
     - 远端尚未内置 `mirror update`（旧版 `< 0.2.8`）：由 `LegacyRemoteUpdateScriptBuilder` 生成 Windows（`schtasks /Create /XML` + 备份回滚）或 macOS/Linux（`setsid` + `launchctl` / `systemctl --user`）脱钩脚本并经 `mirror push` 上传触发。
  4. 实现闭环验收与清理：
     - 触发后按间隔轮询 `mirror ping`（默认上限 45s），等待目标恢复在线且 `generation > generationBefore`；
     - 恢复后复核 `dotrack --version`、`dotrack plugin list`、`dotrack doctor --skip-network --output json` 与 `dotrack mirror service status`；
     - 读取 `update-state.json`（若存在）并在全部通过后清理远端临时目录与旧备份。
  5. 编写纯内存单元测试覆盖：单机成功、批量并发限流、`--dry-run`、同版本跳过、`--force` 强制重装、直拉失败自动回退 `mirror push`、旧版 Agent 兼容分支、重启后 `generation` 未递增超时告警、部分失败不影响其他主机汇总。
  6. 检查入口：
     - `dotnet build Dotrack.Plugins.sln -c Release`
     - `dotnet test tests/Dotrack.Plugin.Mirror.Tests/Dotrack.Plugin.Mirror.Tests.csproj -c Release --no-build --filter "Category!=Integration"`

## Delivery and evidence / 交付与验证证据

- 工作区与基线：待总计划获 `Accepted` 授权后启动实施并记录起始 commit。
- 实际变更与偏差：待实施。
- 检查结果：待实施。
- 风险与阻塞：无。
