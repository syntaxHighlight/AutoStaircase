---
id: task-027
title: 帧峰分阶段打点归因与热路径缓存/分配优化
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-026]
parent: null
---

# 帧峰分阶段打点归因与热路径缓存/分配优化

> 本地任务草稿（归属 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md)，待用户确认规格后进入实施）。依赖 `task-026` 先收敛空间与碰撞单层，避免在已废弃的 `Navigation`/`LocationCollision` 路径上重复优化。

## 目标与背景

实机基准显示三场景均稳定出现 220–321 ms 单帧峰值与 45 秒内 130–243 次 Gen0 / 8–27 次 Gen1 GC（即便普通矿井 0 开包、0 炸弹仍有 ~228 ms 峰值）。本任务先通过轻量分阶段 `Stopwatch` 打点定位真实峰值构成，再集中消除 `RouteMap`/`LazyThetaStar`/`SnapshotBuilder`/`WalkabilityGrid`/`MiningController` 的热路径重建与短命数组分配风暴。

## 涉及文件与改造要点

1. **分阶段帧耗打点归因（[ModEntry.cs](../src/AutoStaircase/ModEntry.cs)、[MiningController.cs](../src/AutoStaircase/MiningController.cs)）**
   - 在基准/调试开关下记录单帧内 `WalkabilityGrid`、`RouteMap`、`SnapshotBuilder`、`TimelinePlanner`、`StrategicMdp`、`AutomaticInventory` 等子阶段耗时，明确拆分三场景 220–320 ms 峰值的真实占比。
2. **消除 `RouteMap` / `LazyThetaStar` / `SnapshotBuilder` 的全图 BFS 与堆分配风暴**
   - [RouteMap.cs](../src/AutoStaircase/RouteMap.cs)：当 `WalkabilityGrid.GridVersion` 未变化时，跨 `Reroot` 保留/复用 `distancesBySource`，并使用实例预分配缓冲或 `ArrayPool<int>` 消除每次 `Distance(from, to)` 的双份 `int[W*H]` 堆分配。
   - [LazyThetaStar.cs](../src/AutoStaircase/LazyThetaStar.cs)（`#L375-L460`）：扩容 `distanceCache` 降低 512 槽直接映射冲突；禁止 256 步有界搜索失败后直接触发无界全图 BFS 回退，改为有界/复用缓冲或合理启发式回退。
   - [SnapshotBuilder.cs](../src/AutoStaircase/SnapshotBuilder.cs)（`#L1344-L1375`）：先对原始爆破候选做轻量启发式预筛并 `SelectIndices` 截断，仅对保留的 Top-K 计算精确 `DistanceSeconds` 并分配 `coveredIndexBuffer.ToArray()` 与 `BlastActionNode`。
3. **减少 `WalkabilityGrid` 退化全图重建与杂项每帧/换层开销**
   - [WalkabilityGrid.cs](../src/AutoStaircase/WalkabilityGrid.cs)（`#L161-L220`）：将 `permittedVolcanoWarp` 改为 O(1) 单格覆盖参数而非整图缓存键；移除脆弱且常被绕过的 `UpdateComponentsLocally` 局部连通分量增量算法；适度放宽爆炸局部脏区更新上限（替代 `MaxLocalDirtyTiles = 16`）并减少无拓扑变化时的 `InvalidateCache()` 误触发。
   - [MiningController.cs](../src/AutoStaircase/MiningController.cs)（`#L1028`）：`BeginFloor` 仅在配置或策略引用变化时重建 `MiningValue`。
   - [AtomicActionRunner.cs](../src/AutoStaircase/AtomicActionRunner.cs)（`#L530-L576`）：`BuildDwaContext` 直接透传 `WalkabilityGrid` 的 `CharacterObstacles`，并对 `RingLoadouts.Choose` 增加同帧/库存变化缓存。
   - [StrategicMdp.cs](../src/AutoStaircase/StrategicMdp.cs)（`#L425-L497`）：改为跨运行共享的静态/参数化 DP 表缓存，避免重复 LOH（427–854 KB）冷启动求解。

## 验收条件

对应 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md) 的 **AC-07 ~ AC-09**：

- [x] **AC-07**：在基准/调试路径补充轻量分阶段 `Stopwatch` 打点，明确量化普通矿井/骷髅洞穴/火山中 ~220–320 ms 单帧峰值的构成（`RebuildGrid`、`SnapshotBuilder`、`StrategicMdp`、GC/JIT 等）并记录到验证报告。
- [x] **AC-08**：`RouteMap` 在 `WalkabilityGrid.GridVersion` 未变时跨 `Reroot` 保留/复用 `distancesBySource` 与 BFS 缓冲（可复用实例缓冲或 `ArrayPool<int>`）；`LazyThetaStar.EstimateDistanceTiles` 扩容缓存并消除无界全图 BFS 回退；`SnapshotBuilder` 在 `SelectIndices` 截断前不再对全部原始候选执行精确 `DistanceSeconds` 与 `ToArray()` 分配。
- [x] **AC-09**：`WalkabilityGrid` 将 `permittedVolcanoWarp` 改为 O(1) 单格覆盖、移除脆弱的 `UpdateComponentsLocally` 并放宽爆炸局部脏区修补上限、减少无拓扑变化时的 `InvalidateCache()`；`BeginFloor` 仅在配置/策略变化时重建 `MiningValue`；`BuildDwaContext` 透传 `CharacterObstacles` 并缓存/降频 `RingLoadouts.Choose`；`StrategicMdp` 共享 DP 表缓存避免重复 LOH 冷启动。

## 2026-12-14 验证进展

- `AUTOSTAIRCASE_PROFILE_PHASES=1` 实机打点已完成并写入 [0004-v2-slimming-verification.md](../reports/0004-v2-slimming-verification.md)：明确证实 340–367 ms 绝对峰值来自首层冷启动（`snapshot ≈ 203–237 ms` + `planner ≈ 47–48 ms` + JIT），稳态 15–30 ms 重规划尖峰来自 `6cd8f50` 恢复的弹弓射线扫描。
- `RouteMap` 跨 `Reroot` 共享 `distancesBySource` + `ArrayPool<int>.Shared`、`LazyThetaStar` 2048 槽缓存 + 消除无界 BFS 回退、`WalkabilityGrid` 单格 Warp 局部修补 + `MaxLocalDirtyTiles=96` + 移除 `UpdateComponentsLocally`、`BeginFloor` 保留 `cachedValuation`、`BuildDwaContext` 透传 `CharacterObstacles` + 同帧缓存 `PickupRadius`、`StrategicMdp` 静态共享 `skullCache` 均已落地并通过 0 警告构建与 278/278 单测。

## 验证入口

- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
- 隔离 QuickTest 基准（带分阶段帧耗打点）对比峰值与 Gen0/Gen1 GC 趋势

## 前置依赖与非目标

- **前置依赖**：`task-026`（空间与碰撞单层已收敛）。
- **非目标**：本任务不调整 `RingLoadouts` 换戒策略与 `LocalDwa`/看门狗停顿参数（归属 `task-028`），不修改目录结构（归属 `task-031`）。
