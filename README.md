# DotRack Mirror

基于 [DotRack](https://github.com/leoninew/dotrack)（`v0.0.2` / `HostApiVersion 0.2`）构建的首个正式插件仓，提供跨公网与局域网的**命令行镜像（CLI Mirror）**能力：在环境 A 运行 `dotrack mirror agent` 主动出站连接中继，在当前环境 B 通过 `dotrack mirror exec` 透明执行远端命令并实时获取 `stdout`/`stderr` 与精确退出码。

本仓库同时预留了多插件平级扩展结构，后续可继续承接其他 DotRack 官方插件。

## 仓库目录规划

```text
dotrack-mirror/
├── docs/                           # 分阶段 SpecFlow 记录（intent / plan / task / verification）与文档
├── protocol/
│   └── mirror-v1/                  # 跨语言二进制帧协议规范与共享测试夹具（Go & .NET）
├── relays/
│   └── mirror-relay/               # Go 轻量中继服务（多平台可执行文件 + 多架构 Docker 镜像）
├── plugins/
│   └── DotRack.Plugin.Mirror/      # 命令行镜像插件（net8.0;net10.0，顶层命令 `mirror`）
├── tests/                          # 插件单元测试 + Go 中继/.NET 插件真实跨进程 E2E
├── scripts/                        # 构建、多平台中继打包与本地联调脚本
├── Directory.Build.props
├── Directory.Packages.props
├── global.json
└── NuGet.config
```

## 分阶段演进路线

每个阶段按 SpecFlow 独立记录与验收：

1. **阶段 1（`mirror-mvp`，规划中）**：[docs/intent/20261217-mirror-mvp.md](docs/intent/20261217-mirror-mvp.md)
   - 跨语言 `mirror-v1` 二进制帧复用协议与共享测试夹具；
   - Go 多平台中继 `mirror-relay`（公网 TLS/反代 + 局域网 HTTP、Docker 镜像、GitHub Releases 多平台发布）；
   - `DotRack.Plugin.Mirror` 插件（顶层命令 `mirror`：`agent` / `exec` / `relay` / `targets` / `ping`），支持按需下载并运行对应平台中继可执行文件、非交互命令流式镜像（`stdin`/`stdout`/`stderr` 原始字节流、`Ctrl+C` 远端进程树终止、`--output json`、精确退出码）与轻量预共享凭据过渡鉴权。
2. **阶段 2（`mirror-device-auth`，待排期）**：
   - 零信任双端设备鉴权：设备标识、Ed25519 密钥对生成、首次短确认码配对、用户目录可信设备库持久化（纳入可信列表后免反复确认、支持在线/离线即时撤销）。
3. **阶段 3（后续增强，待排期）**：
   - 远端命令策略/受限白名单模式、能力声明与发现、本地命令映射/透传、可选端到端加密（E2EE）与后台 detach 任务等。
