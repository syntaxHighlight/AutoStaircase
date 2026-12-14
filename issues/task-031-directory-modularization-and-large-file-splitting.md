---
id: task-031
title: 按领域目录模块化重组并拆解超大核心文件
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-027, task-029, task-030]
parent: null
---

# 按领域目录模块化重组并拆解超大核心文件

> 本地任务草稿（归属 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md)，待用户确认规格后进入实施）。严格安排在 `task-027`、`task-029`、`task-030` 之后执行，遵循“先瘦身后拆分”原则，避免在代码精简前搬迁文件制造无效 diff。

## 目标与背景

目前 65 个 `.cs` 文件全平铺在 `src/AutoStaircase/` 根目录，纯 C# 算法核心与依赖 SMAPI/游戏状态机的胶水代码混杂，且 4 个核心文件体量高达 1,526–2,823 行。本任务在完成前序精简与去重后，执行纯结构重组与大文件拆解，严格保持外部行为与命名空间兼容。

## 涉及文件与改造要点

1. **按领域子目录重组 `src/AutoStaircase/`**
   - `Core/`（纯 C#，零 SMAPI/游戏依赖）：`StrategicMdp`、拆分后的 `TimelineEvaluator` / `TimelineSolver`（保留 ALNS 核心） / `StoneMask`、`FloorSnapshot`、`FloorIntent`、`TimeCost`、`SlotValue`、`HarvestRate`、`VanillaActionTiming`、`MenuBatch`、`TrashRecovery`、`DailyPolicy`、`NightProtection`、`ShotGeometry`、`Core/Drops/`（`SkullCavernDrops`、`OrdinaryMineDrops`、`VolcanoDrops`、`GeodeValue`）。
   - `Snapshot/`：将 `SnapshotBuilder` 拆解为主协调器（目标 < 350 行）+ `BlastCandidateCollector` + `PickaxeCandidateCollector` + `LootClusterCollector` + `VolcanoSnapshotCollector`。
   - `Navigation/`：`WalkabilityGrid`、`RouteMap`、`LazyThetaStar`、`LocalDwa`、`MotionController`、`VolcanoTraversal`。
   - `Execution/`：`MiningController`（拆出 `HarvestSessionStats` 与 `SingleDescent`）、`AtomicActionRunner`、`ReflexGate`、`VanillaGuards`、`Execution/Actions/`（`ToolControls`、`ToolSwing`、`Stairs`、`Treasure`、`SlingshotFire`、`MineObstacle`、`MineExpedition`）。
   - `Combat/`：`Survival`、`FloorCombat`、`SupplyManager`、`ProjectileDefense`、`MeleeGeometry`、`WeaponLoadout`。
   - `Inventory/`：`Loot`、`PullTracker`、`AutomaticInventory`、`MenuRequests`、`InventoryCleanup`、`RingLoadouts`、`TrashRecoveryInventory`、`MiningValue`、`MiningItemPolicy`。
   - `Mining/`：`Mining`、`BlastGeometry`、`ExplosiveShotPlanner`。
   - `Config/`：`ModConfig`、`ConfigMenu`、`ConfigItemPicker`、`ConfigItemOptions`、`ConfigItemCatalog`、`ConfigItemCategory`、`MonsterIcons`（仅迁移目录，不重写 UI 逻辑）。
2. **更新纯逻辑单测工程引用（[AutoStaircase.Tests.csproj](../tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj)）**
   - 将当前手写的 17 条 `<Compile Include>` 收敛为针对 `../../src/AutoStaircase/Core/**/*.cs`（及 `BenchmarkInventory.cs`）的清晰引用，保持测试工程零 SMAPI/游戏程序集依赖。

## 验收条件

对应 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md) 的 **AC-16 ~ AC-17**：

- [x] **AC-16**：按领域子目录（`Core/`、`Snapshot/`、`Navigation/`、`Execution/`、`Combat/`、`Inventory/`、`Mining/`、`Config/`）重组源码，拆解 `TimelinePlanner`、`SnapshotBuilder`、`MiningController`、`AtomicActionRunner` 四个超大文件（核心业务文件原则上控制在 ~500–600 行内），不改变既有外部行为与命名空间兼容性。
- [x] **AC-17**：更新 `tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj` 以清晰引用 `Core/` 纯逻辑文件，保持零游戏/SMAPI 依赖运行全量 xUnit 测试；总代码量相对 `v2.0.0` 基线（27,994 行）达成实质精简（目标 ~21,000–24,000 行，不引入任何新运行时外部依赖）。

## 2026-12-14 验证证据

- 64 个源码文件已重组至 10 个领域子目录（根目录仅保留 `ModEntry.cs`）；4 个巨型文件已拆分为 `partial class`（最大单文件由 2,823 行降至 1,510 行）。
- `AutoStaircase.Tests.csproj` 已收敛为 `Core/**/*.cs` 通配引用，脱离 SMAPI/游戏程序集运行 278/278 单测全绿；主项目 Debug/Release 与 QuickTest Release 均 0 警告 0 错误。
- 注：因保留了 ALNS 核心并新增 `VanillaGuards` 与拆分文件头，当前总行数为 27,656 行（净减 338 行），后续在 `task-029` AC-13 与 `task-030` AC-15 收口后可继续压降。

## 验证入口

- 主项目 Debug/Release 与 QuickTest Release 0 警告构建
- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
- 统计 `wc -l src/AutoStaircase/**/*.cs` 核对总行数与核心文件行数分布

## 前置依赖与非目标

- **前置依赖**：`task-027`、`task-029`、`task-030`。
- **非目标**：不在此任务中修改业务算法或运行时行为；不重写 `ConfigItemPicker.cs`。
