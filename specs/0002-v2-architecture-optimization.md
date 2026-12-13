---
id: spec-0002
status: accepted
date: 2026-12-11
---

# v2 架构系统性优化规格

> 已确认规格（accepted）。基于 [ADR-0002](../docs/adr/0002-v2-mpc-architecture.md) 落地实现后的全层架构审查综合形成；验收项随实施与实测更新。

## 问题陈述

v2 三层架构（`StrategicMdp` + `TimelinePlanner` + `ReflexGate / LazyThetaStar / LocalDwa / AtomicActionRunner`）消除了 v1 的大状态机与参数爆炸，但在当前实现中存在四类显著的结构性瓶颈，直接限制单层产出、推高 60 FPS 帧耗与 GC，并在特定拓扑下引发活锁或决策分裂：

1. **产出天花板受限于建模与规划偏差**：`TimelinePlanner` 将所有炸弹的等待与拾取推迟至序列末尾统一结算，人为惩罚多矿簇连招；`StrategicMdp` 的实机产出倍率只缩放 `ValuePerSecond` 而未缩放 `StaircaseShadowCost` / `ExtraFloorBonus`；`SnapshotBuilder` 的炸弹/弹弓预截断缺乏多样性去重且步行代价硬编码 `60.0`，导致单矿簇挤占全部名额；木乃伊/破障炸弹借用 `GuaranteedExit` 在有梯楼层得分为负被弃选；`activeCommitmentBonus` 直接污染目标函数 `Score`。
2. **帧耗与 GC 热点集中**：`LazyThetaStar` 与 `Navigation/RouteMap` 维护两套几乎完全重复的全图拓扑签名与碰撞探测；`LocalDwa` 每帧产生 32~80 次原版 `isCollidingPosition` 调用且同帧重复执行 `IsPositionThreatened`；`TimelinePlanner`（`StoneMask.Union` 数组分配、循环内 `new Intent`、有向距离缓存）与 `SnapshotBuilder`（过滤前分配数组、弹弓重复全图扫描、活跃炸弹重复构建掉落模型）存在大量短命堆分配，挤占 2ms 规划预算。
3. **流畅度损失与活锁漏洞**：`ReflexGate` 返回 `Busy` 时调用 `motion.Stop()` 反复清零卡死计时器；`MotionController` 的 `Evading` 状态在 24px 横跳时清零卡死计数；动作完成/失败后强制跨帧重规划固定空等 1 tick；`LocalDwa` 转角航点未截断前瞻且大炸弹逃生依赖无全局引导的局部梯度。
4. **跨层契约分裂与隐式状态膨胀**：火山地牢中三层对活怪物通行性定义不一致；不可硬抗爆炸（Untankable Blast）在三处重复计算且口径不同；`HasAbandonedExplosions` 在只读查询中夹带推进副作用；`AtomicActionRunner` 平铺 18 个跨帧字段导致多处状态残留与空等；`Survival` 等模块残留 v1 死路径。

## 解决方案

在严格保持 [ADR-0001](../docs/adr/0001-initiator-only-multiplayer.md)（纯本机决策与原版联机同步）和 [ADR-0002](../docs/adr/0002-v2-mpc-architecture.md)（三层职责边界、无旧版手工阈值回流）的前提下，通过六个协同优化域完成系统性升级：

1. **校准战略定价与候选质量（SC-1）**：同步缩放 MDP 影子价格并修正 `ReachFloor` 与低炸药建模；为快照候选增加多样性保底、动态 `ValuePerSecond` 排序、显式特殊炸弹语义、定向采集 1 格破障补全及远端放梯点支持。
2. **升级时间线事件推进模拟与 ALNS（SC-2）**：将 `EvaluateTimeline` 改为事件推进式结算并校验未爆雷区，移除无谓 `RetreatTile` 绕路；将防抖偏置剥离出 `Score`；修正贪心指标并替换退化 ALNS 算子。
3. **收敛单一可通行性网格与寻路修复（SC-3）**：合并 `LazyThetaStar` 与 `Navigation/RouteMap` 为共享 `WalkabilityGrid`（支持局部脏区更新并统一火山活怪物契约）；修复 `LazyThetaStar` 的 8 向 LOS 失配、重挂父节点重排与必败 4 向重试。
4. **优化 `LocalDwa` 热路径与避障质量（SC-4）**：接入静态网格 O(1) 碰撞快通，消除同帧重复威胁检测；修复转角误罚、大炸弹局部极小值、怪物隔墙外推与窗口不一致，封堵 `Evading` 振荡活锁。
5. **收紧 Layer 3 控制闭环与状态边界（SC-5）**：拆分 `PauseForReflex()` 与 `Stop()`；允许同帧接续 1 次重规划消除空等帧；统一 Untankable Blast 口径；消除 `HasAbandonedExplosions` 副作用；按意图拆分 `AtomicActionRunner` 状态并清理 v1 死代码。
6. **消除规划与快照热路径 GC（SC-6）**：通过 `stackalloc` 掩码运算、延迟意图实例化、无向距离表、扁平 `StoneGrid`、复用缓冲区与透传扫描结果，显著降低 `Plan()` 与 `SnapshotBuilder.Build()` 的帧耗与 Gen0 分配。

## 调用场景

| 编号 | 场景描述 |
| --- | --- |
| SC-1 | **深层多矿簇与特殊场景决策**：在深层骷髅洞穴、定向刷矿层、有梯子且含倒地木乃伊或被障碍封住宝箱的楼层中，`StrategicMdp` 输出尺度一致的影子价格，`SnapshotBuilder` 保留跨矿簇的多样化炸弹/弹弓候选及显式优先任务节点，不漏采、不误弃。 |
| SC-2 | **多波次连招时间线规划**：在同时存在多颗放置型炸弹、爆炸弹丸和活跃引信的楼层中，`TimelinePlanner` 按事件推进真实模拟爆炸结算、就地拾取与未爆雷区回避，并在 2ms 预算内产出稳定、无防抖污染的高收益序列。 |
| SC-3 | **高频破坏地形下的寻路与连通性查询**：在连续炸矿/挥镐的骷髅洞穴、普通矿井和火山地牢中，全局寻路与可达性查询共享同一份权威静态网格与拓扑签名，局部碎石仅更新受影响邻域，8 向斜走不因锯齿擦角陷入重寻路循环。 |
| SC-4 | **60 FPS 密集威胁局部避障**：在 1 格宽拐角通道、贴墙 Mega Bomb 逃生、密集飞蛇/弹幕场景中，`LocalDwa` 保持低帧耗、顺畅过弯、沿最近安全格撤离大炸弹，不隔墙误躲且不会在威胁间无限横跳。 |
| SC-5 | **高频动作串联与硬反射穿插**：在连续放弹、挥镐、吸物、开箱、火山操作与近战/吃药/格挡交替触发时，硬反射打断不丢失卡死进度、动作切换不白耗空等帧、自卫与闪避对不可硬抗爆炸判定一致、单次速降不被路边掉落拉偏。 |
| SC-6 | **复杂楼层重规划帧峰控制**：在石头超过 128 块、并发多炸弹、满地掉落物的楼层中，重规划与每帧更新显著减少托管堆分配和重复全图扫描，2ms 规划预算可留给有效 ALNS 搜索。 |

## 实现决策

1. **共享地形网格权威数据源（SC-3 / SC-4）**：
   - 将 `TopologySignature`、静态 `walkable[]`、`orthoEdges[]` 与连通分量收敛为单一共享网格（如 `WalkabilityGrid`）。`LazyThetaStar` 直接读取该网格，`RouteMap` 在同一网格上执行数组队列 BFS，不再独立运行 `LocationCollision` 探测。
   - **火山活怪物统一契约**：静态网格与 `RouteMap` 仅建模静态地形与倒地木乃伊，不将火山中的活体怪物写入硬碰撞障碍；所有活怪物避让统一由 `LocalDwa` 动态风险场承担，且 `LocalDwa` 的硬碰撞过滤与此保持一致。
2. **特殊炸弹节点显式语义（SC-1 / SC-2）**：
   - `BlastActionNode` 新增显式业务优先级/附加价值字段（如 `BonusValue` / `IsMandatory`），倒地木乃伊补刀与主路/宝箱破障炸弹不再借用 `GuaranteedExit = true` 代理评分。
3. **防抖偏置与净收益解耦（SC-2）**：
   - `activeCommitmentBonus` 不再计入 `EvaluateTimeline` 的 `EvalResult.Score`，仅在规划收尾判断“是否保持原第一步意图”时参与防抖比较；留层/离层门槛比较严格使用不含防抖偏置的真实净收益。
4. **反射暂停与完全停止分离（SC-5）**：
   - `MotionController` 区分 `PauseForReflex()`（停止本帧移动输出、复位 DWA 滞回，保留卡死计时器与 `activeAvoidTile`）与 `Stop()`（意图切换或停止自动化时彻底清空状态）。
5. **同帧单次重规划护栏（SC-5）**：
   - `MiningController.Update()` 在动作返回 `Succeeded` / `Failed` 且玩家仍可自由行动时，允许同帧执行最多 1 次“重规划 → 启动新意图首帧”，严禁多轮循环防止单帧死循环或预算失控。
6. **单帧统一爆炸威胁摘要（SC-5）**：
   - 每帧计算一次统一的不可硬抗爆炸威胁状态，供 `ReflexGate`、`AtomicActionRunner.TryEvadeImminentHazard` 与 `BuildDwaContext` 共享同一口径。
7. **兼容性与边界约束**：
   - 严格遵守 [ADR-0001](../docs/adr/0001-initiator-only-multiplayer.md)，所有动作仍通过原版游戏接口执行。
   - 不修改 `ModConfig` 对外配置结构，不重新引入 v1 手工阈值。

## 测试与验收

### 验证入口

- **单元测试（纯逻辑层）**：`dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`，扩展 `StrategicMdpTests`、`TimelinePlannerTests` 并为新增纯逻辑（如 `WalkabilityGrid`、`LocalDwa` 评分/前瞻截断、候选多样性筛选）补充定向单测。
- **实机基准测试（端到端三场景）**：通过 `tools/AutoStaircase.QuickTest` 的 `AUTOSTAIRCASE_BENCHMARK` 运行 `skull_extreme`、`mines`、`volcano` 三个场景，记录并对比优化前后的 `g/游戏小时`、`层/游戏小时`、停顿率、`modTickMs` 均值/P99/峰值、Gen0/Gen1 GC 次数与异常停止/卡死次数。

### 验收条件

#### 战略定价与候选生成（SC-1）
- [x] **AC-01**：在 `StrategicMdp` 单测中，当 `ObservedRatePerSecond` 或 `cherryPickRateBoost` 将 `ValuePerSecond` 放大时，`StaircaseShadowCost` 与 `ExtraFloorBonus` 按一致尺度同步缩放；`ReachFloor` 模式下观测金币率不拉低冲层虚拟激励；超界深度与 `remainingSec <= 0` 在三场景下行为连续一致。
- [x] **AC-02**：在多矿簇测试快照中，即使单个高价值矿簇存在 20+ 炸弹/弹弓变体，`SnapshotBuilder` 预截断后仍保留其他矿簇的代表候选；且候选排序使用 `input.ValuePerSecond` 而非固定 `60.0`。
- [x] **AC-03**：在已有现成出口的楼层中，倒地木乃伊补刀炸弹与宝箱/主路破障炸弹在 `TimelinePlanner` 中不再因 `ComputeExitCreationBonus == 0` 得分转负被弃选。
- [x] **AC-04**：在已有出口且启用定向采集目标的楼层中，挡住高价值不可达目标矿簇的单块普通石头能被纳入 1 格破障候选。
- [x] **AC-05**：在无现成梯子但携带楼梯的楼层评估远端矿簇时，`TimelinePlanner` 不因 `StaircasePlacements` 仅含初始点旁 1 格而强加“走回初始点放梯”的虚假回程代价。

#### 时间线模拟与 ALNS（SC-2）
- [x] **AC-06**：`TimelinePlanner` 单测验证事件推进式时间线：多波次异地爆破序列中，已先引爆的炸弹不再统一推迟至序列末尾折返拾取；`CanOverlapFuse == false` 时等待引爆后即结算；拾取结算避开尚未引爆的其他炸弹危险区。
- [x] **AC-07**：当下一动作站位已处于当前炸弹安全半径外时，模拟器不再强制计入绕道 `RetreatTile` 的额外步行时间；多活跃炸弹预站位时避开其他活跃炸弹的 `RadiusTiles`。
- [x] **AC-08**：`activeCommitmentBonus` 不影响离层/留层净收益判定（净亏损计划不再因防抖滞留）；`ConstructGreedy` 直接按 `deltaScore` 排序；移除 `ConstructExitCorridor`；ALNS 具备重叠块删除与 `Relocate`/`Swap` 邻域，短序列下不反复删插同一节点空转。

#### 共享网格与寻路（SC-3）
- [x] **AC-09**：`LazyThetaStar` 与 `Navigation/RouteMap` 共享单一拓扑签名与静态网格（消除第二遍全图 `LocationCollision` 探测）；单格碎石触发局部更新而非整图重建；火山地牢三层对活怪物通行性定义一致。
- [x] **AC-10**：`LazyThetaStar` 修复 `ReparentFromClosedNeighbors` 增大 `gScore` 后的重排校验；移除 8 向全图失败后的冗余 4 向全图重试；调整 LOS 安全余量/重算宽容度以消除贴角锯齿反复重寻路。

#### 局部避障与运动控制（SC-4）
- [x] **AC-11**：`LocalDwa` 接入静态网格 O(1) 碰撞快通，且与 `MotionController` 同帧共享一次 `IsPositionThreatened` 结果。
- [x] **AC-12**：`LocalDwa` 对中间转角航点截断碰撞前瞻，消除 90° 拐角墙体误罚；处于大炸弹范围内受威胁时由网格最近安全格引导逃生；统一怪物威胁窗口并对非飞行怪外推做墙体裁剪。
- [x] **AC-13**：`MotionController` 新增仅在单调靠近目标时重置的避障无进展上限，验证在双威胁间 24px 往返横跳场景下能按期超时退出而不活锁。

#### Layer 3 控制闭环与清理（SC-5）
- [x] **AC-14**：`ReflexGate` 返回 `Busy` 时调用 `PauseForReflex()` 保留卡死进度与避让状态；退出 `Busy` 且角色明显位移时触发重规划。
- [x] **AC-15**：动作返回 `Succeeded` / `Failed` 且玩家可自由行动时，同帧最多执行 1 次接续重规划并启动新意图首帧，消除动作切换固定 1 tick 空等。
- [x] **AC-16**：每帧仅计算一次统一口径的不可硬抗爆炸威胁并共享给 `ReflexGate` 与 `AtomicActionRunner`；`HasAbandonedExplosions` 改为纯只读，不再在单帧多次推进 `Pending.Update()`。
- [x] **AC-17**：`AtomicActionRunner` 按意图隔离状态并修复 5 处已确认问题（`lootWaitTicks` 离开磁力圈重置、`ExecutePickaxe` 居中无有效动作即刻失败、`VolcanoActionKind.ClearMonster` 显式清零与退出处理、单次下楼 `ExecuteTakeExit` 关闭吸物提示、`ExecuteBlast` 等木乃伊分支停止移动）；清理 `Survival` 弹道侧步死分支及已确认的全仓零调用死代码。

#### 热路径低 GC 与实机基准（SC-6）
- [x] **AC-18**：代码与单测部分（AC-18a）已完成并通过 Release/Debug 0 警告构建、202/202 单元测试与双轨独立审查；实机基准部分（AC-18b：`AUTOSTAIRCASE_BENCHMARK` 三场景 45s 跑测，归属 `task-015`）全部以 `wall-time-limit` 零异常停止完成（`skull_extreme`: 108,716 g/h、345 铱矿、停顿率 16.7%、P95 0.48 ms；`mines`: +10 层、P95 0.18 ms；`volcano`: 无伤 22 灰烬碎片、停顿率 8.4%、avg 0.48 ms；三场景均 `gcGen2 = 0`）。

## 范围之外

- 不改变 [ADR-0001](../docs/adr/0001-initiator-only-multiplayer.md) 的联机原则（不添加房主端 mod 依赖或非原版同步协议）。
- 不重引入 v1 `config.json` 阈值字段或修改现有 v2 用户配置格式。
- 不做与本规格无关的 UI 重构、新场景扩展或自动提交/发布操作。

## 补充说明

- **实施就绪状态**：已确认并就绪（`accepted`）。
- **已确认事项**：
  1. **联机长锁定期间的夜护与死亡检查**：已确认纳入 `task-012`，将 `farmer.health <= 0` 与 `NightProtection.IsDue` 前置到 `MiningController.TickLockedSubstate` 之前。
  2. **实机基线定位**：三场景 `AUTOSTAIRCASE_BENCHMARK` 作为参考性对比（单次实机受地图随机性影响较大），主验收以构建、定向单元测试、独立审查和实机无回归/帧耗 GC 趋势为准。
  3. **远端放楼梯放置点策略（AC-05）**：实施 `task-009` 时在低开销前提下消除远端矿簇被迫折返初始点放梯的估值偏置。
