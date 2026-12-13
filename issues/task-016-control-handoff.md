---
id: task-016
title: 统一输入所有权与即时交还
status: done
category: enhancement
depends_on: []
parent: null
---

# 统一输入所有权与即时交还

> 归属 [spec-0003](../specs/0003-vanilla-actions-planning-and-assists.md)。

## 目标与边界

ModEntry 已能识别实体输入，但 MiningController.ResumeManually 经 Stop 仍会尝试恢复戒指。区分模组输入与玩家输入，给菜单与日常辅助提供共用的交还规则。

## 验收条件

- [x] **AC-01** 手动移动、使用工具或交互立即终止自动采矿，不吞掉玩家输入。停止键释放模组输入并取消后续计划，不追加换戒指、整理或强制截断原版动画。
- [x] **AC-02** 背包打开且指针持物时交还原状，联机也不延迟。自动失败且无人接管时保留原暂停配置和夜间保护，已有菜单不重复打开。

## 验证入口

结合 NightProtectionTests，在键鼠和手柄下检查停止后的首个更新。同时遵循[公共验证约定](../specs/0003-vanilla-actions-planning-and-assists.md#公共验证约定)。

## 2026-12-12 验证进展

HandoffProbe 核对了持物停止及下一帧，NightProtectionTests 通过。MonoGame 键鼠注入和 SDL 虚拟手柄实测停止、切槽、移动、重绑、使用工具和交互。修正轻微斜向摇杆偏移误停。缺少补给时的自动暂停开关两档及夜间保护通过。硬件驱动未测。 [验证报告](../reports/0003-verification.md)

单人满包暂存回收中，在指针分别持有原栈和待回收物品时调用公开停止接口，两次均在调用当下停止，随后的 12 次更新原菜单仍在，未删除或退款。

本机回环双进程验证通过。客机打开背包持有 17 块石头，调用停止接口当下即交还。游戏时间从 6:10 推进到 6:20，连续 121 次更新状态保持，随后用原版点击放回原槽，房主也看到了 17 块石头。纯原版房主的兼容性由 AC-17 单独跟踪。
