# MahjongPilot

MahjongPilot 是一个 Windows 命令行工具，可识别 Microsoft Mahjong 的游戏画面，规划消牌顺序，并在每次点击后核对结果。支持自动完成当前牌局、按指定顺序和次数游玩经典牌局、批量完成每日挑战，以及离线识别和求解评测。

## 快速开始

需要 Windows 10 版本 2004 或更新版本（x64）、Microsoft Mahjong 和 Windows OCR 语言组件。解压 GitHub Releases 的 `MahjongPilot-win-x64.zip` 即可使用 Native AOT 版，无需单独安装 .NET 运行时。普通 Release 构建需要 .NET 10 桌面运行时（x64）。从源码运行请参阅[从源码运行](#从源码运行)。

1. 在游戏里选择「宁静」主题，开启「显示可用手牌」，关闭「大字牌」和「自动缩放」。
2. 在包含 `MahjongPilot.exe` 的目录打开 PowerShell，根据下表选择命令。
3. 自动游玩前关闭游戏菜单和提示框。第一次使用时，建议先用 `--dry-run` 检查当前画面，或用 `classic --list` 预览选局顺序。

| 想做什么 | 从哪里开始 | 命令 |
| --- | --- | --- |
| 接着玩已打开的牌局 | 经典或每日挑战的牌桌 | `play` |
| 指定牌型、跨难度连玩或重复游玩 | 经典牌局的「选择牌局」页 | `classic` |
| 完成当月指定日期或全部未完成挑战 | 主菜单、每日挑战卡片页或日历页 | `daily` |
| 保存画面或分析已有截图 | 游戏窗口或本地图片 | `capture` / `recognize` |
| 离线评测每日挑战 | 本地缓存的 `.mc` 数据 | `eval-mc` |

> [!IMPORTANT]
> 自动游玩时请保持游戏在前台，不要操作鼠标或键盘。按 **F8** 暂停，等终端显示 `Paused` 后再使用电脑。切回游戏后再按 **F8** 继续。按 **Esc** 或 **Ctrl+C** 停止。同一时间只能有一个 MahjongPilot 进程控制输入。

## 单局自动游玩（`play`）

打开任意经典牌局或每日挑战牌局。先运行以下命令并切回游戏前台，检查牌面和候选配对。`--dry-run` 不会点击屏幕。

```powershell
.\MahjongPilot.exe play --theme tranquility --style standard --dry-run
```

程序根据游戏图集识别普通牌和闪电牌，花牌和季牌各自按同类互配。宁静主题的标准牌还会检查花瓣颜色和图案，减少把空位露出的草地误认成花牌的情况。

开局时，程序尝试匹配游戏安装包和 `LocalState` 缓存中的 `.puzzle` 布局，利用三维坐标判断遮挡和左右邻接关系。这个过程只读取可见牌面。找不到匹配布局时，程序会改用图像识别和二维布局。

确认识别结果后，去掉 `--dry-run` 开始消牌。程序默认尝试将游戏切到前台，手动切窗时可加 `--no-activate`。

```powershell
.\MahjongPilot.exe play --theme tranquility --style standard
```

实机调试可用 `.\MahjongPilot.exe play --max-moves 1 --backtracks 0` 验证单步消牌。经典牌局确认为死局后，可撤回到有备选配对的一步再继续。加 `--shuffle` 可使用局内洗牌。遇到有匹配但读不出的牌面时，截图和识别结果写到 `%TEMP%\mahjong-sweep\unresolved`。

## 经典牌局（`classic`）

**`classic` 会重开选中的牌局。** 程序从「选择牌局」页切换难度、滚动查找牌型，核对计时归零后开始消牌。每次由游戏重新发牌，牌面可能不同。若要继续当前进度，请用 `play`。

### 按编号顺序通关指定难度的所有牌局

只指定 `--difficulty`，省略 `--layout`，程序就会从第 1 局开始，按选局页面从左到右、从上到下的顺序游玩。加上 **`--strict-order`** 后，只有确认本局胜利才会进入下一局。

| 难度 | 局数 | 首局 → 末局 |
| --- | ---: | --- |
| 简单（`easy`） | 39 | 领结 → 弹弓 |
| 中等（`medium`） | 29 | 扣 → 直 |
| 困难（`hard`） | 25 | 帧 → 三明治 |
| 专家（`expert`） | 18 | 战士 → 浅碟 |

```powershell
# 预览困难的全部 25 局
.\MahjongPilot.exe classic --difficulty 困难 --list

# 在游戏的「选择牌局」页开始，按编号逐局通关
.\MahjongPilot.exe classic --difficulty 困难 --strict-order --output .\hard-run

# 若中途停止且已生成报告，从首个未通关的牌局重新开局
.\MahjongPilot.exe classic --difficulty 困难 --strict-order --output .\hard-run --resume
```

每局默认最多重开 3 次，可用 `--restarts N` 调整。严格顺序下，重试耗尽仍未通关时，程序会保存报告并以退出码 `2` 停止。全部通关后退出码为 `0`。不加 `--strict-order` 时，程序会记录失败并继续下一局。

### 按顺序跨难度游玩

`--layout` 接受中文牌型名和英文标识。名称唯一时，程序自动选择难度。多个牌型按输入顺序游玩，重复项会保留。

```powershell
# 先预览顺序，无需打开游戏
.\MahjongPilot.exe classic --layout 蝴蝶 海龟 鳐鱼 龙 --list

# 依次游玩中等、简单、专家、专家四局，保存报告和截图
.\MahjongPilot.exe classic --layout 蝴蝶 海龟 鳐鱼 龙 --output .\classic-run
```

牌型之间可以用空格、英文逗号或中文逗号分隔，也可以多次写 `--layout`。名称中有空格时请加引号，例如 `--layout "资本 X" 龙`。程序会在操作游戏前检查整份列表。

### 指定游玩次数

| 写法 | 执行顺序 | 总局数 |
| --- | --- | ---: |
| `--layout 龙 --repeat 3` | 龙 → 龙 → 龙 | 3 |
| `--layout 龙 海龟 --repeat 2` | 龙 → 海龟 → 龙 → 海龟 | 4 |
| `--layout 龙:2 海龟:2` | 龙 → 龙 → 海龟 → 海龟 | 4 |
| `--layout 龙:2 海龟 --repeat 2` | 龙 → 龙 → 海龟 → 龙 → 龙 → 海龟 | 6 |

`:N` 表示该牌型连续玩 N 局，可加在中文名、英文标识或编号后。`--repeat N` 表示整份列表共玩 N 轮，含首轮，默认 1 轮。次数须为正整数，展开后一次运行最多 10,000 局。

```powershell
# 只玩「龙」，共 10 局
.\MahjongPilot.exe classic --layout 龙 --repeat 10

# 每轮先玩两局蝴蝶，再玩一局海龟。预览三轮共九局的顺序
.\MahjongPilot.exe classic --layout 蝴蝶:2 海龟 --repeat 3 --list
```

### 查找牌型和处理重名

用 `classic --list` 查看全部 111 个牌型，每行依次显示难度、编号、英文标识和中文名。`--difficulty` 支持中英文难度名，`--expert` 是 `--difficulty expert` 的简写。

```powershell
# 查看简单难度的牌型
.\MahjongPilot.exe classic --difficulty 简单 --list

# 按编号依次玩专家的「金字塔」「龙」「战士」
.\MahjongPilot.exe classic --expert --layout 10 5 1
```

每个难度都从 1 开始编号。按编号选局时需指定难度，该难度适用于整份列表。特殊名称 `101` 对应简单第 16 局，直接写 `--layout 101` 即可。

以下中文名有重名，直接使用表中的英文标识即可区分。遇到重名时程序也会列出候选项。

| 中文名 | 牌型一 | 牌型二 |
| --- | --- | --- |
| 领结 | 简单 01 · `bowtie` | 中等 13 · `bow` |
| 连接 | 简单 04 · `linked` | 专家 17 · `connections` |
| 波浪 | 困难 16 · `waves` | 专家 12 · `wave` |
| 螺旋 | 简单 31 · `helix` | 简单 38 · `spirals` |

### 保存进度和断点续跑

`--output` 指定报告和截图目录。省略时，程序会在 `%TEMP%\mahjong-sweep` 下新建带时间戳的 `classic-*` 目录。每局结束后更新 `classic-report.json`，只有识别到胜利结算才记为通关。

```powershell
# 首次运行，四个牌型共玩两轮
.\MahjongPilot.exe classic --layout 蝴蝶 海龟 鳐鱼 龙 --repeat 2 --output .\two-rounds

# 中断后，保留原来的列表、次数和目录，加上 --resume
.\MahjongPilot.exe classic --layout 蝴蝶 海龟 鳐鱼 龙 --repeat 2 --output .\two-rounds --resume
```

`--resume` 需要目录中已有报告。程序按难度、编号、牌型名和出现次数（`Occurrence`）核对记录，只跳过已通关的那一次。例如第一轮「龙」已通关，第二轮「龙」仍会执行。旧报告缺少 `Difficulty` 时按专家难度读取，缺少 `Occurrence` 时按第一次读取。要从头开始，请使用新的输出目录。

`classic` 默认允许局内提示和洗牌。`--backtracks` 控制每盘撤销重选的次数（默认 4），`--restarts` 控制单局失败后额外重开的次数（默认 3）。指定牌型或重复游玩时也可以用 `--strict-order` 防止跳过未通关的牌局。

## 连续清空每日挑战（`daily`）

从主菜单、每日挑战卡片页或日历页启动。程序检查当月已开放的日期，跳过已完成和未开放的挑战，逐日游玩经典、闪电牌、分数攻击、金色牌和匹配攻击。

默认报告为 `%LOCALAPPDATA%\MahjongPilot\daily\daily-report.json`，同目录下的 `daily-YYYY-MM.log` 记录运行过程。无法取得本地应用数据目录时，程序改用 `%TEMP%\mahjong-sweep`。出错时会尝试保存 `stop.png`。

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
| `--help`、`-h` | 主程序、`classic`、`daily`、`eval-mc` | 显示帮助信息 |
| `--difficulty` / `--expert` | `classic` | 指定难度，`--expert` 是专家难度的简写 |
| `--strict-order` | `classic` | 确认通关后才进入下一局，重试耗尽后保存报告并停止 |
| `--layout` | `classic` | 按顺序游玩一个或多个牌型，中文名或英文标识可自动选择难度，按编号需指定难度 |
| `--repeat N` | `classic` | 整份列表共玩 N 轮（含首轮，默认 1）。单个牌型可用 `--layout 龙:3` 连玩 3 次 |
| `--list` | `classic` | 列出牌型或预览指定的游玩顺序，不操作游戏 |
| `--resume` | `classic` | 配合 `--output` 跳过列表中已通关的各局 |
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
| `--hints` | `play`、`daily` | 找不到可靠牌对时，允许在支持的模式中使用游戏内提示。`classic` 默认启用 |
| `--shuffle` | `play` | 经典牌局陷入死局时允许使用局内洗牌。`classic` 默认启用 |
| `--second-chance` | `play`、`classic` | 允许接受游戏提供的奖励洗牌机会 |
| `--mc-assist` | `daily` | 可选：读取本地已缓存的每日挑战 `.mc` 牌局数据辅助离线求解（无缓存时自动回退纯视觉） |
| `--image <board.png>` | `eval-mc` | 指定单张待审计截图（需配合 `--date` 与 `--mode`） |
| `--dir <folder>` | `eval-mc` | 批量审计目录下所有 `YYYY-MM-DD-<Mode>.png` 截图 |
| `--month YYYY-MM` | `eval-mc` | 对指定月份的全部 `.mc` 每日挑战运行离线求解基准评测 |
| `--pure-vision-sim` | `eval-mc` | 配合 `--month` 使用，额外运行纯视觉（隐藏底牌）模拟通关率对比 |

## 实机与自动化验证

### 经典牌局跨难度连跑

2026-12-31 在同一台电脑上使用宁静主题、标准牌并关闭自动缩放，按「蝴蝶 → 海龟 → 鳐鱼 → 龙」的顺序测试。花牌识别优化前后各跑一轮，两轮均按顺序通关 4 局，退出码均为 `0`。已用开局截图核对布局，并核对每局的胜利截图。

| 指标 | 优化前 | 优化后 |
| --- | ---: | ---: |
| 整轮耗时（含选局和重试） | 15 分 43 秒 | 11 分 53 秒 |
| 四局开局截图到胜利截图的用时合计 | 14 分 31 秒 | 11 分 13 秒 |
| 花牌相关的无效配对 | 136 次 | 2 次 |
| 全部无效配对 | 137 次 | 7 次 |

整轮用时缩短了 3 分 50 秒（24.4%）。无效配对按日志中的 `Skipped unchanged pair` 计数，其中含「花」的记录计入花牌项。两轮随机发牌不同，优化前「龙」有一次重开超时，优化后「龙」撤销了 5 对。数据仅反映这两轮实测，多轮重复游玩的顺序和续跑行为另有自动化测试覆盖。

### 其他实机和离线验证

- **六种模式**在宁静主题、普通牌、关闭自动缩放且未启用 `--hints` 的单局测试中均已通关。经典「卷发」和每日经典均为 0 次撤销，每日经典 72 步清空 144 张牌。分数攻击 25 步获得至少 2,700 分，金色牌 57 步，闪电牌 38–39 步，匹配攻击完成 34 对。
- **每日挑战**已通过真实截图检查日历完成标记、五种模式的卡片状态、开局和结算弹窗，以及右侧广告区的误点击防护。水下主题建议关闭「大字牌」。水下、秋、宇宙主题和不同 DPI 下的整月连跑仍待验证。
- **布局对齐**使用 `eval-mc` 检查两张每日经典截图。2026-01-08（`binoculars`）对齐 34/34 个槽位，RMS 误差 2.92 px。2026-01-17（`sand_watch`）对齐 17/17 个槽位，RMS 误差 2.47 px。两张截图的牌类识别准确率均为 100%。
- **离线求解**使用 `eval-mc --month 2026-01 --pure-vision-sim`，在 5.5 秒内评测 155 局。全信息求解时，每日经典、匹配攻击和分数攻击的通关率均为 100%，闪电牌为 96.8%，金色牌为 93.6%。

### 运行测试

测试覆盖牌面识别、四个难度的编号顺序、未通关时停止以及从报告续跑。部分用例依赖本机安装的游戏资源、缓存或历史截图。

```powershell
dotnet test -c Release
```

## 从源码运行

安装 .NET 10 SDK 后，在仓库根目录运行下面的命令。

```powershell
dotnet run --project src/MahjongPilot -- --help
```

从源码运行其他命令时，把示例里的 `.\MahjongPilot.exe` 换成 `dotnet run --project src/MahjongPilot --`。回归脚本会调用 Release 构建产物，运行前先执行 `dotnet build -c Release`。

## 发布 Windows x64 Native AOT 版

[发布工作流](.github/workflows/release.yml) 先运行 Release 测试，再编译原生可执行文件，并解压检查帮助命令和经典牌局预览。GitHub 托管机可能缺少中文 OCR 和微软雅黑字体，工作流会排除标记为 `Requires=WindowsOcr` 的测试。本地完整测试仍包含这些用例。

ZIP 包含 `MahjongPilot.exe`、`README.md` 和 `LICENSE`。同名 `.sha256` 文件用于校验下载内容。

- **试打包**　在 GitHub 的 Actions 页面选择 **Native AOT release → Run workflow**，运行完成后从 Artifacts 下载。手动运行不会创建 Release。
- **正式发布**　将工作流和待发布的代码提交并推送到 GitHub，在目标提交上创建并推送版本标签。以下命令以尚未使用的 `v1.0.0` 为例，可按需更换版本号。

```powershell
git tag v1.0.0
git push origin v1.0.0
```

推送以 `v` 和数字开头的标签会触发发布。工作流校验 ZIP 后创建对应的 GitHub Release，自动生成发布说明并上传 ZIP 和校验文件。只有发布任务使用 `contents: write` 权限。

### 本地打包

在 Windows x64 上安装 PowerShell 7、最新补丁版 .NET 10 SDK，以及 Visual Studio 2022 或更新版本的「使用 C++ 的桌面开发」工作负载和 Windows SDK。在仓库根目录执行以下命令，产物位于 `artifacts/release/`。

```powershell
dotnet test MahjongPilot.slnx -c Release --artifacts-path artifacts/tests
pwsh -File .\scripts\Publish-NativeAot.ps1
```
