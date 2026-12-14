---
id: task-025
title: 修正规划器几何、估值与满包容量建模缺陷
status: done
category: bug
triage: ready-for-agent
depends_on: []
parent: null
---

# 修正规划器几何、估值与满包容量建模缺陷

> 本地任务草稿（归属 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md)，待用户确认规格后进入实施）。

## 目标与背景

全仓审查确认 Layer 1/2 存在多处直接影响矿产产出与规划/执行一致性的建模缺陷：炸弹安全区几何口径与原版正方形伤害盒分裂、默认 `MaxValue` + `HasTargets` 配置下跨层估值与 `Priority` 掉落拾取口径冲突、满包 `NetPrice` 单价减去整格换格成本导致量纲错配与重复堆分配，以及 `UnlocksClusterValue`/`RankBlast`/`ReachFloor` 局部偏差。本任务优先修正这些正确性问题，为后续求解器瘦身提供准确基线。

## 涉及文件与改造要点

1. **炸弹正方形伤害盒与未爆雷区校验（[TimelinePlanner.cs](../src/AutoStaircase/TimelinePlanner.cs)、[BlastGeometry.cs](../src/AutoStaircase/BlastGeometry.cs)）**
   - 将 `TimelinePlanner.cs` 4 处欧氏圆形判定（`#L712`、`#L2072`、`#L2325`、`#L2539`）统一改为与 `BlastGeometry.BlastDamageArea` 一致的正方形（Chebyshev）口径。
   - 在 `EvaluateTimeline` / `SettleBeforeStep`（`#L2121-L2238`、`#L2432-L2448`）中，当序列包含 `[不可硬抗 Blast, Pickaxe/Loot/Combat]` 时，校验后续动作站位是否落入尚未引爆炸弹的伤害区并计入等待或规避时间。
2. **默认配置下估值与 `Priority` 掉落口径对齐（[SnapshotBuilder.cs](../src/AutoStaircase/SnapshotBuilder.cs)、[Loot.cs](../src/AutoStaircase/Loot.cs)、[MiningValue.cs](../src/AutoStaircase/MiningValue.cs)、[MiningController.cs](../src/AutoStaircase/MiningController.cs)）**
   - 对齐 `MiningController.ObserveHarvestFloor`（`#L1282`）、`SnapshotBuilder`（`#L304`）与 `Loot.CollectDrops`（`#L114-L123`）在默认 `Goal = MaxValue` 且 `policy.HasTargets == true` 下的语义，消除 MDP 机会成本与局部石头估值单位错配。
   - 修复 `Loot.cs:114-123` 的 `nearbyPriority` 过滤，避免默认骷髅洞穴中磁吸圈外的五彩碎片、钻石、自动抚摸机等 `Priority` 掉落被跳过。
   - 修正 `MiningValue.Get`（`#L33-L34`）对未列于 `ModConfig.ItemValues` 的配置 `Priority` 物品静态返回 `0` 的问题。
3. **满包 `NetPrice` 量纲与缓存修正（[SnapshotBuilder.cs](../src/AutoStaircase/SnapshotBuilder.cs)、[InventoryCleanup.cs](../src/AutoStaircase/InventoryCleanup.cs)）**
   - 为 `SnapshotBuilder.NetPrice`（`#L292-L300`）增加按 `(itemId, value)` 的局部缓存，消除满包时针对同一基础掉落 ID 反复调用 `ItemRegistry.Create` 与 36 格背包扫描。
   - 修正单件物品单价直接减去整格换格成本的量纲错配，使可堆叠矿簇在满包时与 `InventoryCleanup` 整叠替换语义一致且不被按颗重复扣费。
4. **局部规划边界修正（[SnapshotBuilder.cs](../src/AutoStaircase/SnapshotBuilder.cs)、[TimelinePlanner.cs](../src/AutoStaircase/TimelinePlanner.cs)、[StrategicMdp.cs](../src/AutoStaircase/StrategicMdp.cs)）**
   - `UnlocksClusterValue`（`TimelinePlanner.cs:2571`）扣减后续采收耗时并防相邻两颗挡路石重复领赏。
   - `RankBlast`（`SnapshotBuilder.cs:316-327`）不再仅因爆前 `RouteMap` 不可达丢弃本次爆炸可打通的内部矿簇，并与 `BuildCandidates` 出口收益口径对齐。
   - `StrategicMdp` 中 `ReachFloor` 的 `rawVirtualDvDd`（`#L322`）在极低剩余时间下连续衰减。

## 验收条件

对应 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md) 的 **AC-01 ~ AC-04**：

- [x] **AC-01**：`TimelinePlanner` 4 处炸弹安全判定统一使用 `BlastGeometry` 正方形伤害盒（对角格如超级炸弹 `(±6, ±6)` 不再误判安全跳过撤退）；`EvaluateTimeline` 校验后续非炸弹动作站位是否落入未引爆炸弹伤害区并计入规避/等待代价。
- [x] **AC-02**：对齐默认配置下 `MaxValue` / `HasTargets` / `Priority` 估值与拾取口径：`ObserveHarvestFloor`、`SnapshotBuilder` 与 `Loot` 语义一致；默认骷髅洞穴配置中磁吸圈外的五彩碎片/钻石等 `Priority` 掉落不再被 `nearbyPriority` 跳过；未列 `ItemValues` 的配置 `Priority` 物品不再被静态清零。
- [x] **AC-03**：满包状态下 `SnapshotBuilder.NetPrice` 具备局部缓存且不再按单件物品重复扣除整格换格成本；可堆叠矿簇满包估值与 `InventoryCleanup` 整叠替换语义一致，且消除重复 `ItemRegistry.Create` 分配。
- [x] **AC-04**：`UnlocksClusterValue` 计入后续采收耗时并防相邻挡路石双倍计分；`RankBlast` 不再仅因爆前不可达丢弃本次爆炸可打通的内部矿簇，预筛排序与 `BuildCandidates` 出口收益口径对齐；`ReachFloor` 的 `rawVirtualDvDd` 在极低剩余时间下连续衰减。

## 2026-12-14 验证证据

- `DOTNET_ROLL_FORWARD=Major dotnet test --no-restore tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`：308/308 通过（含新增 4 项定向回归单测：正方形炸弹对角格、未爆雷区非炸弹等待、相邻破障石不双倍领赏、`ReachFloor` 尾部衰减）。
- 主项目 Debug/Release 构建均 0 警告 0 错误。

## 验证入口

- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`（新增/扩展 `TimelinePlannerTests`、`StrategicMdpTests` 覆盖上述 4 项回归）
- 遵循 [spec-0004 公共验证约定](../specs/0004-v2-slimming-correctness-and-modularization.md#公共验证约定)

## 前置依赖与非目标

- **前置依赖**：无（可独立启动）。
- **非目标**：本任务不替换 ALNS 求解器（归属 `task-029`），不调整目录结构或拆分文件（归属 `task-031`）。
