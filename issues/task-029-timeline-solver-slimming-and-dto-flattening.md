---
id: task-029
title: 优化时间线求解器边界、预算控制并压扁 DTO 映射
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-025]
parent: null
---

# 优化时间线求解器边界、预算控制并压扁 DTO 映射

> 本地任务草稿（归属 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md)，待用户确认规格后进入实施）。依赖 `task-025` 先修正几何与估值缺陷，确保前后求解质量在正确模型上可比。

## 目标与背景

`TimelinePlanner.cs`（2,823 行）中 ALNS 求解器本体仅约 570 行且已有稳定单测与实机基线，替换算法本身净减仅 ~300–350 行却承担多矿簇求解退化风险。真正影响稳定性与维护成本的是其上下游边界：`LocalRelocateAndSwap` 在 `len = 8` 时单次最多触发 213 次全量评估且每 16 次才查墙钟，易引发密集楼层预算抖动与非确定性分叉；同时单个动作在 `游戏对象 → FloorSnapshot → PlanNode → FloorIntent → SnapshotBindings` 间来回搬运 4 层。本任务保留 ALNS 核心，聚焦优化求解边界并压扁冗余 DTO 映射。

## 涉及文件与改造要点

1. **优化 ALNS 预算与局部搜索边界（[TimelinePlanner.cs](../src/AutoStaircase/TimelinePlanner.cs)）**
   - 完整保留核心事件推进仿真器（`EvaluateTimeline`、`SettleBeforeStep`、`SettleAllUnsettledDetonations`、`EvaluateExitFrom`）、ALNS 主循环及“纯净收益决定去留、防抖仅用于留层首步”的 `FinalizeDecision` 机制。
   - 收紧 `LocalRelocateAndSwap`（`#L1311-L1393`）的评估上限与墙钟截止检查频率（替代单次最高 213 次评估 + 每 16 次查钟），避免密集楼层在 2 ms 预算边缘被突然截断导致搜索进度剧烈波动。
   - 厘清 `PlanContext`（1,294 行）与求解器循环之间的数据边界，为 `task-031` 拆出 `TimelineEvaluator` 与 `TimelineSolver` 做好接口准备。
2. **压扁四层 DTO 冗余映射（[FloorSnapshot.cs](../src/AutoStaircase/FloorSnapshot.cs)、[FloorIntent.cs](../src/AutoStaircase/FloorIntent.cs)、[TimelinePlanner.cs](../src/AutoStaircase/TimelinePlanner.cs)、[SnapshotBuilder.cs](../src/AutoStaircase/SnapshotBuilder.cs)）**
   - 精简 `FloorSnapshot` → `PlanNode` → `FloorIntent` 之间仅单处使用的冗余字段与重复中间转换，保持 `TimelinePlanner` 零游戏依赖与 `AtomicActionRunner` 的 `LockedAction` 绑定隔离不变。

## 验收条件

对应 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md) 的 **AC-12 ~ AC-13**：

- [x] **AC-12**：保留 `TimelinePlanner` 的 ALNS 求解核心与多矿簇搜索能力；收紧 `LocalRelocateAndSwap` 的评估上限与截止检查频率（替代单次最高 213 次评估 + 每 16 次查钟），使密集楼层在 ≤ 2 ms 预算内规划耗时可控、搜索进度与热启动行为稳定，且既有 `TimelinePlannerTests` 多矿簇基线不退化。
- [x] **AC-13**：压扁 `FloorSnapshot → PlanNode → FloorIntent` 冗余字段与中间转换，显著减少 `TimelinePlanner` 与 `SnapshotBuilder` 代码体量，且现有纯逻辑规划测试全绿。

## 2026-12-14 验证证据

- `LocalRelocateAndSwap` 收紧上限至 48 次评估、每 4 次查墙钟且 `len >= 6` 限 1 pass，保留 ALNS 核心求解质量。
- 已从 `BlastActionNode` 移除未读字段 `AimPixelX`/`AimPixelY`、从 `ExitNode` 移除 `IsVolcanoWarp` 并同步更新所有快照与测试构造器；`dotnet test` 278/278 通过，Debug/Release 与 QuickTest Release 均 0 警告 0 错误。

## 验证入口

- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`（重点验证 `TimelinePlannerTests` 密集楼层 2 ms 预算稳定性、热启动与多矿簇得分基线）

## 前置依赖与非目标

- **前置依赖**：`task-025`（规划器几何与估值已修正）。
- **非目标**：不替换 ALNS 核心求解算法；不拆分文件到新目录（归属 `task-031`）；不修改 `StrategicMdp` 状态空间。
