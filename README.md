# MahjongPilot

MahjongPilot 是一个 Windows 命令行工具，用于在 Microsoft Mahjong 中自动识别牌局、规划并核对消牌，支持单局求解、连续游玩 18 个经典专家牌型和整月每日挑战。运行环境为 Windows 10 版本 2004 或更新版本、.NET 10 x64、Microsoft Mahjong 和 Windows OCR 语言组件。

## 准备设置

在游戏里选择「宁静」主题，并在游戏选项中开启「显示可用手牌」，关闭「大字牌」和「自动缩放」。关闭菜单和提示框。

> [!IMPORTANT]
> 自动游玩期间请保持游戏在前台，不要操作鼠标或键盘。需要临时使用电脑时，按 **`F8`** 暂停，等到终端提示 `Paused` 后再操作；用完切回游戏画面再按 **`F8`** 继续。按 **`Esc`** 或 `Ctrl+C` 可随时停止。同一时间只允许一个 `MahjongPilot` 进程控制输入。

## 单局自动游玩（`play`）

在包含 `MahjongPilot.exe` 的目录打开 PowerShell。先打开任意经典牌局或每日挑战牌局，再用 `--dry-run` 只读核对识别结果（零点击）：

```powershell
.\MahjongPilot.exe play --theme tranquility --style standard --dry-run
```

普通牌会对照已安装游戏的牌面图集读出具体牌名，例如「四筒」「七萬」「西」。同名的普通牌可以直接配对，不同名的普通牌不会配在一起。花牌和季牌仍按同类互配。

确认识别结果无误后去掉 `--dry-run` 开始自动消牌（默认自动尝试将游戏窗口切到前台；如需手动切窗可加 `--no-activate`）：

```powershell
.\MahjongPilot.exe play --theme tranquility --style standard
```

实机调试可用 `.\MahjongPilot.exe play --max-moves 1 --backtracks 0` 验证单步消牌。经典牌局确认为死局后，可撤回到有备选配对的一步再继续。加 `--shuffle` 可使用局内洗牌。遇到有匹配但读不出的牌面时，截图和识别结果写到 `%TEMP%\mahjong-sweep\unresolved`。

## 连续游玩经典专家牌型（`classic`）

从经典牌局选择页启动。程序选择专家难度，并在每个牌型开始时重开牌局，核对计时归零后再消牌。单轮按顺序尝试全部 18 个牌型，死局时可撤销重选或使用游戏内洗牌。只有识别到胜利结算才记为通关。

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

批处理会在每局结算后更新报告，并按日期和模式保存失败截图。中途因切窗或超时停止时，回到日历重新运行即可从剩余未完成项继续。分月验收可用 `--output` 为每个月指定独立目录。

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

## 参数速查

用 `.\MahjongPilot.exe --help` 查看全部命令，直接运行 `.\MahjongPilot.exe` 也会显示帮助。`daily` 可以单独查看参数，例如 `.\MahjongPilot.exe daily --help`。

| 参数 | 适用命令 | 作用 |
| --- | --- | --- |
| `--help`、`-h` | 全部 | 显示帮助信息 |
| `--all-unfinished` | `daily` | 扫描并完成当月全部已开放、尚未完成的每日挑战（与 `--date` 二选一） |
| `--date YYYY-MM-DD` | `daily` | 仅完成当月指定已开放日期的未完成挑战（与 `--all-unfinished` 二选一） |
| `--dry-run` | `play`、`daily` | 只读检查当前画面与识别结果，零点击 |
| `--activate` / `--no-activate` | `play`、`daily` | 是否自动唤醒/切到 Microsoft Mahjong 前台窗口（非 `--dry-run` 默认启用 `--activate`） |
| `--timeout-seconds N` | `play`、`daily` | 前台等待与页面切换超时上限（1–300 秒） |
| `--output DIR` | `daily` | 指定 `daily-report.json` 与异常截图 `stop.png` 的输出目录 |
| `--theme` | `play`、`daily`、`recognize` | `auto`（默认）、`tranquility`（宁静）、`underwater`（水下）、`autumn-glade`（秋）、`cosmos`（宇宙） |
| `--style` | `play`、`daily`、`recognize` | `standard`（默认）、`auto`、`large`（识别左上角数字并单独核对花色） |
| `--mode` | `play`、`recognize` | `auto`（默认）、`classic`、`daily-classic`、`golden-tiles`、`lightning-tiles`、`match-attack`、`score-attack` |
| `--max-moves N` | `play`、`daily` | 单局最多执行的已验证消牌步数（1–1000，默认 450） |
| `--backtracks N` | `play`、`daily` | 单局允许尝试的自动撤销次数（0–100，默认 48） |
| `--restarts N` | `play`、`daily` | 牌局卡死时允许按已记录牌面重开同一挑战的次数（0–100，默认 10） |
| `--hints` | `play`、`daily` | 找不到可靠牌对时，允许在经典、每日经典、金色牌、匹配攻击和闪电牌中使用游戏内提示 |

## 实机与自动化验证

- **宁静主题（普通牌、关闭自动缩放，未启用 `--hints`）已实机端到端通关全部 6 种模式**（均返回退出码 `0`）：普通经典「卷发」（0 次撤销）、每日经典（72 步清空全部 144 张牌，0 次撤销）、分数攻击（25 步达标 2,700+ 分）、金色牌（57 步）、闪电牌（38–39 步，0 次撤销）和匹配攻击（34 / 34）。
- **每日挑战导航与弹层识别**：已在真实截图上验证日历网格与完成标记（`live-calendar.png`）、未完成/已完成 5 模式卡片（`day1.png`、`day15.png`）、开局确认弹窗「开始游戏」（`mah5-score0.png`）以及结算弹窗「请单击任意位置跳过」→「主页」（`mah5-win.png`、`mah5-menu0.png`、`mah5-after-match.png`），并屏蔽右侧广告区误点击。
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
