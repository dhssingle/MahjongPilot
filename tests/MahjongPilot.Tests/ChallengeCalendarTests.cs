using System.Drawing;
using System.Globalization;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;
using Xunit;

namespace MahjongPilot.Tests;

public sealed class ChallengeCalendarTests
{
    [Theory]
    [InlineData(2026, 1, 31)]
    [InlineData(2026, 2, 28)]
    [InlineData(2026, 12, 15)]
    public void ReadsTheOpenMonthAndKeepsFutureDatesUnavailable(int year, int month, int day)
    {
        var today = new DateOnly(year, month, day);
        GameScreen screen = DrawCalendar(today);

        CalendarDay[] days = Assert.IsType<CalendarDay[]>(ChallengeCalendar.ReadDays(screen, today));
        Assert.Equal(DateTime.DaysInMonth(year, month), days.Length);
        Assert.Equal(ChallengeAvailability.Completed, days[0].Availability);
        Assert.Equal(today, days[day - 1].Date);
        Assert.Equal(ChallengeAvailability.Pending, days[day - 1].Availability);
        Assert.All(days[1..(day - 1)], opened => Assert.Equal(ChallengeAvailability.Pending, opened.Availability));
        Assert.All(days[day..], future => Assert.Equal(ChallengeAvailability.Unavailable, future.Availability));
    }

    [Fact]
    public void RefusesACalendarWhoseHeadingIsADifferentMonth()
    {
        GameScreen screen = DrawCalendar(new DateOnly(2026, 12, 15));

        Assert.Null(ChallengeCalendar.ReadDays(screen, new DateOnly(2026, 11, 30)));
    }

    [Fact]
    public void AFinishedTodayShowsTheCompletionBadge()
    {
        var today = new DateOnly(2026, 12, 15);
        GameScreen screen = DrawCalendar(today, todayCompleted: true);

        CalendarDay[] days = Assert.IsType<CalendarDay[]>(ChallengeCalendar.ReadDays(screen, today));
        Assert.Equal(ChallengeAvailability.Completed, days[14].Availability);
        Assert.Equal(ChallengeAvailability.Pending, days[13].Availability);
    }

    [Fact]
    public void ReadsTheMonthFromGridLinesWhenOnlySomeWeekdaysAreRecognized()
    {
        var today = new DateOnly(2026, 12, 15);
        GameScreen screen = DrawGrid(today);

        CalendarDay[] days = Assert.IsType<CalendarDay[]>(ChallengeCalendar.ReadDays(screen, today));
        Assert.Equal(31, days.Length);
        Assert.Equal(ChallengeAvailability.Pending, days[0].Availability);
        Assert.Equal(ChallengeAvailability.Pending, days[13].Availability);
        Assert.Equal(ChallengeAvailability.Completed, days[14].Availability);
        Assert.All(days[15..], future => Assert.Equal(ChallengeAvailability.Unavailable, future.Availability));
    }

    [Fact]
    public void ReadsPendingAndCompletedCardsOnlyForTheSelectedDate()
    {
        var today = new DateOnly(2026, 12, 15);
        var selected = new DateOnly(2026, 12, 1);
        GameScreen screen = DrawCards(selected, today);

        Assert.Null(ChallengeCalendar.ReadCards(screen, selected.AddDays(1), today));
        Assert.Null(ChallengeCalendar.ReadCards(screen, today.AddDays(1), today));
        ChallengeCard[] cards = Assert.IsType<ChallengeCard[]>(ChallengeCalendar.ReadCards(screen, selected, today));
        Assert.Equal(ChallengeCalendar.Modes, cards.Select(card => card.Mode));
        Assert.Equal(ChallengeAvailability.Pending, cards[0].Availability);
        Assert.Equal("中等", cards[0].Difficulty);
        Assert.Equal(ChallengeAvailability.Completed, cards[1].Availability);
        Assert.Equal("简单", cards[1].Difficulty);
        Assert.All(cards[2..], card => Assert.Equal(ChallengeAvailability.Pending, card.Availability));
    }

    [Fact]
    [Trait("Requires", "WindowsOcr")]
    public void ReadsCardsWhenTheSelectedDayIsPaintedButMissingFromFullScreenOcr()
    {
        var today = new DateOnly(2026, 2, 28);
        var selected = new DateOnly(2026, 2, 1);
        using var bitmap = new Bitmap(1400, 1000);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.FromArgb(8, 70, 78));
            graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Microsoft YaHei", 18, FontStyle.Bold);
            graphics.DrawString("二月 1", font, Brushes.White, 90, 148);
        }
        TextWord[][] words =
        [
            [new("每日挑战", new(48, 28, 150, 36))],
            [new("日历", new(700, 160, 56, 28))],
            [new("中等", new(150, 280, 48, 22)), new("经验", new(150, 340, 48, 22)), new("经典", new(160, 500, 70, 30))],
            [new("简单", new(430, 280, 48, 22)), new("经验", new(430, 340, 48, 22)), new("闪电牌", new(430, 500, 90, 30))],
            [new("中等", new(700, 280, 48, 22)), new("经验", new(700, 340, 48, 22)), new("分数攻击", new(690, 500, 110, 30))],
            [new("简单", new(250, 620, 48, 22)), new("经验", new(250, 680, 48, 22)), new("金色牌", new(250, 800, 90, 30))],
            [new("简单", new(560, 620, 48, 22)), new("经验", new(560, 680, 48, 22)), new("匹配攻击", new(540, 800, 120, 30))]
        ];
        var screen = new GameScreen(new PixelImage(bitmap), words, new GameTextReader(), default);

        ChallengeCard[] cards = Assert.IsType<ChallengeCard[]>(ChallengeCalendar.ReadCards(screen, selected, today));
        Assert.Equal(ChallengeCalendar.Modes, cards.Select(card => card.Mode));
        Assert.All(cards, card => Assert.Equal(ChallengeAvailability.Pending, card.Availability));
        Assert.Null(ChallengeCalendar.ReadCards(screen, selected.AddDays(1), today));
    }

    [Fact]
    public void ResultDismissFindsHomeButtonAndClickAnywhereSkip()
    {
        using var bitmap = new Bitmap(1500, 1165);
        var px = new PixelImage(bitmap);

        var homeWin = new GameScreen(px,
        [
            [new("挑战成功！", new(440, 200, 240, 50))],
            [new("主页", new(510, 840, 110, 42))]
        ]);
        Assert.Equal(new Rectangle(510, 840, 110, 42), homeWin.ResultDismiss());

        var skipWin = new GameScreen(px,
        [
            [new("挑战成功！", new(440, 200, 240, 50))],
            [new("请单击任意位置跳过", new(380, 840, 320, 36))]
        ]);
        Assert.NotNull(skipWin.ResultDismiss());
    }

    [Fact]
    public void ResultDismissClosesTheLevelUpDialogAboveTheWinScreen()
    {
        using var bitmap = new Bitmap(1500, 1165);
        var screen = new GameScreen(new PixelImage(bitmap),
        [
            [new("升级！", new(650, 235, 195, 66))],
            [new("您达到了", new(668, 360, 152, 36))],
            [new("确定", new(707, 873, 91, 35))]
        ]);

        Assert.Equal(new Rectangle(707, 873, 91, 35), screen.ResultDismiss());
    }

    [Fact]
    public void StartChallengeFindsExactAndOcrCorruptedStartButton()
    {
        using var bitmap = new Bitmap(1500, 1165);
        var px = new PixelImage(bitmap);

        var exact = new GameScreen(px,
        [
            [new("开始游戏", new(460, 640, 140, 40)), new("取消", new(860, 640, 90, 40))]
        ]);
        Assert.Equal(new Rectangle(460, 640, 140, 40), exact.StartChallenge());

        var ocrTypo = new GameScreen(px,
        [
            [new("开始游咙", new(460, 640, 140, 40)), new("取消", new(860, 640, 90, 40))]
        ]);
        Assert.Equal(new Rectangle(460, 640, 140, 40), ocrTypo.StartChallenge());

        using var buttons = new Bitmap(1000, 800);
        using (var graphics = Graphics.FromImage(buttons))
        {
            graphics.Clear(Color.FromArgb(12, 90, 96));
            graphics.FillRectangle(Brushes.Orange, 340, 430, 150, 54);
            graphics.FillRectangle(Brushes.Teal, 590, 430, 150, 54);
        }
        Assert.NotNull(GameScreen.StartButton(new PixelImage(buttons)));
        var intro = new GameScreen(new PixelImage(buttons), [[new("难度", new(420, 300, 80, 32))]]);
        Assert.NotNull(intro.StartChallenge());
    }

    [Fact]
    public void SummerTileOnBlueBoardDoesNotLookLikeChallengeButtons()
    {
        using var bitmap = new Bitmap(1482, 1151);
        using (var graphics = Graphics.FromImage(bitmap))
        using (var summer = new SolidBrush(Color.FromArgb(212, 164, 56)))
        {
            // 2026-09-16 Score Attack: the two center samples hit 夏 and the blue board.
            graphics.Clear(Color.FromArgb(73, 121, 175));
            graphics.FillRectangle(summer, 532, 678, 59, 76);
        }
        var image = new PixelImage(bitmap);
        Assert.Null(GameScreen.StartButton(image));
        Assert.Null(new GameScreen(image, []).CancelStartChallenge());
    }

    [Fact]
    public void ChallengeButtonsRequireBothFillsAndTolerateWhiteLabels()
    {
        using var bitmap = new Bitmap(1000, 800);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Black);
            graphics.FillRectangle(Brushes.Orange, 270, 480, 200, 56);
            graphics.FillRectangle(Brushes.Teal, 610, 480, 40, 56);
        }
        Assert.Null(GameScreen.StartButton(new PixelImage(bitmap)));
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.FillRectangle(Brushes.Teal, 530, 480, 200, 56);
            graphics.FillRectangle(Brushes.White, 335, 480, 70, 56);
            graphics.FillRectangle(Brushes.White, 610, 480, 40, 56);
        }
        Rectangle? start = GameScreen.StartButton(new PixelImage(bitmap));
        Assert.NotNull(start);
        Assert.True(new Rectangle(270, 480, 200, 56).Contains(GameScreen.Center(start.Value)));
    }

    [Fact]
    public void ConfirmLeaveFindsConfirmButtonWhenCancelIsPresent()
    {
        using var bitmap = new Bitmap(1500, 1165);
        var px = new PixelImage(bitmap);

        var leave = new GameScreen(px,
        [
            [new("离开挑战", new(500, 420, 180, 40))],
            [new("确定", new(460, 640, 90, 40)), new("取消", new(820, 640, 90, 40))]
        ]);
        Assert.Equal(new Rectangle(460, 640, 90, 40), leave.ConfirmLeave());
    }

    [Fact]
    public void ConfirmLeaveUsesTheDialogButtonsWhenTheConfirmLabelWasMissed()
    {
        using var bitmap = new Bitmap(1500, 1165);
        bitmap.SetPixel(510, 733, Color.FromArgb(246, 167, 44));
        bitmap.SetPixel(930, 733, Color.FromArgb(7, 111, 113));
        var screen = new GameScreen(new PixelImage(bitmap),
        [
            [new("此操作将会放弃当前的游戏。", new(510, 515, 355, 35))],
            [new("取消", new(975, 710, 90, 40))]
        ]);

        Assert.True(screen.HasLeavePrompt());
        Rectangle confirm = Assert.IsType<Rectangle>(screen.ConfirmLeave());
        Assert.True(confirm.Contains(600, 725));
    }

    [Fact]
    public void DailyCommandParsesAllUnfinishedDateOutputAndActivationOptions()
    {
        var today = new DateOnly(2026, 12, 15);
        var all = MahjongPilot.Solver.DailyCommand.Parse(
            ["--all-unfinished", "--no-activate", "--timeout-seconds", "60", "--output", @"C:\temp\out", "--theme", "tranquility"], today);
        Assert.True(all.AllUnfinished);
        Assert.Null(all.SingleDate);
        Assert.False(all.Settings.Activate);
        Assert.Equal(60, all.Settings.TimeoutSeconds);
        Assert.Equal(TimeSpan.FromSeconds(60), all.Navigation);
        Assert.Equal(@"C:\temp\out", all.OutputDirectory);
        Assert.Equal(Theme.Tranquility, all.Settings.Theme);
        Assert.Equal(10, all.Settings.Restarts);

        var limited = MahjongPilot.Solver.DailyCommand.Parse(
            ["--date", "2026-12-14", "--restarts", "3"], today);
        Assert.Equal(3, limited.Settings.Restarts);

        var single = MahjongPilot.Solver.DailyCommand.Parse(["--date", "2026-12-14"], today);
        Assert.False(single.AllUnfinished);
        Assert.Equal(new DateOnly(2026, 12, 14), single.SingleDate);
        Assert.True(single.Settings.Activate);

        var dry = MahjongPilot.Solver.DailyCommand.Parse(["--all-unfinished", "--dry-run"], today);
        Assert.True(dry.DryRun);
        Assert.False(dry.Settings.Activate);

        Assert.Throws<ArgumentException>(() => MahjongPilot.Solver.DailyCommand.Parse(["--all-unfinished", "--date", "2026-12-14"], today));
        Assert.Throws<ArgumentException>(() => MahjongPilot.Solver.DailyCommand.Parse(["--date", "2026-12-20"], today));
        Assert.Throws<ArgumentException>(() => MahjongPilot.Solver.DailyCommand.Parse(["--all-unfinished", "--activate", "--no-activate"], today));
    }

    [Fact]
    public void ReadsCardsProportionallyAtCompactWindowResolution()
    {
        var today = new DateOnly(2026, 1, 31);
        var selected = new DateOnly(2026, 1, 1);
        using var bitmap = new Bitmap(960, 746);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.FromArgb(8, 70, 78));
        TextWord[][] words =
        [
            [new("每日挑战", new(135, 39, 110, 28))],
            [new("一月", new(90, 149, 44, 15)), new("1", new(140, 149, 12, 15)), new("日历", new(295, 149, 31, 15))],
            [new("简单", new(55, 196, 30, 16)), new("300", new(112, 223, 28, 16)), new("经", new(141, 222, 14, 16)), new("经典", new(111, 334, 42, 20))],
            [new("中等", new(246, 196, 32, 16)), new("500", new(323, 223, 28, 16)), new("经", new(352, 222, 14, 16)), new("闪电牌", new(311, 333, 62, 20))],
            [new("中等", new(462, 196, 32, 16)), new("500", new(534, 223, 28, 16)), new("经验", new(564, 222, 28, 16)), new("分数攻击", new(513, 334, 82, 20))],
            [new("中等", new(147, 386, 32, 16)), new("500", new(221, 413, 28, 16)), new("经验", new(250, 412, 28, 16)), new("金色牌", new(210, 533, 62, 20))],
            [new("简单", new(356, 385, 32, 16)), new("300", new(430, 413, 28, 16)), new("经验", new(460, 412, 28, 16)), new("匹配攻击", new(409, 534, 82, 20))]
        ];
        var screen = new GameScreen(new PixelImage(bitmap), words);
        ChallengeCard[] cards = Assert.IsType<ChallengeCard[]>(ChallengeCalendar.ReadCards(screen, selected, today));
        Assert.Equal(5, cards.Length);
        Assert.All(cards, c => Assert.Equal(ChallengeAvailability.Pending, c.Availability));
    }

    private static GameScreen DrawCalendar(DateOnly today, bool todayCompleted = false)
    {
        const int width = 1200, height = 980, spacing = 110, tile = 72, pitch = 80;
        int left = 120, headerY = 320, gridTop = headerY + 28;
        using var bitmap = new Bitmap(width, height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(7, 55, 63));
        List<TextWord[]> lines =
        [
            [new("每日挑战", new(48, 28, 150, 36))],
            [new("日历", new(620, 180, 56, 28))],
            [
                new(MonthName(today.Month), new(360, 248, 90, 24)),
                new(today.Year.ToString(CultureInfo.InvariantCulture), new(460, 248, 64, 24))
            ]
        ];
        for (int column = 0; column < 7; column++)
            lines.Add([new(Weekday(column), new(left + spacing * column - 18, headerY, 36, 20))]);

        using var pending = new SolidBrush(Color.FromArgb(2, 107, 115));
        using var completed = new SolidBrush(Color.FromArgb(228, 176, 8));
        using var locked = new SolidBrush(Color.FromArgb(6, 39, 47));
        using var badge = new SolidBrush(Color.FromArgb(20, 90, 210));
        DateOnly first = new(today.Year, today.Month, 1);
        int offset = (int)first.DayOfWeek;
        int days = DateTime.DaysInMonth(today.Year, today.Month);
        int weeks = (offset + days + 6) / 7;
        for (int slot = 0; slot < weeks * 7; slot++)
        {
            int number = slot - offset + 1;
            int column = slot % 7;
            int week = slot / 7;
            int x = left + spacing * column - tile / 2;
            int y = gridTop + pitch * week;
            bool inMonth = number >= 1 && number <= days;
            bool future = number > today.Day;
            bool finished = inMonth && (number == 1 || (todayCompleted && number == today.Day));
            graphics.FillRectangle(!inMonth || future ? locked : finished && number == today.Day ? completed : pending,
                x, y, tile, tile - 4);
            if (!inMonth) continue;
            lines.Add([new(number.ToString(CultureInfo.InvariantCulture), new(x + 4, y + 4, 22, 16))]);
            if (finished && number == today.Day)
                graphics.FillRectangle(badge, x + tile / 2 + 8, y + 16, 22, 22);
            else if (!future)
                lines.Add([new(finished ? "5/5" : "0/5", new(x + 36, y + 40, 28, 16))]);
        }

        return new GameScreen(new PixelImage(bitmap), lines.ToArray());
    }

    private static GameScreen DrawGrid(DateOnly today)
    {
        const int width = 1500, height = 1165;
        int[] edges = [50, 191, 328, 465, 603, 740, 877, 1014, 1032];
        int[] rowTops = [425, 503, 581, 658, 736];
        using var bitmap = new Bitmap(width, height);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(20, 80, 90));
        using var line = new SolidBrush(Color.FromArgb(7, 55, 63));
        using var pending = new SolidBrush(Color.FromArgb(2, 107, 115));
        using var completed = new SolidBrush(Color.FromArgb(228, 176, 8));
        using var locked = new SolidBrush(Color.FromArgb(6, 39, 47));
        using var badge = new SolidBrush(Color.FromArgb(20, 90, 210));
        graphics.FillRectangle(line, 50, 420, 982, 470);
        DateOnly first = new(today.Year, today.Month, 1);
        int offset = (int)first.DayOfWeek;
        for (int week = 0; week < rowTops.Length; week++)
        {
            for (int column = 0; column < 7; column++)
            {
                int number = week * 7 + column - offset + 1;
                bool inMonth = number >= 1 && number <= 31;
                bool future = number > today.Day;
                bool finishedToday = number == today.Day;
                Brush fill = !inMonth || future ? locked : finishedToday ? completed : pending;
                graphics.FillRectangle(fill, edges[column] + 4, rowTops[week], edges[column + 1] - edges[column] - 7, 74);
                if (finishedToday)
                    graphics.FillRectangle(badge, edges[column] + 90, rowTops[week] + 8, 24, 24);
            }
        }

        int[] labelColumns = [0, 4, 5];
        string[] labelNames = ["周日", "周四", "周五"];
        List<TextWord[]> lines =
        [
            [new("每日挑战", new(48, 28, 150, 36))],
            [new("日历", new(620, 180, 56, 28))],
            [new("十二月", new(360, 248, 90, 24)), new("2026", new(460, 248, 64, 24))]
        ];
        for (int index = 0; index < labelColumns.Length; index++)
        {
            int column = labelColumns[index];
            int x = (edges[column] + edges[column + 1]) / 2 - 18;
            lines.Add([new(labelNames[index], new(x, 370, 36, 20))]);
        }
        return new GameScreen(new PixelImage(bitmap), lines.ToArray());
    }

    [Fact]
    public void FindModeCardLocatesThePendingChallengeLabel()
    {
        GameScreen screen = DrawCards(new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 7));
        Assert.Equal(new Rectangle(540, 800, 120, 30), ChallengeCalendar.FindModeCard(screen, GameMode.MatchAttack));
        Assert.Equal(new Rectangle(430, 500, 90, 30), ChallengeCalendar.FindModeCard(screen, GameMode.LightningTiles));
        Assert.Null(ChallengeCalendar.FindModeCard(screen, GameMode.Classic));

        using var partial = new Bitmap(1400, 1000);
        var shortLabel = new GameScreen(new PixelImage(partial),
        [
            [new("每日挑战", new(48, 28, 150, 36))],
            [new("匹", new(640, 710, 36, 28))]
        ]);
        Assert.NotNull(ChallengeCalendar.FindModeCard(shortLabel, GameMode.MatchAttack));
    }

    [Fact]
    public void HasEarnedChallengeRewardAndLoadingStartGuardAndIsWinResult()
    {
        using var bitmap = new Bitmap(1500, 1165);
        var px = new PixelImage(bitmap);

        var earned = new GameScreen(px,
        [
            [new("难度：简单", new(620, 420, 180, 40))],
            [new("奖励：已经挣得", new(620, 480, 240, 40))],
            [new("正在加载", new(620, 620, 180, 40))]
        ]);
        Assert.True(earned.HasEarnedChallengeReward());
        Assert.Null(earned.StartChallenge());

        var unearned = new GameScreen(px,
        [
            [new("难度：简单", new(620, 420, 180, 40))],
            [new("奖励：50经验值", new(620, 480, 240, 40))]
        ]);
        Assert.False(unearned.HasEarnedChallengeReward());
        Assert.NotNull(unearned.StartChallenge());

        var winBadge = new GameScreen(px,
        [
            [new("真棒！你已经赢取了银奖徽章！", new(300, 400, 480, 40))],
            [new("确定", new(510, 840, 110, 42))]
        ]);
        Assert.True(winBadge.IsWinResult());

        var winLevelUp = new GameScreen(px,
        [
            [new("升级！", new(650, 235, 195, 66))],
            [new("您达到了", new(668, 360, 152, 36))],
            [new("确定", new(707, 873, 91, 35))]
        ]);
        Assert.True(winLevelUp.IsWinResult());

        var failure = new GameScreen(px,
        [
            [new("挑战未完成", new(420, 230, 260, 50))],
            [new("再试一次", new(220, 840, 140, 42))],
            [new("主页", new(510, 840, 110, 42))]
        ]);
        Assert.False(failure.IsWinResult());
    }

    [Fact]
    public void FindModeCardStatusDistinguishesCompletedAndPending()
    {
        GameScreen screen = DrawCards(new DateOnly(2026, 12, 7), new DateOnly(2026, 12, 7));
        var pending = ChallengeCalendar.FindModeCardStatus(screen, GameMode.MatchAttack);
        Assert.NotNull(pending);
        Assert.Equal(ChallengeAvailability.Pending, pending!.Value.Availability);

        var completed = ChallengeCalendar.FindModeCardStatus(screen, GameMode.LightningTiles);
        Assert.NotNull(completed);
        Assert.Equal(ChallengeAvailability.Completed, completed!.Value.Availability);
    }

    [Fact]
    public void DailyCommandDefaultsOutputOutsideTempDirectory()
    {
        MahjongPilot.Solver.DailyCommand.Options parsed = MahjongPilot.Solver.DailyCommand.Parse(["--all-unfinished"], new DateOnly(2026, 12, 25));
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            Assert.Contains("MahjongPilot", parsed.OutputDirectory, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(localAppData, parsed.OutputDirectory, StringComparison.OrdinalIgnoreCase);
            Assert.False(parsed.OutputDirectory.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void HasLeavePromptDetectsLeaveChallengeHeadingWithoutAbandonText()
    {
        using var bitmap = new Bitmap(1500, 1165);
        var px = new PixelImage(bitmap);
        var screen = new GameScreen(px,
        [
            [new("离开挑战", new(520, 420, 200, 44))],
            [new("确定", new(460, 640, 90, 40)), new("取消", new(820, 640, 90, 40))]
        ]);
        Assert.True(screen.HasLeavePrompt());
        Assert.Equal(new Rectangle(460, 640, 90, 40), screen.ConfirmLeave());
    }

    private static GameScreen DrawCards(DateOnly selected, DateOnly today)
    {
        using var bitmap = new Bitmap(1400, 1000);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(8, 70, 78));
        graphics.FillRectangle(Brushes.DodgerBlue, 470, 330, 90, 70);
        TextWord[][] words =
        [
            [new("每日挑战", new(48, 28, 150, 36))],
            [new("日历", new(700, 160, 56, 28))],
            [
                new(MonthName(selected.Month), new(80, 160, 90, 28)),
                new(selected.Day.ToString(CultureInfo.InvariantCulture), new(180, 160, 28, 28))
            ],
            [new("中等", new(150, 280, 48, 22)), new("经验", new(150, 340, 48, 22)), new("经典", new(160, 500, 70, 30))],
            [new("简单", new(430, 280, 48, 22)), new("闪电牌", new(430, 500, 90, 30))],
            [new("中等", new(700, 280, 48, 22)), new("经验", new(700, 340, 48, 22)), new("分数攻击", new(690, 500, 110, 30))],
            [new("简单", new(250, 620, 48, 22)), new("经验", new(250, 680, 48, 22)), new("金色牌", new(250, 800, 90, 30))],
            [new("简单", new(560, 620, 48, 22)), new("经验", new(560, 680, 48, 22)), new("匹配攻击", new(540, 800, 120, 30))]
        ];
        _ = today;
        return new GameScreen(new PixelImage(bitmap), words);
    }

    private static string MonthName(int month) => month switch
    {
        1 => "一月",
        2 => "二月",
        11 => "十一月",
        12 => "十二月",
        _ => throw new ArgumentOutOfRangeException(nameof(month))
    };

    private static string Weekday(int column) => column switch
    {
        0 => "周日",
        1 => "周一",
        2 => "周二",
        3 => "周三",
        4 => "周四",
        5 => "周五",
        6 => "周六",
        _ => throw new ArgumentOutOfRangeException(nameof(column))
    };
}
