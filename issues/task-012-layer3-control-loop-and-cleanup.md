---
id: task-012
title: 收紧 Layer 3 控制闭环、反射恢复与执行器状态清理
status: done
category: enhancement
triage: ready-for-agent
depends_on: []
parent: null
---

# 收紧 Layer 3 控制闭环、反射恢复与执行器状态清理

> 本地任务草稿（待用户确认规格 [spec-0002](../specs/0002-v2-architecture-optimization.md) 后就绪）。含 1 项待确认项（联机长锁定期间是否前置夜护与死亡检查）。

## 目标与背景

修复 Layer 3 主控与执行器中的活锁漏洞、动作切换固定空等 1 帧、不可硬抗爆炸三处口径分裂、`HasAbandonedExplosions` 只读副作用、`AtomicActionRunner` 隐式状态残留以及 v1 遗留死代码。

## 涉及模块与改造要点

1. **反射暂停与卡死进度保护（[MiningController.cs](../src/AutoStaircase/MiningController.cs)、[MotionController.cs](../src/AutoStaircase/MotionController.cs)）**
   - 拆分 `motion.PauseForReflex()`（暂停移动输出与 DWA 滞回，保留卡死计数与 `activeAvoidTile`）与 `motion.Stop()`；`ReflexGate` 返回 `Busy` 时改为调用 `PauseForReflex()`。
   - `ReflexGate` 退出 `Busy` 且角色位移明显偏离时标记 `needsReplan = true`；为非战斗移动意图补充意图级进度看门狗。
2. **消除动作切换固定 1 tick 空等（[MiningController.cs](../src/AutoStaircase/MiningController.cs)）**
   - `Update()` 在意图返回 `Succeeded`/`Failed`、本帧尚未重规划且玩家仍可自由行动时，允许同帧执行最多 1 次“立即重规划 → 启动新意图首帧”。
3. **爆炸威胁口径统一与副作用消除（[MiningController.cs](../src/AutoStaircase/MiningController.cs)、[ReflexGate.cs](../src/AutoStaircase/ReflexGate.cs)、[AtomicActionRunner.cs](../src/AutoStaircase/AtomicActionRunner.cs)）**
   - 每帧计算一次统一的不可硬抗爆炸威胁摘要，共享给 `ReflexGate`、`TryEvadeImminentHazard` 与 `BuildDwaContext`。
   - 将 `HasAbandonedExplosions` 改为纯只读查询，仅由每帧开头的 `UpdateAbandonedExplosions()` 推进一次 `Pending.Update()`；合并 `IsPickupPause` 处连续两次重复的 `HasNearbyThreat` 调用。
4. **`AtomicActionRunner` 状态隔离与 5 处缺陷修复（[AtomicActionRunner.cs](../src/AutoStaircase/AtomicActionRunner.cs)）**
   - 将平铺的 18 个跨帧字段拆为按意图生命周期绑定的轻量状态，消除跨意图/跨阶段残留：
     1. `ExecuteSweepLoot` 离开磁力圈移动时重置 `lootWaitTicks`，`IsSameOngoingIntent` 比对关键目标而非仅 `TargetTile`；
     2. `ExecutePickaxe` 已居中且无可用镐子/无法瞄准时即刻返回失败，不空等 10 帧；
     3. `VolcanoActionKind.ClearMonster` 显式清零 `volcanoWaitUpdates` 并避免因 `ReflexGate` 跳过自卫而干耗 180 帧；
     4. `ExecuteTakeExit` 改为 `includeLootHints: !ctx.SingleDescent`；
     5. `ExecuteBlast` 等木乃伊分支在不闪避时停止移动。
5. **死代码与重复逻辑清理（[Survival.cs](../src/AutoStaircase/Survival.cs)、[ReflexGate.cs](../src/AutoStaircase/ReflexGate.cs)、[MiningController.cs](../src/AutoStaircase/MiningController.cs)、[BlastGeometry.cs](../src/AutoStaircase/BlastGeometry.cs)、[Mining.cs](../src/AutoStaircase/Mining.cs)、[ExplosiveShotPlanner.cs](../src/AutoStaircase/ExplosiveShotPlanner.cs)）**
   - 移除 `Survival` 中已移交 `LocalDwa` 的弹道侧步死分支及 `tryProjectileStep` 参数；收敛 `ReflexGate` 与 `Survival` 重复的 `TryInterceptProjectile` / `IsActionBlocked`。
   - 清理恒为真的 `!actionRunner.IsMidLockedAction` 守卫及全仓零调用死方法（`BlastGeometry.CollectCentersCoveringTile`、`Mining.CanUseBombs`、`ExplosiveShotPlanner` 9 参数重载）。

## 待确认项

- 是否将 `farmer.health <= 0` 与 `NightProtection.IsDue` 前置到 `MiningController.TickLockedSubstate` 之前（保护联机模式下开箱/火山长锁定期间不漏夜护与死亡退出）。

## 验收条件

对应 [spec-0002](../specs/0002-v2-architecture-optimization.md#layer-3-控制闭环与清理sc-5) 的 **AC-14 ~ AC-17**：

- [x] **AC-14**：`ReflexGate` 返回 `Busy` 不再清零卡死计时器与避让格；退出 `Busy` 且发生击退位移时及时重规划。
- [x] **AC-15**：意图完成/失败且玩家自由时同帧完成 1 次接续重规划并执行新意图首帧，无多余 1 tick 空等且不会同帧无限循环。
- [x] **AC-16**：不可硬抗爆炸威胁每帧单次计算、三处口径一致；`HasAbandonedExplosions` 为纯只读且无多次推进 `Pending.Update()`。
- [x] **AC-17**：`AtomicActionRunner` 5 处状态/特判缺陷全部修复，且 `Survival`/全仓已确认死代码清理完成、构建与测试全绿；已将联机死亡/夜护前置至 `TickLockedSubstate` 之前。

## 验证入口

- `dotnet build src/AutoStaircase/AutoStaircase.csproj`
- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
