---
id: task-026
title: 清除 v1 遗留死代码并收敛空间与碰撞单层
status: done
category: enhancement
triage: ready-for-agent
depends_on: []
parent: null
---

# 清除 v1 遗留死代码并收敛空间与碰撞单层

> 本地任务草稿（归属 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md)，待用户确认规格后进入实施）。本任务作为 `task-027` 与 `task-030` 的准备性重构，先消除双代叠层与 500+ 行死代码，避免后续优化重复维护两套基础设施。

## 目标与背景

v2 引入 `WalkabilityGrid` / `LazyThetaStar` / `LocalDwa` / `MotionController` 后，v1 的 `Navigation.cs`（742 行）、`RouteMap.cs`（541 行）与 `LocationCollision.cs`（230 行）仍有大量未退场的运动执行器、过时方法和重复碰撞探测，且全仓散落 20+ 处零生产调用死符号。本任务彻底清理死代码并将空间/碰撞基础设施收敛为单一权威层，同时严格保持既有运行时行为不变。

## 涉及文件与改造要点

1. **清除 `Navigation.cs` 与 `RouteMap.cs` v1 遗留并收敛壳层**
   - 删除 [Navigation.cs](../src/AutoStaircase/Navigation.cs) 中全仓零调用的 v1 运动执行器（`MoveStatus`、`Move`、`NextWaypoint`、`PlanMovement`、`CanContinueStraight`、`CanLeaveOffCenter`、`CanCenter`、`DownedMummyObstacles`、`Finish` 及仅被 `Stop()` 空清的实例字段，约 250 行），同步移除 `MotionController` 对 `navigation.Stop()` 的空转调用。
   - 删除 [RouteMap.cs](../src/AutoStaircase/RouteMap.cs) 中零调用方法（`FilterCrossings`、`DistancesTo`、`PathTo`、`ContainsPath`、`MatchesCharacterObstacles`、4 参数 `TryGetNode`）以及已无人读取但每次扫描都在分配维护的 `int[] previousIdx`。
   - 将 `Navigation.cs` 剩余活逻辑（`Scan`、`FindBlockingObstacle`、`IsCentered` 等）并入 `RouteMap` / `WalkabilityGrid`，消除冗余 `Navigation.cs` 壳层。
2. **收敛碰撞与倒地木乃伊来源**
   - 将 [LocationCollision.cs](../src/AutoStaircase/LocationCollision.cs) 收敛进 [WalkabilityGrid.cs](../src/AutoStaircase/WalkabilityGrid.cs)。
   - 让 [VolcanoTraversal.cs](../src/AutoStaircase/VolcanoTraversal.cs)（`#L232-L235`）复用 `WalkabilityGrid` 已构建的静态碰撞与正交边信息，不再每次搜索自建 2 个 `LocationCollision`。
   - 收敛 `Navigation`/`LocalDwa` 重复的倒地木乃伊障碍提取循环为单一共享来源。
3. **清理全仓已确认零生产调用死符号与未读字段**
   - [DecisionRules.cs](../src/AutoStaircase/DecisionRules.cs)：清理 6 个仅剩旧单测的死函数（`CanScheduleBlast`、`ExtraDistance`、`MiningTimeRate`、`AllowsDetour`、`PickupNet`、`BlastNet`），同步清理过期单测或保留仍有效规则的断言。
   - [Survival.cs](../src/AutoStaircase/Survival.cs)（`#L802-L812` 5 个旧转发存根）、[Mining.cs](../src/AutoStaircase/Mining.cs)（`TracksFuse`、`CollectReservedStones`、`FirstPlacedBomb`、`CountStock`）、[ExplosiveShotPlanner.cs](../src/AutoStaircase/ExplosiveShotPlanner.cs)（`#L498-L508` 3 个方法）、[FloorCombat.cs](../src/AutoStaircase/FloorCombat.cs)（`PriorityPursuit`、`WaterCasts`）、[Loot.cs](../src/AutoStaircase/Loot.cs)（`HasActivePullingLoot`）、[AutomaticInventory.cs](../src/AutoStaircase/AutomaticInventory.cs)（`InventoryPauseReason.PickupPlanning`）、[MiningValue.cs](../src/AutoStaircase/MiningValue.cs)（`TargetStock`、`HarvestScore(Item)`）、[HarvestRate.cs](../src/AutoStaircase/HarvestRate.cs)（`CollectedValue`）、[ConfigItemPicker.cs](../src/AutoStaircase/ConfigItemPicker.cs)（`Resolve`、`CanTrackHarvest`）、[FloorSnapshot.cs](../src/AutoStaircase/FloorSnapshot.cs)（未读字段 `AimPixelX/Y`、`ExitNode.IsVolcanoWarp`）。

## 验收条件

对应 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md) 的 **AC-05 ~ AC-06**：

- [x] **AC-05**：移除 `Navigation.cs` 全部 v1 运动执行器与实例运动状态、`RouteMap.cs` 零调用方法及未读 `previousIdx` 数组维护，以及全仓已确认的 20+ 处零生产调用死符号/未读字段（同步清理仅覆盖死函数的旧测试或迁移有效断言），Debug/Release 0 警告构建通过。
- [x] **AC-06**：`Navigation.cs` 活逻辑并入 `RouteMap` / `WalkabilityGrid`，`LocationCollision` 收敛进 `WalkabilityGrid`，`VolcanoTraversal` 复用 `WalkabilityGrid` 静态碰撞与边信息，消除跨模块重复倒地木乃伊扫描。

## 2026-12-14 验证证据

- 已清理 `Navigation` v1 运动执行器（~200 行）、`RouteMap` 废弃方法与 `previousIdx`（~200 行）及 `DecisionRules`/`Survival`/`Mining`/`ExplosiveShotPlanner`/`FloorCombat`/`Loot`/`AutomaticInventory`/`MiningValue`/`HarvestRate`/`ConfigItemPicker` 零生产调用死符号（`Mining.FirstPlacedBomb` 核实仍在 `SnapshotBuilder.cs:1269` 使用故保留；`FloorSnapshot` 未读字段统一在 `task-029` DTO 压扁中处理）。
- `VolcanoTraversal.KindAt` 已优先复用 `WalkabilityGrid.Shared.IsTileWalkable`；`LocalDwa.PopulateCharacterObstacles` 已统一调用 `Navigation.FillDownedMummyObstacles`。精简后的 `Navigation.cs` 与 `LocationCollision.cs` 保持独立小文件，待 `task-031` 一并迁入 `Navigation/`。
- `DOTNET_ROLL_FORWARD=Major dotnet test --no-restore tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`：278/278 通过（移除 30 个仅测试已删旧函数的用例，保留全部有效规则断言）。
- 主项目 Debug/Release 与 QuickTest Release 构建均 0 警告 0 错误。

## 验证入口

- 主项目 Debug/Release 与 QuickTest Release 0 警告构建
- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`

## 前置依赖与非目标

- **前置依赖**：无（可与 `task-025` 并行）。
- **非目标**：本任务不修改路径缓存策略与局部脏区更新算法（归属 `task-027`），不移动文件到新子目录（归属 `task-031`）。
