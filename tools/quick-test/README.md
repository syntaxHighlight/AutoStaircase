# AutoStaircase 本地快速启动

在安装 Stardew Valley、SMAPI 和 .NET SDK 的 macOS 上，双击本目录的 `RunExtreme.command`。启动器会构建当前代码并在 `dist/Extreme` 中启动隔离环境。默认创建简体中文测试角色，携带装备和补给进入危险骷髅洞穴第 1999 层。

模式使用 AutoStaircase 自己的默认设置。已有的 `dist/Extreme/Mods/AutoStaircase/config.json` 会继续生效，启动器会保留该目录中的配置、存档和第三方模组。

- 用 `bash tools/quick-test/RunExtreme.command --prepare` 只构建并准备环境。
- 游戏装在非默认位置时，设置 `AUTOSTAIRCASE_GAME_PATH` 为包含 `StardewModdingAPI` 的目录。
- 停止自动化并关闭菜单后，可在 SMAPI 控制台用 `autostaircase_test_basic` 或 `autostaircase_test_dangerous` 切换到相应难度的第 1 层，用 `autostaircase_test_extreme` 回到第 1999 层，或用 `autostaircase_test_reward` 到第 200 层。
- Turbo 1.1.0 可用时，默认下层 2×、采矿 1×。可用 `autostaircase_test_speed 3 1` 调整，或用 `autostaircase_test_speed off` 恢复手动调速。

## 隔离验证

先执行 `bash tools/quick-test/RunExtreme.command --prepare`。以下场景各启动一个临时农场，单独运行，完成时自动退出。查看 SMAPI 输出的 PASS 或 FAIL，退出码本身不表示测试通过。

| 启动命令 | 检查 |
|---|---|
| `AUTOSTAIRCASE_TRASH_PROBE=1 bash dist/Extreme/Launch.command` | 原版满包暂存、吸入、交换归位和回收 |
| `AUTOSTAIRCASE_TRASH_PROBE=production bash dist/Extreme/Launch.command` | 生产回收事务、换戒与丢弃合批、普通掉落满包替换，使用固定时间价格与安全条件 |
| `AUTOSTAIRCASE_TRASH_PROBE=pickup bash dist/Extreme/Launch.command` | 矿井一层生成真实掉落并指定可达站位，核对吸附边界、合并与分站、品质和剩余容量。核对回收许可、重新编号和同站新物品的超时。再逐帧观察同一堆掉落越界、重选站位、行走和入包。另验吸附中出现史莱姆时释放自动背包并重新规划 |
| `AUTOSTAIRCASE_TRASH_PROBE=hold bash dist/Extreme/Launch.command` | 暂拿原栈时调用公开停止接口，检查菜单、指针、槽位和余额 |
| `AUTOSTAIRCASE_TRASH_PROBE=takeover bash dist/Extreme/Launch.command` | 原栈归位、待回收物仍在指针上时停止，继续检查 12 次更新 |
| `AUTOSTAIRCASE_TRASH_PROBE=missing bash dist/Extreme/Launch.command` | 在暂存期间移除目标，验证原栈归位且不返款 |
| `AUTOSTAIRCASE_TRASH_PROBE=unexpected bash dist/Extreme/Launch.command` | 注入同种同量的不同物品，验证保留菜单、指针与金额 |
| `AUTOSTAIRCASE_HANDOFF_PROBE=1 bash dist/Extreme/Launch.command` | 公开停止接口在持物时交还菜单，核对下一帧和六项配置默认值 |
| `AUTOSTAIRCASE_HANDOFF_PROBE=receipt bash dist/Extreme/Launch.command` | 原版举起古物时改写最近拾取物，核对古物提示能推进，未知对话仍交还 |
| `AUTOSTAIRCASE_HANDOFF_PROBE=pickaxe bash dist/Extreme/Launch.command` | 对比原版挥镐、普通自动挥镐和请求取消后摇的命中帧、恢复帧、体力及计时 |
| `AUTOSTAIRCASE_HANDOFF_PROBE=shaft bash dist/Extreme/Launch.command` | 在相邻格布置竖井，先关闭再开启自动跳井，核对普通下层、原版问题与落地提示、预测层数、扣血和楼梯余量 |
| `AUTOSTAIRCASE_HANDOFF_PROBE=water bash dist/Extreme/Launch.command` | 火山入口原版与自动洒水对照，核对切排、普通及迅捷蓄力、取水、地图变化、耗水、体力和可操作时点 |
| `AUTOSTAIRCASE_HANDOFF_PROBE=stairs bash dist/Extreme/Launch.command` | 交替关闭与开启快速下楼，核对四次放梯消耗、换层、背包和可操作时点，遇到天然楼梯时另验零消耗 |
| `AUTOSTAIRCASE_HANDOFF_PROBE=input bash dist/Extreme/Launch.command` | 默认键位、夜间保护 2530。前台运行，在 MonoGame 中注入 U、2、S、重绑 K、C、鼠标左右键和 X，再验证缺补给自动暂停开关、夜间开包与持物交还 |
| `AUTOSTAIRCASE_HANDOFF_PROBE=pad bash dist/Extreme/Launch.command` | macOS 前台运行，首个手柄槽须空闲。用游戏自带 SDL2 创建进程内虚拟手柄，对照方向键位移，测试摇杆轻微偏移、主动移动和 A 键交互 |
| `AUTOSTAIRCASE_DAILY_PROBE=1 bash dist/Extreme/Launch.command` | 独立控制器逐项验证持物时的玩家菜单、手动让出、回血、食物和饮料 Buff、解除恶心及 12/24/36 格背包轮换 |
| `AUTOSTAIRCASE_DAILY_PROBE=interrupt bash dist/Extreme/Launch.command` | 四项补给逐一测试开关切换、手动接管、拒绝旧询问并等待新请求 |
| `AUTOSTAIRCASE_DAILY_PROBE=switch bash dist/Extreme/Launch.command` | 日常选好补给后启动采矿，原版进食中停止采矿，核对没有重复消耗 |
| `python3 tools/quick-test/run-benchmarks.py` | 依次运行普通矿井、骷髅洞穴和火山，默认种子 314159，各 45 秒。输出目录在启动时打印，保留各场 JSON、控制台和更新过的 SMAPI 日志 |
| `AUTOSTAIRCASE_BENCHMARK=mines bash dist/Extreme/Launch.command` | 45 秒实机基准，也支持 skull_extreme 和 volcano。保持游戏窗口前台聚焦 |

基准模式优先。探针通过游戏测试环境或独立配置设置初始状态，不能据此推断联机同步或实体键鼠行为。

设置 `AUTOSTAIRCASE_BENCHMARK_SEED=314159` 可在三场景首次进矿前固定世界 ID、游戏随机数初始状态和团队每日运气。它优先于仅在火山生效的 `AUTOSTAIRCASE_VOLCANO_SEED`。角色实际运气见 dailyLuck，装备等因素仍可影响结果。固定种子不保证路线与掉落完全相同。报告的 benchmarkSeed 记录使用的种子，unfocusedTicks 记录失焦更新数，goldPerRealMinute 和 floorsPerRealMinute 使用现实分钟作分母。起止游戏时刻相同时，游戏分钟和按游戏小时换算的字段均记为零，这时只比较现实时间产出。设置 `AUTOSTAIRCASE_TRACE_INTENT=1` 可记录停顿动作分布。

批量运行前先准备 Extreme 环境。失焦只提示，不触发失败或重跑。正式性能对比选用全程前台样本。可用 `AUTOSTAIRCASE_BENCHMARK_SECONDS` 和 `AUTOSTAIRCASE_BENCHMARK_SEED` 覆盖默认值。运行异常、提前结束、空闲、自动停机、Gen2 回收或停顿统计不一致时，脚本返回非零。耗时和收益仍需查阅报告。

每场启动前，批量脚本在输出目录写入 `<场景>-inputs.json`，记录主模组、QuickTest、Turbo 的 DLL 和 JSON 文件 SHA-256 以及选用的基准参数。比较历史样本时同时核对配置、种子和实际矿点分布。游戏报告的 gameVersion 和 smapiVersion 记录运行版本。

库存统计包括背包、指针、两枚已装备戒指和工具中原先计入的附件。按对象引用排除菜单中同一物品的重复记录。只对同一物品 ID 的净增加数量估值，使用结束时该 ID 的首个样本售价。inventoryScope 字段标识这一口径。旧报告缺少指针和戒指快照，不能事后准确重算。

readyIntervals 记录连续至少 60 次更新可移动且原地静止的片段。StartTick 从 1 开始，Updates 是更新次数，Seconds 从首次静止量到退出该状态或采样结束。Location、X、Y 是起点，UnfocusedTicks 是该段内的失焦更新数。开启动作跟踪后，FirstIntent、LastIntent 和 IntentChanges 记录首尾动作类型及类型变更次数。End 记录静止结束时观察到的状态。sample-end 表示采样截断，该段时长仅为下限。原地静止期间仍可能在执行动作。

基准 JSON 中的 stallsByScreen 将停顿按菜单类型、对话、可操作和忙碌分组。free 只表示当时可操作，不能直接推断规划器空转。longestFreeStall 是连续可操作停顿的最长更新次数，freeStallsAtLeast60Ticks 统计至少持续 60 次更新的段数。发生自动停止时，若有对话框，会在隔离环境的 Trace 日志记录对话内容。ringChanges 统计左右戒指引用发生变化的更新次数。cinderNodes 记录火山各层进入时和结束时的灰烬矿点数，最后一层可能只停留了很短时间。

`freeStallsByState` 只细分原统计里的 `free`，按单次动画、移动受限、其余可移动状态依次归类。时钟运行时对应 `animation`、`locked`、`ready`，停钟时对应 `pausedAnimation`、`pausedLocked`、`paused`。`longestReadyStall` 是连续处于 `ready` 的最长更新次数，仍可能包括正常等待。

单屏隔离基准可加 `AUTOSTAIRCASE_TRACE_INTENT=1`。QuickTest 会只读采样本版本控制器，在 `readyStallsByIntent` 输出上述 `ready` 更新的动作分布。换层和即时响应优先记录，None 表示采样时没有活动动作。采样点在模组更新后，动作可能刚结束。此选项依赖内部字段，默认关闭，初始化失败时会记录错误并退出测试窗口。

火山基准可加 `AUTOSTAIRCASE_VOLCANO_SEED=314159`。仅在隔离临时农场生成第一层前设置游戏 ID 与随机数种子，并将团队每日运气固定为零。同种子也可能生成不同矿点。比较报告中的 volcanoSeed 和 cinderNodes.tiles，逐层核对矿点坐标，操作时序与后续随机掉落仍可能不同。

## 本机联机持物交还

先执行 `bash tools/quick-test/RunExtreme.command --prepare`，再执行 `bash tools/quick-test/run-coop.sh`。脚本只给客机安装 AutoStaircase。房主保留 SMAPI、QuickTest 和 Skip Intro，使用 Python 3 将房主临时目录中 QuickTest 对 AutoStaircase 的依赖设为可选。两端在启动时检查实际加载状态。脚本为两个游戏进程分别创建临时配置和存档，输出目录中保留 host.log 和 guest.log。测试仅使用本机回环，脚本确认房主只绑定 127.0.0.1 的 UDP 24642 端口，客机核对本次创建的小屋 ID 后加入。

客机在矿井持物时停止采矿，保持背包打开直到游戏时钟推进，再模拟玩家点击归位。房主核对矿层和归位数量。随后在临时农场里填满客机背包，先用原版菜单完成暂拿、吸入、交换及回收，再执行生产回收。检查关闭开关和风险不许可时均不发起，开启且安全时只返款一次。房主核对整包石头及两笔各 15g 的共享余额变化。最后注入另一玩家的吸附归属，确认原栈归位且不退款。房主随后进入同一矿层捡起余下的物品，两端核对数量和余额。最后房主与客机进入第 121 层。客机调用生产控制器单次下层，测试只计数放置和使用调用。要求放置与使用各一次、分属不同更新，楼梯从 3 变为 2，房主留在第 121 层并观察到客机进入第 122 层。脚本比对两端的梯子坐标并要求均输出 PASS。两端都加载 QuickTest，纯原版房主兼容性仍需另测。
