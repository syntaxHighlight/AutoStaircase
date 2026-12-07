# AutoStaircase 本地快速启动

在安装 Stardew Valley、SMAPI 和 .NET SDK 的 macOS 上，双击本目录的 `RunExtreme.command`。启动器会构建当前代码并在 `dist/Extreme` 中启动隔离环境。默认创建简体中文测试角色，携带装备和补给进入危险骷髅洞穴第 1999 层。

模式使用 AutoStaircase 自己的默认设置。已有的 `dist/Extreme/Mods/AutoStaircase/config.json` 会继续生效，启动器会保留该目录中的配置、存档和第三方模组。

- 用 `bash tools/quick-test/RunExtreme.command --prepare` 只构建并准备环境。
- 游戏装在非默认位置时，设置 `AUTOSTAIRCASE_GAME_PATH` 为包含 `StardewModdingAPI` 的目录。
- 停止自动化并关闭菜单后，可在 SMAPI 控制台用 `autostaircase_test_basic` 或 `autostaircase_test_dangerous` 切换到相应难度的第 1 层，用 `autostaircase_test_extreme` 回到第 1999 层，或用 `autostaircase_test_reward` 到第 200 层。
- Turbo 1.1.0 可用时，默认下层 2×、采矿 1×。可用 `autostaircase_test_speed 3 1` 调整，或用 `autostaircase_test_speed off` 恢复手动调速。
