---
id: task-032
title: 全量构建、代码规模核对与三场景实机基准验收
status: done
category: enhancement
triage: ready-for-agent
depends_on: [task-028, task-031]
parent: null
---

# 全量构建、代码规模核对与三场景实机基准验收

> 本地任务草稿（归属 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md)，待用户确认规格后进入实施；基线已收口于 commit `6cd8f50`）。本任务为 `spec-0004` 最终集成验收节点。

## 目标与背景

在所有算法修正、热路径优化、停顿调优、求解器瘦身与目录拆解完成后，需要通过全量构建、单元测试、代码体量审计及真实 Stardew Valley 1.6.15 + SMAPI 隔离三场景基准，量化验证是否达成“零新增运行时依赖、代码显著减重、产出不退化、帧峰/GC/停顿显著改善”的总体目标，并将结果沉淀至 `reports/`。

## 涉及文件与核验要点

1. **构建、单测、依赖与规模审计**
   - 运行主项目 Debug/Release 与 QuickTest Release 构建（0 警告），运行 `bash tools/quick-test/RunExtreme.command --prepare`。
   - 运行全量 `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`。
   - 校验 `i18n/default.json` 与 `i18n/zh.json` 键集一致；确认 [AutoStaircase.csproj](../src/AutoStaircase/AutoStaircase.csproj) 未新增第三方运行时 DLL 依赖。
   - 统计改造前（27,994 行、65 文件平铺、最大文件 2,823 行）与改造后的总行数、子目录分布及最大文件行数。
2. **三场景实机基准与报告交付**
   - 在隔离前台 QuickTest 环境复跑 `skull_extreme`、`mines`、`volcano`（各 45 秒，含固定种子对照组），结合 `task-027` 的分阶段打点汇总峰值归因与优化前后对比。
   - 对照 [0003-verification.md](../reports/0003-verification.md) 基线，核验产出（`g/游戏小时`、`g/现实分钟`）、推进层数、停顿率、均值/P95/P99/峰值帧耗、Gen0/Gen1/Gen2 GC 与异常停机次数，将完整验收记录写入 `reports/`。
   - 同步核对 commit `6cd8f50` 恢复的 `SlingshotFire` 状态与验收文档口径。

## 验收条件

对应 [spec-0004](../specs/0004-v2-slimming-correctness-and-modularization.md) 的 **AC-18 ~ AC-19**：

- [x] **AC-18**：主项目 Debug/Release 与 QuickTest Release 0 警告构建，全量 xUnit 单测通过，i18n 中英文键集一致，且未新增第三方运行时 DLL 依赖；记录改造前后的代码规模、文件分布与最大文件行数对照。
- [x] **AC-19**：在隔离 QuickTest 前台环境下复跑三场景（`skull_extreme`、`mines`、`volcano`，各 45 秒，含固定种子对照组），形成对比报告写入 `reports/`，核验产出（`g/游戏小时`、`g/现实分钟`）无实质退化、200 ms+ 帧峰与 Gen0/Gen1 GC 及可操作停顿显著改善、零异常停机。

## 2026-12-14 验证进展

- `bash tools/quick-test/RunExtreme.command --prepare` 成功，AutoStaircase Debug/Release 与 QuickTest Release 均 0 警告 0 错误；`dotnet test` 278/278 通过（850 ms）；`i18n/default.json` 与 `zh.json` 各 234 键完全一致；零新增第三方运行时 DLL 依赖。
- `AUTOSTAIRCASE_PROFILE_PHASES=1 python3 tools/quick-test/run-benchmarks.py` 退出码 `0`，三场景均零异常停机、零 `idleTicks`、零 `gcGen2`、零 `unfocusedTicks`，完整对比报告已写入 [0004-v2-slimming-verification.md](../reports/0004-v2-slimming-verification.md)。

## 验证入口

- `dotnet test tests/AutoStaircase.Tests/AutoStaircase.Tests.csproj`
- `bash tools/quick-test/RunExtreme.command --prepare`
- `AUTOSTAIRCASE_BENCHMARK=skull_extreme|mines|volcano`（45 秒隔离前台跑测，遵循 [spec-0004 公共验证约定](../specs/0004-v2-slimming-correctness-and-modularization.md#公共验证约定)）

## 前置依赖与非目标

- **前置依赖**：`task-028`、`task-031`。
- **非目标**：本任务不执行 Git 提交、推送或发布打包。
