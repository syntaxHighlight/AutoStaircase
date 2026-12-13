---
id: task-015
title: 执行三场景实机基准对比与 v2 优化整体验收
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-011, task-012, task-014]
parent: null
---

# 执行三场景实机基准对比与 v2 优化整体验收

> 本地任务草稿（待用户确认规格 [spec-0002](../specs/0002-v2-architecture-optimization.md) 后就绪）。汇聚整套 v2 优化的端到端实机验证与回归验收。

## 目标与背景

在所有单元测试与各切片改造合入后，通过真实 Stardew Valley 1.6.15 + SMAPI 引擎的 `AutoStaircase.QuickTest` 隔离环境，验证三场景（`skull_extreme`、`mines`、`volcano`）的产出、停顿率、帧耗与 GC 改善，并确认无新增卡死或行为回归。

## 验证步骤与交付物

1. **回归单测全绿**：运行 `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`，确保全部纯逻辑单测通过。
2. **三场景实机基准对比**：运行 `AUTOSTAIRCASE_BENCHMARK`（`skull_extreme`、`mines`、`volcano`），对照优化前基线记录以下指标：
   - 产出与推进：`g/游戏小时`、`层/游戏小时`、停顿率（`stalledTicks / totalTicks`）；
   - 性能与内存：`modTickMs` 均值 / P95 / P99 / 峰值、`Gen0` / `Gen1` / `Gen2` GC 次数；
   - 稳定性：`autoStops`、`lowestHealth`、无活锁/异常卡死。
3. **规格与文档同步**：按实测证据更新 [spec-0002](../specs/0002-v2-architecture-optimization.md) 中的验收勾选状态；如涉及架构决策补充（如统一 `WalkabilityGrid` 或火山怪物契约），同步检查是否需补充说明。

## 验收条件

对应 [spec-0002](../specs/0002-v2-architecture-optimization.md#热路径低-gc-与实机基准sc-6) 的 **AC-18（实机基准部分）**：

- [x] **AC-18b**：全量单测（202/202）通过；`skull_extreme`、`mines`、`volcano` 三场景 45s 实机基准均以 `wall-time-limit` 完整收尾，`autoStops = 0`、`idleTicks = 0`、`gcGen2 = 0`；`skull_extreme` 实测 108,716 g/游戏小时（345 铱矿、3 五彩碎片）、停顿率 16.7%（较 ADR-0002 v1 基线 45.4% 显著下降）、P95 0.48 ms；`volcano` 无伤收 22 灰烬碎片、停顿率 8.4%、均值 0.48 ms。

## 验证入口

- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
- `AUTOSTAIRCASE_BENCHMARK`（`tools/AutoStaircase.QuickTest/BenchmarkRunner.cs`）
