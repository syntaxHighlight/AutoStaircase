---
id: task-019
title: 合并菜单事务并计入真实成本
status: in-progress
category: enhancement
depends_on: [task-016, task-017, task-018]
parent: null
---

# 合并菜单事务并计入真实成本

> 归属 [spec-0003](../specs/0003-vanilla-actions-planning-and-assists.md)。

## 目标与边界

AutomaticInventory 直接构造菜单，InventoryCleanup、RingLoadouts 等绕过菜单。用上游交还规则、时间定价与审计结果迁移这些调用，为套现提供可中断的指针操作。

## 验收条件

- [x] **AC-07** 兼容且同时可执行的请求只开关一次背包，按原版可达顺序执行，确认结果后推进。共享开销只计一次，按实际停钟区间计价。
- [x] **AC-08** 开包失败、目标变化或用户接管时不沿用旧槽位，不误丢或重复消费物品，不关闭玩家菜单。仅为当前请求做必要的快捷栏调整。

## 验证入口

实机组合清包、换戒与装填，记录开关次数及耗时，再测试切页、物品移位与开包失败。同时遵循[公共验证约定](../specs/0003-vanilla-actions-planning-and-assists.md#公共验证约定)。

## 2026-12-12 验证进展

MenuBatchTests 覆盖中止、等待、按键释放和批次计价。生产探针同一次开包换戒并丢弃，物品和金额核对通过。自动装填因上游功能停用，未做端到端验证。 [验证报告](../reports/0003-verification.md)
