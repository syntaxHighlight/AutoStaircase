---
id: task-017
title: 增加游戏时间与现实时间倾向
status: done
category: enhancement
depends_on: []
parent: null
---

# 增加游戏时间与现实时间倾向

> 归属 [spec-0003](../specs/0003-vanilla-actions-planning-and-assists.md)。

## 目标与边界

沿用 StrategicMdp 的秒数换算和 ValuePerSecond，让候选预排与时间线对相同耗时定价一致，供菜单和远端拾取使用。

## 验收条件

- [x] **AC-03** 新增 −50 至 +50 独立倾向，默认 0。两端分别仅按游戏和现实耗时评分，不改变下层倾向、截止时间或实际剩余游戏时间。
- [x] **AC-04** 以每秒 200g、耗时 0.1 秒为例，正常流逝时各档均扣 20g，全程停钟时扣 20α g。部分暂停与并行等待不重复扣费，筛选与完整评分口径一致。

## 验证入口

在 StrategicMdpTests、TimelinePlannerTests 对照固定收益与不同暂停比例，检查旧配置加载及界面。同时遵循[公共验证约定](../specs/0003-vanilla-actions-planning-and-assists.md#公共验证约定)。

## 2026-12-12 验证进展

TimeCostTests、TimelinePlannerTests 覆盖权重、并发、候选排序和最终分数。原隔离配置缺失新字段仍可正常运行，双语键集一致。 [验证报告](../reports/0003-verification.md)
