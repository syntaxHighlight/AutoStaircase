---
id: task-013
title: 消除规划与快照热路径高频堆分配与重复全图扫描
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-009, task-010]
parent: null
---

# 消除规划与快照热路径高频堆分配与重复全图扫描

> 本地任务草稿（待用户确认规格 [spec-0002](../specs/0002-v2-architecture-optimization.md) 后就绪）。依赖 `task-009`（候选生成逻辑稳定）与 `task-010`（共享网格就位），为 `task-014` 提供低 GC 规划基础设施。

## 目标与背景

在石头 > 128 块、并发多炸弹或高密度掉落物楼层中，`TimelinePlanner`、`SnapshotBuilder`、`ExplosiveShotPlanner` 与 Layer 3 每帧热路径存在大量短命数组/字典/委托分配与重复全图扫描，直接挤占 2ms 规划预算并抬高 Gen0 GC 与帧耗峰值。

## 涉及模块与改造要点

1. **`TimelinePlanner` 零/低分配底座（[TimelinePlanner.cs](../src/AutoStaircase/TimelinePlanner.cs)）**
   - `EvaluateTimeline` 中的 `claimed` 掩码改为 `stackalloc ulong[wordCount]` 原地按位或，消除石头 > 128 块时每次 `StoneMask.Union` 分配 `new ulong[len]`。
   - `EvaluateExitFrom` 仅在选出最终最优出口后实例化 1 次 `FloorIntent`，消除循环内临时对象分配。
   - `distCache` 规范化无向键 `(min, max)` 或对 `Shortlist` 节点建立平坦索引距离矩阵；复用实例级工作缓冲区，避免每次 `Plan()` 重建整套集合。
2. **`SnapshotBuilder` 与 `ExplosiveShotPlanner` 复用与降扫（[SnapshotBuilder.cs](../src/AutoStaircase/SnapshotBuilder.cs)、[BlastGeometry.cs](../src/AutoStaircase/BlastGeometry.cs)、[ExplosiveShotPlanner.cs](../src/AutoStaircase/ExplosiveShotPlanner.cs)、[Mining.cs](../src/AutoStaircase/Mining.cs)）**
   - `StoneGrid` 改为存储扁平复用 `int[] stoneIndex` 与 `stoneValues[idx]`；`TryCollectCovered` 写入可复用 buffer，**先完成价值阈值、站位与撤退校验，确认保留后再分配最终 `int[]`**。
   - `canBePlacedHere` 按 `center` 缓存或前置到 `placeableCenters` 构建阶段（3 种炸弹共用一次判定）；复用 `placeableMask` / `occupiedGrid` / `placeableCenters` 缓冲区。
   - 将已建好的 `allBreakableStones` 与 `StoneGrid` 透传给 `ExplosiveShotPlanner.FindShotCandidates`，移除其内部二次全图 `mine.Objects.Pairs` 扫描和未用参数 `allStones`，复用空间桶与站位缓冲。
   - `BuildActiveBlasts` 与 `ScanStoneValues` 共享单次掉落估值器与 `geology` 字典；`FindSafeEdgeTile` 改为围绕 `lootCenter` 局部搜索或单遍共享全局安全格集合。
   - 合并同一次重规划中重复的 `Mining.Stock` / `Mining.CountStock` 背包扫描。
3. **Layer 3 每帧热路径（[MiningController.cs](../src/AutoStaircase/MiningController.cs)、[AtomicActionRunner.cs](../src/AutoStaircase/AtomicActionRunner.cs)）**
   - 复用单一 `AtomicExecutionContext` 实例（构造时绑定方法委托，每帧仅刷新可变字段），消除每帧 9 个闭包分配。
   - 火山地牢 `CountUnopenedChests` 改为入层/重规划时缓存或仅跟踪已知宝箱坐标，停止每帧扫描全图 `Objects.Pairs`。
   - `ExecuteSweepLoot` 复用字段级 `HashSet<string>` 避免每帧堆分配并消除 O(M×N) 的 `debris.Contains`；`HasBugKiller` 在入层/重规划时缓存。

## 验收条件

对应 [spec-0002](../specs/0002-v2-architecture-optimization.md#热路径低-gc-与实机基准sc-6) 的 **AC-18（代码与单测部分）**：

- [x] **AC-18a**：上述热路径均完成无回归改造，主项目 0 警告编译通过，202/202 单元测试（含 >128 块石头回归）通过，独立代码审查确认无缓冲复用污染或越界。

## 验证入口

- `dotnet build src/AutoStaircase/AutoStaircase.csproj`
- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
