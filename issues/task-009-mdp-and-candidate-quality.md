---
id: task-009
title: 校准 MDP 影子价格与快照候选生成质量
status: done
category: enhancement
triage: ready-for-agent
depends_on: []
parent: null
---

# 校准 MDP 影子价格与快照候选生成质量

> 本地任务草稿（待用户确认规格 [spec-0002](../specs/0002-v2-architecture-optimization.md) 后就绪）。

## 目标与背景

修复 Layer 1（`StrategicMdp`）影子价格内部尺度失衡与 Layer 2 上游（`SnapshotBuilder`）候选截断/漏选问题，解除多矿簇连炸、深层竖井决策与特殊场景（木乃伊补刀、障碍后宝箱、定向刷矿破障、远端放梯）的收益天花板。

## 涉及模块与改造要点

1. **`StrategicMdp`（[StrategicMdp.cs](../src/AutoStaircase/StrategicMdp.cs)）**
   - 将 `cherryPickRateBoost` 与 `BlendWithObserved` 带来的有效产出倍率（加合理上下限）同步缩放到 `rawDvDs`（`StaircaseShadowCost`）与 `rawDvDd`（`ExtraFloorBonus`），消除深层高产期竖井被低估、楼梯过便宜的失衡。
   - `ReachFloor` 模式下把虚拟奖励 `ReachFloorStepReward` 与纯矿石收益分离，不对虚拟分做 `ObservedRatePerSecond` 混合。
   - 扣除预期耗材成本或对低炸药库存增加平滑过渡，避免炸药归零瞬间影子价格断崖跳变；修复 `stairs > 1000`、`depth >= 1195` 及 `remainingSec <= 0` 在三场景下的边界不一致。
2. **`SnapshotBuilder` 与契约（[SnapshotBuilder.cs](../src/AutoStaircase/SnapshotBuilder.cs)、[FloorSnapshot.cs](../src/AutoStaircase/FloorSnapshot.cs)、[TimelinePlanner.cs](../src/AutoStaircase/TimelinePlanner.cs)）**
   - `CollectPlacedBlastCandidates`（Top 28）与 `CollectSlingshotCandidates`（Top 24）：将步行时间惩罚硬编码 `60.0` 替换为 `Math.Max(30.0, input.ValuePerSecond)`；预截断前按空间桶/覆盖石块集合做多样性保底，防止单个大矿簇独占全部配额。
   - 为 `BlastActionNode` 新增显式 `BonusValue` / `IsMandatory` 字段；倒地木乃伊补刀炸弹与宝箱/主路破障炸弹不再借用 `GuaranteedExit = true` 代理评分，避免已有出口楼层得分为负被弃选。
   - 当楼层已有出口且启用定向采集目标（`policy.HasTargets`）时，若存在不可达高价值目标矿石，扫描其边界可破普通石头纳入 1 格破障候选。
   - 修复 `CollectStaircasePlacements` 找到玩家身旁 1 格即 `return` 导致的远端动作链虚假回程代价（补充代表性远端可放梯点或在远端终点附近按可放梯评估）。

## 验收条件

对应 [spec-0002](../specs/0002-v2-architecture-optimization.md#战略定价与候选生成sc-1) 的 **AC-01 ~ AC-05**：

- [x] **AC-01**：`StrategicMdpTests` 覆盖产出倍率同步缩放、`ReachFloor` 量纲分离、超界深度与 `remainingSec <= 0` 一致性且全部通过。
- [x] **AC-02**：多矿簇用例验证炸弹/弹弓预截断保留跨矿簇代表候选，且排序随 `ValuePerSecond` 动态调整。
- [x] **AC-03**：已有出口楼层用例验证倒地木乃伊补刀炸弹与宝箱破障炸弹可被 `TimelinePlanner` 正常选中。
- [x] **AC-04**：已有出口 + 定向采集目标用例验证挡住高价值矿簇的单块普通石头能进入破障候选。
- [x] **AC-05**：无现成出口但携带楼梯时，远端矿簇评估不再强加走回初始点放梯的虚假回程时间。

## 验证入口

- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
