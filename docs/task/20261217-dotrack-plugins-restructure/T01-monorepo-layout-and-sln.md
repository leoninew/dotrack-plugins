# Task / 任务：T01 - monorepo-layout-and-sln

最后修改时间: 2026-12-17 18:26:00

## Review status / 审查状态

Accepted

## Goal / 目标

依据用户补充（消息 `#94`：目录无需移动），保留现有 `plugins/DotRack.Plugin.Mirror/`、`relays/mirror-relay/`、`protocol/mirror-v1/`、`tests/` 目录路径零移动，将根解决方案更名为 `DotRack.Plugins.sln` 作为多插件根入口。

## Scope & writable boundaries / 范围与可写边界

- 执行者：`产品（Lead）`
- 范围：`DotRack.Mirror.sln` → `DotRack.Plugins.sln`。

## Acceptance checks / 验收标准

- `DotRack.Plugins.sln` 已生效，`plugins/`、`relays/`、`protocol/`、`tests/` 保持原路径零移动。

## Execution & delivery log / 接收与交付记录

- 已通过 `git mv DotRack.Mirror.sln DotRack.Plugins.sln` 完成根解决方案切换，原有目录保持零移动。
