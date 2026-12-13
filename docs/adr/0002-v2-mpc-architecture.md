---
id: ADR-0002
date: 2026-12-10
status: accepted
deciders: [项目发起人]
supersedes: []
superseded_by: null
---

# v2 统一三层架构：MDP 战略定价 + 时间线 ALNS/MPC + 8 向 Lazy Theta*/DWA

## 背景与问题

v1 在经过代码级热路径与模块拆分优化后，依然受限于早期设计带来的结构性天花板（在 `SkullExtreme` 实机基线中表现为：有效 tick 中 45.4% 处于原地干等引信/拾取，拥有近 2,000 发爆炸弹丸却仅发射 9 发，单帧峰值 167.7 ms）：

1. **双轨大状态机耦合**：`DescentRun` 维护 ~20 个 `Phase` 与 `RunAction` 双轨状态，把本应并行的“放弹、射弹弓、躲伤害、卡边等爆、拾取、找出口”强行切成串行阶段，跨阶段协同全靠特判补丁。
2. **手工阈值与参数爆炸**：起炸门槛、12 层自适应窗口、放梯折算格数、每秒耗时价格、竖井减免格数、普通拾取上限等十余项经验参数彼此耦合，无法随剩余时间、深度与楼梯余量动态最优调整。
3. **4 方向网格走位与割裂避障**：仅支持 4 方向正交移动浪费了星露谷原生 8 方向斜走 15%~29% 的路径收益；炸弹、火球、装甲虫与近战各管各的，多威胁叠加时容易冲突或停顿。

## 架构决定

在严格遵守 [ADR-0001](0001-initiator-only-multiplayer.md)（纯本机决策 + 原版游戏动作与联机同步）的前提下，放弃对旧版 `config.json` 阈值字段的兼容，按三场景（骷髅洞穴、普通矿井、姜岛火山）统一抽象重写为三层架构：

### Layer 1：战略定价层（`StrategicMdp`）
- 纯 C#、无游戏依赖的有限时域 Bellman 逆向动态规划（Finite-Horizon MDP），按 `(DungeonKind, MiningGoal, Aggressiveness, TimeOfDay, ClosingTime, Depth, TargetFloor, Staircases, Explosives)` 计算值函数 $V(t, d, s)$。
- 输出 3 个动态影子价格：`ValuePerSecond`（$\lambda_t$）、`StaircaseShadowCost`（$\lambda_s$）、`ExtraFloorBonus`（$\lambda_d$）及每层边际停留门槛。
- 保留用户可控的 `Goal`（`MaxValue` / `TargetItems` / `ReachFloor`）、`Aggressiveness`（`-50..+50` 冲层/稳健风格偏置）与耗材成本覆盖，彻底移除旧版十余项手工阈值与折算参数。

### Layer 2：单层时间线规划层（`FloorSnapshot` + `FloorIntent` + `TimelinePlanner`）
- 统一抽象三场景当前楼层状态（矿石、含相邻格保守交集估值的弹弓射点、炸弹候选、1 格挡路破障点、活跃引信炸弹、掉落物、宝箱、出口/竖井/火山传送点、火山门开关与净耗时浇水点、怪物）。
- **精确时间线模拟器 + Anytime ALNS（自适应大邻域搜索）**：在单条时间线上联合排程放弹、引信期内穿插弹弓/下一爆点/卡边预站位、顺带开梯红利、磁力走廊掠过拾取与最终离开方案，单次规划严格限时（≤ 2 ms）并由上轮计划热启动。
- **事件驱动 MPC（Receding Horizon）**：只执行计划的第 0 步原子意图 `FloorIntent`，在爆炸结算、新出口出现、开箱完成、背包变化、动作完成/受阻或低频心跳时重规划，彻底淘汰旧 `Phase` 状态机。

### Layer 3：60 FPS 反应与执行层（`ReflexGate` + `LazyThetaStar` + `LocalDwa` + `AtomicActionRunner` + `MiningController`）
- **硬反射门控（`ReflexGate`）**：最高优先级，独立于规划器处理夜晚保护、紧急回血/解恶心、近身自卫与弹道格挡、增益维护与戒指切换。
- **统一 8 向运动控制（`LazyThetaStar` + `LocalDwa`）**：
  - 全局采用 8 方向任意角度寻路（Lazy Theta\*）配合玩家碰撞盒视线拉直，兼顾 4 方向回退选项与火山地形；
  - 局部每帧评估原版 9 种移动输入（8 方向 + 静止），融合路径推进、活跃炸弹倒计时风险场、怪物速度外推（含装甲虫/飞蛇/尖刺）、投射物预测盒与磁力圈牵引奖励。
- **无状态原子动作执行器（`AtomicActionRunner`）**：复用已验证的原版动作原语（`ToolControls`、`ToolSwing`、`SlingshotFire`、`Treasure`、`Stairs`、`InventoryCleanup`、`AutomaticInventory`）执行单个 `FloorIntent`。

## 验证策略
- Layer 1（`StrategicMdp`）与 Layer 2（`TimelinePlanner`）保持纯逻辑并配备完整 xUnit 单元测试与离线蒙特卡洛对标仿真。
- 通过 `AutoStaircase.QuickTest` 隔离环境中的 `AUTOSTAIRCASE_BENCHMARK` 在真实 Stardew Valley 1.6.15 + SMAPI 引擎下运行三场景实机基准，对照 v1 基线（`SkullExtreme`: 45.4% 停顿率、14 层/游戏小时、87,373g/游戏小时、167.7 ms 峰值）验证产出、流畅度与帧耗提升。
