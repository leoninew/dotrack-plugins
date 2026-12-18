# T04: 跨进程 E2E、文档同步与最终验收

- 状态：done
- 负责人：主责（Lead）
- 依赖：`T02`、`T03`
- 内容：
  1. 在 `tests/DotRack.Plugin.Mirror.E2E.Tests/` 新增真实 Go 中继 + `DotRack.Host` 跨进程 E2E：
     - `setup agent --start` 自动出码 → 控制机 `setup client --join-code <码>` 免审批秒批 + 公钥钉扎 + `exec`（默认 E2EE）成功；
     - 同一单次接入码二次复用立即以 `join_code_invalid`（退出 `255`）拒绝；
     - `dotrack mirror invite` 签发新码 → 第二台控制机免审批接入成功；
  2. 同步更新 `README.md`、`docs/guides/mirror-usage.md` 与验收报告 `docs/verification/20261218-mirror-join-code.md`；
  3. 跑通全量 Go `-race` + .NET 双目标单测 + 跨进程 E2E + `pack-plugins.sh`。
