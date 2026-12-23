# MahjongPilot

MahjongPilot 是一个 Windows 命令行工具，用于在 Microsoft Mahjong 中自动识别牌局、规划并核对消牌，支持单局求解、连续游玩 18 个经典专家牌型、整月每日挑战以及离线 `.mc` 识别/求解评测。工具默认基于纯视觉识别，并自动结合已安装游戏的牌面/闪电牌图集与 `.puzzle` 3D 布局拓扑提高定位和求解质量。运行环境为 Windows 10 版本 2004 或更新版本、.NET 10 x64、Microsoft Mahjong 和 Windows OCR 语言组件。

## 准备设置

在游戏里选择「宁静」主题，并在游戏选项中开启「显示可用手牌」，关闭「大字牌」和「自动缩放」。关闭菜单和提示框。

> [!IMPORTANT]
> 自动游玩期间请保持游戏在前台，不要操作鼠标或键盘。需要临时使用电脑时，按 **`F8`** 暂停，等到终端提示 `Paused` 后再操作；用完切回游戏画面再按 **`F8`** 继续。按 **`Esc`** 或 `Ctrl+C` 可随时停止。同一时间只允许一个 `MahjongPilot` 进程控制输入。

## 单局自动游玩（`play`）

在包含 `MahjongPilot.exe` 的目录打开 PowerShell。先打开任意经典牌局或每日挑战牌局，再用 `--dry-run` 只读核对识别结果（零点击）：

```powershell
.\MahjongPilot.exe play --theme tranquility --style standard --dry-run
```

普通牌会对照已安装游戏的牌面图集读出具体牌名，例如「四筒」「七萬」「西」，闪电牌也会结合 6 色官方图集辅助区分花色。同名的普通牌可以直接配对，不同名的普通牌不会配在一起；花牌和季牌仍按同类互配。开局时程序还会自动尝试将当前盘面对齐到本地内置及 `LocalState` 缓存中的 `.puzzle` 3D 布局，用精确的 `(x, y, z)` 投影坐标做漏牌补检、遮挡核对和压盖/左右邻接拓扑建模（不读取隐藏底牌；若本机未安装游戏或未匹配到布局，则自动回退到纯像素识别与二维拓扑）。

确认识别结果无误后去掉 `--dry-run` 开始自动消牌（默认自动尝试将游戏窗口切到前台；如需手动切窗可加 `--no-activate`）：

```powershell
.\MahjongPilot.exe play --theme tranquility --style standard
```

实机调试可用 `.\MahjongPilot.exe play --max-moves 1 --backtracks 0` 验证单步消牌。经典牌局确认为死局后，可撤回到有备选配对的一步再继续。加 `--shuffle` 可使用局内洗牌。遇到有匹配但读不出的牌面时，截图和识别结果写到 `%TEMP%\mahjong-sweep\unresolved`。

## 连续游玩经典专家牌型（`classic`）

从经典牌局选择页启动。程序选择专家难度，并在每个牌型开始时重开牌局，核对计时归零后再消牌。单轮按顺序尝试全部 18 个牌型，开局时自动按牌型名锁定对应的 3D `.puzzle` 布局拓扑；死局时可撤销重选或使用游戏内洗牌。只有识别到胜利结算才记为通关。

```powershell
.\MahjongPilot.exe classic --expert --theme tranquility --style standard --output .\expert-run
```

加 `--second-chance` 可接受游戏提供的奖励洗牌机会。`--backtracks` 控制每盘的撤销重选次数（默认 4），`--restarts` 控制每个牌型的重开次数（默认 3）。程序逐局写入 `classic-report.json`，并保存开局与结算截图。中断后用原来的 `--output` 目录加 `--resume`，继续未确认通关的牌型。

## 连续清空每日挑战（`daily`）

参照 SudokuPilot 的每日挑战批量流程，支持从**主菜单**、**每日挑战卡片页**或**日历页**启动，自动检查当月已开放的日期，跳过已完成和未开放的日期，逐日依次完成 5 种每日挑战模式（经典、闪电牌、分数攻击、金色牌、匹配攻击），并在结束后输出 JSON 报告（默认写入 `%TEMP%\mahjong-sweep\daily-report.json`，出错时同步保存 `stop.png`）。

清空当月全部未完成挑战：

```powershell
.\MahjongPilot.exe daily --all-unfinished --theme tranquility --style standard
```

只跑当月某一天（例如 2026-12-14）：

```powershell
.\MahjongPilot.exe daily --date 2026-12-14 --theme tranquility --style standard
```

只读检查当前日历/卡片识别（零点击）：

```powershell
.\MahjongPilot.exe daily --all-unfinished --dry-run --activate
```

批处理会在每局结算后更新报告，并按日期和模式保存失败截图。默认保持纯视觉 + `.puzzle` 3D 布局拓扑；如需利用本机已缓存的每日挑战 `.mc` 数据做全信息离线求解，可额外加上 `--mc-assist`（未命中本地缓存时自动回退纯视觉）。中途因切窗或超时停止时，回到日历重新运行即可从剩余未完成项继续。分月验收可用 `--output` 为每个月指定独立目录。

实机回归时可以用脚本打开指定月份。脚本临时将 Windows 日期设到该月最后一天，重启游戏，运行批处理，并恢复系统时间。加 `-Day` 可以只重试指定日期。

```powershell
dotnet build -c Release
./scripts/Invoke-DailyMonth.ps1 -Year 2026 -Month 1 -Day 1
```

用 `-ThroughDay 15` 将测试日期设到月中，只开放当月 1–15 日。如果 Windows 会在长跑途中自动校时，可用 `-Day` 按天分批，例如 `./scripts/Invoke-DailyMonth.ps1 -Year 2026 -Month 11 -ThroughDay 15 -Day 1 -BudgetSeconds 570`。

全年回归用 `./scripts/Invoke-DailyYear.ps1 -Year 2026`。再次运行时会跳过报告中已确认全部完成的月份，未完成月份仍按客户端日历续跑。

## 离线截图与识别（`capture` / `recognize`）

保存游戏窗口截图并离线识别（输出坐标以窗口客户区左上角为原点，单位物理像素）：

```powershell
.\MahjongPilot.exe capture board.png
.\MahjongPilot.exe recognize board.png --theme tranquility --style standard
```

## 每日挑战 `.mc` 评测与可选辅助（`eval-mc` / `--mc-assist`）

工具会按需读取安装包 `archives\data-*.archive` 以及 `%LOCALAPPDATA%\Packages\Microsoft.MicrosoftMahjong_8wekyb3d8bbwe\LocalState\Cache\dlfiles\` 中的本地 `.puzzle` 3D 布局与 `.mc` 每日挑战数据（缺失时自动平滑降级，不影响运行）。

默认情况下，实机游玩仅使用纯视觉与 `.puzzle` 3D 几何结构，不偷看隐藏底牌；`eval-mc` 则利用 `.mc` 真值做离线识别审计与求解基准评测：

```powershell
# 1. 单张截图识别审计：输出 3D 投影 RMS 误差、牌名/牌类准确率及误识明细
.\MahjongPilot.exe eval-mc --image board.png --date 2026-01-08 --mode daily-classic --theme tranquility

# 2. 整目录截图批量审计（自动解析目录下 YYYY-MM-DD-<Mode>.png 文件名）
.\MahjongPilot.exe eval-mc --dir $env:TEMP\mahjong-sweep --theme tranquility

# 3. 整月求解基准评测：统计 5 种模式全信息求解率、耗时与状态数；
#    加 --mode 可只测单一模式，加 --pure-vision-sim 可同步对比纯视觉模拟通关率
.\MahjongPilot.exe eval-mc --month 2026-01 --pure-vision-sim
.\MahjongPilot.exe eval-mc --month 2026-01 --mode lightning-tiles

# 4. 可选：在 daily 实机运行中启用本地 .mc 全信息辅助（无缓存时自动回退纯视觉）
.\MahjongPilot.exe daily --date 2026-01-08 --theme tranquility --style standard --mc-assist
```

## 参数速查

用 `.\MahjongPilot.exe --help` 查看全部命令，直接运行 `.\MahjongPilot.exe` 也会显示帮助。`daily`、`classic`、`eval-mc` 均可单独查看帮助，例如 `.\MahjongPilot.exe daily --help` 或 `.\MahjongPilot.exe eval-mc --help`。

| 参数 | 适用命令 | 作用 |
| --- | --- | --- |
| `--help`、`-h` | 全部 | 显示帮助信息 |
| `--all-unfinished` | `daily` | 扫描并完成当月全部已开放、尚未完成的每日挑战（与 `--date` 二选一） |
| `--date YYYY-MM-DD` | `daily`、`eval-mc` | `daily` 中指定当月单个已开放日期；`eval-mc --image` 中指定截图对应的挑战日期 |
| `--dry-run` | `play`、`daily` | 只读检查当前画面与识别结果，零点击 |
| `--activate` / `--no-activate` | `play`、`classic`、`daily` | 是否自动唤醒/切到 Microsoft Mahjong 前台窗口（非 `--dry-run` 默认启用 `--activate`） |
| `--timeout-seconds N` | `play`、`classic`、`daily` | 前台等待与页面切换超时上限（1–300 秒） |
| `--output DIR` | `classic`、`daily` | 指定报告（`classic-report.json` / `daily-report.json`）与截图的输出目录 |
| `--theme` | `play`、`classic`、`daily`、`recognize`、`eval-mc` | `auto`（默认）、`tranquility`（宁静）、`underwater`（水下）、`autumn-glade`（秋）、`cosmos`（宇宙） |
| `--style` | `play`、`classic`、`daily`、`recognize`、`eval-mc` | `standard`（默认）、`auto`、`large`（识别左上角数字并单独核对花色） |
| `--mode` | `play`、`recognize`、`eval-mc` | `auto`（默认）、`classic`、`daily-classic`、`golden-tiles`、`lightning-tiles`、`match-attack`、`score-attack` |
| `--max-moves N` | `play`、`classic`、`daily` | 单局最多执行的已验证消牌步数（1–1000，默认 450） |
| `--backtracks N` | `play`、`classic`、`daily` | 单局允许尝试的自动撤销次数（0–100，`play`/`daily` 默认 48，`classic` 默认 4） |
| `--restarts N` | `play`、`classic`、`daily` | 牌局卡死时允许重开的次数（0–100，`play`/`daily` 默认 10，`classic` 默认 3） |
| `--hints` | `play`、`daily` | 找不到可靠牌对时，允许在经典、每日经典、金色牌、匹配攻击和闪电牌中使用游戏内提示 |
| `--mc-assist` | `daily` | 可选：读取本地已缓存的每日挑战 `.mc` 牌局数据辅助离线求解（无缓存时自动回退纯视觉） |
| `--image <board.png>` | `eval-mc` | 指定单张待审计截图（需配合 `--date` 与 `--mode`） |
| `--dir <folder>` | `eval-mc` | 批量审计目录下所有 `YYYY-MM-DD-<Mode>.png` 截图 |
| `--month YYYY-MM` | `eval-mc` | 对指定月份的全部 `.mc` 每日挑战运行离线求解基准评测 |
| `--pure-vision-sim` | `eval-mc` | 配合 `--month` 使用，额外运行纯视觉（隐藏底牌）模拟通关率对比 |

## 实机与自动化验证

- **宁静主题（普通牌、关闭自动缩放，未启用 `--hints`）已实机端到端通关全部 6 种模式**（均返回退出码 `0`）：普通经典「卷发」（0 次撤销）、每日经典（72 步清空全部 144 张牌，0 次撤销）、分数攻击（25 步达标 2,700+ 分）、金色牌（57 步）、闪电牌（38–39 步，0 次撤销）和匹配攻击（34 / 34）。
- **每日挑战导航与弹层识别**：已在真实截图上验证日历网格与完成标记（`live-calendar.png`）、未完成/已完成 5 模式卡片（`day1.png`、`day15.png`）、开局确认弹窗「开始游戏」（`mah5-score0.png`）以及结算弹窗「请单击任意位置跳过」→「主页」（`mah5-win.png`、`mah5-menu0.png`、`mah5-after-match.png`），并屏蔽右侧广告区误点击。
- **3D 布局对齐与 `.mc` 离线评测**：`dotnet test -c Release` 共 172 项单元与本地资源集成测试全部通过；实机截图 `eval-mc` 验证 `2026-01-08-DailyClassic.png`（`binoculars`，34/34 槽位对齐，RMS `2.92px`，牌类 `100%`）与 `2026-01-17-DailyClassic.png`（`sand_watch`，17/17 槽位对齐，RMS `2.47px`，牌类 `100%`）；`eval-mc --month 2026-01 --pure-vision-sim` 在 5.5 秒内完成全部 155 局离线基准评测（每日经典/匹配攻击/分数攻击全信息 `100%`，闪电牌 `96.8%`，金色牌 `93.6%`）。
- 水下主题建议关闭「大字牌」（开启大字牌时同花色不同点数共用图标易误配）。其他三个主题（水下、秋、宇宙）及不同 DPI 的整月连跑仍待进一步实机回归。

```powershell
dotnet test -c Release
```

## 从源码运行

安装 .NET 10 SDK 后，在仓库根目录运行下面的命令。

```powershell
dotnet run --project src/MahjongPilot -- --help
```

从源码运行其他命令时，把示例里的 `.\MahjongPilot.exe` 换成 `dotnet run --project src/MahjongPilot --`。回归脚本会调用 Release 构建产物，运行前先执行 `dotnet build -c Release`。
