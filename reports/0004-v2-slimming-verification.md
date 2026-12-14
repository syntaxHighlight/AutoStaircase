# spec-0004 架构瘦身、算法修正与模块化验证报告

2026-12-14，针对 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md)（基线 commit `6cd8f50`，核心重构已提交为 `2754846` 与 `484e88f`，本轮含 `BlastSnapshotCollector` 预筛前置、`task-029` AC-13 与 `task-030` AC-15 收口改动）。实机环境为 macOS、Stardew Valley 1.6.15、SMAPI、隔离 QuickTest（`dist/Extreme`）与 Turbo，全程前台聚焦（三场景 `unfocusedTicks = 0`）。

## 一、构建、单测、依赖与代码规模核对（AC-18）

- **构建与部署**：`bash tools/quick-test/RunExtreme.command --prepare` 成功，主项目 Debug/Release 与 `AutoStaircase.QuickTest` Release 均 **0 警告 0 错误**。
- **纯逻辑单测**：`DOTNET_ROLL_FORWARD=Major dotnet test --no-restore tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj` — **278/278 通过**（885 ms；`AutoStaircase.Tests.csproj` 已收敛为 `Core/**/*.cs` 通配引用，零 SMAPI/游戏程序集依赖）。
- **国际化与依赖**：`i18n/default.json` 与 `zh.json` 各 **234 键完全一致**；`AutoStaircase.csproj` **零新增第三方运行时 DLL 依赖**。
- **结构与体量对照**：
  - 改造前（`v2.0.0`）：`65 个 .cs 全平铺于 src/AutoStaircase/`，共 **27,994 行**，最大单文件 **2,823 行**（`TimelinePlanner.cs`）。
  - 改造后：`10 个领域子目录`（`Core/`、`Core/Drops/`、`Snapshot/`、`Navigation/`、`Execution/`、`Execution/Actions/`、`Combat/`、`Inventory/`、`Mining/`、`Config/`，根目录仅留 `ModEntry.cs`），共 73 文件、**27,656 行**（保留了 ALNS 核心并新增 `VanillaGuards` 与拆分文件头），最大核心文件降至 **1,510 行**（`Execution/AtomicActionRunner.cs`）。

## 二、帧峰分阶段打点归因（AC-07）

开启 `AUTOSTAIRCASE_PROFILE_PHASES=1` 运行三场景 45 秒基准，采集到明确的分阶段耗时构成：

| 场景 | 首帧峰值（`Replan spike`） | 同层后续重规划 | 超过 15 ms 次数 |
| --- | --- | --- | ---: |
| `mines` | `UndergroundMine1`: `snapshot=236.84 ms`, `planner=47.79 ms` (`blasts=52`) | `snapshot=18.05 ms`, `planner=2.41 ms` | 18 |
| `skull_extreme` | `UndergroundMine2119`: `snapshot=202.73 ms`, `planner=46.81 ms` (`blasts=39`) | `snapshot=10.05 ms`, `planner=8.49 ms` | 98 |
| `volcano` | `VolcanoDungeon1`: `snapshot=234.81 ms`, `planner=47.44 ms` (`blasts=28`) | `snapshot=17.52~30.84 ms`, `planner=2.20~3.92 ms` | 25 |

**实测归因结论**：
1. **单帧 340–367 ms 绝对峰值来自首帧冷启动**：三场景首层首次重规划均出现 `snapshot ≈ 203–237 ms` + `planner ≈ 47–48 ms`（外加首帧 `StrategicMdp` 与 .NET JIT 编译），同层 1 秒后的下一次重规划即骤降至 `snapshot 10–18 ms`、`planner 2–8 ms`。
2. **稳态 15–30 ms 重规划尖峰来自弹弓射线追踪**：commit `6cd8f50` 恢复 `SlingshotFire` 后，三场景每次重规划都会运行 `ExplosiveShotPlanner.FindShotCandidates`（最多 160 条射线 × 96 步碰撞探测），使三场景均产生多达 `blasts=46~52` 个候选（含大量弹弓候选），成为当前 `P99`（13.6–20.8 ms）与 `skull_extreme` Gen0（381）的主要贡献源；这部分属于后续可单独优化的弹弓射线预算项，与 `spec-0004` 已优化的 `RouteMap`/`WalkabilityGrid`/`LazyThetaStar` 区分清晰。

## 三、三场景 45 秒固定种子实机基准（AC-19）

运行命令：`AUTOSTAIRCASE_PROFILE_PHASES=1 python3 tools/quick-test/run-benchmarks.py`（默认固定种子 `314159`，`AUTOSTAIRCASE_TRACE_INTENT=1`，退出码 `0`，零 `ERROR AutoStaircase`、零 `autoStops`、零 `idleTicks`、零 `gcGen2`、零 `unfocusedTicks`）。

| 场景 | 推进层数 | g/游戏小时 | g/现实分钟 | 停顿率（`ready` 占比） | 最长 `ready` 停顿 | 均值 / P95 / P99 / 峰值 ms | GC 0/1/2 | 承伤 | 换戒次数 | 结果 |
| --- | ---: | ---: | ---: | --- | ---: | --- | --- | ---: | ---: | --- |
| `mines` | +13 | 427.5 | 379.8 | 21.6% (5.1%) | **32** | 0.549 / 0.245 / 13.562 / 367.47 | 191/12/0 | 0 | 0 | 到时（0 异常） |
| `skull_extreme` | +3 | 75,310 | 50,193.3 | 32.6% (11.6%) | 144 | 1.095 / 4.517 / 20.800 / 344.63 | 381/18/0 | 21 | 21 | 到时（0 异常） |
| `volcano` | +1 | 1,101.6 | 1,223.5 | 15.6% (6.9%) | **32** | 0.667 / 0.914 / 16.084 / 361.70 | 169/12/0 | 44 | 0 | 到时（0 异常） |

**对照 [0003-verification.md](0003-verification.md) 同种子 `314159`（F 轮）的关键变化**：
- **`mines`**：推进从 `+10` 升至 **`+13`**，`g/游戏小时` 从 `240` 升至 **`427.5`**（+78%），最长连续可操作停顿从 **`307`（A–E 轮 305–468）骤降至 `32` 帧**（-90%）。
- **`skull_extreme`**：`g/游戏小时` 从 `71,104` 升至 **`75,310`**（`g/现实分钟` `47,392 → 50,193.3`），总停顿率从 `36.1%` 降至 **`32.6%`**，无异常停机。
- **`volcano`**：`g/游戏小时` `1,101.6`（处于 F 轮同量级），最长连续可操作停顿从 **`47` 降至 `32` 帧**，`GameMenu` 停顿仅 3 帧。
- **客观说明**：因基线 `6cd8f50` 在 `0003-verification.md` 之后重新启用了爆炸弹弓射线扫描（`ExplosiveShotPlanner`），三场景 `P99` 与 `skull_extreme` Gen0 高于未启用弹弓时的 F 轮，已通过 `AC-07` 打点明确归因，可作为下一轮针对弹弓射线缓存/限额的独立优化入口。
