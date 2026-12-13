---
id: task-021
title: 按整叠损失与槽位机会成本腾格
status: done
category: enhancement
depends_on: [task-019]
parent: null
---

# 按整叠损失与槽位机会成本腾格

> 归属 [spec-0003](../specs/0003-vanilla-actions-planning-and-assists.md)。

## 目标与边界

MiningItemPolicy.ShouldMakeRoom 限制触发物，InventoryCleanup 按清单排序。引入容量边际价值并用已验证的菜单事务执行替换。

## 验收条件

- [x] **AC-11** 有空位或能完整合堆时不腾格。满包只在通过保护检查的 Discard 栈中选整叠净损失最低者，无合法候选则放弃。低单价但总损失高的栈不会优先被丢。
- [x] **AC-12** 普通掉落也能触发替换。新物价值 250g、损失 200g 时，额外机会与操作成本合计低于或高于 50g 分别接受或拒绝。可腾容量和未来需求变化能改变决策。

## 验证入口

固定背包快照，对比品质、数量、垃圾桶等级、剩余时间与未来掉落预期，实机检查整包差异。同时遵循[公共验证约定](../specs/0003-vanilla-actions-planning-and-assists.md#公共验证约定)。

## 2026-12-12 验证进展

SlotValueTests 覆盖整叠净损失、叠加容量、增量检查、50g 边界和未来需求。白名单与保护条件经代码复核。满背包实测普通钻石触发替换。保留 999 个石头的整栈，丢弃 5 个史莱姆泥，到账 15g，核对其余槽位及指针。多掉落同时抢占空位仍属额外覆盖缺口。 [验证报告](../reports/0003-verification.md)
