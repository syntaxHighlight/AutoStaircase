---
id: task-023
title: 提供六项独立日常辅助
status: in-progress
category: enhancement
depends_on: [task-016, task-018]
parent: null
---

# 提供六项独立日常辅助

> 归属 [spec-0003](../specs/0003-vanilla-actions-planning-and-assists.md)。

## 目标与边界

ReflexGate 目前由 MiningController 驱动。复用 Survival、SupplyManager 和现有防御能力，使用上游输入仲裁和合规动作，脱离采矿计划运行。

## 验收条件

- [x] **AC-15** 自卫、回血、食物 Buff、饮料 Buff、解除负面状态、投射物防御独立启停且默认关闭。食物与饮料互不代开，缺少物品不阻塞玩家，采矿默认值不变。
- [ ] **AC-16** 日常自卫可切装备，不追击或控制位移。手动输入只打断冲突辅助，条件恢复后自动继续。采矿和日常需要同一动作时只执行一次，不抢占玩家菜单。

## 验证入口

矿外逐项启停，检查同时触发、缺少补给、手动操作与采矿模式切换。同时遵循[公共验证约定](../specs/0003-vanilla-actions-planning-and-assists.md#公共验证约定)。

## 2026-12-12 验证进展

DailyPolicyTests 验证优先级和开关。HandoffProbe 核对六项独立配置。DailyProbe 实测四项补给逐项开启，每项在手动标记解除后消费一份并核对效果。补给询问按发起功能检查开关，手动接管不再重放。四项均通过关停重开与手动中断复测，日常切入采矿再退出也只消费一份。自卫与投射物防御尚缺实机验证。 [验证报告](../reports/0003-verification.md)

四组日常补给均通过持物菜单复测。补给仍在背包时，指针拿起 17 块石头并保持 12 次更新。菜单、指针、位置和补给保持不变。玩家归位并关包后各项均恢复且只消费一份。
