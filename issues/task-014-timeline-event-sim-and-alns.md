---
id: task-014
title: 升级时间线事件推进模拟与 ALNS 搜索算子
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-009, task-013]
parent: null
---

# 升级时间线事件推进模拟与 ALNS 搜索算子

> 本地任务草稿（待用户确认规格 [spec-0002](../specs/0002-v2-architecture-optimization.md) 后就绪）。依赖 `task-009`（特殊炸弹显式字段）与 `task-013`（低 GC 评估器与无向距离表，使 2ms 预算真正可供 ALNS 有效迭代）。

## 目标与背景

`TimelinePlanner.EvaluateTimeline` 当前将所有炸弹的等待与拾取推迟到序列末尾统一结算，扭曲多波次异地连招时序并忽略未爆雷区；同时 `activeCommitmentBonus` 直接污染目标函数 `Score`，贪心指标双重扣时间，ALNS 算子在短序列上易原地打转。本任务全面提升 Layer 2 时间线仿真保真度与搜索效率。

## 涉及模块与改造要点

1. **事件推进式时间线模拟（[TimelinePlanner.cs](../src/AutoStaircase/TimelinePlanner.cs)）**
   - 将 `EvaluateTimeline` 改为按时间推进的事件结算：当时间 `t` 越过 `detBuffer` 中最早 `DetonateAt`（或在 `CanOverlapFuse == false` 快进等待引爆结束）时，按就近/顺路原则就地结算已引爆掉落，消除序列末尾虚假跨图折返。
   - 结算 `detBuffer[d]` 去 `LootCenter` 拾取前，检查其余尚未引爆的 `DetonationEntry` 爆炸半径与剩余引信，避免规划出会被 `LocalDwa` 拦住的不可行拾取。
   - 当 `k + 1 < len` 且 `nodes[seq[k + 1]].Stand` 已在当前炸弹安全半径外时，跳过强制绕道 `RetreatTile`。
   - 消费 `ActiveBlastNode.RadiusTiles / Damage`：多活跃炸弹预站位（`PrepositionForBlastIntent`）时过滤落入其他活跃炸弹半径内的位置。
2. **目标函数净化与搜索算子改进（[TimelinePlanner.cs](../src/AutoStaircase/TimelinePlanner.cs)）**
   - 将 `activeCommitmentBonus` 从 `EvalResult.Score` 中彻底剥离，仅在最终确认“是否切换第一步意图”时做防抖比较，不参与留层/离层净收益门槛判定。
   - `ConstructGreedy` 统一直接按 `deltaScore` 排序（消除与内部 `-t * ValuePerSecond` 的双重时间惩罚），并控制贪心评估窗口以保留 2ms 预算给 ALNS。
   - 移除失真的 `ConstructExitCorridor`。
   - `Shortlist` 去重键改为 `(Mask, IsSlingshot)`，并在存在活跃炸弹引信时减免可并行弹弓的静态罚分。
   - 改进 ALNS：基于 `Mask.Overlaps` 实现真正的关联/重叠块删除；为权重引入衰减；以 `Relocate` / `Swap` 替代或补充对短时间线低效的 `LocalTwoOpt`；减少 `HashSeed` 因 `PlayerTile` 每步变化引起的跨帧近分方案抖动。

## 验收条件

对应 [spec-0002](../specs/0002-v2-architecture-optimization.md#时间线模拟与-alnssc-2) 的 **AC-06 ~ AC-08**：

- [x] **AC-06**：`TimelinePlannerTests` 新增多波次异地爆破、不可重叠引信就地结算、未爆雷区拾取避让单测并全部通过。
- [x] **AC-07**：单测验证安全区外下一动作不绕道 `RetreatTile`，以及多活跃炸弹预站位避开其他炸弹 `RadiusTiles`。
- [x] **AC-08**：单测验证净亏损计划不会因 `activeCommitmentBonus` 滞留；`ConstructExitCorridor` 已移除；ALNS 在多矿簇测试用例中能稳定超越纯贪心初始解且不原地空转。

## 验证入口

- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
