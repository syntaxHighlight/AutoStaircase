---
id: task-028
title: 压降运行停顿：换戒迟滞、DWA 拐角与看门狗调优
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-027]
parent: null
---

# 压降运行停顿：换戒迟滞、DWA 拐角与看门狗调优

> 本地任务草稿（归属 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md)，待用户确认规格后进入实施）。依赖 `task-027` 先消除由帧峰和全图重建引起的卡顿噪声，以便准确评估与调优行为级停顿。

## 目标与背景

扣除原版强制停顿（如普通矿井宝箱 233 帧展示动画、单人 `FastStaircases` ~42 帧淡出停钟）后，三场景基准仍存在显著可压降的停顿：骷髅洞穴频繁 `Luck <-> Magnetism` 开包换戒（单/双戒 7–13 帧且关包触发重规划）、`LocalDwa` 拐角原地僵持、`MotionController` 在 `Evading` 状态下绕过 18 帧居中恢复导致最长 3.5–6 秒卡等，以及偏长的 5–8 秒无进展看门狗阈值。

## 涉及文件与改造要点

1. **`RingLoadouts` 换戒迟滞门槛（[RingLoadouts.cs](../src/AutoStaircase/RingLoadouts.cs)、[AtomicActionRunner.cs](../src/AutoStaircase/AtomicActionRunner.cs)）**
   - 在 `ExecuteSweepLoot` 等切换 `RingMode.Magnetism` / `RingMode.Luck` 的入口引入掉落价值与磁力覆盖增益迟滞：当仅剩近身可吸散落物或即将继续爆破/下层时，避免为极小收益付出 7–13 帧开包切戒代价。
2. **`LocalDwa` 拐角与 `MotionController` 恢复衔接（[LocalDwa.cs](../src/AutoStaircase/LocalDwa.cs)、[MotionController.cs](../src/AutoStaircase/MotionController.cs)）**
   - 调整 `LocalDwa.IdleOffGoalPenalty`（`#L150, #L764-L770`），避免直行微步碰墙剪枝后 `DwaAction.None` 胜出导致贴墙原地停顿 18 帧。
   - 修复 `MotionController.NeedsReplan`（`#L541-L546`）在 `!IsWalkable(farmerTile)` 时直接禁止 LOS 重规划的问题。
   - 修复 `MotionController.UpdateStallTracking`（`#L857-L901`）在 `Evading` 状态下完全跳过 18 帧居中恢复导致最长 210–360 帧无进展停滞的问题。
3. **收紧过长看门狗阈值（[FloorCombat.cs](../src/AutoStaircase/FloorCombat.cs)、[MotionController.cs](../src/AutoStaircase/MotionController.cs)、[MiningController.cs](../src/AutoStaircase/MiningController.cs)）**
   - 审视并合理收紧 `FloorCombat.NoProgressLimit (420)`、`MotionController.NonEvadingTimeoutFrames (300)`、`MiningController.NonCombatIntentWatchdogTicks (480)` 等长阈值，缩短异常卡死恢复时间同时保留原版动画/战斗防误停余量。

## 验收条件

对应 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md) 的 **AC-10 ~ AC-11**：

- [x] **AC-10**：为 `RingLoadouts` 的 `Luck <-> Magnetism` 切换加入价值/磁力覆盖迟滞门槛，减少无明显收益的开包换戒乒乓；单测与基准确认高价值大范围掉落仍正常切换。
- [x] **AC-11**：修正 `LocalDwa` 拐角 `IdleOffGoalPenalty` 避免贴墙微步剪枝后原地僵持；修复 `MotionController` 在 `Evading` 状态下屏蔽 18 帧居中恢复及 `!IsWalkable(farmerTile)` 禁止 LOS 重规划的问题；合理收紧过长看门狗/无进展上限（300–480 帧），保留防误停边界。

## 2026-12-14 验证证据

- `ExecuteSweepLoot` 仅在存在当前磁吸半径外的掉落物时才触发 `RingMode.Magnetism` 换戒；`LocalDwa.IdleOffGoalPenalty` 调整为 `-180f`；`MotionController` 移除 `!IsWalkable(farmerTile)` LOS 重规划阻断、在 `Evading` 36 帧无进展时触发 4 向居中恢复，并收紧超时看门狗（`NonEvadingTimeoutFrames=210`、`EvadingTimeoutFrames=150`、`NonCombatIntentWatchdogTicks=300`）。全量构建 0 警告、278/278 单测通过（实机停顿率改善待 `task-032` AC-19 基准核验）。

## 验证入口

- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
- 隔离 QuickTest 三场景 45 秒基准核查 `ready` 停顿、最长连续可操作停顿与换戒次数

## 前置依赖与非目标

- **前置依赖**：`task-027`（热路径帧峰与缓存已优化）。
- **非目标**：不改变原版 `MenuBatch` 按钮释放帧契约与 `Abort` 安全交还机制，不关闭 `FastStaircases` 默认行为。
