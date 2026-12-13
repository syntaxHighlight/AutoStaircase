---
id: task-011
title: 优化 LocalDwa 碰撞快通、避障质量与活锁封堵
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-010]
parent: null
---

# 优化 LocalDwa 碰撞快通、避障质量与活锁封堵

> 本地任务草稿（待用户确认规格 [spec-0002](../specs/0002-v2-architecture-optimization.md) 后就绪）。依赖 `task-010` 提供的统一 `WalkabilityGrid` 与火山怪物障碍契约。

## 目标与背景

`LocalDwa` 处于 60 FPS 热路径，当前每帧触发 32~80 次原版 `location.isCollidingPosition` 且同帧重复执行 `IsPositionThreatened`；同时在 90° 拐角、大炸弹贴墙逃生、隔墙怪物与双威胁横跳场景下存在减速抖动、贴墙吃伤与活锁漏洞。

## 涉及模块与改造要点

1. **热路径性能（[LocalDwa.cs](../src/AutoStaircase/LocalDwa.cs)、[MotionController.cs](../src/AutoStaircase/MotionController.cs)）**
   - 将 `MotionController.MoveTowards` 已计算的 `standingThreatened` 透传进 `DwaContext`，消除 `LocalDwa.Choose` 内部重复调用 `IsPositionThreatened`。
   - 在 `LocalDwa.CollidesAtOffset` 前接入 `WalkabilityGrid` 的 O(1) 快速放行通道（仅当包围盒触及非 `walkable` 格、缺失 `orthoEdges`、存在动态障碍或火山 warp 时回退原版 `isCollidingPosition`），并补齐资源块重叠补偿与统一的 `VolcanoWaterBlocks` / 角色障碍过滤。
2. **避障质量（[LocalDwa.cs](../src/AutoStaircase/LocalDwa.cs)、[MotionController.cs](../src/AutoStaircase/MotionController.cs)）**
   - 对非最终转角航点同样按到达航点投影距离截断碰撞前瞻，消除 90° 转角因穿出后墙导致的 `-26~-61` 墙体误罚。
   - 处于大炸弹危险区且 `standingThreatened == true` 时，基于共享网格 BFS 寻找最近非爆区安全格作为临时引导目标，替代退化为无目标纯梯度的 `StepEvasionOnly`。
   - 统一 `IsPositionThreatened` 与 `EvaluateMonsters` 的扫掠盒/膨胀窗口，并对非飞行怪的线性速度外推做静态网格阻挡裁剪（消除隔墙误触发 `Evading`）。
3. **封堵振荡活锁（[MotionController.cs](../src/AutoStaircase/MotionController.cs)）**
   - 在 `UpdateStallTracking` 中新增不受 `movedFromAnchor >= 24px` 重置、仅在单调靠近目标（`closerToTarget`）时清零的 `evadingNoProgressFrames` 超时上限。

## 验收条件

对应 [spec-0002](../specs/0002-v2-architecture-optimization.md#局部避障与运动控制sc-4) 的 **AC-11 ~ AC-13**：

- [x] **AC-11**：静态网格快通生效且同帧只执行一次 `IsPositionThreatened`；独立审查与主项目编译确认无穿墙回归。
- [x] **AC-12**：90° 拐角截断后墙前瞻误罚；大炸弹靠近墙壁时沿最近安全格 BFS 引导撤离；隔墙非飞行怪做墙体阻挡裁剪。
- [x] **AC-13**：`MotionController` 落地 `evadingNoProgressFrames` 上限，24px 往返横跳按期超时退出。

## 验证入口

- `dotnet build src/AutoStaircase/AutoStaircase.csproj`
- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
