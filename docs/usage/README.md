# Dotrack 官方插件手册

本目录收录 Dotrack 官方插件的使用手册。每个插件都可以单独安装和升级，按需选用，互不影响。

## 插件目录

| 插件 | 命令入口 | 用途 | 手册 |
| --- | --- | --- | --- |
| **Dotrack Mirror**（`dotrack-plugin-mirror`） | `dotrack mirror` / `dotrack m` | 跨网段远程执行命令、传输大文件与目录（无需公网 IP 与入站端口） | [查看 Mirror 使用手册](dotrack-plugin-mirror/README.md) |

## 如何获取插件

通常有两种方式：

1. **在已安装的 Dotrack 中安装（适合同时使用多个插件的用户）**
   ```bash
   dotrack plugin install <plugin-id>
   ```
   关于 `dotrack` 本身的安装、多环境配置、私有源和插件管理，请参阅 [Dotrack 官方仓库](https://github.com/leoninew/dotrack) 中的使用手册（`docs/usage/`）。

2. **使用插件便携包（适合开箱即用）**
   部分插件提供内置 `dotrack` 与插件本体的单包下载，解压即可直接使用，具体下载与使用方式见对应插件手册。
