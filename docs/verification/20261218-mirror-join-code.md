# Verification: 一次性接入码免审批配对（`mirror-join-code`）

- 状态：Passed
- 日期：2026-12-18
- 对应意图：[20261218-mirror-join-code.md](../intent/20261218-mirror-join-code.md)
- 对应计划：[20261218-mirror-join-code.md](../plan/20261218-mirror-join-code.md)

## 交付项核对

1. **跨语言协议与夹具（`T01`）**：
   - `protocol/mirror-v1/SPEC.md` 新增第 11 节；
   - `protocol/mirror-v1/fixtures/join_code.json` 固化 Crockford Base32 字符表、规范化样本、确定性 HMAC-SHA256 `joinProof` 向量（`h05iE7XGJJ9p-d7P74FUUdzmkzbgPPDI2hG7GVEisK4`）与 `PAIR_REQUEST` 含 `joinProof` 帧样本。
2. **Go 中继（`T02` / `T29`）**：
   - `protocol/v1` 新增 `ErrCodeJoinCodeInvalid`、`JoinProof`、`Reason` 与 `join_code.go` 辅助，契约测试全量核验 `join_code.json`；
   - `internal/pairing` 在 `POST /v1/pairings` 校验 `joinProof <= 128` 并零日志/零落盘盲透传至 `PAIR_REQUEST (10)`，`GET /v1/pairings/{requestId}` 透传拒绝 `reason`；
   - `go.mod` 零新增第三方依赖（仍仅 `github.com/coder/websocket v1.8.15`）。
3. **.NET 插件（`T03` / `T30`）**：
   - `JoinCodeCrypto`、`JoinCodeStore`（`<DataDir>/mirror/join-codes.json`，跨进程锁 + 原子写 + Unix `0600` + 默认 5 分钟过期 + 单次消费即删 + 5 次失败自动销毁）；
   - `DeviceAuthService` 本地验签 `joinProof` 秒批并回发 Agent 公钥三元组，错码立即返回 `join_code_invalid` 不落入待审队列；
   - `dotrack mirror setup agent --start` 默认签发一次性接入码并打印可直接复制的控制机命令（支持 `--no-join-code` / `--join-code-ttl`）；
   - 新增 `dotrack mirror invite`（支持 `--ttl`、`--uses`、`--label`、`--list` 零明文、`--clear`、`--output json`）；
   - `dotrack mirror setup client` 与 `dotrack mirror pair` 支持 `--join-code <code|->` 与 `DOTRACK_MIRROR_JOIN_CODE`；
   - 顺手修复 `DetachedJobManager` 状态持久化先于内存快照发布的微竞态。
4. **跨进程 E2E 与文档（`T04` / `T31`）**：
   - 新增 `tests/DotRack.Plugin.Mirror.E2E.Tests/MirrorJoinCodeE2ETests.cs`（覆盖 `setup agent --start` 自动出码 → 控制机 1 免审批秒批 + 公钥钉扎 + 默认 E2EE 远端执行 → 单次码二次复用 `[mirror:join_code_invalid]` 退出 `255` → `mirror invite` 动态签发 + `--list` 零明文 → 控制机 2 经 `--join-code -` stdin 自动配对执行 → `invite --clear`）；
   - 同步更新 `README.md` 与 `docs/guides/mirror-usage.md`。

## 全量验证结果

| 验证项 | 命令 | 结果 |
| --- | --- | --- |
| Go 静态检查与单测（Windows） | `cd relays/mirror-relay && go vet ./... && go test -count=1 ./...` | **6/6 包 PASS** |
| Go 竞态检测（Docker `golang:1.25`） | `go vet ./... && go test -race -count=1 ./...` | **6/6 包 PASS（0 race）** |
| .NET 双目标构建 | `dotnet build DotRack.Plugins.sln -c Release -p:RestoreAdditionalProjectSources=...` | **0 Warning(s), 0 Error(s)**（`net8.0` & `net10.0`） |
| .NET 双目标单测与协议契约 | `dotnet test tests/DotRack.Plugin.Mirror.Tests/... -c Release --no-build` | **`net8.0` 107/107 PASS、`net10.0` 107/107 PASS** |
| .NET 全量跨进程 E2E | `dotnet test tests/DotRack.Plugin.Mirror.E2E.Tests/... -c Release --no-build` | **`net8.0` 14/14 PASS、`net10.0` 14/14 PASS** |
| 插件打包 | `scripts/pack-plugins.sh --skip-tests --dotrack-feed ./artifacts/dotrack-feed` | **成功**（`dotrack-mirror-plugin.0.1.0.nupkg`，SHA-256 `1ec574e9...be4bde`） |
| 空白与补丁检查 | `git diff --check` | **0 错误** |
