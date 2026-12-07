---
id: ADR-0001
date: 2026-12-02
status: accepted
deciders: [项目发起人]
supersedes: []
superseded_by: null
---

# 联机时仅由操作玩家安装模组

## 背景与约束

桌面版联机中，加入他人农场的玩家也应能使用楼梯和炸矿自动化，即使房主运行纯原版游戏。SMAPI 可以识别原版房主，模组消息的转发则要求房主运行 SMAPI。 [房主识别](https://github.com/Pathoschild/SMAPI/blob/4.4.0/src/SMAPI/Framework/SMultiplayer.cs#L16-L27) · [模组消息转发](https://github.com/Pathoschild/SMAPI/blob/4.4.0/src/SMAPI/Framework/SMultiplayer.cs#L343-L404)

## 决定与理由

只有启用自动化的玩家需要安装 SMAPI 和本模组。自动化的输入、路线和当前进度由操作者本机管理。物品消耗、地图变化、拾取和下层沿用原版游戏动作及其联机同步。每个操作者控制自己的角色。

## 考虑过的备选

要求房主运行 SMAPI，以便使用模组消息转发。这会增加房主的安装要求，并排除纯原版房主场景。

## 后果与代价

纯原版房主与唯一安装本模组的客机是桌面联机的验收场景。需要在同一游戏构建下，验证客机的物品扣减、房主看到的梯子和爆炸结果、客机拾取及换层后的状态判断。具体的同步时序和动作能否完整复用原版路径仍需游戏内验证。
