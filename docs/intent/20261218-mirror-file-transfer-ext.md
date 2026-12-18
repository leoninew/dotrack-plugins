# Intent / 意图：20261218-mirror-file-transfer-ext

最后修改时间: 2026-12-18 19:53:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- 在一期（`20261218-mirror-file-transfer`）完成单文件大文件分片、断点续传、进度展示与 E2EE 的基础上，用户在日常研发与运维中还需要便捷地传输整个目录（构建产物、配置目录、日志目录）、降低文本/日志跨公网传输流量，以及使用更接近 `scp` 习惯的快捷命令。
- **二期目标（批次 2）**：在一期稳定落地之后，扩展目录递归传输（`--recursive` / `-r`）、可选流式压缩（`--compress` / `-z`）与 `dotrack mirror cp` 语法糖，全程复用一期 `mirror-v1` 文件流框架与 E2EE/策略底座，**不依赖远端 `tar`/`gzip` 等外部系统命令**，保持 Windows/Linux/macOS 行为一致。

## Scope / 范围

- **本轮交付（二期：目录传输与增强）**：
  - **目录递归传输（`--recursive` / `-r`）**：
    - `dotrack mirror push --recursive <localDir> [remoteDir]` 与 `dotrack mirror pull --recursive <remoteDir> [localDir]`；
    - 使用 `.NET` 内置 `System.Formats.Tar` + `System.IO.Compression`（零新增第三方包、零外部 `tar` 进程）实现边打包边流式分片、边接收边解包，不产生全量临时压缩包占用双倍磁盘；
    - 强制防御 **Zip Slip / Tar Slip**（拒绝绝对路径、含 `..` 的条目及指向目标目录外的符号链接），并严格遵守 Agent `AllowedTransferRoots` / `MaxFileSizeBytes` / `AllowFileUpload` / `AllowFileDownload` 策略；
    - 支持 `--exclude <glob>` 过滤（如 `.git`、`node_modules`、`bin`/`obj`）与目录传输实时进度（已传文件数、当前文件名、已传字节、速率）；
    - 目标目录已存在且非空时，默认受 `--overwrite` 保护（或按策略拒绝覆盖已有文件）。
  - **可选流式压缩（`--compress` / `-z`）**：
    - 对单文件与目录流提供可选 Gzip 流式压缩（`FILE_OPEN` 协商 `compression: "none" | "gzip"`），对已压缩后缀（`.zip`、`.gz`、`.tar.gz`、`.tgz`、`.7z`、`.xz`、`.zst`、`.jpg`、`.png`、`.mp4`、`.nupkg` 等）在自动模式下智能跳过压缩避免浪费 CPU；
    - 压缩在 E2EE 加密之前执行（或明文模式下直接压缩载荷），校验仍针对未压缩内容或流式完整校验。
  - **`dotrack mirror cp` 语法糖**：
    - 支持类似 `scp` 的统一入口：`dotrack mirror cp <local> <agent>:<remote>`（映射 `push`）与 `dotrack mirror cp <agent>:<remote> <local>`（映射 `pull`），自动正确处理 Windows 盘符（如 `C:\...` 不误判为 `<agent>:`）；
    - 透传 `--recursive`、`--compress`、`--resume`、`--overwrite`、`--e2ee`、`--output` 等全部选项。
- **前置依赖与非目标**：
  - **强依赖一期** `20261218-mirror-file-transfer` 全部验收通过并合入 `develop`；
  - 不做双向实时目录同步（类 `rsync --delete` / 文件监控同步）或远端直传（Agent A ↔ Agent B 中转）；
  - Go 中继继续保持零落盘、零解包、零新增外部依赖。

## Acceptance criteria / 验收标准

- A01：目录递归 `push -r` 与 `pull -r` 可跨 Windows/Linux/macOS 无损传输多级子目录、空目录与多文件（无需远端安装 `tar`），大目录流式传输内存占用恒定且支持实时进度展示（文件计数 + 字节数 + 速率，`stderr` 与 `stdout` 严格分离）。
- A02：安全防护通过负向测试：恶意归档条目包含绝对路径、`../` 路径穿越或逃逸符号链接时立即以 `path_denied` 拒绝，绝不在目标目录外创建文件。
- A03：`--exclude` 过滤按预期跳过匹配路径；目标已有同名文件时遵循 `--overwrite` 保护语义。
- A04：`--compress` 对大文本/日志显著降低线缆传输字节数且还原后 `SHA-256` 完全一致，并与 `--e2ee` 兼容。
- A05：`dotrack mirror cp` 正确识别 Windows 盘符路径（`C:\path`、`D:/path`）与 `<agent>:<remotePath>`，分别等价路由至 `push` 与 `pull`。
- A06：Go 中继零新增第三方依赖，继续盲透传目录与压缩流；一期单文件 `push`/`pull` 与断点续传零回归。

## Workload and decomposition / 工作量与拆分

- 二期复用一期全部中继桥接能力，协议仅需在 `FILE_OPEN`/`FILE_READY` 做极轻量前向兼容字段扩展（`entryType: "file"|"directory"`、`compression: "none"|"gzip"`、`fileCount`），主要工作集中在 `.NET` 流式归档引擎与安全防护，初步拆分为 3 个子任务：
  - `T01`（主责 Lead）：协议小幅扩展（`SPEC.md` 补充 `entryType`/`compression` 字段与夹具样本）；
  - `T02`（`插件开发`，按需联动 `Go中继开发` 核对协议夹具）：`.NET` 流式 `TarReader`/`TarWriter` + Tar Slip 防护 + `--compress` + `cp` 命令 + 双目标单测；
  - `T03`（主责 Lead）：跨进程目录传输/压缩/`cp` E2E、文档同步与验收报告。

## Questions and decisions / 未决问题与决定

- **分期决策**：一期不做目录，二期专项交付目录递归传输、流式压缩与 `cp` 语法糖（用户于 `<internal-id>` `messageSeq: 162`、`163` 确认）。
- **已确认细节（`messageSeq: 178` 授权启动选项 A）**：
  1. 短选项命名：递归选项采用 **`-R|--recursive`**（避免与全局 `-r|--relay` 短选项冲突），压缩选项采用 `-z|--compress`（附 `--compress-force`）；
  2. 目录流覆盖保护与一期一致：目标目录内存在同名文件且未传 `--overwrite` 时默认返回 `file_exists` 拒绝覆盖，传入 `--overwrite` 原子替换；
  3. 目录流元数据保留相对路径、空目录、UTC `mtime` 及 Unix 文件权限位（屏蔽 setuid/setgid，不恢复跨机 UID/GID）；流式 Tar 校验以未压缩 PAX Tar 字节流 SHA-256 保障端到端完整。

## Risks and review / 风险与审查记录

- **风险**：Tar Slip / 符号链接逃逸安全风险 → `T02` 强制校验每条 `TarEntry.Name` 规范化后必须严格位于目标根目录内，默认忽略或拒绝危险符号链接；Windows 路径分隔符 `\` 与 tar 标准 `/` 转换 → 统一在归档内使用 POSIX `/` 并在解包端安全还原。
- **审查记录**：批次 1（`20261218-mirror-file-transfer`）已于提交 `a3301a4` 验收落盘；用户已于 `<internal-id>` `messageSeq: 178` 授权启动批次 2（选项 A）。
