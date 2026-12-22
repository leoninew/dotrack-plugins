[English](SECURITY.md) | 简体中文

# 安全策略

## 支持的版本

仅对 `develop` 分支上的最新正式版本提供安全修复：

| 组件 | 版本 | 是否支持 |
| --- | --- | --- |
| `dotrack-plugin-mirror` | `0.2.6+`（最新） | 是 |
| `dotrack-plugin-mirror-relay` | `0.1.0+`（最新） | 是 |
| 更早版本 | — | 否 |

## 报告安全漏洞

由于 `dotrack-plugin-mirror` 涉及跨网段远程命令执行与文件传输，我们会以最高优先级响应安全报告。

请**不要**在公开的 GitHub Issue、Pull Request 或 Discussion 中披露漏洞。

请通过 **GitHub 私密漏洞报告**（在 `leoninew/dotrack-plugins` 仓库进入 `Security` → `Advisories` → `Report a vulnerability`）提交，或发送邮件至 `leoninewang@outlook.com`。

报告中请尽量包含：
- 受影响组件（`dotrack-plugin-mirror` 或 `dotrack-plugin-mirror-relay`）、版本与操作系统。
- 最小复现步骤或 PoC。
- 受影响的信任边界与潜在危害。

我们力争在 **72 小时**内确认收到，并在 **7 天**内给出修复计划。

## 威胁模型与安全边界

属于安全响应范围：
- **密码协议（`mirror-v1`）**：Ed25519 设备身份与挑战应答鉴权、`dmj1_...` 口令指纹钉扎、X25519 + HKDF-SHA256 + AES-256-GCM 端到端加密（`--e2ee`）及防中继 MITM 的 Ed25519 握手签名。
- **授权与撤销**：接入码防暴力尝试作废、信任库校验、在线即时终止与离线持久化撤销（`mirror trust revoke` 与签名自撤销）。
- **被控端策略与传输边界**：命令白名单/黑名单、工作目录与文件传输根目录约束（含符号链接与路径穿越校验）、`--no-shell` 限制及高危环境变量拦截。
- **中继安全**：公网模式强制 TLS 或 `--trusted-proxy`（禁止静默降级明文 HTTP）、单流滑动窗口防 OOM 背压及配对速率限制。
- **密钥管理**：私钥（`device-private-key`）、授权凭据与中继 API Token 统一托管于 `ISecretStore` 或环境变量，严禁明文写入普通配置文件。

重要运维边界说明：
- **默认无限制模式**：未传入 `--allow` 或 `--policy-file` 时，已授权控制机可以被控机当前操作系统用户权限执行命令；面向共享或敏感主机时，请务必配置白名单策略（`--policy-file`、`--allow`、`--allow-cwd`、`--no-shell`、`--require-e2ee`）。
- **E2EE 与后台作业互斥**：`--detach` 异步作业依赖中继暂存输出日志，与 `--e2ee` 互斥；对中继保密敏感载荷时请保持默认的端到端加密模式。
- **中继自建责任**：本仓库不内置公共中继，部署自建 `dotrack-plugin-mirror-relay` 时请自行保障 TLS 证书、访问控制与资源配额。
