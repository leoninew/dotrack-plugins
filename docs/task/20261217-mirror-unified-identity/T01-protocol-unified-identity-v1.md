# Task / 任务：T01 - protocol-unified-identity-v1

最后修改时间: 2026-12-17 17:17:00

## Review status / 审查状态

Accepted

## Goal / 目标

完成 `protocol/mirror-v1/` 统一 Ed25519 双端身份协议规范与跨语言确定性测试夹具（不做 `agentSecret` 向前兼容），作为 `T02` 与 `T03` 并行开发的唯一权威契约。

## Scope / 范围与可写边界

- 仅写 `protocol/mirror-v1/SPEC.md`、`protocol/mirror-v1/fixtures/frames.json`、`protocol/mirror-v1/fixtures/device_auth.json`、`protocol/mirror-v1/fixtures/stage3.json`、`protocol/mirror-v1/fixtures/unified_identity.json`。

## Delivery evidence / 交付与验收记录

- 分配编号：`D-T01-1`（主责 `产品` 直推，基线 `786dd44`）。
- 已使用 Go 标准库 `crypto/ed25519` 基于 RFC 8032 Test Vector 2 生成 `protocol/mirror-v1/fixtures/unified_identity.json`（含 `tunnelAuth`、`relayApiAuth`、`e2eeHandshakeAuth` 3 套确定性签名与 6 条协议帧样本），并同步更新 `SPEC.md`、`frames.json`、`device_auth.json`、`stage3.json` 移除 `agentSecret`。
- 结论：**Accepted**，可立即并行派发 `T02` 与 `T03`。
