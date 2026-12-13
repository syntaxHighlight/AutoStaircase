---
id: task-010
title: 统一共享可通行性网格并修复 LazyThetaStar
status: done
category: enhancement
triage: ready-for-agent
depends_on: []
parent: null
---

# 统一共享可通行性网格并修复 LazyThetaStar

> 本地任务草稿（待用户确认规格 [spec-0002](../specs/0002-v2-architecture-optimization.md) 后就绪）。本任务为准备性重构 + 寻路正确性修复，下游 `task-011` 与 `task-013` 依赖其产出的单一权威网格契约。

## 目标与背景

当前 `LazyThetaStar` 与 `Navigation/RouteMap` 各自维护一套 ~150 行的全图 `ComputeTopologySignature` 和整图 `LocationCollision` 探测，每次炸石/敲石都会触发双倍整图碰撞扫描；且两者在 `VolcanoDungeon` 中对活体怪物的通行性定义冲突。本任务将地形建模收敛为单一权威数据源，并修复 `LazyThetaStar` 的 8 向失配与次优路径问题。

## 涉及模块与改造要点

1. **单一共享 `WalkabilityGrid`（[LazyThetaStar.cs](../src/AutoStaircase/LazyThetaStar.cs)、[LocationCollision.cs](../src/AutoStaircase/LocationCollision.cs)、[Navigation.cs](../src/AutoStaircase/Navigation.cs)、[RouteMap.cs](../src/AutoStaircase/RouteMap.cs)）**
   - 抽离单一 `WalkabilityGrid`（承载统一 `TopologySignature`、12-tick `CheapSummary` 节流、`walkable[]`、`orthoEdges[]`、`componentId[]` 与 `VolcanoWaterBlocks` 判定）。
   - `LazyThetaStar` 直接消费该网格；`RouteMap` 在同一份 `orthoEdges[]` 上做紧凑数组队列 BFS（消除第二遍 `LocationCollision` 探测与 `RouteMap.Reroot` 整图 `Dictionary<Point, Node>` 分配）。
   - 支持单格/小范围破坏（如碎石）时的局部 3×3 脏区更新，避免每次敲石全图重建。
   - 明确统一火山地牢契约：静态网格与 `RouteMap` 仅建模静态地形与倒地木乃伊，不将活体怪物塞入硬碰撞障碍（活怪交由 `LocalDwa` 动态风险场）。
2. **`LazyThetaStar` 与 `MotionController` 修复（[LazyThetaStar.cs](../src/AutoStaircase/LazyThetaStar.cs)、[MotionController.cs](../src/AutoStaircase/MotionController.cs)）**
   - `ReparentFromClosedNeighbors` 增大 `gScore[s]` 后，对 `s == goalIdx` 或 `open` 存在更小 `f` 时重新入队校验，避免障碍拐角返回次优绕路。
   - 移除 8 向全图 `FindPath` 失败后降级 4 向的冗余全图重试（仅在居中恢复 `inRecovery` 时切换 4 向）。
   - 放宽 `HasLineOfSight` 碰撞膨胀余量或优化 `NeedsReplan` 容差，避免 8 向锯齿微偏离触发“拉直→擦角→重算”循环。

## 验收条件

对应 [spec-0002](../specs/0002-v2-architecture-optimization.md#共享网格与寻路sc-3) 的 **AC-09 ~ AC-10**：

- [x] **AC-09**：代码库仅保留一套拓扑签名与静态网格构建逻辑，`Navigation.Scan` / `RouteMap` 复用共享网格无二次 `LocationCollision` 全图扫描；支持局部脏区更新；火山地牢三层活怪物通行性定义一致。
- [x] **AC-10**：单测/独立审查与编译验证覆盖重挂父节点重排最优性、无冗余 4 向全图重试、以及贴角 8 向移动不反复重寻路。

## 验证入口

- `dotnet build src/AutoStaircase/AutoStaircase.csproj`
- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
