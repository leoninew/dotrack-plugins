[English](README.md) | 简体中文

# Dotrack 官方插件手册

本目录收录 Dotrack 官方插件的使用手册。每个插件都可以单独安装和升级，按需选用，互不影响。

## 插件目录

| 插件 | 命令入口 | 用途 | 手册 |
| --- | --- | --- | --- |
| **Dotrack Mirror**（`dotrack-plugin-mirror`） | `dotrack mirror` / `dotrack m` | 跨网段远程执行命令、传输大文件与目录（无需公网 IP 与入站端口） | [查看 Mirror 使用手册](zh-CN/dotrack-plugin-mirror/README.md) |

## 如何获取插件

无论采用哪条路线，最终调用入口始终统一为 **`dotrack`**：

1. **直接下载插件压缩包（一步到位，开箱即用）**
   部分插件提供已内置 `dotrack` 与插件本体的平台压缩包（`.zip` / `.tar.gz`），免 `.NET SDK` 解压即用，具体下载与安装步骤见对应插件手册。

2. **先装 `dotrack` 宿主，再装插件（适合同时使用多个插件的用户）**
   ```bash
   # 在线从 NuGet 源安装
   dotrack plugin install <plugin-id>

   # 或从离线下载的 .nupkg 文件安装
   dotrack plugin install ./<plugin-id>.<版本号>.nupkg
   ```
   关于 `dotrack` 宿主的安装（一键脚本、`dotnet tool`、独立压缩包）、多环境配置、私有源和插件管理，请参阅 [Dotrack 使用手册](https://github.com/leoninew/dotrack/blob/develop/docs/usage/README.zh-CN.md)。
