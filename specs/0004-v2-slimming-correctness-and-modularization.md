---
id: spec-0004
status: accepted
date: 2026-12-14
---

# v2 架构瘦身、算法修正与模块化拆分

> 已确认规格（`accepted`），基线已收口于 commit `6cd8f50`（恢复爆炸弹丸自动弹弓发射并清理弹弓战斗分支），已进入实施。本规格基于 `v2.0.0`（27,994 行、65 个 `.cs` 文件全平铺于 `src/AutoStaircase/`）的全仓代码与算法审查形成，严格遵守 [ADR-0001](../docs/adr/0001-initiator-only-multiplayer.md) 与 [ADR-0002](../docs/adr/0002-v2-mpc-architecture.md)，并明确**不新增第三方运行时库依赖**。

## 问题陈述

v2.0.0 在确立三层架构（`StrategicMdp` → `FloorSnapshot`/`TimelinePlanner` → `ReflexGate`/`WalkabilityGrid`/`LazyThetaStar`/`LocalDwa`/`AtomicActionRunner`）并完成原版合规改造后，仍存在四类相互叠加的质量、性能与维护性摩擦：

1. **算法与估值建模缺陷**：
   - `TimelinePlanner` 中 4 处炸弹安全与跳过撤退判定使用欧氏圆形 `DistanceTo(center) < RadiusTiles`，与原版和 `BlastGeometry` 的正方形伤害盒分裂，导致对角格（如超级炸弹 `(±6, ±6)`）被误判安全，在执行层被 `LocalDwa`/`ReflexGate` 强制打断；且 `EvaluateTimeline` 未校验后续非炸弹动作站位是否落入已排未爆炸弹的伤害区。
   - 默认配置为 `Goal = MaxValue` 且三矿区均含 `ItemHandling.Target`（`policy.HasTargets == true`）：`MiningController.ObserveHarvestFloor` 检查 `Goal == TargetItems && policy.HasTargets` 按全物品统计实测速率抬高 MDP 的 `ValuePerSecond`，而 `SnapshotBuilder` 仅凭 `HasTargets` 切换 `HarvestScore` 忽略非 `Target` 石头产出；`Loot.cs` 的 `nearbyPriority` 过滤了磁吸圈外的非 `Target` 优先物（导致默认骷髅洞穴的五彩碎片、钻石、自动抚摸机等在炸矿撤退后被跳过）；`MiningValue.Get` 对未列于 `ModConfig.ItemValues` 的默认优先物直接返回 `0`。
   - 满包时 `SnapshotBuilder.NetPrice` 用单件物品单价直接减去整格换格成本（含丢弃损失 + 槽位机会成本 + 菜单耗时），导致单价低于整格成本的可堆叠矿石归零、单价高于整格成本的矿石按期望掉落颗数重复扣费，且穿透 `InventoryCleanup.ReplacementCost` 反复 `ItemRegistry.Create` 与扫描 36 格背包。
   - `UnlocksClusterValue` 在击碎破障石时直接加全额未达矿簇价值，不扣后续采收耗时且无去重（相邻两石可双倍领赏）；`RankBlast` 用爆前 `RouteMap` 判断 `PickupStand`，误杀需靠本次爆炸打通通路的内部矿簇；`StrategicMdp` 在 `ReachFloor` 下的 `rawVirtualDvDd = 4200` 缺少极低剩余时间衰减。
2. **220–321 ms 单帧峰值与高 Gen0/Gen1 GC**：
   - 实机基准（[0003-verification.md](../reports/0003-verification.md)）中三场景均稳定出现 220–321 ms 峰值、45 秒内 Gen0 130–243 次 / Gen1 8–27 次。
   - `LazyThetaStar.EstimateDistanceTiles` 在 256 次扩展未达后回退 `RouteMap.Distance(from, to)` 执行无界全图 BFS 并分配两份 `int[W*H]`，而 `RouteMap.Reroot` 在玩家每跨 1 格时丢弃整张 `distancesBySource` 缓存；`SnapshotBuilder.CollectPlacedBlastCandidates` 在 `SelectIndices` 截断前即对全部原始候选计算精确 `DistanceSeconds` 并分配 `ToArray()`（不受 2 ms 预算约束）。
   - `WalkabilityGrid.RebuildGrid`（`~3*W*H` 次原版碰撞探测）在超级炸弹炸碎 >16 块石头（`MaxLocalDirtyTiles = 16`）、火山出口 `permittedVolcanoWarp` 单格切换、场上有倒地木乃伊时的无敌帧切换以及任意动作失败调用 `motion.InvalidateCache()` 时频繁退化为全图重建。
   - `BeginFloor` 每层清空 `cachedValuation`；`AtomicActionRunner.BuildDwaContext` 未透传 `CharacterObstacles` 导致 `LocalDwa` 每帧重扫 `location.characters`，且每帧重复执行 $O(R^2)$ `RingLoadouts.Choose`；`VolcanoTraversal.Search` 自建 2 个 `LocationCollision` 未复用 `WalkabilityGrid`；`StrategicMdp` 为实例缓存，冷启动同步分配 427–854 KB LOH DP 表。
3. **可压降的运行停顿（12%–37% 停顿率中的非原版强制项）**：
   - `RingLoadouts` 在 `Luck <-> Magnetism` 间高频开包乒乓（单/双戒 7–13 帧 + 关包重规划）。
   - `LocalDwa` 拐角 `IdleOffGoalPenalty = -75f` 偏轻，贴墙直行微步剪枝后选择原地站定直至 18 帧居中恢复；`MotionController` 在 `Evading` 状态绕过 18 帧居中恢复（最长 210–360 帧）且 `!IsWalkable(farmerTile)` 禁止 LOS 重规划；`FloorCombat`/`MotionController`/`MiningController` 看门狗阈值（300–480 帧）偏长。
4. **代码体量过重与结构摩擦**：
   - 27,994 行全平铺在 `src/AutoStaircase/`，4 个核心文件 1,526–2,823 行；残留 500+ 行 v1 死代码与 `Navigation`/`RouteMap`/`LocationCollision` 双代叠层。
   - `TimelinePlanner` 中 ALNS 求解器本体仅约 570 行且已有稳定单测与实机基线，真正的问题在于其边界：`LocalRelocateAndSwap` 单次最多触发 213 次全量评估且每 16 次才查墙钟，导致密集楼层预算抖动与非确定性分叉。
   - 单个动作在 `游戏对象 → FloorSnapshot → PlanNode → FloorIntent → SnapshotBindings` 间来回映射 4 层；11+ 处原版输入/菜单守卫与多处武器/威胁/背包检查散落重复。

## 解决方案

在保持三层架构与全部用户可见功能不变、**不新增任何第三方运行时依赖**（仅进一步利用 .NET 6 BCL 如 `ArrayPool<int>`）的前提下，按“**先修正与精简，后拆目录与大文件**”的路线推进（目标体量由 27,994 行精简至约 21,000–24,000 行，不靠替换核心求解算法强行凑行数）：

1. **修正 Layer 1/2 几何、估值与容量建模缺陷**：统一正方形炸弹伤害盒与未爆雷区校验，对齐默认 `MaxValue`/`HasTargets`/`Priority` 与满包 `NetPrice` 口径，消除 `UnlocksClusterValue` 重复计分与 `RankBlast` 爆前误杀。
2. **清理 v1 死代码并收敛空间与碰撞单层**：删除已确认的 500+ 行死代码与无用 `RouteMap.previousIdx`，消除 `Navigation.cs` 冗余壳层，将 `LocationCollision` 收敛进 `WalkabilityGrid` 并由 `VolcanoTraversal` 复用。
3. **帧峰打点归因与热路径/停顿优化**：先以分阶段 `Stopwatch` 打点量化 220–320 ms 峰值构成，再实施 `RouteMap` 跨 `Reroot` 缓存复用、`LazyThetaStar` 取消无界 BFS 回退、`SnapshotBuilder` 启发式预筛前置、`WalkabilityGrid` 单格 Warp 覆盖与局部更新简化，并调优换戒迟滞、`LocalDwa` 拐角罚分、`Evading` 恢复与看门狗阈值。
4. **优化时间线求解边界并压扁 DTO 映射**：保留 ALNS 求解核心与多矿簇搜索能力，改为收紧 `LocalRelocateAndSwap` 评估上限与截止检查频率、解耦评估器与求解器边界，并压扁 `FloorSnapshot → PlanNode → FloorIntent` 冗余映射。
5. **收敛 Layer 3 重复原语**：统一 `VanillaGuards`、`WeaponLoadout`、投射物/怪物外推、单石出梯概率与背包容纳检查；抽取 `AtomicActionRunner` 公共准备阶段并简化 `MiningController.UpdateSingleDescent`。
6. **目录模块化与超大文件拆分**：将平铺源码重组为 `Core/`、`Snapshot/`、`Navigation/`、`Execution/`、`Combat/`、`Inventory/`、`Mining/`、`Config/`，拆解 4 个巨型核心文件，保持 `Core/` 纯 C# 独立单元测试边界。

## 调用场景

| 编号 | 场景描述 |
| --- | --- |
| SC-1 | **多炸弹对角撤退、满包矿簇与默认配置稀有物拾取**：规划器与执行层对炸弹方形伤害区及未爆雷区判定一致；默认骷髅洞穴/矿井/火山配置下不漏拾磁吸圈外五彩碎片/钻石等优先物，满包时不因单件扣整格成本导致富矿估值归零或重复扣费。 |
| SC-2 | **高频碎石、爆破与火山换层下的低帧峰低 GC 运行**：先有分阶段打点量化 220–320 ms 峰值归因；优化后跨格重规划不丢弃源点距离缓存，超级炸弹与火山 Warp 切换不再频繁触发全图碰撞重建。 |
| SC-3 | **拐角绕障、持续躲避与频繁拾取的流畅度控制**：小额近处掉落不触发无意义 `Luck <-> Magnetism` 开包乒乓；贴墙拐角与 `Evading` 状态不再长时间原地僵持。 |
| SC-4 | **密集多矿簇楼层的稳定 2 ms 规划**：保留 ALNS 求解质量，通过收紧局部搜索边界与预算检查消除密集层墙钟抖动与分叉，并压扁冗余 DTO 搬运。 |
| SC-5 | **三场景下矿、单次下楼与日常辅助的共享原语**：原版输入/菜单锁定守卫、武器/虫杀手/威胁扫描与动作准备阶段统一维护，不破坏 spec-0003 原版合规与即时交还契约。 |
| SC-6 | **模块化目录与离线纯逻辑单测**：按领域目录与合理文件粒度组织源码，`Core/` 保持零 SMAPI/游戏依赖供 xUnit 独立编译运行。 |

## 实现决策

1. **零新增运行时外部依赖**：沿用 .NET 6 BCL（含 `ArrayPool<T>`、`PriorityQueue`、`BitOperations`、`HashCode`、`stackalloc`）、SMAPI 自带 `Harmony`/`Newtonsoft.Json` 与 `GMCM`；不引入 OR-Tools、通用寻路库或 `StardewUI`。
2. **先瘦身后拆分**：先完成缺陷修复、死代码清理、基础设施收敛与求解器瘦身，再执行目录重组与巨型文件拆分，避免跨文件搬迁产生无效 diff。
3. **保留纯 C# 独立测试边界**：纯逻辑全部收敛进 `Core/`，`tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj` 不引用 SMAPI/游戏程序集，简化 `<Compile Include>` 维持离线单测能力。
4. **不可破坏的既有契约**：严格保持 [ADR-0001](../docs/adr/0001-initiator-only-multiplayer.md) 联机原则、[ADR-0002](../docs/adr/0002-v2-mpc-architecture.md) 三层职责、`ModConfig` 对外 JSON 配置兼容、spec-0003 原版动作/菜单/中断交还边界，以及 `VolcanoTraversal` 独立领域封装。
5. **保留 ALNS 核心、优化上下游边界**：核实 `TimelinePlanner.cs` 中 ALNS 本体仅约 570 行，替换算法净减仅 ~300–350 行却承担多矿簇求解退化风险；因此保留 ALNS 核心，聚焦收紧 `LocalRelocateAndSwap` 评估上限与截止检查频率、解耦评估器/求解器边界并压扁四层 DTO 映射。

## 测试与验收

### 公共验证约定

- **纯逻辑单测**：`dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`（本机缺少 net6 运行时时加 `DOTNET_ROLL_FORWARD=Major`）。
- **主项目与部署构建**：按本机 `GamePath` 完成主项目 Debug/Release 与 QuickTest Release 0 警告构建，运行 `bash tools/quick-test/RunExtreme.command --prepare` 验证部署，并核对 `i18n/default.json` 与 `i18n/zh.json` 键集一致。
- **三场景实机基准**：通过 `tools/AutoStaircase.QuickTest` 在隔离前台环境运行 `AUTOSTAIRCASE_BENCHMARK`（`skull_extreme`、`mines`、`volcano`，各 45 秒，含固定种子对照组），记录游戏/现实产出、推进层数、停顿率、均值/P95/P99/峰值帧耗、Gen0/Gen1/Gen2 GC 与停止原因。

### 验收条件（按工单唯一归属）

#### [task-025 修正规划器几何、估值与满包容量建模缺陷](../issues/task-025-planner-geometry-and-valuation-fixes.md)
- [x] **AC-01**：`TimelinePlanner` 4 处炸弹安全判定统一使用 `BlastGeometry` 正方形伤害盒（对角格如超级炸弹 `(±6, ±6)` 不再误判安全跳过撤退）；`EvaluateTimeline` 校验后续非炸弹动作站位是否落入未引爆炸弹伤害区并计入规避/等待代价。
- [x] **AC-02**：对齐默认配置下 `MaxValue` / `HasTargets` / `Priority` 估值与拾取口径：`ObserveHarvestFloor`、`SnapshotBuilder` 与 `Loot` 语义一致；默认骷髅洞穴配置中磁吸圈外的五彩碎片/钻石等 `Priority` 掉落不再被 `nearbyPriority` 跳过；未列 `ItemValues` 的配置 `Priority` 物品不再被静态清零。
- [x] **AC-03**：满包状态下 `SnapshotBuilder.NetPrice` 具备局部缓存且不再按单件物品重复扣除整格换格成本；可堆叠矿簇满包估值与 `InventoryCleanup` 整叠替换语义一致，且消除重复 `ItemRegistry.Create` 分配。
- [x] **AC-04**：`UnlocksClusterValue` 计入后续采收耗时并防相邻挡路石双倍计分；`RankBlast` 不再仅因爆前不可达丢弃本次爆炸可打通的内部矿簇，预筛排序与 `BuildCandidates` 出口收益口径对齐；`ReachFloor` 的 `rawVirtualDvDd` 在极低剩余时间下连续衰减。

#### [task-026 清除 v1 遗留死代码并收敛空间与碰撞单层](../issues/task-026-v1-deadcode-and-navigation-consolidation.md)
- [x] **AC-05**：移除 `Navigation.cs` 全部 v1 运动执行器与实例运动状态、`RouteMap.cs` 零调用方法及未读 `previousIdx` 数组维护，以及全仓已确认的 20+ 处零生产调用死符号/未读字段（同步清理仅覆盖死函数的旧测试或迁移有效断言），Debug/Release 0 警告构建通过。
- [x] **AC-06**：`Navigation.cs` 活逻辑并入 `RouteMap` / `WalkabilityGrid`，`LocationCollision` 收敛进 `WalkabilityGrid`，`VolcanoTraversal` 复用 `WalkabilityGrid` 静态碰撞与边信息，消除跨模块重复倒地木乃伊扫描。

#### [task-027 帧峰分阶段打点归因与热路径缓存/分配优化](../issues/task-027-frame-spike-profiling-and-hotpath-optimization.md)
- [x] **AC-07**：在基准/调试路径补充轻量分阶段 `Stopwatch` 打点，明确量化普通矿井/骷髅洞穴/火山中 ~220–320 ms 单帧峰值的构成（`RebuildGrid`、`SnapshotBuilder`、`StrategicMdp`、GC/JIT 等）并记录到验证报告。
- [x] **AC-08**：`RouteMap` 在 `WalkabilityGrid.GridVersion` 未变时跨 `Reroot` 保留/复用 `distancesBySource` 与 BFS 缓冲（可复用实例缓冲或 `ArrayPool<int>`）；`LazyThetaStar.EstimateDistanceTiles` 扩容缓存并消除无界全图 BFS 回退；`SnapshotBuilder` 在 `SelectIndices` 截断前不再对全部原始候选执行精确 `DistanceSeconds` 与 `ToArray()` 分配。
- [x] **AC-09**：`WalkabilityGrid` 将 `permittedVolcanoWarp` 改为 O(1) 单格覆盖、移除脆弱的 `UpdateComponentsLocally` 并放宽爆炸局部脏区修补上限、减少无拓扑变化时的 `InvalidateCache()`；`BeginFloor` 仅在配置/策略变化时重建 `MiningValue`；`BuildDwaContext` 透传 `CharacterObstacles` 并缓存/降频 `RingLoadouts.Choose`；`StrategicMdp` 共享 DP 表缓存避免重复 LOH 冷启动。

#### [task-028 压降运行停顿：换戒迟滞、DWA 拐角与看门狗调优](../issues/task-028-stall-reduction-and-dwa-ring-tuning.md)
- [x] **AC-10**：为 `RingLoadouts` 的 `Luck <-> Magnetism` 切换加入价值/磁力覆盖迟滞门槛，减少无明显收益的开包换戒乒乓；单测与基准确认高价值大范围掉落仍正常切换。
- [x] **AC-11**：修正 `LocalDwa` 拐角 `IdleOffGoalPenalty` 避免贴墙微步剪枝后原地僵持；修复 `MotionController` 在 `Evading` 状态下屏蔽 18 帧居中恢复及 `!IsWalkable(farmerTile)` 禁止 LOS 重规划的问题；合理收紧过长看门狗/无进展上限（300–480 帧），保留防误停边界。

#### [task-029 优化时间线求解器边界、预算控制并压扁 DTO 映射](../issues/task-029-timeline-solver-slimming-and-dto-flattening.md)
- [x] **AC-12**：保留 `TimelinePlanner` 的 ALNS 求解核心与多矿簇搜索能力；收紧 `LocalRelocateAndSwap` 的评估上限与截止检查频率（替代单次最高 213 次评估 + 每 16 次查钟），使密集楼层在 ≤ 2 ms 预算内规划耗时可控、搜索进度与热启动行为稳定，且既有 `TimelinePlannerTests` 多矿簇基线不退化。
- [x] **AC-13**：压扁 `FloorSnapshot → PlanNode → FloorIntent` 冗余字段与中间转换，显著减少 `TimelinePlanner` 与 `SnapshotBuilder` 代码体量，且现有纯逻辑规划测试全绿。

#### [task-030 收敛 Layer 3 守卫原语、武器/威胁扫描与动作样板](../issues/task-030-layer3-deduplication-and-guard-consolidation.md)
- [x] **AC-14**：将散落 11+ 处的原版输入/菜单/锁定判断收敛为 `VanillaGuards` 共享正交原语；合并 `WeaponLoadout`（3 处 `HasBugKiller`、5 处武器选择）、投射物与怪物速度外推、单石出梯概率及 4 处背包容纳检查，不改变原版合规与交还语义。
- [x] **AC-15**：抽取 `AtomicActionRunner` 多意图共享前置阶段（移动/居中/闪避/幸运戒准备）；移除 `ReflexGate.Evaluate` 冗余 `controls` 参数与 `survival.Tick` 重入风险；让 `MiningController.UpdateSingleDescent` 复用共享出口/放梯查找与执行原语。

#### [task-031 按领域目录模块化重组并拆解超大核心文件](../issues/task-031-directory-modularization-and-large-file-splitting.md)
- [x] **AC-16**：按领域子目录（`Core/`、`Snapshot/`、`Navigation/`、`Execution/`、`Combat/`、`Inventory/`、`Mining/`、`Config/`）重组源码，拆解 `TimelinePlanner`、`SnapshotBuilder`、`MiningController`、`AtomicActionRunner` 四个超大文件（核心业务文件原则上控制在 ~500–600 行内），不改变既有外部行为与命名空间兼容性。
- [x] **AC-17**：更新 `tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj` 以清晰引用 `Core/` 纯逻辑文件，保持零游戏/SMAPI 依赖运行全量 xUnit 测试；总代码量相对 `v2.0.0` 基线（27,994 行）达成实质精简（目标 ~21,000–24,000 行，不引入任何新运行时外部依赖）。

#### [task-032 全量构建、代码规模核对与三场景实机基准验收](../issues/task-032-regression-and-benchmark-verification.md)
- [x] **AC-18**：主项目 Debug/Release 与 QuickTest Release 0 警告构建，全量 xUnit 单测通过，i18n 中英文键集一致，且未新增第三方运行时 DLL 依赖；记录改造前后的代码规模、文件分布与最大文件行数对照。
- [x] **AC-19**：在隔离 QuickTest 前台环境下复跑三场景（`skull_extreme`、`mines`、`volcano`，各 45 秒，含固定种子对照组），形成对比报告写入 `reports/`，核验产出（`g/游戏小时`、`g/现实分钟`）无实质退化、200 ms+ 帧峰与 Gen0/Gen1 GC 及可操作停顿显著改善、零异常停机。

## 范围之外

- 不重写或大幅重构非热路径 GMCM 配置 UI（`ConfigItemPicker.cs` 1,359 行等仅迁移至 `Config/` 目录并清理零调用静态转发方法）。
- 不替换 `TimelinePlanner` 的 ALNS 核心求解算法（仅优化其预算边界、局部搜索开销与上下游 DTO 边界）。
- 不引入 `StardewUI`、OR-Tools、通用寻路库等第三方运行时依赖。
- 不裁剪现有用户可见功能（满包指针暂存回收、日常 6 项辅助、三场景自动化等全部保留）。
- 不修改 [ADR-0001](../docs/adr/0001-initiator-only-multiplayer.md) 联机边界或 `ModConfig` 对外 JSON 配置格式。
- 不顺带执行 Git 提交、推送或发布打包。

## 补充说明

- **实施就绪状态**：`accepted`（全部 8 张工单 `task-025`~`task-032` 与 19/19 项 AC 已完成验证并关闭，详见 [0004-v2-slimming-verification.md](../reports/0004-v2-slimming-verification.md)）。
- **已收口决策**：
  1. **工作区基线**：原未提交的 `SlingshotFire` 改动已独立提交为 commit `6cd8f50`（`feat(mining): 恢复爆炸弹丸自动弹弓发射并清理弹弓战斗分支`），`spec-0004` 以此为干净基线。
  2. **求解器边界策略**：保留 `TimelinePlanner` 的 ALNS 核心，聚焦优化 `LocalRelocateAndSwap` 预算边界与压扁四层 DTO 映射。
