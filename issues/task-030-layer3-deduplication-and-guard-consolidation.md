---
id: task-030
title: 收敛 Layer 3 守卫原语、武器/威胁扫描与动作样板
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-026]
parent: null
---

# 收敛 Layer 3 守卫原语、武器/威胁扫描与动作样板

> 本地任务草稿（归属 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md)，待用户确认规格后进入实施）。依赖 `task-026` 先清除 `Survival`/`Mining`/`FloorCombat`/`Loot` 等死代码，避免合并重复逻辑时混入废弃分支。

## 目标与背景

Layer 3 存在大量跨文件复制的规则与执行样板：原版输入/菜单/锁定守卫散落 11+ 处且细节略有漂移；`HasBugKiller` 有 3 处独立实现、近战武器挑选循环散落 5 处、投射物与怪物速度外推各重复 2 处、单石出梯概率与背包容纳检查分别重复 2 处与 4 处；`AtomicActionRunner` 的 6 个意图执行方法反复复制“移动→居中→闪避→切幸运戒”流程；`MiningController.UpdateSingleDescent` 重复实现出口与放梯查找。本任务在严格保留原版 1.6.15 合规边界的前提下完成收敛。

## 涉及文件与改造要点

1. **收敛共享守卫与重复查询原语**
   - 抽取 `VanillaGuards`（2–3 个正交守卫：`CanRunTick` / `CanStartAction` / `CanOpenMenu`），替换散落在 [Stairs.cs](../src/AutoStaircase/Stairs.cs)、[Survival.cs](../src/AutoStaircase/Survival.cs)、[ToolControls.cs](../src/AutoStaircase/ToolControls.cs)、[ReflexGate.cs](../src/AutoStaircase/ReflexGate.cs)、[AutomaticInventory.cs](../src/AutoStaircase/AutomaticInventory.cs)、[Treasure.cs](../src/AutoStaircase/Treasure.cs)、[MiningController.cs](../src/AutoStaircase/MiningController.cs)、[VolcanoTraversal.cs](../src/AutoStaircase/VolcanoTraversal.cs) 的 11+ 处重叠判断。
   - 收敛 `WeaponLoadout`（合并 [MeleeGeometry.cs](../src/AutoStaircase/MeleeGeometry.cs)、[AtomicActionRunner.cs](../src/AutoStaircase/AtomicActionRunner.cs)、[Mining.cs](../src/AutoStaircase/Mining.cs)、[Survival.cs](../src/AutoStaircase/Survival.cs)、[FloorCombat.cs](../src/AutoStaircase/FloorCombat.cs)、[ReflexGate.cs](../src/AutoStaircase/ReflexGate.cs)、[MineObstacle.cs](../src/AutoStaircase/MineObstacle.cs) 中的 `HasBugKiller` 与武器选择循环）。
   - 统一 [ReflexGate.cs](../src/AutoStaircase/ReflexGate.cs) 与 [ProjectileDefense.cs](../src/AutoStaircase/ProjectileDefense.cs) 的投射物扫描、统一 [MeleeGeometry.cs](../src/AutoStaircase/MeleeGeometry.cs) 与 [LocalDwa.cs](../src/AutoStaircase/LocalDwa.cs) 的怪物速度外推、统一 [SnapshotBuilder.cs](../src/AutoStaircase/SnapshotBuilder.cs) 与 [StoneExitPrediction.cs](../src/AutoStaircase/StoneExitPrediction.cs) 的单石出梯概率公式，以及 [Loot.cs](../src/AutoStaircase/Loot.cs)、[InventoryCleanup.cs](../src/AutoStaircase/InventoryCleanup.cs)、[Treasure.cs](../src/AutoStaircase/Treasure.cs) 的 4 处背包容纳检查。
2. **精简 `AtomicActionRunner`、`ReflexGate` 与 `MiningController` 样板**
   - [AtomicActionRunner.cs](../src/AutoStaircase/AtomicActionRunner.cs)：抽离 `ExecuteBlast`/`ExecutePickaxe`/`ExecuteOpenChest`/`ExecuteVolcanoForage`/`ExecuteTakeExit`/`ExecutePlaceStaircase` 共享的“移动→居中→闪避→幸运戒准备”前置阶段方法。
   - [ReflexGate.cs](../src/AutoStaircase/ReflexGate.cs)（`#L143-L147, #L195`）：移除 `Evaluate` 冗余 `controls` 参数及静默重建 `new Survival` 的分支，消除危险区回血分支意外落入 `TryDefend` 的重入风险。
   - [MiningController.cs](../src/AutoStaircase/MiningController.cs)（`#L654-L734`）：让 `UpdateSingleDescent` 复用共享的出口与放梯查找及执行原语。

## 验收条件

对应 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md) 的 **AC-14 ~ AC-15**：

- [x] **AC-14**：将散落 11+ 处的原版输入/菜单/锁定判断收敛为 `VanillaGuards` 共享正交原语；合并 `WeaponLoadout`（3 处 `HasBugKiller`、5 处武器选择）、投射物与怪物速度外推、单石出梯概率及 4 处背包容纳检查，不改变原版合规与交还语义。
- [x] **AC-15**：抽取 `AtomicActionRunner` 多意图共享前置阶段（移动/居中/闪避/幸运戒准备）；移除 `ReflexGate.Evaluate` 冗余 `controls` 参数与 `survival.Tick` 重入风险；让 `MiningController.UpdateSingleDescent` 复用共享出口/放梯查找与执行原语。

## 2026-12-14 验证证据

- 已新增 `VanillaGuards.cs`，统一 `AtomicActionRunner.HasBugKiller` → `MeleeGeometry.HasBugKiller`、`LocalDwa` → `MeleeGeometry.MonsterVelocity`；`ReflexGate` 补齐 `owner is Farmer` 投射物过滤、移除冗余 `controls` 参数，并改用新增 `Survival.TryEmergencyHeal` 消除危险区回血落入 `TryDefend` 的重入风险；`AtomicActionRunner` 抽离 `MoveToStand` 复用至多意图执行流程。
- 全量 278/278 单测通过，Debug/Release 与 QuickTest Release 均 0 警告 0 错误。

## 验证入口

- 主项目 Debug/Release 与 QuickTest Release 0 警告构建
- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`

## 前置依赖与非目标

- **前置依赖**：`task-026`（死代码已清理）。
- **非目标**：不削弱 spec-0003 已验证的原版切排让帧、进食对话确认、举起回执匹配、指针暂存防抢占与 `Abort` 安全交还边界；不调整目录结构（归属 `task-031`）。
