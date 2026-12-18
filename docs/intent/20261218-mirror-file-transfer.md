# Intent / 意图：20261218-mirror-file-transfer

最后修改时间: 2026-12-18 18:28:00

## Review status / 审查状态

Accepted

## Background and goals / 背景与目标

- 当前 `dotrack-mirror-plugin` 已具备零信任双端 Ed25519 身份、一次性接入码配对、策略白名单、E2EE 与后台任务能力，但缺少原生文件传输通道。通过 `cat | dotrack mirror exec` 拼凑传输大文件存在五大痛点：无总大小与实时进度/速率/ETA、无端到端 SHA-256 校验与原子落盘、断流无法续传、依赖远端 shell（与 `allowlist` 策略冲突）且 Windows 跨平台体验差。
- **一期目标（批次 1）**：基于既有 `mirror-v1` 复用出站 WSS 隧道，新增原生单文件流传输能力（`dotrack mirror push` / `dotrack mirror pull`），原生支持大文件分片流控、默认断点续传、显式 `--overwrite` 覆盖保护、流式 SHA-256 校验与原子落盘、TTY/非 TTY/JSON 进度展示、可选/强制 E2EE 加密以及 Agent 路径边界策略与审计日志，同时保持 Go 中继无状态、零落盘、零新增外部依赖。

## Scope / 范围

- **本轮交付（一期：单文件传输）**：
  - `mirror-v1` 协议新增文件流帧段 `30..33`（`FILE_OPEN`、`FILE_READY`、`FILE_CHUNK`、`FILE_DONE`），复用 `/exec/v1` 入口按首帧分流，**不新增中继 HTTP 路由与反代配置**；
  - Go 中继（`relays/mirror-relay`）完成 `FILE_*` 帧盲透传桥接、按 `GrantID` 在线 `trust revoke` 实时中断、文件流并发/内存预算保护；
  - `.NET` 插件（`plugins/DotRack.Plugin.Mirror`）新增 `dotrack mirror push` 与 `dotrack mirror pull`：
    - 大文件分片（默认 `256 KiB`，支持 `--chunk-size` `64 KiB`–`512 KiB`）与大窗口流控协商（默认 `2 MiB`，支持 `512 KiB`–`4 MiB`）；
    - 默认开启断点续传（`--resume` 默认 `true`，提供 `--no-resume` 强制从零重传），写入方统一使用同目录 `.part` 临时文件并在续传握手时校验前缀哈希防源文件变更错拼；
    - 覆盖保护默认开启（目标文件已存在时默认拒绝并返回 `file_exists`，必须显式传 `--overwrite` 才允许覆盖）；
    - 边传输边计算增量 `SHA-256`，完成后校验一致再原子 `Move` 落盘；
    - 进度展示严格遵循 `stdout`/`stderr` 分离：TTY 向 `stderr` 节流刷新单行进度条（进度条、百分比、已传/总大小、速率、ETA、E2EE 标识），非 TTY 降级为无 ANSI 里程碑行，`--output json` 保持 `stdout` 单条纯净 JSON，提供 `--no-progress` 与 `--progress-json`；
    - 复用现有 Ed25519 设备令牌与 X25519 + HKDF-SHA256 + AES-256-GCM E2EE（`--e2ee` / `--no-e2ee` 继承 Profile `defaultE2ee`，Agent `RequireE2ee` 强制生效）；
    - Agent 侧路径安全边界校验（复用 `AllowedCwds` / 新增 `AllowedTransferRoots`、防 `..` 与符号链接逃逸、`AllowFileUpload`/`AllowFileDownload`/`MaxFileSizeBytes` 与磁盘剩余空间检查）并写入 `audit.jsonl`。
- **明确非目标（留待二期 `20261218-mirror-file-transfer-ext`）**：
  - 不做目录递归传输（`--recursive`），若传入本地或远端目录直接以明确错误拒绝；
  - 不做流式压缩（`--compress`）；
  - 不做 `dotrack mirror cp` 语法糖。

## Acceptance criteria / 验收标准

- A01：跨语言协议规范（`protocol/mirror-v1/SPEC.md` 第 12 节）与共享夹具（`protocol/mirror-v1/fixtures/file_transfer.json`）在 Go `go test -race` 与 `.NET` 双目标（`net8.0`/`net10.0`）单测中 100% 逐字节双向契约通过。
- A02：Go 中继保持零新增第三方依赖（仅 `github.com/coder/websocket`），零落盘、零日志打印凭据与文件内容；复用 `/exec/v1` 盲透传 `FILE_*` 帧并支持文件流内存/并发上限保护与在线 `trust revoke` 实时中断。
- A03：`dotrack mirror push` 与 `dotrack mirror pull` 可稳定传输大于滑动窗口数倍的二进制大文件（E2E 实测 `>= 6 MiB`），端到端 `SHA-256` 完全一致，且在明文与 `--e2ee` 模式下均无损通过。
- A04：中断传输保留 `.part` 文件后，二次执行默认 `--resume` 可从断点续传（`resumedFrom > 0`）并原子落盘；若源文件在续传前发生篡改，前缀校验拒绝错误拼接并自动回退或报错；传入 `--no-resume` 从 0 重传。
- A05：目标文件已存在时，未传 `--overwrite` 拒绝覆盖且原文件保持完整；传入 `--overwrite` 后仅在 `SHA-256` 校验通过时原子替换；传入目录路径时明确拒绝并提示一期仅支持单文件。
- A06：进度渲染全部写向 `stderr`（TTY 单行进度条、非 TTY 里程碑行、`--no-progress` 静默、`--progress-json` NDJSON）；`--output json` 下 `stdout` 仅为单条可解析 JSON，严禁混入进度或诊断文本；插件零静态 `Console.` 调用。
- A07：Agent 路径穿越（`..` / 越出允许根目录）、策略禁止上传/下载、超 `MaxFileSizeBytes`、缺失强制 E2EE、以及传输中途执行 `mirror trust revoke` 均被及时拒绝或掐断并记录至 `audit.jsonl`。

## Workload and decomposition / 工作量与拆分

- 一期涉及跨语言协议、Go 中继桥接、`.NET` 分片续传/进度引擎及跨进程 E2E，按既有仓库职责拆分为 4 个独立子任务：
  - `T01`（主责 Lead）：协议规范第 12 节与跨语言夹具 `file_transfer.json`；
  - `T02`（`Go中继开发`，依赖 `T01`）：Go 中继 `FILE_*` 帧协议、`/exec/v1` 分流盲透传与内存预算；
  - `T03`（`插件开发`，依赖 `T01`）：`.NET` 协议层、文件分片/窗口/续传/E2EE/策略引擎、进度渲染与 `push`/`pull` 命令；
  - `T04`（主责 Lead，依赖 `T02`、`T03`）：跨进程真实 E2E、文档同步与最终验收。
- `T02` 与 `T03` 写边界完全隔离，可在 `T01` 完成后并行推进。

## Questions and decisions / 未决问题与决定

- **命令命名**：一期提供 `dotrack mirror push` / `dotrack mirror pull`；`cp` 语法糖放二期（用户于 `messageSeq: 162` 采纳）。
- **一期/二期边界**：一期聚焦单文件大文件分片、默认 `--resume`、显式 `--overwrite`、进度展示与 E2EE，不做目录；目录递归传输纳入二期 `20261218-mirror-file-transfer-ext`（用户于 `messageSeq: 163` 明确确认）。
- **覆盖与续传默认策略**：`--resume` 默认开启（支持 `--no-resume` 关闭）；覆盖已有目标文件默认禁止，需显式 `--overwrite`（用户于 `messageSeq: 163` 明确确认）。

## Risks and review / 风险与审查记录

- **风险**：多条大文件流同时打满 2–4 MiB 窗口可能推高小内存容器版 `mirror-relay` 的瞬时内存占用 → 在 `T02` 中引入可配置的文件传输流并发/缓冲上限；Windows 目标文件被占用导致 `.part` 替换失败 → 同目录 `.part` 配合清晰错误码反馈；反代 WS 单消息上限 → 默认分片 `256 KiB`（远小于 `1 MiB`）且沿用 20s 心跳保活。
- **用户确认来源**：Conflua 频道 `<internal-id>` `messageSeq: 162`（采纳分析建议并按两期文档推进）、`messageSeq: 163`（明确一期纳入 `--resume`、`--overwrite`、不做目录，二期做目录）。
