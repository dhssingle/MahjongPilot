using System.Drawing;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;
using Xunit;

namespace MahjongPilot.Tests;

public sealed class GameTests
{
    [Theory]
    [InlineData("找到并匹配 4 对金色", (int)GameMode.GoldenTiles)]
    [InlineData("匹配闪电牌", (int)GameMode.LightningTiles)]
    [InlineData("Clear the board", (int)GameMode.DailyClassic)]
    [InlineData("Find 20 matches", (int)GameMode.MatchAttack)]
    [InlineData("Score 4500 points", (int)GameMode.ScoreAttack)]
    public void SeparatesDailyObjectives(string objective, int expected)
        => Assert.Equal((GameMode)expected, HudReader.InferDaily(objective));

    [Fact]
    public void ClassicProgressRequiresExactlyTwoTilesRemoved()
    {
        var before = new Hud(GameMode.Classic, 14, 4, null, null, null, Rectangle.Empty, 0);
        Assert.True(GamePlayer.Accepted(before, before with { Remaining = 12 }));
        Assert.False(GamePlayer.Accepted(before, before with { Remaining = 10 }));
        Assert.False(GamePlayer.Accepted(before, before with { Remaining = 14, Matches = 5 }));
    }

    [Fact]
    public void FailedDailyResultOpensTheSameChallengeUsingRetry()
    {
        using var bitmap = new Bitmap(1482, 1151);
        var image = new PixelImage(bitmap);
        var failure = new TextWord("挑战未完成！", new Rectangle(405, 195, 310, 55));
        var retry = new TextWord("再试一次", new Rectangle(290, 839, 139, 35));
        var home = new TextWord("主页", new Rectangle(710, 840, 70, 35));
        Assert.Equal(retry.Bounds, new GameScreen(image, [[failure], [retry, home]]).RetryChallenge());
        Assert.Null(new GameScreen(image, [[failure with { Text = "挑战完成！" }], [retry, home]]).RetryChallenge());
    }

    [Fact]
    public void TranquilityNineBambooRequiresOchreInAllThreeRows()
    {
        using var bitmap = new Bitmap(57, 78);
        using var graphics = Graphics.FromImage(bitmap);
        using var green = new SolidBrush(Color.FromArgb(69, 135, 40));
        using var ochre = new SolidBrush(Color.FromArgb(155, 119, 47));
        graphics.Clear(Color.WhiteSmoke);
        for (int y = 9; y <= 51; y += 21)
        {
            graphics.FillRectangle(green, 11, y, 10, 16);
            graphics.FillRectangle(green, 34, y, 10, 16);
        }
        var bounds = new Rectangle(0, 0, 57, 78);
        Assert.False(TileReader.HasNineBambooColors(new PixelImage(bitmap), bounds));
        graphics.FillRectangle(ochre, 23, 30, 8, 16);
        Assert.False(TileReader.HasNineBambooColors(new PixelImage(bitmap), bounds));
        graphics.FillRectangle(ochre, 23, 9, 8, 16);
        graphics.FillRectangle(ochre, 23, 51, 8, 16);
        Assert.True(TileReader.HasNineBambooColors(new PixelImage(bitmap), bounds));
    }

    [Fact]
    public void ACharacterRankWithTallBlueInkCannotBeOneWan()
    {
        using var bitmap = new Bitmap(58, 79);
        using var graphics = Graphics.FromImage(bitmap);
        using var ink = new SolidBrush(Color.FromArgb(25, 35, 104));
        graphics.Clear(Color.WhiteSmoke);
        graphics.FillRectangle(ink, 13, 16, 32, 4);
        var bounds = new Rectangle(0, 0, 58, 79);
        Assert.False(TileReader.HasTallWanRank(new PixelImage(bitmap), bounds));
        graphics.FillRectangle(ink, 26, 9, 4, 7);
        graphics.FillRectangle(ink, 15, 23, 4, 9);
        graphics.FillRectangle(ink, 39, 23, 4, 9);
        Assert.True(TileReader.HasTallWanRank(new PixelImage(bitmap), bounds));
    }

    [Fact]
    public void ClassicUndoPrefersAChangedPartnerAndDoesNotRepeatTheOldPair()
    {
        var hud = new Hud(GameMode.Classic, 12, 2, null, null, null, Rectangle.Empty, 0);
        Face a = MakeFace(20, FaceKind.Regular, true, []);
        Face b = MakeFace(80, FaceKind.Regular, true, []);
        Face c = MakeFace(140, FaceKind.Regular, true, []);
        Face d = MakeFace(200, FaceKind.Regular, true, []);
        Face e = MakeFace(260, FaceKind.Regular, true, []);
        var previous = new Move(a, b, .04, false, 3);
        var alternate = new Move(a, c, .04, false, 1);
        var independent = new Move(d, e, .04, false, 4);
        var choice = new GamePlayer.Branch(hud, [independent, previous, alternate], 40) { Before = ([], []) };
        choice.RecordAttempt(previous);
        var recent = new GamePlayer.Branch(hud, [independent], 40) { Before = ([], []) };
        recent.RecordAttempt(independent);
        var dead = new GamePlayer.Branch(hud, [], 40);

        Assert.Equal(2, GamePlayer.ClassicUndoDepth([dead, recent, choice]));
        choice.PreferAlternative();
        Assert.Same(alternate, choice.Next());
        choice.RecordAttempt(alternate);
        Assert.Same(independent, choice.Next());
    }

    [Fact]
    public void ReopenedDailyDealKeepsTheOnlyPairAndPrefersAChangedPartnerWhenAvailable()
    {
        var memory = new DeadEndMemory();
        Face a = MakeFace(20, FaceKind.Regular, true, []);
        Face b = MakeFace(80, FaceKind.Regular, true, []);
        Face c = MakeFace(140, FaceKind.Regular, true, []);
        Face d = MakeFace(200, FaceKind.Regular, true, []);
        Face e = MakeFace(260, FaceKind.Regular, true, []);
        var failed = new Move(a, b, .04, false, 99);
        var replacement = new Move(a, c, .04, false, 1);
        var independent = new Move(d, e, .04, false, 4);
        Assert.True(memory.RecordFailedChoice(failed));
        Assert.False(memory.RecordFailedChoice(failed));
        Assert.Same(failed, Assert.Single(memory.OrderAfterReopening([failed])));
        Assert.Equal([replacement, independent, failed], memory.OrderAfterReopening([failed, independent, replacement]));
    }

    [Fact]
    public void ClassicReshuffleDistinguishesASecondChanceFromTheSpendConfirmation()
    {
        using var bitmap = new Bitmap(1482, 1151);
        var image = new PixelImage(bitmap);
        var yes = new TextWord("是", new Rectangle(562, 640, 45, 35));
        var normal = new GameScreen(image, [[new TextWord("重新洗牌", new Rectangle(270, 483, 200, 45))], [yes]]);
        var bonus = new GameScreen(image, [[new TextWord("第二次机会", new Rectangle(270, 483, 200, 45))],
            [new TextWord("重新洗牌的机会", new Rectangle(450, 548, 200, 35))], [yes]]);

        Assert.Equal(yes.Bounds, ClassicScreen.ShuffleConfirm(normal));
        Assert.True(ClassicScreen.IsSecondChance(bonus));
        Assert.Null(ClassicScreen.ShuffleConfirm(bonus));
        Assert.Equal(yes.Bounds, ClassicScreen.DialogButton(bonus, accept: true));
    }

    [Fact]
    public void ClassicRestartCanReadTheSidebarWhenBoardOcrCrowdsOutTheLabel()
    {
        using var bitmap = new Bitmap(1482, 1151);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.ForestGreen);
        graphics.FillRectangle(Brushes.Black, 0, 122, 450, 1029);
        Assert.Null(ClassicScreen.Restart(new GameScreen(new PixelImage(bitmap), [])));
        graphics.FillRectangle(Brushes.White, 31, 207, 8, 33);
        graphics.FillRectangle(Brushes.White, 20, 219, 33, 8);

        var button = ClassicScreen.Restart(new GameScreen(new PixelImage(bitmap), []));
        Assert.NotNull(button);
        Assert.True(button.Value.Contains(137, 225));
    }

    [Theory]
    [InlineData("0", "00", true)]
    [InlineData("1", "00", false)]
    public void ClassicFreshClockHandlesSplitDigits(string minutes, string seconds, bool fresh)
    {
        using var bitmap = new Bitmap(1482, 1151);
        var screen = new GameScreen(new PixelImage(bitmap), [[
            new TextWord("时间", new Rectangle(727, 64, 76, 34)),
            new TextWord(minutes, new Rectangle(818, 64, 22, 34)),
            new TextWord("：", new Rectangle(842, 64, 11, 34)),
            new TextWord(seconds, new Rectangle(856, 64, 48, 34))]]);
        Assert.Equal(fresh, ClassicScreen.HasFreshClock(screen));
    }

    [Fact]
    public void GoldenProgressCanAdvanceWithoutTheScoreBeingRead()
    {
        var before = new Hud(GameMode.GoldenTiles, null, null, null, 1, 4, Rectangle.Empty, 0);
        Assert.True(GamePlayer.Accepted(before, before with { Progress = 2 }));
        Assert.False((before with { Progress = 3 }).ReachedGoal);
        Assert.True((before with { Progress = 4 }).ReachedGoal);
    }

    [Fact]
    public void PlansOnlyAnAvailablePairAndPrioritizesGold()
    {
        var red = new float[22 * 28 * 3];
        var green = new float[red.Length];
        for (int i = 15; i < 300; i += 3)
        {
            red[i] = -150;
            green[i + 1] = -150;
        }

        Face first = MakeFace(10, FaceKind.Regular, true, red);
        Face blocked = MakeFace(60, FaceKind.Regular, false, red);
        Face second = MakeFace(100, FaceKind.Regular, true, red);
        Face different = MakeFace(150, FaceKind.Regular, true, green);
        Face goldA = MakeFace(220, FaceKind.Gold, true, red);
        Face goldB = MakeFace(280, FaceKind.Gold, true, green);
        var view = new BoardView(Theme.Tranquility, [first, blocked, second, different, goldA, goldB], 40);
        Move[] moves = MovePlanner.Find(view, GameMode.GoldenTiles, default);
        Assert.Collection(moves,
            gold => Assert.True(gold.Special),
            normal => Assert.Equal((first.Center, second.Center), (normal.A, normal.B)));
    }

    [Fact]
    public void ReadsGroupedNumbersInScoreTargets()
    {
        Assert.Equal(((int?)3730, (int?)10000), HudReader.ReadProgress("3，730 / 10,000"));
        Assert.Equal(((int?)658, (int?)3100), HudReader.ReadProgress("658 / 3.100"));
        Assert.Equal(((int?)658, (int?)3100), HudReader.ReadProgress("658 / 3, 100"));
        Assert.Equal(((int?)514, (int?)4000), HudReader.ReadProgress("514 / 4 000"));
    }

    [Fact]
    public void LightningRequiresMatchingCountersAndUsesTheMostUrgentPairFirst()
    {
        var pattern = new float[22 * 28 * 3];
        var urgent = new LightningCounter(210, 3);
        var later = new LightningCounter(130, 12);
        Face[] faces =
        [
            MakeFace(20, FaceKind.Lightning, true, pattern) with { Lightning = later },
            MakeFace(70, FaceKind.Lightning, true, pattern) with { Lightning = urgent },
            MakeFace(120, FaceKind.Lightning, true, pattern) with { Lightning = later },
            MakeFace(220, FaceKind.Lightning, true, pattern) with { Lightning = urgent }
        ];
        Move[] moves = MovePlanner.Find(new BoardView(Theme.Tranquility, faces, 40), GameMode.LightningTiles, default);
        Assert.Collection(moves,
            first => Assert.Equal((faces[1].Center, faces[3].Center), (first.A, first.B)),
            second => Assert.Equal((faces[0].Center, faces[2].Center), (second.A, second.B)));
    }

    [Fact]
    public void IgnoresTilesInUndoHistoryAndLeavesTheBoardEdgePlayable()
    {
        var board = new Rectangle(0, 195, 1500, 808);
        Assert.True(BoardReader.InControlArea(new Rectangle(1294, 854, 66, 89), board));
        Assert.True(BoardReader.InControlArea(new Rectangle(1367, 854, 66, 89), board));
        Assert.False(BoardReader.InControlArea(new Rectangle(1110, 855, 66, 89), board));
        Assert.False(BoardReader.InControlArea(new Rectangle(1294, 510, 66, 89), board));
    }

    [Fact]
    public void SeasonTileUnderTheGreenUndoFrameIsNotABoardTile()
    {
        using var bmp = new Bitmap(1000, 700);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(24, 42, 78));
            using var frame = new SolidBrush(Color.FromArgb(78, 138, 48));
            g.FillRectangle(frame, 780, 500, 200, 18);
            using var tile = new SolidBrush(Color.FromArgb(232, 150, 48));
            g.FillRectangle(tile, 820, 520, 62, 84);
            g.FillRectangle(Brushes.WhiteSmoke, 200, 520, 62, 84);
            g.FillRectangle(frame, 820, 200, 62, 84);
        }

        var image = new PixelImage(bmp);
        var board = new Rectangle(0, 80, 1000, 600);
        Assert.True(BoardReader.SitsOnUndoTray(image, new Rectangle(820, 520, 62, 84), board));
        Assert.False(BoardReader.SitsOnUndoTray(image, new Rectangle(200, 520, 62, 84), board));
        Assert.False(BoardReader.SitsOnUndoTray(image, new Rectangle(820, 200, 62, 84), board));
    }

    [Fact]
    public void ReadsASolidCountdownWithoutTreatingTheColoredBadgeAsInk()
    {
        using var image = new Bitmap(82, 45);
        using var graphics = Graphics.FromImage(image);
        using var font = new Font("Segoe UI", 30, FontStyle.Bold, GraphicsUnit.Pixel);
        graphics.Clear(Color.DarkSeaGreen);
        graphics.DrawString("45", font, Brushes.White, 8, 3);
        Assert.Equal(45, CounterDigits.Read(new PixelImage(image), new Rectangle(0, 0, 82, 45)));
    }

    [Fact]
    public void RequiresTwoDistinctHighlightsBeforeUsingAGameHint()
    {
        using var initial = new Bitmap(500, 360);
        using var highlighted = new Bitmap(500, 360);
        using (var graphics = Graphics.FromImage(initial)) graphics.Clear(Color.LightBlue);
        using var cue = Graphics.FromImage(highlighted);
        cue.Clear(Color.LightBlue);
        cue.FillRectangle(Brushes.LightGoldenrodYellow, 100, 70, 47, 62);
        Rectangle board = new(0, 40, 500, 310);
        Assert.Empty(HintReader.Find(new PixelImage(initial), new PixelImage(highlighted), board, 50));
        cue.FillRectangle(Brushes.LightGoldenrodYellow, 280, 190, 47, 62);
        Rectangle[] hits = HintReader.Find(new PixelImage(initial), new PixelImage(highlighted), board, 50);
        Assert.Equal(2, hits.Length);
        Assert.True(hits[0].Contains(122, 101));
        Assert.True(hits[1].Contains(302, 220));
    }

    [Theory]
    [InlineData(0, 64)]
    [InlineData(48, 0)]
    public void FindsBothHintedTilesWhenTheirHighlightsTouch(int dx, int dy)
    {
        using var initial = new Bitmap(500, 360);
        using var highlighted = new Bitmap(500, 360);
        using (var graphics = Graphics.FromImage(initial)) graphics.Clear(Color.LightBlue);
        using var cue = Graphics.FromImage(highlighted);
        cue.Clear(Color.LightBlue);
        cue.FillRectangle(Brushes.LightGoldenrodYellow, 160, 85, 48, 64);
        cue.FillRectangle(Brushes.LightGoldenrodYellow, 160 + dx, 85 + dy, 48, 64);

        Rectangle[] hits = HintReader.Find(new PixelImage(initial), new PixelImage(highlighted),
            new Rectangle(0, 40, 500, 310), 50);

        Assert.Equal(2, hits.Length);
        Assert.True(hits[0].Contains(184, 117));
        Assert.True(hits[1].Contains(184 + dx, 117 + dy));
    }

    [Fact]
    public void FindsHintedSeasonTilesWhenTheGlowMakesThemPaler()
    {
        using var initial = new Bitmap(500, 360);
        using var highlighted = new Bitmap(500, 360);
        var first = new Rectangle(150, 85, 48, 64);
        var second = new Rectangle(275, 185, 48, 64);
        using (var graphics = Graphics.FromImage(initial))
        using (var season = new SolidBrush(Color.FromArgb(243, 200, 49)))
        {
            graphics.Clear(Color.LightBlue);
            graphics.FillRectangle(season, first);
            graphics.FillRectangle(season, second);
        }
        using (var graphics = Graphics.FromImage(highlighted))
        using (var glow = new SolidBrush(Color.FromArgb(243, 225, 108)))
        {
            graphics.Clear(Color.LightBlue);
            graphics.FillRectangle(glow, first);
            graphics.FillRectangle(glow, second);
        }

        Rectangle[] hits = HintReader.Find(new PixelImage(initial), new PixelImage(highlighted),
            new Rectangle(0, 40, 500, 310), 50);

        Assert.Equal(2, hits.Length);
        Assert.True(hits[0].Contains(174, 117));
        Assert.True(hits[1].Contains(299, 217));
    }

    [Fact]
    public void DoesNotTreatTwoComponentsOfTheSameHintedTileAsAPair()
    {
        using var initial = new Bitmap(500, 360);
        using var highlighted = new Bitmap(500, 360);
        using (var graphics = Graphics.FromImage(initial)) graphics.Clear(Color.LightBlue);
        using var cue = Graphics.FromImage(highlighted);
        cue.Clear(Color.LightBlue);
        cue.FillRectangle(Brushes.LightGoldenrodYellow, 150, 85, 56, 74);
        cue.FillRectangle(Brushes.LightBlue, 157, 92, 42, 60);
        cue.FillRectangle(Brushes.LightGoldenrodYellow, 162, 99, 32, 46);

        Assert.Empty(HintReader.Find(new PixelImage(initial), new PixelImage(highlighted),
            new Rectangle(0, 40, 500, 310), 50));
    }

    [Fact]
    public void ReadsAdjacentDigitsThatWindowsOcrSplitsIntoWords()
    {
        var label = new TextWord("牌", new Rectangle(268, 63, 39, 39));
        TextWord[] words =
        [
            new("1", new Rectangle(325, 65, 15, 32)),
            new("6", new Rectangle(350, 65, 23, 32)),
            new("3", new Rectangle(547, 65, 21, 32))
        ];
        Assert.Equal(16, HudReader.NumberAfter(words, label, 240));
    }

    [Fact]
    public void UndoHistoryFindsBothThumbnailsAtTheirExpandedPosition()
    {
        Rectangle board = new(0, 120, 1000, 630);
        using var before = new Bitmap(1000, 800);
        using var after = new Bitmap(1000, 800);
        using var a = Graphics.FromImage(before);
        using var b = Graphics.FromImage(after);
        a.Clear(Color.Navy);
        b.Clear(Color.Navy);
        int expandedTop = 280;
        a.FillRectangle(Brushes.Cyan, UndoTray.Slot(board, 0));
        a.FillRectangle(Brushes.Coral, UndoTray.Slot(board, 1));
        b.FillRectangle(Brushes.Cyan, UndoTray.Slot(board, 0, expandedTop));
        b.FillRectangle(Brushes.Coral, UndoTray.Slot(board, 1, expandedTop));
        b.FillRectangle(Brushes.Cyan, UndoTray.Slot(board, 0, expandedTop + 75));
        b.FillRectangle(Brushes.Silver, UndoTray.Slot(board, 1, expandedTop + 75));
        Point? newest = UndoTray.FindNewest(new PixelImage(before), new PixelImage(after), board);
        Assert.NotNull(newest);
        Assert.True(UndoTray.Slot(board, 0, expandedTop).Contains(newest.Value));
    }

    [Fact]
    public void SimilarLargePrintFacesWithDifferentRanksAreNotPaired()
    {
        var ink = Enumerable.Repeat(-40f, 22 * 28 * 3).ToArray();
        var a = MakeFace(20, FaceKind.Regular, true, ink) with { Rank = 6 };
        var b = MakeFace(100, FaceKind.Regular, true, ink) with { Rank = 8 };
        Assert.Empty(MovePlanner.Find(new BoardView(Theme.Underwater, [a, b], 42), GameMode.ScoreAttack, default));
    }

    [Fact]
    public void DailyClassicAndScoreAttackRequireTheClientResult()
    {
        var hud = new Hud(GameMode.DailyClassic, null, null, 500, 5, 5, Rectangle.Empty, 0);
        Assert.False(hud.ReachedGoal);
        Assert.False((hud with { Mode = GameMode.ScoreAttack }).ReachedGoal);
    }

    [Fact]
    public void KeepsAGoodRankEightAlternativeWhenAnotherCopyScoresBetter()
    {
        float[] exact = new float[22 * 28 * 3];
        float[] alternate = new float[exact.Length];
        for (int y = 3; y < 25; y++)
        for (int x = 4; x < 15; x++)
        {
            int i = (y * 22 + x) * 3;
            exact[i] = alternate[i] = -140;
            if (x >= 11) alternate[i + 1] = -132;
        }

        var a = MakeFace(20, FaceKind.Regular, true, exact) with { Rank = 8, RankHue = 190 };
        var b = MakeFace(100, FaceKind.Regular, true, exact) with { Rank = 8, RankHue = 190 };
        var c = MakeFace(210, FaceKind.Regular, true, alternate) with { Rank = 8, RankHue = 190 };
        Assert.InRange(BoardReader.Compare(exact, alternate), .13, .255);

        Move[] moves = MovePlanner.Find(new BoardView(Theme.Underwater, [a, b, c], 40), GameMode.DailyClassic, default);
        Assert.Equal((a.Center, b.Center), (moves[0].A, moves[0].B));
        Assert.Contains(moves, m => (m.A, m.B) == (a.Center, c.Center));
    }

    [Fact]
    public void RescanningAnUndoBranchDoesNotRetryTheSamePairWithShiftedBounds()
    {
        float[] pattern = [];
        var a = MakeFace(15, FaceKind.Regular, true, pattern);
        var b = MakeFace(95, FaceKind.Regular, true, pattern);
        var c = MakeFace(165, FaceKind.Regular, true, pattern);
        var taken = new Move(a, b, 0, false, 0);
        var shifted = new Move(b with { Bounds = new Rectangle(105, 208, 40, 54) }, a, 0, false, 0);
        var alternative = new Move(a, c, .17, false, 0);
        var hud = new Hud(GameMode.DailyClassic, null, null, null, null, null, Rectangle.Empty, 0);
        var branch = new GamePlayer.Branch(hud, [taken], 40);
        Assert.Same(taken, branch.Next());
        Assert.Same(taken, branch.Next());
        branch.RecordAttempt(taken);
        branch.Refresh([shifted, alternative]);
        Assert.Same(alternative, branch.Next());
    }

    [Fact]
    public void RecognizesDenseTilesWhoseArtworkReachesNearTheSideBorder()
    {
        using var image = new Bitmap(900, 600);
        using var g = Graphics.FromImage(image);
        g.Clear(Color.FromArgb(40, 60, 100));

        // Draw two adjacent 55x76 Tranquility tiles with 3D bevels whose inner circles reach w/10 from the sides,
        // leaving only a narrow ~3px bright rim (matching 9-dot tiles).
        foreach (int tx in new[] { 380, 441 })
        {
            const int ty = 220, tw = 55, th = 76;
            using var bevel = new SolidBrush(Color.FromArgb(140, 82, 52));
            g.FillRectangle(bevel, tx + 4, ty + 4, tw + 2, th + 3);
            using var face = new SolidBrush(Color.FromArgb(232, 232, 232));
            g.FillRectangle(face, tx, ty, tw, th);
            for (int row = 0; row < 3; row++)
            for (int col = 0; col < 3; col++)
            {
                using var brush = new SolidBrush(row == 1 ? Color.FromArgb(200, 55, 50) : Color.FromArgb(55, 95, 165));
                g.FillEllipse(brush, tx + 4 + col * 16, ty + 10 + row * 19, 14, 15);
            }
        }

        var board = new BoardReader().Read(new PixelImage(image), new Rectangle(0, 80, 900, 500),
            Theme.Tranquility, TileStyle.Standard, default);
        Face[] direct = board.Faces.Where(f => f.Shape == 190).ToArray();
        Assert.Equal(2, direct.Length);
        Move[] moves = MovePlanner.Find(board, GameMode.DailyClassic, default);
        Assert.Contains(moves, m => m.A == direct[0].Center && m.B == direct[1].Center);
    }

    [Fact]
    public void UndoHistoryKeepsTheTopmostNewestRowEvenWhenAnOlderRowMatchesSlightlyCloser()
    {
        Rectangle board = new(0, 120, 1000, 630);
        using var before = new Bitmap(1000, 800);
        using var after = new Bitmap(1000, 800);
        using var a = Graphics.FromImage(before);
        using var b = Graphics.FromImage(after);
        a.Clear(Color.Navy);
        b.Clear(Color.Navy);
        int newestTop = 280;
        int olderTop = newestTop + 75;
        a.FillRectangle(Brushes.Cyan, UndoTray.Slot(board, 0));
        a.FillRectangle(Brushes.Coral, UndoTray.Slot(board, 1));
        // Topmost row matches with a tiny tint difference; older row matches identically.
        using var nearCyan = new SolidBrush(Color.FromArgb(0, 250, 250));
        using var nearCoral = new SolidBrush(Color.FromArgb(250, 125, 78));
        b.FillRectangle(nearCyan, UndoTray.Slot(board, 0, newestTop));
        b.FillRectangle(nearCoral, UndoTray.Slot(board, 1, newestTop));
        b.FillRectangle(Brushes.Cyan, UndoTray.Slot(board, 0, olderTop));
        b.FillRectangle(Brushes.Coral, UndoTray.Slot(board, 1, olderTop));

        Point? newest = UndoTray.FindNewest(new PixelImage(before), new PixelImage(after), board);
        Assert.NotNull(newest);
        Assert.True(UndoTray.Slot(board, 0, newestTop).Contains(newest.Value), $"Expected inside {UndoTray.Slot(board, 0, newestTop)}, got {newest}");
    }

    [Fact]
    public void UndoHistoryClicksEveryVisibleRowIncludingThePairInTheButtonWell()
    {
        // 12月7日匹配攻击, 1482px client. Six history rows, the last one sitting in the
        // green well. The gaps are tile rims, so a single changed-run used to split
        // them from the gap and drop the well row.
        Rectangle board = new(0, 192, 1482, 797);
        Assert.Equal(837, UndoTray.Slot(board, 0).Y);
        int[] faces = [318, 422, 526, 630, 734, 836];
        Color[] marks = [Color.Cyan, Color.Yellow, Color.Lime, Color.Orange, Color.White, Color.Pink];
        using var before = new Bitmap(1482, 1151);
        using var after = new Bitmap(1482, 1151);
        using var collapsed = Graphics.FromImage(before);
        using var expanded = Graphics.FromImage(after);
        collapsed.Clear(Color.Navy);
        expanded.Clear(Color.Navy);
        expanded.FillRectangle(Brushes.SaddleBrown, UndoTray.Slot(board, 0).X - 4, 300,
            UndoTray.Slot(board, 1).Right - UndoTray.Slot(board, 0).X + 8, 640);
        for (int i = 0; i < faces.Length; i++)
        {
            using var brush = new SolidBrush(marks[i]);
            expanded.FillRectangle(brush, UndoTray.Slot(board, 0, faces[i]));
            expanded.FillRectangle(brush, UndoTray.Slot(board, 1, faces[i]));
        }
        collapsed.FillRectangle(Brushes.Cyan, UndoTray.Slot(board, 0));
        collapsed.FillRectangle(Brushes.Cyan, UndoTray.Slot(board, 1));

        var collapsedImage = new PixelImage(before);
        var expandedImage = new PixelImage(after);
        int[] tops = UndoTray.RowTops(collapsedImage, expandedImage, board);
        Assert.Equal(faces.Length, tops.Length);
        for (int depth = 1; depth <= faces.Length; depth++)
        {
            Point? click = UndoTray.ClickForDepth(collapsedImage, expandedImage, board, depth);
            Assert.NotNull(click);
            Assert.True(UndoTray.Slot(board, 0, faces[depth - 1]).Contains(click.Value),
                $"depth {depth} click {click} missed the face at {faces[depth - 1]}");
        }
    }

    [Fact]
    public void FollowUpUndoTakesAnotherVisiblePage()
    {
        Assert.Equal(10, GamePlayer.FollowUpUndo(20));
        Assert.Equal(6, GamePlayer.FollowUpUndo(8));
        Assert.Equal(2, GamePlayer.FollowUpUndo(2));
        Assert.Equal(0, GamePlayer.FollowUpUndo(0));
    }

    [Fact]
    public void BulkUndoClicksTheRowThatRestoresTheWholeChunk()
    {
        Assert.Equal((6, 5), GamePlayer.BulkUndoTarget(20, 6, 0));
        Assert.Equal((20, 5), GamePlayer.BulkUndoTarget(20, 6, 14));
        Assert.Equal((3, 2), GamePlayer.BulkUndoTarget(3, 6, 0));
        Assert.Equal((0, 0), GamePlayer.BulkUndoTarget(8, 0, 0));
    }

    [Fact]
    public void UnverifiedUndoContinuesWhenPairsRemain()
    {
        Assert.True(GamePlayer.ResumeAfterUnverifiedUndo(7, 0));
        Assert.True(GamePlayer.ResumeAfterUnverifiedUndo(1, 2));
        Assert.False(GamePlayer.ResumeAfterUnverifiedUndo(7, 3));
        Assert.False(GamePlayer.ResumeAfterUnverifiedUndo(0, 0));
    }

    [Fact]
    public void UndoRowPitchMatchesMeasuredHistorySpacing()
    {
        // 1482px client: history row tops were 104px apart. Integer 70/1000 lands on 103.
        Assert.Equal(103, UndoTray.RowPitch(new Rectangle(0, 0, 1482, 900)));
    }

    [Fact]
    public void UndoWheelSitsOnTheRightThumbnailOfTheOpenHistoryRow()
    {
        Rectangle board = new(0, 195, 1500, 808);
        int rowTop = 540;
        Point anchor = UndoTray.WheelAnchor(board, rowTop);
        Assert.True(UndoTray.Slot(board, 1, rowTop).Contains(anchor), $"{anchor}");
        Assert.False(UndoTray.Slot(board, 1).Contains(anchor));

        using var still = new Bitmap(200, 160);
        using var trayOnly = new Bitmap(200, 160);
        using var zoomed = new Bitmap(200, 160);
        using (var graphics = Graphics.FromImage(still)) graphics.Clear(Color.Navy);
        using (var graphics = Graphics.FromImage(trayOnly)) graphics.Clear(Color.Navy);
        using (var graphics = Graphics.FromImage(zoomed)) graphics.Clear(Color.DarkRed);
        using var mark = Graphics.FromImage(trayOnly);
        mark.FillRectangle(Brushes.White, 170, 100, 22, 28);
        Rectangle sample = new(0, 20, 200, 120);
        Assert.False(UndoTray.BoardShifted(new PixelImage(still), new PixelImage(trayOnly), sample));
        Assert.True(UndoTray.BoardShifted(new PixelImage(still), new PixelImage(zoomed), sample));

        using var faces = new Bitmap(1000, 800);
        using var faceGraphics = Graphics.FromImage(faces);
        faceGraphics.Clear(Color.Navy);
        Rectangle tray = new(0, 120, 1000, 630);
        faceGraphics.FillRectangle(Brushes.White, UndoTray.Slot(tray, 1, 280));
        var trayImage = new PixelImage(faces);
        Assert.True(UndoTray.FaceUnder(trayImage, tray, UndoTray.WheelAnchor(tray, 280)));
        Assert.False(UndoTray.FaceUnder(trayImage, tray, new Point(40, 200)));
    }

    [Fact]
    public void UndoHistoryFindsTheNewestPairWhenItStaysInTheButtonSlot()
    {
        Rectangle board = new(0, 120, 1000, 630);
        using var before = new Bitmap(1000, 800);
        using var after = new Bitmap(1000, 800);
        using var collapsed = Graphics.FromImage(before);
        using var expanded = Graphics.FromImage(after);
        collapsed.Clear(Color.Navy);
        expanded.Clear(Color.Navy);
        collapsed.FillRectangle(Brushes.DimGray, UndoTray.Slot(board, 0));
        collapsed.FillRectangle(Brushes.DimGray, UndoTray.Slot(board, 1));
        expanded.FillRectangle(Brushes.White, UndoTray.Slot(board, 0));
        expanded.FillRectangle(Brushes.Pink, UndoTray.Slot(board, 1));

        Point? newest = UndoTray.FindNewest(new PixelImage(before), new PixelImage(after), board);
        Assert.NotNull(newest);
        Assert.True(UndoTray.Slot(board, 0).Contains(newest.Value), $"Expected the button slot, got {newest}");
    }

    [Fact]
    public void UndoHistoryClickOnAnOlderRowIncludesEveryPairAboveIt()
    {
        Rectangle board = new(0, 120, 1000, 630);
        using var before = new Bitmap(1000, 800);
        using var after = new Bitmap(1000, 800);
        using var collapsed = Graphics.FromImage(before);
        using var expanded = Graphics.FromImage(after);
        collapsed.Clear(Color.Navy);
        expanded.Clear(Color.Navy);
        int pitch = UndoTray.RowPitch(board);
        int newestTop = 280;
        collapsed.FillRectangle(Brushes.Cyan, UndoTray.Slot(board, 0));
        collapsed.FillRectangle(Brushes.Coral, UndoTray.Slot(board, 1));
        expanded.FillRectangle(Brushes.Cyan, UndoTray.Slot(board, 0, newestTop));
        expanded.FillRectangle(Brushes.Coral, UndoTray.Slot(board, 1, newestTop));
        expanded.FillRectangle(Brushes.Yellow, UndoTray.Slot(board, 0, newestTop + pitch));
        expanded.FillRectangle(Brushes.Lime, UndoTray.Slot(board, 1, newestTop + pitch));
        expanded.FillRectangle(Brushes.White, UndoTray.Slot(board, 0, newestTop + pitch * 2));
        expanded.FillRectangle(Brushes.Pink, UndoTray.Slot(board, 1, newestTop + pitch * 2));

        var collapsedImage = new PixelImage(before);
        var expandedImage = new PixelImage(after);
        Point? one = UndoTray.ClickForDepth(collapsedImage, expandedImage, board, 1);
        Point? three = UndoTray.ClickForDepth(collapsedImage, expandedImage, board, 3);
        Assert.NotNull(one);
        Assert.NotNull(three);
        Assert.True(UndoTray.Slot(board, 0, newestTop).Contains(one.Value));
        Assert.True(UndoTray.Slot(board, 0, newestTop + pitch * 2).Contains(three.Value));
        Assert.Null(UndoTray.ClickForDepth(collapsedImage, expandedImage, board, 4));
        Assert.Equal(0, UndoTray.NotchesToReach(3, 3));
        Assert.Equal(2, UndoTray.NotchesToReach(8, 6));
    }

    [Fact]
    public void UndoClickKeepsARepeatedFaceOnTheRowThatMatchesTheRequestedDepth()
    {
        Rectangle board = new(0, 120, 1000, 630);
        using var bitmap = new Bitmap(1000, 800);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.Navy);
        int pitch = UndoTray.RowPitch(board);
        int top = 280;
        DrawMarkedPair(graphics, board, top, Color.Firebrick);
        DrawMarkedPair(graphics, board, top + pitch, Color.DodgerBlue);
        DrawMarkedPair(graphics, board, top + pitch * 2, Color.Firebrick);
        var image = new PixelImage(bitmap);
        int[] tops = [top, top + pitch, top + pitch * 2];
        Move red = PairFromRow(image, board, top);
        Move blue = PairFromRow(image, board, top + pitch);

        Point? newest = UndoTray.ClickConfirmed(image, board, tops, red, TileStyle.Standard, 1, 0);
        Point? oldest = UndoTray.ClickConfirmed(image, board, tops, red, TileStyle.Standard, 3, 0);
        Point? middle = UndoTray.ClickConfirmed(image, board, tops, blue, TileStyle.Standard, 2, 0);
        Assert.NotNull(newest);
        Assert.NotNull(oldest);
        Assert.NotNull(middle);
        Assert.True(UndoTray.Slot(board, 0, top).Contains(newest.Value));
        Assert.True(UndoTray.Slot(board, 0, top + pitch * 2).Contains(oldest.Value));
        Assert.True(UndoTray.Slot(board, 0, top + pitch).Contains(middle.Value));
        Assert.Null(UndoTray.ClickConfirmed(image, board, tops, blue, TileStyle.Standard, 3, 0));
        int[] afterTwoNotches = [top + pitch * 2];
        Point? scrolled = UndoTray.ClickConfirmed(image, board, afterTwoNotches, red, TileStyle.Standard, 3, 2);
        Assert.NotNull(scrolled);
        Assert.True(UndoTray.Slot(board, 0, top + pitch * 2).Contains(scrolled.Value));
        Assert.Null(UndoTray.ClickConfirmed(image, board, afterTwoNotches, blue, TileStyle.Standard, 3, 2));
        Assert.Equal(0, UndoTray.VisibleIndex(1, 0));
        Assert.Equal(5, UndoTray.VisibleIndex(13, 7));
    }

    private static void DrawMarkedPair(Graphics graphics, Rectangle board, int top, Color mark)
    {
        using var brush = new SolidBrush(mark);
        foreach (int index in new[] { 0, 1 })
        {
            Rectangle slot = UndoTray.Slot(board, index, top);
            graphics.FillRectangle(Brushes.WhiteSmoke, slot);
            graphics.FillRectangle(brush, slot.X + slot.Width / 4, slot.Y + slot.Height / 3, slot.Width / 2, slot.Height / 3);
        }
    }

    private static Move PairFromRow(PixelImage image, Rectangle board, int top)
        => new(new Face(default, FaceKind.Regular, true, BoardReader.ReadPattern(image, UndoTray.Slot(board, 0, top), TileStyle.Standard), 0),
            new Face(default, FaceKind.Regular, true, BoardReader.ReadPattern(image, UndoTray.Slot(board, 1, top), TileStyle.Standard), 0),
            0, false, 0);

    [Fact]
    public void LightningMoveIsAcceptedWhenFinalCounterClears()
    {
        var before = new Hud(GameMode.LightningTiles, null, null, 12000, null, null, Rectangle.Empty, 0)
        {
            Counters = [new LightningCounter(130, 8)]
        };
        var after = before with { Counters = [] };
        Assert.True(GamePlayer.Accepted(before, after));
    }

    [Fact]
    public void LightningPlannerPrioritizesUnblockingBuriedTargetOverUnrelatedCloserMatch()
    {
        var patA = new float[22 * 28 * 3];
        var patB = new float[patA.Length];
        var patBAlt = new float[patA.Length];
        for (int i = 15; i < 600; i += 3)
        {
            patA[i] = -150;
            patB[i + 1] = -150;
            patBAlt[i + 1] = -140;
            if (i % 9 == 0) patBAlt[i + 2] = -60;
        }

        // Buried lightning tile at x=200, y=200 (blocked on left by blocker at x=160 and right by x=240, x=280).
        var urgent = new LightningCounter(210, 5);
        var buriedLightning = MakeFace(200, FaceKind.Lightning, false, patA) with { Lightning = urgent };
        var shortSideBlocker = MakeFace(160, FaceKind.Regular, true, patB);
        var blockerPartner = new Face(new Rectangle(600, 400, 40, 54), FaceKind.Regular, true, patBAlt, 100);
        var right1 = MakeFace(240, FaceKind.Regular, false, patA);
        var right2 = MakeFace(280, FaceKind.Regular, true, patA);
        // Unrelated exact match far away at y=400.
        var farA = new Face(new Rectangle(50, 400, 40, 54), FaceKind.Regular, true, patA, 100);
        var farB = new Face(new Rectangle(120, 400, 40, 54), FaceKind.Regular, true, patA, 100);

        var board = new BoardView(Theme.Tranquility,
            [shortSideBlocker, buriedLightning, right1, right2, farA, farB, blockerPartner], 40);
        Move[] moves = MovePlanner.Find(board, GameMode.LightningTiles, default, [urgent], [buriedLightning]);
        Assert.NotEmpty(moves);
        Assert.Equal((shortSideBlocker.Center, blockerPartner.Center), (moves[0].A, moves[0].B));
    }

    [Fact]
    public void PlannerNeverPairsOverlappingStackedTiles()
    {
        var pat = new float[22 * 28 * 3];
        for (int i = 15; i < 600; i += 3) pat[i] = -150;
        var upper = new Face(new Rectangle(622, 426, 64, 88), FaceKind.Regular, true, pat, 190);
        var lower = new Face(new Rectangle(622, 485, 64, 88), FaceKind.Regular, true, pat, 150);
        Assert.Empty(MovePlanner.Find(new BoardView(Theme.Tranquility, [upper, lower], 64), GameMode.LightningTiles, default));
    }

    [Fact]
    public void PlannerPairsFreeTilesWithAStaggeredPerspectiveOverlap()
    {
        var pat = new float[22 * 28 * 3];
        var upper = new Face(new Rectangle(1009, 434, 49, 66), FaceKind.Regular, true, pat, 184)
        {
            Name = "四筒"
        };
        var lower = new Face(new Rectangle(994, 483, 47, 65), FaceKind.Regular, true, pat, 190)
        {
            Name = "四筒"
        };

        Move[] moves = MovePlanner.Find(new BoardView(Theme.Tranquility, [upper, lower], 48), GameMode.DailyClassic, default);

        Assert.Single(moves);
        Assert.Equal((upper.Center, lower.Center), (moves[0].A, moves[0].B));
    }

    [Fact]
    public void RouteMemoryDefersAnEdgeThatFailedOnAnEarlierRetry()
    {
        float[] pattern = new float[22 * 28 * 3];
        var faces = new[]
        {
            MakeFace(40, FaceKind.Regular, true, pattern) with { Name = "一筒" },
            MakeFace(140, FaceKind.Regular, true, pattern) with { Name = "一筒" },
            MakeFace(240, FaceKind.Regular, true, pattern) with { Name = "一筒" },
            MakeFace(340, FaceKind.Regular, true, pattern) with { Name = "一筒" }
        };
        var board = new BoardView(Theme.Tranquility, faces, 40);
        var memory = new DeadEndMemory();
        Rectangle area = new(0, 0, 500, 500);
        string state = memory.ObserveState(board, area, GameMode.DailyClassic);
        Move[] moves = MovePlanner.Find(board, GameMode.DailyClassic, default);
        memory.RecordMoveOutcome(state, moves[0], board, area, confirmed: false, GameMode.DailyClassic);

        Move[] reordered = memory.OrderRecordedRoutes(state, moves, board, area, GameMode.DailyClassic);

        Assert.NotEqual((moves[0].A, moves[0].B), (reordered[0].A, reordered[0].B));
        Assert.DoesNotContain(reordered, move => move.SameSlots(moves[0]));
    }

    [Fact]
    public void RouteMemoryMergesSmallPositionAndOcrJitter()
    {
        float[] pattern = new float[22 * 28 * 3];
        var first = new BoardView(Theme.Tranquility,
            [MakeFace(40, FaceKind.Regular, true, pattern) with { Name = "五萬" },
             MakeFace(140, FaceKind.Regular, true, pattern) with { Name = "六萬" }], 40);
        var shifted = new BoardView(Theme.Tranquility,
            [MakeFace(43, FaceKind.Regular, true, pattern) with { Name = "筒" },
             MakeFace(143, FaceKind.Regular, true, pattern) with { Name = "未知" }], 40);
        Rectangle area = new(0, 0, 500, 500);
        var memory = new DeadEndMemory();
        string firstKey = memory.ObserveState(first, area, GameMode.LightningTiles);
        string shiftedKey = memory.ObserveState(shifted, area, GameMode.LightningTiles);

        Assert.Equal(firstKey, shiftedKey);
    }

    [Fact]
    public void FailedSearchFrontierSurvivesAProcessReload()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mahjong-route-{Guid.NewGuid():N}.json");
        try
        {
            float[] pattern = new float[22 * 28 * 3];
            var first = MakeFace(40, FaceKind.Regular, true, pattern);
            var second = MakeFace(140, FaceKind.Regular, true, pattern);
            var alternate = MakeFace(240, FaceKind.Regular, true, pattern);
            var independentFirst = MakeFace(340, FaceKind.Regular, true, pattern);
            var independentSecond = MakeFace(440, FaceKind.Regular, true, pattern);
            var board = new BoardView(Theme.Tranquility,
                [first, second, alternate, independentFirst, independentSecond], 40);
            Rectangle area = new(0, 0, 600, 600);
            var memory = new DeadEndMemory(path);
            string state = memory.ObserveState(board, area, GameMode.DailyClassic);
            var failed = new Move(first, second, .04, false, 2);
            var replacement = new Move(first, alternate, .04, false, 1);
            var independent = new Move(independentFirst, independentSecond, .04, false, 4);

            Assert.True(memory.RecordFailedChoice(state, failed, board, area, GameMode.DailyClassic));

            var reloaded = DeadEndMemory.Load(path);
            Move[] reordered = reloaded.OrderAfterReopening(state,
                [failed, independent, replacement], board, area, GameMode.DailyClassic);

            Assert.Equal((replacement.A, replacement.B), (reordered[0].A, reordered[0].B));
            Assert.Equal(1, reloaded.RecordedSearchCheckpointCount);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void StateSignatureSeparatesConfidentNamesAndPatternIdentity()
    {
        Rectangle area = new(0, 0, 600, 600);
        Face named = MakeFace(40, FaceKind.Regular, true, []) with { Name = "五萬", NameScore = .92f };
        Face otherName = named with { Name = "六萬" };
        var namedBoard = new BoardView(Theme.Tranquility, [named], 40);
        var otherNamedBoard = new BoardView(Theme.Tranquility, [otherName], 40);
        var memory = new DeadEndMemory();

        Assert.NotEqual(memory.ObserveState(namedBoard, area, GameMode.DailyClassic),
            memory.ObserveState(otherNamedBoard, area, GameMode.DailyClassic));

        float[] firstPattern = new float[22 * 28 * 3];
        float[] secondPattern = new float[firstPattern.Length];
        secondPattern[0] = -192;
        var firstBoard = new BoardView(Theme.Tranquility,
            [MakeFace(40, FaceKind.Regular, true, firstPattern)], 40);
        var secondBoard = new BoardView(Theme.Tranquility,
            [MakeFace(40, FaceKind.Regular, true, secondPattern)], 40);
        Assert.NotEqual(memory.ObserveState(firstBoard, area, GameMode.DailyClassic),
            memory.ObserveState(secondBoard, area, GameMode.DailyClassic));
    }

    [Fact]
    public async Task ConcurrentRouteMemoryWritersMergeTheirUpdates()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mahjong-route-race-{Guid.NewGuid():N}.json");
        try
        {
            Rectangle area = new(0, 0, 800, 800);
            Task[] writers = Enumerable.Range(0, 2).Select(index => Task.Run(() =>
            {
                float[] pattern = new float[22 * 28 * 3];
                Face first = MakeFace(40 + index * 260, FaceKind.Regular, true, pattern);
                Face second = MakeFace(140 + index * 260, FaceKind.Regular, true, pattern);
                var board = new BoardView(Theme.Tranquility, [first, second], 40);
                var memory = new DeadEndMemory(path);
                string state = memory.ObserveState(board, area, GameMode.DailyClassic);
                Assert.True(memory.RecordFailedChoice(state,
                    new Move(first, second, .04, false, 1), board, area, GameMode.DailyClassic));
            })).ToArray();
            await Task.WhenAll(writers);

            var merged = DeadEndMemory.Load(path);
            Assert.Equal(2, merged.ObservedStateCount);
            Assert.Equal(2, merged.RecordedSearchCheckpointCount);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void RouteMemoryFileIsolatedByChallengeAndMode()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mahjong-route-scope");
        string first = GameNavigator.RouteMemoryFile(directory,
            "2026-11-10-DailyClassic-expert", GameMode.DailyClassic);
        string secondDate = GameNavigator.RouteMemoryFile(directory,
            "2026-11-11-DailyClassic-expert", GameMode.DailyClassic);
        string secondMode = GameNavigator.RouteMemoryFile(directory,
            "2026-11-10-LightningTiles-expert", GameMode.LightningTiles);

        Assert.NotEqual(first, secondDate);
        Assert.NotEqual(first, secondMode);
        Assert.StartsWith(directory, first, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".json", first, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RouteMemoryRetriesAConcurrentWriteFailureAndLogsRecovery()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mahjong-route-retry-{Guid.NewGuid():N}.json");
        var logs = new List<string>();
        try
        {
            int injectedFailures = 0;
            var memory = new DeadEndMemory(path, logs.Add, attempt =>
            {
                if (attempt < 2)
                {
                    injectedFailures++;
                    return new IOException("simulated sharing violation");
                }
                return null;
            });
            var board = new BoardView(Theme.Tranquility,
                [MakeFace(40, FaceKind.Regular, true, [])], 40);

            memory.ObserveState(board, new Rectangle(0, 0, 500, 500), GameMode.DailyClassic);

            Assert.Equal(2, injectedFailures);
            Assert.True(File.Exists(path));
            Assert.Contains(logs, line => line.Contains("write retry 1", StringComparison.Ordinal));
            Assert.Contains(logs, line => line.Contains("write recovered", StringComparison.Ordinal));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void RouteMemoryCleanupRemovesStaleJsonAndTemporaryFiles()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"mahjong-route-clean-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string old = Path.Combine(directory, "old.json");
        string fresh = Path.Combine(directory, "fresh.json");
        string temporary = Path.Combine(directory, "failed.tmp");
        try
        {
            File.WriteAllText(old, "{}");
            File.WriteAllText(fresh, "{}");
            File.WriteAllText(temporary, "partial");
            DateTime oldTime = DateTime.UtcNow - TimeSpan.FromDays(3);
            File.SetLastWriteTimeUtc(old, oldTime);
            File.SetLastWriteTimeUtc(temporary, oldTime);
            var logs = new List<string>();

            int removed = DeadEndMemory.CleanupRouteMemory(directory,
                TimeSpan.FromDays(1), maxFiles: 10, logger: logs.Add);

            Assert.Equal(2, removed);
            Assert.False(File.Exists(old));
            Assert.False(File.Exists(temporary));
            Assert.True(File.Exists(fresh));
            Assert.Contains(logs, line => line.Contains("removed 2", StringComparison.Ordinal));
            Assert.True(DeadEndMemory.DeleteRouteMemoryFile(fresh, logs.Add));
            Assert.False(File.Exists(fresh));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void DeadEndRecordsTheNearestBranchWithAnUntriedAlternative()
    {
        var hud = new Hud(GameMode.DailyClassic, 10, 2, null, null, null, new Rectangle(0, 0, 600, 600), 0);
        Face first = MakeFace(40, FaceKind.Regular, true, []);
        Face second = MakeFace(140, FaceKind.Regular, true, []);
        Face alternateFace = MakeFace(240, FaceKind.Regular, true, []);
        Face otherFirst = MakeFace(340, FaceKind.Regular, true, []);
        Face otherSecond = MakeFace(440, FaceKind.Regular, true, []);
        var failed = new Move(first, second, .04, false, 2);
        var alternate = new Move(first, alternateFace, .04, false, 1);
        var independent = new Move(otherFirst, otherSecond, .04, false, 4);
        var branch = new GamePlayer.Branch(hud, [independent, failed, alternate], 40)
        {
            StateKey = "daily-state",
            BoardArea = hud.Board
        };
        branch.RecordAttempt(failed);
        var child = new GamePlayer.Branch(hud, [], 40)
        {
            StateKey = "child-state",
            BoardArea = hud.Board
        };
        var history = new Stack<GamePlayer.Branch>();
        history.Push(branch);
        history.Push(child);
        var memory = new DeadEndMemory();

        Assert.Same(failed, GamePlayer.RecordNearestFailedChoice(memory, history));
        Move[] reordered = memory.OrderAfterReopening("daily-state",
            [failed, independent, alternate],
            new BoardView(Theme.Tranquility, [], 40), hud.Board, GameMode.DailyClassic);
        Assert.Equal((alternate.A, alternate.B), (reordered[0].A, reordered[0].B));
    }

    [Fact]
    public void DeadEndRecordsSeveralAncestorFrontierChoices()
    {
        var hud = new Hud(GameMode.DailyClassic, 10, 2, null, null, null, new Rectangle(0, 0, 600, 600), 0);
        Face first = MakeFace(40, FaceKind.Regular, true, []);
        Face second = MakeFace(140, FaceKind.Regular, true, []);
        Face third = MakeFace(240, FaceKind.Regular, true, []);
        Face fourth = MakeFace(340, FaceKind.Regular, true, []);
        Face fifth = MakeFace(440, FaceKind.Regular, true, []);
        var firstTaken = new Move(first, second, .04, false, 2);
        var firstAlternate = new Move(first, third, .04, false, 1);
        var secondTaken = new Move(fourth, fifth, .04, false, 2);
        var secondAlternate = new Move(fourth, third, .04, false, 1);
        var older = new GamePlayer.Branch(hud, [firstTaken, firstAlternate], 40)
        {
            StateKey = "older-state", BoardArea = hud.Board
        };
        older.RecordAttempt(firstTaken);
        var newer = new GamePlayer.Branch(hud, [secondTaken, secondAlternate], 40)
        {
            StateKey = "newer-state", BoardArea = hud.Board
        };
        newer.RecordAttempt(secondTaken);
        var child = new GamePlayer.Branch(hud, [], 40);
        var history = new Stack<GamePlayer.Branch>();
        history.Push(older);
        history.Push(newer);
        history.Push(child);
        var memory = new DeadEndMemory();

        IReadOnlyList<Move> recorded = GamePlayer.RecordFailedFrontier(memory, history, maxChoices: 2);

        Assert.Equal(2, recorded.Count);
        Assert.Same(secondTaken, recorded[0]);
        Assert.Same(firstTaken, recorded[1]);
    }

    [Fact]
    public void UnverifiedBoardsUseTheBoundedRestartBudget()
    {
        Assert.True(GamePlayer.ShouldRestartAfterUnverified(true, 12, 0, 2));
        Assert.False(GamePlayer.ShouldRestartAfterUnverified(false, 12, 0, 2));
        Assert.False(GamePlayer.ShouldRestartAfterUnverified(true, 12, 2, 2));
        Assert.False(GamePlayer.ShouldRestartAfterUnverified(true, 0, 0, 2));
    }

    [Fact]
    public void BranchDefersUncertainPairsUntilReliablePairsAreExhausted()
    {
        var hud = new Hud(GameMode.DailyClassic, 10, 2, null, null, null, Rectangle.Empty, 0);
        Face first = MakeFace(40, FaceKind.Regular, true, []);
        Face second = MakeFace(140, FaceKind.Regular, true, []);
        Face third = MakeFace(240, FaceKind.Regular, true, []);
        var reliable = new Move(first, second, .04, false, 2);
        var uncertain = new Move(first, third, .32, false, 1, Uncertain: true);
        var branch = new GamePlayer.Branch(hud, [uncertain, reliable], 40);

        Assert.Same(reliable, branch.Next(allowUncertain: false));
        branch.RecordAttempt(reliable);
        Assert.Null(branch.Next(allowUncertain: false));
        Assert.Same(uncertain, branch.Next(allowUncertain: true));
    }

    [Fact]
    public void RecoveryPenalizesMovesThatStrandTheOnlyPartnerOfAnotherFace()
    {
        Face a = MakeFace(40, FaceKind.Regular, true, []);
        Face b = MakeFace(140, FaceKind.Regular, true, []);
        Face c = MakeFace(240, FaceKind.Regular, true, []);
        Face d = MakeFace(340, FaceKind.Regular, true, []);
        var safe = new Move(a, b, .04, false, 0);
        var risky = new Move(a, c, .04, false, 0);
        var continuation = new Move(c, d, .04, false, 0);
        var moves = new List<Move> { risky, safe, continuation };

        MovePlanner.PenalizeStrandedPartners(moves, [a, b, c, d], recovery: true);

        Assert.True(moves[0].Opens < moves[1].Opens);
    }

    [Fact]
    public void HintsAreUsedOnlyAfterReliableCandidatesAreGone()
    {
        Assert.True(GamePlayer.ShouldUseHint(true, false, false, true));
        Assert.False(GamePlayer.ShouldUseHint(true, false, true, true));
        Assert.False(GamePlayer.ShouldUseHint(true, true, false, true));
        Assert.False(GamePlayer.ShouldUseHint(true, false, false, false));
    }

    [Fact]
    public void SearchRouteCheckpointSurvivesReloadAndFindsItsNextMove()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mahjong-route-checkpoint-{Guid.NewGuid():N}.json");
        try
        {
            float[] pattern = new float[22 * 28 * 3];
            Face first = MakeFace(40, FaceKind.Regular, true, pattern);
            Face second = MakeFace(140, FaceKind.Regular, true, pattern);
            Face alternate = MakeFace(240, FaceKind.Regular, true, pattern);
            var board = new BoardView(Theme.Tranquility, [first, second, alternate], 40);
            Rectangle area = new(0, 0, 600, 600);
            var memory = new DeadEndMemory(path);
            string state = memory.ObserveState(board, area, GameMode.DailyClassic);
            var expected = new Move(first, second, .04, false, 1);
            string edge = memory.EdgeKeyFor(state, expected, board.TileWidth, area, GameMode.DailyClassic);
            memory.SaveSearchRoute([edge]);

            var reloaded = DeadEndMemory.Load(path);
            Move? found = reloaded.FindCheckpointMove(0, state,
                [new Move(first, alternate, .04, false, 1), expected],
                board, area, GameMode.DailyClassic);

            Assert.Equal(1, reloaded.SearchRouteCount);
            Assert.Same(expected, found);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void KeepsSimilarConflictingNamesAsALastResortPair()
    {
        var pattern = new float[22 * 28 * 3];
        var alternate = new float[pattern.Length];
        for (int y = 3; y < 25; y++)
        for (int x = 4; x < 18; x++)
        {
            int i = (y * 22 + x) * 3;
            pattern[i] = alternate[i] = -140;
            if (x >= 12) alternate[i + 1] = -168;
        }
        var first = MakeFace(40, FaceKind.Regular, true, pattern) with { Name = "五萬" };
        var second = MakeFace(140, FaceKind.Regular, true, alternate) with { Name = "六萬" };

        Move[] moves = MovePlanner.Find(new BoardView(Theme.Tranquility, [first, second], 40), GameMode.DailyClassic, default);

        Assert.Single(moves);
        Assert.True(moves[0].Uncertain);
    }

    [Fact]
    public void KeepsAVisiblePairWhoseOtherFaceWasMarkedBlockedForLastResort()
    {
        var pattern = new float[22 * 28 * 3];
        var blocked = MakeFace(40, FaceKind.Regular, false, pattern) with { Name = "六萬" };
        var visible = MakeFace(140, FaceKind.Regular, true, pattern) with { Name = "六萬" };

        Move[] moves = MovePlanner.Find(new BoardView(Theme.Tranquility, [blocked, visible], 40), GameMode.DailyClassic, default, recovery: true);

        Assert.Single(moves);
        Assert.True(moves[0].Uncertain);
    }

    [Fact]
    public void EvictsRejectedPairWhenNearbyMoveUnblocksIt()
    {
        Point rejectedA = new(669, 578), rejectedB = new(1104, 643);
        Assert.True(GamePlayer.ShouldEvictRejected(rejectedA, rejectedB, new Point(1166, 641), new Point(656, 779), 60));
        Assert.False(GamePlayer.ShouldEvictRejected(rejectedA, rejectedB, new Point(404, 401), new Point(714, 814), 60));
    }

    [Fact]
    public void PixelImageClampsOutOfBoundsCoordinatesWithoutThrowing()
    {
        using var bmp = new Bitmap(20, 15);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.FromArgb(12, 34, 56));
        var img = new PixelImage(bmp);
        Assert.Equal(new Rgb(12, 34, 56), img[-5, -10]);
        Assert.Equal(new Rgb(12, 34, 56), img[100, 100]);
    }

    [Fact]
    public void LightningAvailabilityRejectsTilesCoveredFromAboveEvenWhenSidesAreOpen()
    {
        var lightning = new Face(new Rectangle(200, 200, 60, 80), FaceKind.Lightning, true, [], 150)
        {
            Lightning = new LightningCounter(120, 10)
        };
        var cover = new Face(new Rectangle(215, 215, 60, 80), FaceKind.Regular, true, [], 190);
        Assert.False(BoardReader.IsLightningAvailable(lightning, [lightning, cover]));

        var leftOnly = new Face(new Rectangle(140, 200, 60, 80), FaceKind.Regular, true, [], 190);
        Assert.True(BoardReader.IsLightningAvailable(lightning, [lightning, leftOnly]));

        var rightAlso = new Face(new Rectangle(260, 200, 60, 80), FaceKind.Regular, true, [], 190);
        Assert.False(BoardReader.IsLightningAvailable(lightning, [lightning, leftOnly, rightAlso]));
    }

    [Fact]
    public void NoMovesDialogDistinguishesPresentWithoutButtonFromAbsent()
    {
        TextWord[][] noDialog = [[new TextWord("分数", new Rectangle(400, 400, 60, 30))]];
        Assert.False(HudReader.ParseNoMovesDialog(noDialog, 1500).Present);

        TextWord[][] modalWithoutButton = [[new TextWord("没有更多的匹配", new Rectangle(500, 420, 200, 40))]];
        NoMovesDialog blocked = HudReader.ParseNoMovesDialog(modalWithoutButton, 1500);
        Assert.True(blocked.Present);
        Assert.True(blocked.UndoesLastPair);
        Assert.Null(blocked.ContinueButton);

        TextWord[][] modalWithButton =
        [
            [new TextWord("没有更多的匹配", new Rectangle(500, 420, 200, 40))],
            [new TextWord("继续游戏", new Rectangle(480, 560, 140, 40))]
        ];
        NoMovesDialog resumable = HudReader.ParseNoMovesDialog(modalWithButton, 1500);
        Assert.True(resumable.Present);
        Assert.True(resumable.UndoesLastPair);
        Assert.NotNull(resumable.ContinueButton);
    }

    [Fact]
    public void NoMovesPanelIsRecognizedFromTheWhiteHeadingOnTeal()
    {
        using var dialog = new Bitmap(200, 200);
        using var board = new Bitmap(200, 200);
        using (var graphics = Graphics.FromImage(dialog)) graphics.Clear(Color.FromArgb(41, 159, 151));
        dialog.SetPixel(100, 84, Color.White);
        using (var graphics = Graphics.FromImage(board)) graphics.Clear(Color.FromArgb(8, 12, 22));
        Assert.True(HudReader.LooksLikeDeadEndCard(new PixelImage(dialog)));
        Assert.True(HudReader.LooksLikeNoMovesPanel(new PixelImage(dialog)));
        Assert.False(HudReader.LooksLikeDeadEndCard(new PixelImage(board)));
        Assert.False(HudReader.LooksLikeNoMovesPanel(new PixelImage(board)));

        using var explosion = new Bitmap(200, 200);
        using (var graphics = Graphics.FromImage(explosion)) graphics.Clear(Color.FromArgb(12, 75, 75));
        explosion.SetPixel(76, 124, Color.FromArgb(205, 199, 172));
        explosion.SetPixel(124, 124, Color.FromArgb(11, 107, 100));
        Assert.False(HudReader.LooksLikeDeadEndCard(new PixelImage(explosion)));
        Assert.True(HudReader.LooksLikeNoMovesPanel(new PixelImage(explosion)));
        Assert.True(HudReader.IsDeadEndPopup(new PixelImage(dialog), new NoMovesDialog(false, null)));
        Assert.False(HudReader.IsDeadEndPopup(new PixelImage(explosion), new NoMovesDialog(true, null)));
        Assert.True(HudReader.IsDeadEndPopup(new PixelImage(board), new NoMovesDialog(true, null, UndoesLastPair: true)));
        Assert.False(HudReader.IsDeadEndPopup(new PixelImage(board), new NoMovesDialog(false, null)));
    }

    [Fact]
    public void ActiveBlueBoardAndLeavePromptAreNotMisclassifiedAsNoMovesOrDeadEnd()
    {
        // Reproduces 2026-06-14-MatchAttack.png: white tile face above blue table cloth.
        using var blueBoard = new Bitmap(200, 200);
        using (var g = Graphics.FromImage(blueBoard)) g.Clear(Color.FromArgb(41, 60, 107));
        blueBoard.SetPixel(100, 84, Color.FromArgb(223, 224, 223));
        blueBoard.SetPixel(100, 104, Color.FromArgb(71, 116, 173));
        var boardImg = new PixelImage(blueBoard);
        Assert.False(HudReader.LooksLikeDeadEndCard(boardImg));
        Assert.False(HudReader.LooksLikeNoMovesPanel(boardImg));
        Assert.False(HudReader.IsDeadEndPopup(boardImg, new NoMovesDialog(false, null)));

        // Reproduces 2026-06-14-GoldenTiles.png: leave prompt with orange 确定 (white text) and teal 取消.
        using var leaveModal = new Bitmap(200, 200);
        using (var g = Graphics.FromImage(leaveModal)) g.Clear(Color.FromArgb(20, 150, 144));
        leaveModal.SetPixel(76, 124, Color.FromArgb(255, 255, 255));
        leaveModal.SetPixel(124, 124, Color.FromArgb(0, 117, 107));
        var leaveImg = new PixelImage(leaveModal);
        Assert.False(HudReader.LooksLikeDeadEndCard(leaveImg));
        Assert.False(HudReader.LooksLikeNoMovesPanel(leaveImg));
    }

    [Fact]
    public void DescribeFaceNamesTheSuitForTheMoveLog()
    {
        float[] dots = new float[22 * 28 * 3];
        for (int y = 6; y <= 21; y++)
        for (int x = 5; x <= 16; x++)
        {
            int idx = (y * 22 + x) * 3;
            bool red = (x + y) % 2 == 0;
            dots[idx] = red ? -10 : -80;
            dots[idx + 1] = -80;
            dots[idx + 2] = red ? -80 : -10;
        }
        var face = new Face(new Rectangle(10, 10, 40, 54), FaceKind.Regular, true, dots, 200);
        Assert.Equal("筒", MovePlanner.DescribeFace(face));
        Assert.Equal("花", MovePlanner.DescribeFace(face with { Kind = FaceKind.Green }));
        Assert.Equal("4筒", MovePlanner.DescribeFace(face with { Rank = 4 }));
        Assert.Equal("四筒", MovePlanner.DescribeFace(face with { Name = "四筒" }));
    }

    [Fact]
    public void NamedStandardTilesPairByNameEvenWhenPatternsDiffer()
    {
        var leftInk = Enumerable.Repeat(-30f, 22 * 28 * 3).ToArray();
        var rightInk = Enumerable.Repeat(-90f, 22 * 28 * 3).ToArray();
        var four = MakeFace(20, FaceKind.Regular, true, leftInk) with { Name = "四筒" };
        var same = MakeFace(120, FaceKind.Regular, true, rightInk) with { Name = "四筒" };
        var other = MakeFace(220, FaceKind.Regular, true, leftInk) with { Name = "二筒" };

        Move[] sameMoves = MovePlanner.Find(new BoardView(Theme.Tranquility, [four, same], 40), GameMode.DailyClassic, default);
        Assert.Single(sameMoves);
        Assert.Equal("四筒", MovePlanner.DescribeFace(sameMoves[0].First));
        Assert.Equal("四筒", MovePlanner.DescribeFace(sameMoves[0].Second));

        Assert.Empty(MovePlanner.Find(new BoardView(Theme.Tranquility, [four, other], 40), GameMode.DailyClassic, default));
    }

    [Fact]
    public void LightningOnTopOfLowerOverlappingTileRemainsAvailable()
    {
        var upperRect = new Rectangle(622, 426, 64, 88);
        var lowerRect = new Rectangle(622, 485, 64, 88);
        var greenCounter = new LightningCounter(120, 10);
        var redCounter = new LightningCounter(0, 10);
        var upperGreenLt = new Face(upperRect, FaceKind.Lightning, true, [], 150) { Lightning = greenCounter };
        var lowerGreenLt = new Face(lowerRect, FaceKind.Lightning, true, [], 150) { Lightning = greenCounter };
        var lowerDimRegular = new Face(lowerRect, FaceKind.Regular, false, [], 120);
        var upperDimRegular = new Face(upperRect, FaceKind.Regular, false, [], 120);

        // Case 1: Same-hue dimmed green cover ON TOP of green lightning (overlapping top 45%) -> covered!
        using (var bmp = new Bitmap(800, 650))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(40, 60, 100));
                using var ltFill = new SolidBrush(Color.FromArgb(55, 130, 55));
                using var ltPen = new Pen(Color.FromArgb(30, 80, 30), 2);
                using var coverFill = new SolidBrush(Color.FromArgb(65, 145, 65));
                using var coverPen = new Pen(Color.FromArgb(90, 60, 40), 2);
                g.FillRectangle(ltFill, lowerRect);
                g.DrawRectangle(ltPen, lowerRect);
                g.FillRectangle(coverFill, upperRect);
                g.DrawRectangle(coverPen, upperRect);
            }
            Assert.False(BoardReader.IsLightningAvailable(lowerGreenLt, [lowerGreenLt, upperDimRegular], new PixelImage(bmp)));
        }

        // Case 2: Dark neutral cover (Lightness < 98) ON TOP of green lightning's top 45% (with border and flat) -> covered!
        using (var bmp = new Bitmap(800, 650))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(40, 60, 100));
                using var darkTop = new SolidBrush(Color.FromArgb(45, 50, 45));
                using var greenBot = new SolidBrush(Color.FromArgb(60, 130, 60));
                using var darkCover = new SolidBrush(Color.FromArgb(35, 35, 35));
                using var coverPen = new Pen(Color.FromArgb(80, 55, 40), 2);
                g.FillRectangle(darkTop, lowerRect);
                g.FillRectangle(greenBot, lowerRect.X, lowerRect.Y + 35, lowerRect.Width, lowerRect.Height - 35);
                g.FillRectangle(darkCover, upperRect);
                g.DrawRectangle(coverPen, upperRect);
            }
            Assert.False(BoardReader.IsLightningAvailable(lowerGreenLt, [lowerGreenLt, upperDimRegular], new PixelImage(bmp)));
        }

        // Case 3: Green lightning ON TOP of lower same-hue tile -> available!
        using (var bmp = new Bitmap(800, 650))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(40, 60, 100));
                using var lowerFill = new SolidBrush(Color.FromArgb(65, 145, 65));
                using var lowerPen = new Pen(Color.FromArgb(90, 60, 40), 2);
                using var ltFill = new SolidBrush(Color.FromArgb(55, 130, 55));
                using var ltPen = new Pen(Color.FromArgb(30, 80, 30), 2);
                g.FillRectangle(lowerFill, lowerRect);
                g.DrawRectangle(lowerPen, lowerRect);
                g.FillRectangle(ltFill, upperRect);
                g.DrawRectangle(ltPen, upperRect);
            }
            Assert.True(BoardReader.IsLightningAvailable(upperGreenLt, [upperGreenLt, lowerDimRegular], new PixelImage(bmp)));
        }

        // Case 4: Bright glowing green lightning (lightness > 181) ON TOP of dimmed gray lower tile -> available!
        using (var bmp = new Bitmap(800, 650))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(40, 60, 100));
                using var dimReg = new SolidBrush(Color.FromArgb(140, 140, 140));
                using var brightGreenLt = new SolidBrush(Color.FromArgb(175, 225, 175));
                g.FillRectangle(dimReg, lowerRect);
                g.FillRectangle(brightGreenLt, upperRect);
            }
            Assert.True(BoardReader.IsLightningAvailable(upperGreenLt, [upperGreenLt, lowerDimRegular], new PixelImage(bmp)));
        }

        // Case 5: 3D-stacked (-5, -8) same-hue cover ON TOP of green lightning -> covered!
        var stackCoverRect = new Rectangle(617, 418, 64, 88);
        var stackCover = new Face(stackCoverRect, FaceKind.Regular, false, [], 120);
        using (var bmp = new Bitmap(800, 650))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(40, 60, 100));
                using var ltFill = new SolidBrush(Color.FromArgb(60, 130, 60));
                using var coverFill = new SolidBrush(Color.FromArgb(55, 135, 55));
                using var coverPen = new Pen(Color.FromArgb(100, 65, 40), 2);
                g.FillRectangle(ltFill, upperRect);
                g.FillRectangle(coverFill, stackCoverRect);
                g.DrawRectangle(coverPen, stackCoverRect);
            }
            Assert.False(BoardReader.IsLightningAvailable(upperGreenLt, [upperGreenLt, stackCover], new PixelImage(bmp)));
        }

        // Case 6: Concentric tie-breaker (no interior crossing edges) pins hue and rejects dark neutral!
        var sameBoundsOther = new Face(upperRect, FaceKind.Regular, false, [], 120);
        var upperRedLt = new Face(upperRect, FaceKind.Lightning, true, [], 150) { Lightning = redCounter };
        using (var bmp = new Bitmap(800, 650))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(40, 60, 100));
                using var darkGreen = new SolidBrush(Color.FromArgb(60, 130, 60));
                g.FillRectangle(darkGreen, upperRect);
            }
            var img = new PixelImage(bmp);
            Assert.True(BoardReader.IsLightningAvailable(upperGreenLt, [upperGreenLt, sameBoundsOther], img));
            Assert.False(BoardReader.IsLightningAvailable(upperRedLt, [upperRedLt, sameBoundsOther], img));
        }
        using (var bmp = new Bitmap(800, 650))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(40, 60, 100));
                using var darkNeutral = new SolidBrush(Color.FromArgb(40, 40, 40));
                g.FillRectangle(darkNeutral, upperRect);
            }
            Assert.False(BoardReader.IsLightningAvailable(upperGreenLt, [upperGreenLt, sameBoundsOther], new PixelImage(bmp)));
        }
    }

    [Fact]
    [Trait("Requires", "WindowsOcr")]
    public void MinimumShapeStillEnforcesRegularThresholdOnLightningFallback()
    {
        var rect = new Rectangle(200, 200, 60, 81);
        var weak = new Candidate(rect, FaceKind.Lightning, false, 90, FaceKind.Regular);
        var strong = new Candidate(rect, FaceKind.Lightning, true, 115, FaceKind.Regular);
        var dark = new Candidate(rect, FaceKind.Lightning, false, 120, FaceKind.Dark);
        var counter = new LightningCounter(120, 10);

        Assert.Null(BoardReader.ResolveCandidateKind(weak, null, Theme.Tranquility));
        Assert.Equal(FaceKind.Regular, BoardReader.ResolveCandidateKind(strong, null, Theme.Tranquility));
        Assert.Null(BoardReader.ResolveCandidateKind(dark, null, Theme.Tranquility));
        Assert.Equal(FaceKind.Lightning, BoardReader.ResolveCandidateKind(weak, counter, Theme.Tranquility));

        // End-to-end BoardReader.Read check:
        // Weak-contrast dimmed neutral tile (145 vs bg 60 -> edge ~85, between 81 and 105) with a dark/green
        // FaceHue patch matching the lightning counter must be dropped when ReadTile fails,
        // while a strong-contrast regular tile (225 vs bg 60 -> edge ~165) with the same patch is kept.
        using var bmp = new Bitmap(900, 600);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(60, 60, 60));
            const int tw = 60, th = 81;
            // Weak tile at x=220, y=220 (edge ~85 -> < 105 Tranquility regular threshold, >= 81 lightning threshold)
            using var weakBrush = new SolidBrush(Color.FromArgb(145, 145, 145));
            using var strongBrush = new SolidBrush(Color.FromArgb(225, 225, 225));
            using var darkSpot = new SolidBrush(Color.FromArgb(40, 40, 40));
            using var greenSpot = new SolidBrush(Color.FromArgb(50, 130, 50));
            g.FillRectangle(weakBrush, 220, 220, tw, th);
            g.FillRectangle(darkSpot, 220 + tw * 3 / 4 - 4, 220 + th / 5 - 4, 10, 10);
            g.FillRectangle(greenSpot, 220 + tw * 2 / 3 - 5, 220 + th * 4 / 5 - 5, 12, 12);

            // Strong regular tile at x=420, y=220 (edge ~165 >= 105)
            g.FillRectangle(strongBrush, 420, 220, tw, th);
            g.FillRectangle(darkSpot, 420 + tw * 3 / 4 - 4, 220 + th / 5 - 4, 10, 10);
            g.FillRectangle(greenSpot, 420 + tw * 2 / 3 - 5, 220 + th * 4 / 5 - 5, 12, 12);
        }

        var view = new BoardReader().Read(new PixelImage(bmp), new Rectangle(0, 80, 900, 500),
            Theme.Tranquility, TileStyle.Standard, default, lightning: [counter]);
        Assert.DoesNotContain(view.Faces, f => Math.Abs(f.Center.X - 250) < 25);
        Assert.Contains(view.Faces, f => Math.Abs(f.Center.X - 450) < 25 && f.Kind == FaceKind.Regular);
    }

    [Fact]
    public void SameProgressRejectsDroppedProgressOrMissingLightningCounters()
    {
        var priorGolden = new Hud(GameMode.GoldenTiles, null, null, 500, 2, 4, Rectangle.Empty, 0);
        Assert.True(GamePlayer.SameProgress(priorGolden, priorGolden));
        Assert.False(GamePlayer.SameProgress(priorGolden with { Progress = null }, priorGolden));

        var priorLightning = new Hud(GameMode.LightningTiles, null, null, 1000, null, null, Rectangle.Empty, 0)
        {
            Counters = [new LightningCounter(120, 10), new LightningCounter(210, 15)]
        };
        Assert.True(GamePlayer.SameProgress(priorLightning, priorLightning));
        Assert.False(GamePlayer.SameProgress(priorLightning with { Counters = [new LightningCounter(120, 10)] }, priorLightning));
        Assert.False(GamePlayer.SameProgress(priorLightning with { Counters = [] }, priorLightning));
    }

    [Fact]
    public void PlannerPrefersFourOfAKindSafeClearAndLongRowPeeling()
    {
        var patQuad = new float[22 * 28 * 3];
        var patIso = new float[patQuad.Length];
        for (int i = 15; i < 600; i += 3)
        {
            patQuad[i] = -150;
            patIso[i + 1] = -150;
        }

        // Four free copies of patQuad vs two isolated free copies of patIso.
        Face q1 = new(new Rectangle(40, 100, 40, 54), FaceKind.Regular, true, patQuad, 100);
        Face q2 = new(new Rectangle(120, 100, 40, 54), FaceKind.Regular, true, patQuad, 100);
        Face q3 = new(new Rectangle(200, 100, 40, 54), FaceKind.Regular, true, patQuad, 100);
        Face q4 = new(new Rectangle(280, 100, 40, 54), FaceKind.Regular, true, patQuad, 100);
        Face isoA = new(new Rectangle(40, 320, 40, 54), FaceKind.Regular, true, patIso, 100);
        Face isoB = new(new Rectangle(120, 320, 40, 54), FaceKind.Regular, true, patIso, 100);

        Move[] quadMoves = MovePlanner.Find(new BoardView(Theme.Tranquility, [isoA, isoB, q1, q2, q3, q4], 40), GameMode.DailyClassic, default);
        Assert.NotEmpty(quadMoves);
        Assert.True(quadMoves[0].First.Bounds.Y == 100 && quadMoves[0].Second.Bounds.Y == 100);

        Move[] recoveryMoves = MovePlanner.Find(
            new BoardView(Theme.Tranquility, [isoA, isoB, q1, q2, q3, q4], 40),
            GameMode.DailyClassic, default, recovery: true);
        Assert.NotEmpty(recoveryMoves);
        Assert.Equal((isoA.Center, isoB.Center), (recoveryMoves[0].A, recoveryMoves[0].B));

        // Long-row peeling: pair at the end of a 4-tile blocked chain beats an isolated pair.
        Face rowEndA = new(new Rectangle(40, 200, 40, 54), FaceKind.Regular, true, patQuad, 100);
        Face b1 = new(new Rectangle(80, 200, 40, 54), FaceKind.Regular, false, patIso, 100);
        Face b2 = new(new Rectangle(120, 200, 40, 54), FaceKind.Regular, false, patIso, 100);
        Face b3 = new(new Rectangle(160, 200, 40, 54), FaceKind.Regular, false, patIso, 100);
        Face b4 = new(new Rectangle(200, 200, 40, 54), FaceKind.Regular, false, patIso, 100);
        Face rowEndB = new(new Rectangle(300, 200, 40, 54), FaceKind.Regular, true, patQuad, 100);

        Move[] rowMoves = MovePlanner.Find(new BoardView(Theme.Tranquility, [isoA, isoB, rowEndA, b1, b2, b3, b4, rowEndB], 40), GameMode.DailyClassic, default);
        Assert.NotEmpty(rowMoves);
        Assert.Equal((rowEndA.Center, rowEndB.Center), (rowMoves[0].A, rowMoves[0].B));
    }

    [Fact]
    public void PlannerPrioritizesUnblockingStackCoveringBuriedLightning()
    {
        var patA = new float[22 * 28 * 3];
        var patB = new float[patA.Length];
        for (int i = 15; i < 600; i += 3)
        {
            patA[i] = -150;
            patB[i + 1] = -150;
        }

        var urgent = new LightningCounter(210, 6);
        // Buried lightning at (200,200), covered by blocked tile (205,195), which is blocked on left by coverBlocker (165,195).
        var buriedLt = new Face(new Rectangle(200, 200, 40, 54), FaceKind.Lightning, false, patA, 100) { Lightning = urgent };
        var coverTile = new Face(new Rectangle(205, 195, 40, 54), FaceKind.Regular, false, patA, 100);
        var coverBlocker = new Face(new Rectangle(165, 195, 40, 54), FaceKind.Regular, true, patB, 100);
        var coverPartner = new Face(new Rectangle(500, 380, 40, 54), FaceKind.Regular, true, patB, 100);
        // Unrelated pair far away.
        var farA = new Face(new Rectangle(40, 400, 40, 54), FaceKind.Regular, true, patA, 100);
        var farB = new Face(new Rectangle(120, 400, 40, 54), FaceKind.Regular, true, patA, 100);

        var board = new BoardView(Theme.Tranquility, [farA, farB, buriedLt, coverTile, coverBlocker, coverPartner], 40);
        Move[] moves = MovePlanner.Find(board, GameMode.LightningTiles, default, [urgent], [buriedLt]);
        Assert.NotEmpty(moves);
        Assert.Equal((coverBlocker.Center, coverPartner.Center), (moves[0].A, moves[0].B));
    }

    [Fact]
    public void PlannerRewardsImmediateComboUnlockOverIsolatedPair()
    {
        var patA = new float[22 * 28 * 3];
        var patB = new float[patA.Length];
        var patC = new float[patA.Length];
        for (int i = 15; i < 600; i += 3)
        {
            patA[i] = -150;
            patB[i + 1] = -150;
            patC[i + 2] = -150;
        }

        // Pair (unlockA, unlockB) touches a blocked patC tile that already has a free patC partner on the board.
        // Pair (otherA, otherB) also touches 1 blocked tile, but that blocked tile has NO free partner.
        Face unlockA = new(new Rectangle(100, 120, 40, 54), FaceKind.Regular, true, patA, 100);
        Face blockedWithFreePartner = new(new Rectangle(140, 120, 40, 54), FaceKind.Regular, false, patC, 100);
        Face unlockB = new(new Rectangle(300, 120, 40, 54), FaceKind.Regular, true, patA, 100);
        Face freePartnerC = new(new Rectangle(420, 120, 40, 54), FaceKind.Regular, true, patC, 100);

        Face otherA = new(new Rectangle(100, 320, 40, 54), FaceKind.Regular, true, patB, 100);
        Face blockedNoPartner = new(new Rectangle(140, 320, 40, 54), FaceKind.Regular, false, patA, 100);
        Face otherB = new(new Rectangle(300, 320, 40, 54), FaceKind.Regular, true, patB, 100);

        // Make blockedNoPartner have a 4th distinct pattern so it has no free partner.
        var patD = new float[patA.Length];
        for (int i = 15; i < 600; i += 3) { patD[i] = -100; patD[i + 2] = -100; }
        blockedNoPartner = blockedNoPartner with { Pattern = patD };

        var board = new BoardView(Theme.Tranquility,
            [otherA, blockedNoPartner, otherB, unlockA, blockedWithFreePartner, unlockB, freePartnerC], 40);
        Move[] moves = MovePlanner.Find(board, GameMode.DailyClassic, default);
        Assert.NotEmpty(moves);
        Assert.Equal((unlockA.Center, unlockB.Center), (moves[0].A, moves[0].B));
    }

    [Fact]
    public void CompareRejectsTilesThatShareOnlyBottomHalf()
    {
        float[] tileA = new float[22 * 28 * 3];
        float[] tileB = new float[tileA.Length];
        // Identical bottom half (rows 14..25, like the red '萬' character).
        for (int y = 14; y < 26; y++)
        for (int x = 4; x < 18; x++)
        {
            int i = (y * 22 + x) * 3;
            tileA[i] = tileB[i] = -160;
        }
        // Completely different top half (rows 3..12, like '二' vs '八').
        for (int y = 4; y < 12; y++)
        for (int x = 5; x < 17; x++)
        {
            int i = (y * 22 + x) * 3;
            if (y is 5 or 10) tileA[i + 2] = -130;
            if (x is 7 or 14) tileB[i + 2] = -130;
        }

        double dist = BoardReader.Compare(tileA, tileB);
        Assert.True(dist > .25, $"Expected regional mismatch > 0.25, got {dist:0.000}");
    }

    [Fact]
    public void StandardTileLimitKeepsAWeakCandidateForLastResort()
    {
        float[] patA = new float[22 * 28 * 3];
        float[] patB = new float[patA.Length];
        for (int y = 3; y < 25; y++)
        for (int x = 4; x < 18; x++)
        {
            int i = (y * 22 + x) * 3;
            patA[i] = patB[i] = -140;
            if (x >= 12) patB[i + 1] = -168;
        }
        double dist = BoardReader.Compare(patA, patB);
        Assert.InRange(dist, .20, .25);

        Face a = MakeFace(40, FaceKind.Regular, true, patA);
        Face b = MakeFace(140, FaceKind.Regular, true, patB);
        Face trusted = MakeFace(240, FaceKind.Regular, true, patA);
        var board = new BoardView(Theme.Tranquility, [a, b, trusted], 40);
        Move[] normal = MovePlanner.Find(board, GameMode.DailyClassic, default, recovery: false);
        Move[] recovery = MovePlanner.Find(board, GameMode.DailyClassic, default, recovery: true);
        Assert.Equal((a.Center, trusted.Center), (normal[0].A, normal[0].B));
        Assert.False(normal[0].Uncertain);
        Assert.Contains(normal, move => move.Uncertain);
        Assert.Equal((a.Center, trusted.Center), (recovery[0].A, recovery[0].B));
        Assert.False(recovery[0].Uncertain);
    }

    [Fact]
    public void BoardSolverAvoidsDeadEndTrapUsingLookahead()
    {
        float[] patA = new float[22 * 28 * 3];
        float[] patB = new float[patA.Length];
        float[] patC = new float[patA.Length];
        for (int i = 15; i < 600; i += 3)
        {
            patA[i] = -150;
            patB[i + 1] = -150;
            patC[i + 2] = -150;
        }

        // Row 1 (y=120): [A1(free)] [B1(blocked)] [C1(blocked)] [A2(free)]
        // Row 2 (y=260): [A3(free)]
        // Row 3 (y=400): [B2(free)] [C2(blocked)] [B3(blocked)] -> actually simple 6-tile trap:
        // Three free A's: A_left (x=100,y=120) blocks B1 (x=140,y=120) which blocks C1 (x=180,y=120);
        // right side of C1 is blocked by B2 (x=220,y=120,free) -> wait: make A_trap have higher immediate Benefit
        // while leaving A_good stranded, vs pairing (A_left, A_good) which clears all 6 tiles!
        // Specifically:
        // Row 1 (y=120): A_left(100,free), B1(140,blocked), A_mid(180,blocked), B2(220,free)
        // Row 2 (y=280): A_iso(100,free)
        // Row 3 (y=400): dummy blocker row? Simpler:
        // 6 tiles total:
        //   Row 1 (y=120): A1(100,free) | B1(140,blocked) | C1(180,blocked) | B2(220,free)
        //   Row 2 (y=260): C2(100,free) | A2(140,blocked)
        // Wait: A1 & A3(340,260,free), B2 & B3(340,400,free).
        // Let's construct a clean 6-tile board with 3 pairs (A, B, C):
        //   A1(100,120,free) - B1(140,120,blocked) - C1(180,120,blocked) - A2(220,120,free)
        //   B2(400,120,free)
        //   C2(400,260,free)
        // Here ONLY A1+A2 is available. Let's give TWO choices at start:
        // Choice 1 (TRAP): A1(100,120,free) + A_trap(300,320,free) -> leaves A2(180,120) trapped behind B1 & B2!
        // Choice 2 (WIN):  A1(100,120,free) + A2(220,120,free) -> frees B1(140,120) and B2(180,120) -> clears all 4 tiles!
        // Even cleaner 4-tile + 2-tile trap:
        //   Row 1 (y=120): A1(100,free), B1(140,blocked), B2(180,blocked), A2(220,free)
        //   Row 2 (y=260): A3(100,free), A4(220,free) -> wait that's 4 A's.
        //   Make B1 sit on Row 1 between A1(100,free) and C1(180,free):
        //   Row 1 (y=120): A1(100,free), B1(140,blocked), A2(180,blocked), C1(220,free)
        //   Row 2 (y=260): A3(100,free), C2(220,free)
        //   Row 3 (y=400): B2(100,free)
        // Look at the 2 starting moves:
        //   Move 1: A1+A3 -> removes A1 and A3, leaving A2(180,120) with NO partner! Only C1+C2 and B1+B2 left -> A2 stranded (5/7 cleared, DEAD END)!
        //   Move 2: C1+C2 -> frees A2(180,120) -> then A2+A3 (or A1+A2) -> frees B1 -> B1+B2 -> leaves A1+A3 -> ALL 6/6? (Wait 7 tiles is odd; make 6 tiles: A1, B1, A2, C1, B2, C2 -> only C1+C2 is available! To have 2 moves at start with 6 tiles, we need 2 pairs: A1+A3 and C1+C2, with B1+B2 blocked, total 8 tiles: A1,A2,A3,A4 is 4 A's!
        //   YES! 6 tiles with 3 pairs where 2 pairs are initially free:
        //   Row 1 (y=120): A1(100,free) | B1(140,blocked) | C1(180,blocked) | A2(220,free) -> B1 & C1 are blocked.
        //   Wait: if A1+A2 is free, and B2+B3? No, 8 tiles:
        //   Row 1 (y=120): A1(100,free) | B1(140,blocked) | C1(180,blocked) | B2(220,free)
        //   Row 2 (y=260): A2(100,free) | A3(140,blocked) | C2(180,free)
        //   Wait: make Row 1 have 3 tiles: [A1(100,free)] [B1(140,blocked)] [A2(180,free)]
        //   Row 2: [A3(100,free)] (isolated) -> A1+A3 removes A1 (frees B1) & A3, leaving A2 stranded (odd)!
        //   Wait: 6 tiles = 3 pairs: A1,A2,B1,B2,C1,C2.
        //   If A1,A2,A3,A4 (4 A's) + B1,B2 (2 B's) = 6 tiles:
        //   Row 1 (y=120): A1(100,free) | B1(140,blocked) | A2(180,free)
        //   Row 2 (y=260): A3(100,free) | B2(140,blocked) | A4(180,free)
        //   Wait: if you pick (A1,A3), B1 and B2 are BOTH free -> B1+B2 -> A2+A4 -> ALL 6 CLEARED!
        //   What if Row 2 is: [A3(100,free)] [C1(140,blocked)] [C2(180,blocked)] [A4(220,free)]? No, C1 & C2 can't be freed if only one side opens.
        //   AHA! Two copies of the same tile trapped in one row:
        //   Row 1 (y=120): A1(100,free) | B1(140,blocked) | B2(180,blocked) | C1(220,free)
        //   Row 2 (y=260): A2(100,free) | C2(220,free)
        //   Wait: BOTH A1+A2 and C1+C2 work in order. To make ONE a dead-end trap:
        //   Put A1 on TOP of B1, and C1 blocking A2!
        //   Row 1 (y=120): C1(100,free) | B1(140,blocked) | B2(180,blocked) | A1(220,free)
        //   Row 2 (y=260): A2(100,free) | A3(140,blocked) | A4(180,free)
        //   Still 2 pairs. Simplest 6-tile dead-end trap with 3 copies of A visible:
        //   Row 1 (y=120): A1(100,free) | A2(140,blocked) | B1(180,blocked) | A3(220,free)
        //   Row 2 (y=260): B2(100,free) | A4(220,free)
        //   Check ALL 3 starting A-pairs:
        //   - (A1, A4): frees A2, leaving A2+A3 free -> frees B1 -> B1+B2 -> ALL 6 CLEARED!
        //   - (A1, A3): frees A2 AND B1 -> B1+B2 -> A2+A4 -> ALL 6 CLEARED!
        //   - (A3, A4): frees B1 -> B1+B2 -> frees A2 -> A1+A2 -> ALL 6 CLEARED!
        //   To make (A3, A4) a DEAD END: put B1 between A1 and A2, and B2 between A3 and A4!
        //   Row 1 (y=120): A1(100,free) | B1(140,blocked) | B2(180,blocked) | A2(220,free)
        //   Here if you pick (A1, A3) where A3 is isolated at (400,260,free) and A4 is at (400,380,free):
        //   Wait: if you pick (A3, A4) -> B1 & B2 are still blocked by A1 & A2, then A1+A2 frees both -> still solvable!
        //   Why does Mahjong dead-end? When two copies of B are stacked/trapped:
        //   Row 1 (y=120): A1(100,free) | B1(140,blocked) | A2(180,blocked) | B2(220,free) -> only 1 A free.
        //   Add A3(400,260,free) and B3(400,380,free), and A4(480,260,free) and B4(480,380,free):
        //   - Trap move (A3, A4) has 4-of-a-kind? No, only 3 free A's (A1, A3, A4)!
        //   - If you play (A3, A4), A1 stays -> must play B2+B3? Wait: put B1 & B2 BOTH blocked:
        //     Row 1 (y=120): A1(100,free) | B1(140,blocked) | B2(180,blocked) | A2(220,blocked) | C1(260,free)
        //     Row 2 (y=260): A3(100,free) | A4(220,free) | C2(340,free)
        //     Wait: if you play (A3, A4), A1 & A2 are STILL left, and C1+C2 frees A2 -> A1+A2 -> B1+B2 -> still solvable!
        //   AHA! Put A1 & A2 on the SAME side of B1:
        //     Row 1 (y=120): A1(100,free) | B1(140,blocked) | A2(180,blocked) | C1(220,blocked) | C2(260,free)
        //     Wait: C1 & C2 can't pair if C1 is blocked by C2!
        //   YES!! THAT'S THE CLASSIC MAHJONG TRAP:
        //     Row 1 (y=120): A1(100,free) | B1(140,blocked) | B2(180,blocked) | C1(220,free)
        //     Wait, even simpler: 4 tiles in a row where the 2 inner tiles are the SAME suit B1, B2:
        //     Row 1 (y=120): [A1(100,free)] [B1(140,blocked)] [B2(180,blocked)] [A2(220,free)]  (only solvable if BOTH A1 and A2 are removed!)
        //     AND put A3(400,260,free) and B3? No, just 3 free A's + 1 blocked A4:
        //     Row 1 (y=120): [A1(100,free)] [B1(140,blocked)] [B2(180,blocked)] [A2(220,free)]
        //     Row 2 (y=260): [A3(100,free)] [A4(140,blocked)] [C1(180,blocked)] [C2(220,free)] -> C1 blocked by A4 & C2!
        //     Now look at the 3 starting A-pairs: (A1,A2), (A1,A3), (A2,A3):
        //     - If you play (A1, A2): Row 1 clears (B1+B2), leaving Row 2: [A3] [A4] [C1] [C2] -> A3 is free, A4 is blocked on BOTH sides! DEAD END (only 2 moves, 4 tiles left)!
        //     - If you play (A1, A3): frees A4 on Row 2 -> A2+A4 frees B2 & C1 -> B1+B2 -> C1+C2 -> ALL 8 TILES CLEARED (4 moves)!
        Face a1 = new(new Rectangle(100, 120, 40, 54), FaceKind.Regular, true, patA, 100);
        Face b1 = new(new Rectangle(140, 120, 40, 54), FaceKind.Regular, false, patB, 100);
        Face b2 = new(new Rectangle(180, 120, 40, 54), FaceKind.Regular, false, patB, 100);
        Face a2 = new(new Rectangle(220, 120, 40, 54), FaceKind.Regular, true, patA, 100);

        Face a3 = new(new Rectangle(100, 260, 40, 54), FaceKind.Regular, true, patA, 100);
        Face a4 = new(new Rectangle(140, 260, 40, 54), FaceKind.Regular, false, patA, 100);
        Face c1 = new(new Rectangle(180, 260, 40, 54), FaceKind.Regular, false, patC, 100);
        Face c2 = new(new Rectangle(220, 260, 40, 54), FaceKind.Regular, true, patC, 100);

        var board = new BoardView(Theme.Tranquility, [a1, b1, b2, a2, a3, a4, c1, c2], 40);
        Move[] moves = MovePlanner.Find(board, GameMode.DailyClassic, default);
        Assert.NotEmpty(moves);
        // (a1, a2) is a dead-end trap; winning first move must involve a3 (either a1+a3 or a2+a3).
        Assert.True(moves[0].First == a3 || moves[0].Second == a3,
            $"Expected winning move involving a3, got ({moves[0].A}) + ({moves[0].B})");
    }

    [Fact]
    public void BoardSolverFindsMinimumMovePathForUrgentLightning()
    {
        float[] patA = new float[22 * 28 * 3];
        float[] patB = new float[patA.Length];
        float[] patC = new float[patA.Length];
        for (int i = 15; i < 600; i += 3)
        {
            patA[i] = -150;
            patB[i + 1] = -150;
            patC[i + 2] = -150;
        }

        var urgent = new LightningCounter(210, 4);
        // Urgent lightning pair: lt1 (free at 420,120) and lt2 (blocked on left by blockerA, right by blockerC).
        // blockerA is free and matches partnerA -> 1 move frees lt2, 2nd move clears urgent pair!
        // Meanwhile an unrelated pair (isoB1, isoB2) has more adjacent non-lightning tiles.
        Face blockerA = new(new Rectangle(100, 120, 40, 54), FaceKind.Regular, true, patA, 100);
        Face lt2 = new(new Rectangle(140, 120, 40, 54), FaceKind.Lightning, false, patC, 100) { Lightning = urgent };
        Face blockerC = new(new Rectangle(180, 120, 40, 54), FaceKind.Regular, true, patC, 100);
        Face partnerA = new(new Rectangle(420, 260, 40, 54), FaceKind.Regular, true, patA, 100);
        Face lt1 = new(new Rectangle(420, 120, 40, 54), FaceKind.Lightning, true, patC, 100) { Lightning = urgent };

        Face isoB1 = new(new Rectangle(100, 340, 40, 54), FaceKind.Regular, true, patB, 100);
        Face isoB2 = new(new Rectangle(220, 340, 40, 54), FaceKind.Regular, true, patB, 100);

        var board = new BoardView(Theme.Tranquility, [isoB1, isoB2, blockerA, lt2, blockerC, partnerA, lt1], 40);
        Move[] moves = MovePlanner.Find(board, GameMode.LightningTiles, default, [urgent], [lt1, lt2]);
        Assert.NotEmpty(moves);
        Assert.Equal((blockerA.Center, partnerA.Center), (moves[0].A, moves[0].B));
    }

    [Fact]
    public void CanonicalSlotHashIsOrderIndependent()
    {
        ulong s1 = GamePlayer.Mix64(1);
        ulong s2 = GamePlayer.Mix64(2);
        ulong s3 = GamePlayer.Mix64(3);
        ulong s4 = GamePlayer.Mix64(4);
        Assert.Equal((s1 ^ s2) ^ (s3 ^ s4), (s3 ^ s4) ^ (s1 ^ s2));
        Assert.Equal((s1 ^ s2) ^ (s3 ^ s4), (s1 ^ s3) ^ (s2 ^ s4));
        Assert.NotEqual(s1 ^ s2, s3 ^ s4);
    }

    [Fact]
    public void LightningAvailabilityDetectsSandwichedTileAcrossBevelGap()
    {
        var counter = new LightningCounter(270, 47);
        var lt = new Face(new Rectangle(513, 845, 55, 77), FaceKind.Lightning, true, [], 150) { Lightning = counter };
        var left = new Face(new Rectangle(447, 837, 56, 76), FaceKind.Regular, true, [], 190);  // 10px bevel gap
        var right = new Face(new Rectangle(574, 845, 57, 77), FaceKind.Regular, false, [], 150); // 6px gap
        Assert.False(BoardReader.IsLightningAvailable(lt, [left, lt, right]));
    }

    [Fact]
    public void RaisedLightningBetweenLowerTilesStaysAvailable()
    {
        var counter = new LightningCounter(214, 20);
        var lightning = new Face(new Rectangle(220, 222, 84, 113), FaceKind.Lightning, true, [], 140) { Lightning = counter };
        var five = new Face(new Rectangle(130, 246, 84, 112), FaceKind.Regular, false, [], 130);
        var flower = new Face(new Rectangle(316, 250, 80, 109), FaceKind.Green, false, [], 120);
        using var bmp = new Bitmap(520, 420);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(30, 45, 79));
            using var lower = new SolidBrush(Color.FromArgb(150, 150, 152));
            using var cap = new SolidBrush(Color.FromArgb(90, 110, 140));
            using var rim = new SolidBrush(Color.FromArgb(210, 220, 230));
            using var glow = new SolidBrush(Color.FromArgb(150, 175, 205));
            g.FillRectangle(lower, five.Bounds);
            g.FillRectangle(lower, flower.Bounds);
            g.FillRectangle(cap, lightning.Bounds.Left, 198, lightning.Bounds.Width, 20);
            g.FillRectangle(rim, lightning.Bounds.Left, lightning.Bounds.Top, lightning.Bounds.Width, 8);
            g.FillRectangle(glow, lightning.Bounds.Left, lightning.Bounds.Top + 8, lightning.Bounds.Width, lightning.Bounds.Height - 8);
        }
        var image = new PixelImage(bmp);
        Assert.True(BoardReader.IsLightningAvailable(lightning, [five, lightning, flower], image));

        var sameLeft = five with { Bounds = new Rectangle(130, 198, 84, 137) };
        var sameRight = flower with { Bounds = new Rectangle(310, 198, 80, 137) };
        Assert.False(BoardReader.IsLightningAvailable(lightning, [sameLeft, lightning, sameRight], image));
    }

    [Fact]
    public void BrightLightningStaysPlayableWhenGeometrySaysSandwiched()
    {
        var brightCounter = new LightningCounter(214, 27);
        var darkCounter = new LightningCounter(0, 13);
        var sandwiched = new Face(new Rectangle(180, 80, 80, 108), FaceKind.Lightning, true, [], 140) { Lightning = brightCounter };
        var open = new Face(new Rectangle(420, 80, 80, 108), FaceKind.Lightning, true, [], 140) { Lightning = brightCounter };
        var dark = new Face(new Rectangle(420, 220, 80, 108), FaceKind.Lightning, true, [], 140) { Lightning = darkCounter };
        var left = new Face(new Rectangle(96, 80, 80, 108), FaceKind.Regular, true, [], 190);
        var right = new Face(new Rectangle(264, 80, 80, 108), FaceKind.Regular, false, [], 120);
        var dim = new Face(new Rectangle(40, 220, 80, 108), FaceKind.Regular, false, [], 120);
        using var bmp = new Bitmap(640, 400);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(30, 45, 79));
            using var lit = new SolidBrush(Color.FromArgb(150, 180, 215));
            using var unlit = new SolidBrush(Color.FromArgb(30, 40, 55));
            g.FillRectangle(lit, sandwiched.Bounds);
            g.FillRectangle(lit, open.Bounds);
            g.FillRectangle(unlit, dark.Bounds);
        }
        var image = new PixelImage(bmp);
        Face[] faces = [left, sandwiched, right, open, dark, dim];
        Assert.True(BoardReader.IsLightningAvailable(sandwiched, faces, image));
        Assert.True(BoardReader.IsLightningAvailable(open, faces, image));
        Assert.False(BoardReader.IsLightningAvailable(dark, faces, image));

        Face[] noHighlight = faces.Select(f => f.Kind == FaceKind.Regular ? f with { Available = true } : f).ToArray();
        Assert.False(BoardReader.IsLightningAvailable(sandwiched, noHighlight, image));
    }

    [Fact]
    public void BrightLightningMatchesFreeTilesWhenEveryLightningIsLit()
    {
        var counter = new LightningCounter(100, 4);
        var sandwiched = new Face(new Rectangle(180, 80, 80, 108), FaceKind.Lightning, true, [], 140) { Lightning = counter };
        var open = new Face(new Rectangle(420, 80, 80, 108), FaceKind.Lightning, true, [], 140) { Lightning = counter };
        var left = new Face(new Rectangle(96, 80, 80, 108), FaceKind.Regular, true, [], 190);
        var right = new Face(new Rectangle(264, 80, 80, 108), FaceKind.Regular, false, [], 120);
        var dim = new Face(new Rectangle(40, 240, 80, 108), FaceKind.Regular, false, [], 120);
        using var bmp = new Bitmap(640, 400);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(30, 45, 79));
            using var lit = new SolidBrush(Color.FromArgb(155, 185, 205));
            using var freeFace = new SolidBrush(Color.FromArgb(200, 205, 200));
            using var blockedFace = new SolidBrush(Color.FromArgb(108, 110, 108));
            g.FillRectangle(lit, sandwiched.Bounds);
            g.FillRectangle(lit, open.Bounds);
            g.FillRectangle(freeFace, left.Bounds);
            g.FillRectangle(blockedFace, right.Bounds);
            g.FillRectangle(blockedFace, dim.Bounds);
        }
        var image = new PixelImage(bmp);
        Face[] faces = [left, sandwiched, right, open, dim];
        Assert.True(BoardReader.IsLightningAvailable(sandwiched, faces, image));
        Assert.True(BoardReader.IsLightningAvailable(open, faces, image));
    }

    [Fact]
    public void BoardReaderMarksTopShadowedThreeDotTileAsAvailable()
    {
        using var bmp = new Bitmap(900, 600);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(40, 60, 100));
            const int tx = 360, ty = 220, tw = 77, th = 105;
            using var face = new SolidBrush(Color.FromArgb(228, 228, 228));
            using var bevelShadow = new SolidBrush(Color.FromArgb(135, 95, 75));
            using var dot = new SolidBrush(Color.FromArgb(45, 75, 145));
            g.FillRectangle(face, tx, ty, tw, th);
            // Simulate top-edge 3D bevel shadow from an upper tile.
            g.FillRectangle(bevelShadow, tx, ty, tw, 14);
            // Simulate diagonal 3-dot circles covering top-left, center, bottom-right.
            g.FillEllipse(dot, tx + 6, ty + 10, 24, 24);
            g.FillEllipse(dot, tx + 26, ty + 40, 24, 24);
            g.FillEllipse(dot, tx + 48, ty + 74, 24, 24);
        }

        var view = new BoardReader().Read(new PixelImage(bmp), new Rectangle(0, 80, 900, 500),
            Theme.Tranquility, TileStyle.Standard, default, allowGold: false);
        Face? detected = view.Faces.FirstOrDefault(f => Math.Abs(f.Center.X - 398) < 25);
        Assert.NotNull(detected);
        Assert.True(detected!.Available);
    }

    [Fact]
    [Trait("Requires", "WindowsOcr")]
    public void LightningReaderDetectsBrightGlowingGreenLightningTile()
    {
        var greenCounter = new LightningCounter(99, 19);
        var redCounter = new LightningCounter(4, 31);
        LightningCounter[] counters = [greenCounter, redCounter];
        var reader = new GameTextReader();

        using var bmp = new Bitmap(300, 300);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(40, 60, 100));
            // Real glowing green lightning tile: dark top (lightness ~48), bright mint glow bottom (RGB 190,214,174 -> lightness 193),
            // plus white countdown strokes in the top-left corner.
            using var darkTop = new SolidBrush(Color.FromArgb(45, 55, 42));
            using var midGlow = new SolidBrush(Color.FromArgb(172, 202, 155));
            using var brightGlow = new SolidBrush(Color.FromArgb(190, 214, 174));
            g.FillRectangle(darkTop, 40, 40, 64, 34);
            g.FillRectangle(midGlow, 40, 74, 64, 24);
            g.FillRectangle(brightGlow, 40, 98, 64, 28);
            g.FillRectangle(Brushes.White, 45, 45, 16, 12);

            // Empty dark-blue board background hole (no white corner digits) -> must NOT match as lightning.
            using var blueBg = new SolidBrush(Color.FromArgb(30, 52, 92));
            g.FillRectangle(blueBg, 40, 160, 64, 86);
            // A neighboring face can add white pixels in the countdown corner of a gap.
            g.FillRectangle(blueBg, 160, 160, 64, 86);
            g.FillRectangle(Brushes.White, 164, 164, 16, 12);

            // Regular white tile with a green bamboo spot at bottom -> must NOT match as lightning.
            using var whiteFace = new SolidBrush(Color.FromArgb(230, 230, 230));
            g.FillRectangle(whiteFace, 160, 40, 64, 86);
            g.FillRectangle(midGlow, 170, 95, 44, 24);
        }

        var img = new PixelImage(bmp);
        var ltRect = new Rectangle(40, 40, 64, 86);
        var bgHoleRect = new Rectangle(40, 160, 64, 86);
        var regRect = new Rectangle(160, 40, 64, 86);
        var blueCounter = new LightningCounter(217, 58);

        int hue = LightningReader.FaceHue(img, ltRect);
        Assert.InRange(hue, 90, 110);
        Assert.Equal(greenCounter, LightningReader.ReadTile(img, ltRect, counters, reader, default));
        Assert.Null(LightningReader.ReadTile(img, bgHoleRect, [blueCounter, greenCounter], reader, default));
        Assert.Null(LightningReader.ReadTile(img, new Rectangle(160, 160, 64, 86), [blueCounter], reader, default));
        Assert.Null(LightningReader.ReadTile(img, regRect, counters, reader, default));
    }

    [Fact]
    public void ResultDismissHandlesChallengeIncompleteDialog()
    {
        using var bmp = new Bitmap(1500, 1166);
        var homeBox = new Rectangle(680, 845, 90, 42);
        TextWord[][] lines =
        [
            [new TextWord("挑战未完成！", new Rectangle(420, 200, 260, 48))],
            [new TextWord("时间已耗尽", new Rectangle(480, 680, 160, 36))],
            [new TextWord("再试一次", new Rectangle(280, 845, 130, 42)), new TextWord("主页", homeBox)],
            [new TextWord("想要关闭广告？", new Rectangle(1150, 740, 260, 36))]
        ];
        var screen = new GameScreen(new PixelImage(bmp), lines);
        Assert.Equal(homeBox, screen.ResultDismiss());
    }

    [Theory]
    [InlineData("已获得铜奖徽章！")]
    [InlineData("已获得银奖徽章！")]
    [InlineData("已获得金奖徽章！")]
    [InlineData("已获得钻石徽章！")]
    [InlineData("已获得完美徽章！")]
    public void ResultDismissClosesAMonthlyBadge(string title)
    {
        using var bitmap = new Bitmap(1500, 1166);
        var close = new Rectangle(980, 900, 120, 48);
        var screen = new GameScreen(new PixelImage(bitmap),
        [
            [new TextWord(title, new Rectangle(420, 280, 460, 48))],
            [new TextWord("真棒！你已经赢取了徽章！", new Rectangle(400, 700, 520, 40))],
            [new TextWord("关闭", close)],
            [new TextWord("想要关闭广告？", new Rectangle(1180, 740, 260, 36))]
        ]);
        Assert.Equal(close, screen.ResultDismiss());
    }

    [Fact]
    public void ApplyMatchGoalOverridesTruncatedRatioTarget()
    {
        var overridden = HudReader.ApplyMatchGoal("在 3:10 内进行 47 次匹配！", 0, 4);
        Assert.Equal((null, 47), overridden);

        var noisy = HudReader.ApplyMatchGoal("行47认匹配！", 4, 4);
        Assert.Equal((null, 47), noisy);

        var matching = HudReader.ApplyMatchGoal("在 3:10 内进行 47 次匹配！", 4, 47);
        Assert.Equal((4, 47), matching);

        var missing = HudReader.ApplyMatchGoal("", 4, 47);
        Assert.Equal((4, 47), missing);
    }

    [Fact]
    [Trait("Requires", "WindowsOcr")]
    public void ReadScaledTextHandlesClippedRegions()
    {
        using var bmp = new Bitmap(320, 80);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(14, 72, 86));
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Microsoft YaHei", 20, FontStyle.Bold);
            g.DrawString("十二月 11", font, Brushes.White, 40, 20);
        }
        var img = new PixelImage(bmp);
        var reader = new GameTextReader();
        Assert.Equal("", reader.ReadScaledText(img, new Rectangle(400, 100, 40, 20), default));
        string text = GameScreen.Clean(reader.ReadScaledText(img, new Rectangle(-10, -10, 340, 100), default, scale: 2));
        Assert.Contains("十二月11", text);
    }

    [Fact]
    public void TopShadowedGoldenTileRemainsAvailableWhileBlockedGoldenTileStaysUnavailable()
    {
        using var bmp = new Bitmap(700, 420);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(24, 42, 76));
            // 1. Free golden tile with a neighbor drop-shadow over its top 18%.
            using var shadowGold = new SolidBrush(Color.FromArgb(190, 178, 88));
            using var brightGold = new SolidBrush(Color.FromArgb(245, 208, 82));
            g.FillRectangle(brightGold, 80, 120, 62, 84);
            g.FillRectangle(shadowGold, 80, 120, 62, 16);

            // 2. Blocked dark golden tile.
            using var darkGold = new SolidBrush(Color.FromArgb(165, 132, 24));
            g.FillRectangle(darkGold, 220, 120, 62, 84);

            // 3. Free orange Amber season tile (R - G > 55).
            using var amber = new SolidBrush(Color.FromArgb(244, 152, 52));
            g.FillRectangle(amber, 360, 120, 62, 84);
        }

        var board = new BoardReader().Read(new PixelImage(bmp), new Rectangle(0, 40, 700, 360),
            Theme.Tranquility, TileStyle.Standard, default, allowGold: true);
        Face? freeGold = board.Faces.FirstOrDefault(f => Math.Abs(f.Center.X - 111) < 12);
        Face? blockedGold = board.Faces.FirstOrDefault(f => Math.Abs(f.Center.X - 251) < 12);
        Face? amberTile = board.Faces.FirstOrDefault(f => Math.Abs(f.Center.X - 391) < 12);

        Assert.NotNull(freeGold);
        Assert.Equal(FaceKind.Gold, freeGold.Kind);
        Assert.True(freeGold.Available);

        Assert.NotNull(blockedGold);
        Assert.Equal(FaceKind.Gold, blockedGold.Kind);
        Assert.False(blockedGold.Available);

        Assert.NotNull(amberTile);
        Assert.Equal(FaceKind.Amber, amberTile.Kind);
    }

    [Fact]
    [Trait("Requires", "WindowsOcr")]
    public void PulsingLightningTileWithRedUrgentDigitMatchesCounter()
    {
        var reader = new GameTextReader();
        var greenCounter = new LightningCounter(100, 4);
        using var bmp = new Bitmap(260, 220);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(30, 50, 88));
            using var pulseTop = new SolidBrush(Color.FromArgb(148, 174, 134));
            using var pulseBot = new SolidBrush(Color.FromArgb(156, 192, 136));
            g.FillRectangle(pulseTop, 40, 40, 68, 44);
            g.FillRectangle(pulseBot, 40, 84, 68, 48);
            using var redInk = new SolidBrush(Color.FromArgb(245, 10, 10));
            g.FillRectangle(redInk, 46, 46, 14, 16);
        }

        var img = new PixelImage(bmp);
        var rect = new Rectangle(40, 40, 68, 92);
        int hue = LightningReader.FaceHue(img, rect);
        Assert.InRange(hue, 80, 120);
        Assert.Equal(greenCounter, LightningReader.ReadTile(img, rect, [greenCounter], reader, default));
    }

    [Fact]
    public void NoMovesDialogRecognizesLightningExplosionWarning()
    {
        var continueBox = new Rectangle(420, 690, 160, 46);
        TextWord[][] lines =
        [
            [new TextWord("闪电手牌即将爆炸！", new Rectangle(490, 450, 320, 46))],
            [new TextWord("继续游戏", continueBox), new TextWord("结束游戏", new Rectangle(920, 690, 160, 46))]
        ];
        NoMovesDialog modal = HudReader.ParseNoMovesDialog(lines, 1500);
        Assert.True(modal.Present);
        Assert.False(modal.UndoesLastPair);
        Assert.NotNull(modal.ContinueButton);
        Assert.True(continueBox.Contains(modal.ContinueButton!.Value));
    }

    [Fact]
    public void ThreeOfAKindAndZeroUnlockHeuristicsPreferStrategicPair()
    {
        var patA = new float[22 * 28 * 3];
        var patB = new float[22 * 28 * 3];
        for (int i = 0; i < patA.Length; i += 3) { patA[i] = -120; patB[i + 2] = -120; }

        // 3 free copies of patA: t1 & t2 unlock blocked tiles underneath, t3 unlocks nothing.
        // Plus a zero-unlock pair of patB.
        var t1 = new Face(new Rectangle(100, 200, 44, 60), FaceKind.Regular, true, patA, 150);
        var t2 = new Face(new Rectangle(200, 200, 44, 60), FaceKind.Regular, true, patA, 150);
        var t3 = new Face(new Rectangle(300, 200, 44, 60), FaceKind.Regular, true, patA, 150);
        var under1 = new Face(new Rectangle(104, 204, 44, 60), FaceKind.Regular, false, patB, 110);
        var under2 = new Face(new Rectangle(204, 204, 44, 60), FaceKind.Regular, false, patB, 110);
        var hold1 = new Face(new Rectangle(460, 200, 44, 60), FaceKind.Regular, true, patB, 150);
        var hold2 = new Face(new Rectangle(560, 200, 44, 60), FaceKind.Regular, true, patB, 150);

        var board = new BoardView(Theme.Tranquility, [t1, t2, t3, under1, under2, hold1, hold2], 44);
        Move[] moves = MovePlanner.Find(board, GameMode.DailyClassic, default);
        Assert.NotEmpty(moves);
        Assert.Equal((t1.Center, t2.Center), (moves[0].A, moves[0].B));
        int holdIdx = Array.FindIndex(moves, m => m.A == hold1.Center && m.B == hold2.Center);
        Assert.True(holdIdx > 0, "Zero-unlock holding pair should rank below the unlocking strategic pair.");
        // Removing t2+t3 strands t1 (which covers under1), so it must rank below t1+t2.
        int badThreeIdx = Array.FindIndex(moves, m => m.A == t2.Center && m.B == t3.Center);
        Assert.True(badThreeIdx > 0);
    }

    [Fact]
    public void ScoreAttackPrefersContinuingActiveSuitChain()
    {
        // Synthetic Character (blue top, red bottom) and Bamboo (green sticks) patterns.
        float[] charPat = new float[22 * 28 * 3];
        float[] bamPat = new float[22 * 28 * 3];
        for (int y = 4; y <= 10; y++)
        for (int x = 6; x <= 15; x++)
        {
            int idx = (y * 22 + x) * 3;
            charPat[idx] = -140; charPat[idx + 1] = -120; charPat[idx + 2] = -40; // blue top
        }
        for (int y = 15; y <= 23; y++)
        for (int x = 6; x <= 15; x++)
        {
            int idx = (y * 22 + x) * 3;
            charPat[idx] = -30; charPat[idx + 1] = -160; charPat[idx + 2] = -160; // red bottom 萬
        }
        for (int y = 5; y <= 22; y++)
        for (int x = 9; x <= 12; x++)
        {
            int idx = (y * 22 + x) * 3;
            bamPat[idx] = -140; bamPat[idx + 1] = -40; bamPat[idx + 2] = -140; // green bamboo
        }

        var c1 = MakeFace(100, FaceKind.Regular, true, charPat);
        var c2 = MakeFace(200, FaceKind.Regular, true, charPat);
        var b1 = MakeFace(300, FaceKind.Regular, true, bamPat);
        var b2 = MakeFace(400, FaceKind.Regular, true, bamPat);

        Assert.Equal(MovePlanner.SuitGroup.Character, MovePlanner.ClassifySuit(c1));
        Assert.Equal(MovePlanner.SuitGroup.Bamboo, MovePlanner.ClassifySuit(b1));

        var board = new BoardView(Theme.Tranquility, [b1, b2, c1, c2], 40);
        Move[] moves = MovePlanner.Find(board, GameMode.ScoreAttack, default, activeSuit: MovePlanner.SuitGroup.Character);
        Assert.Equal(2, moves.Length);
        Assert.Equal((c1.Center, c2.Center), (moves[0].A, moves[0].B));
    }

    [Fact]
    [Trait("Requires", "WindowsOcr")]
    public void HasLeavePromptFallsBackToScaledOcrWhenFullScreenOcrDropsModalText()
    {
        using var bmp = new Bitmap(1500, 1166);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(14, 72, 86));
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var font = new Font("Microsoft YaHei", 24, FontStyle.Bold);
            g.DrawString("放弃当前挑战？", font, Brushes.White, 450, 440);
            using var orange = new SolidBrush(Color.FromArgb(230, 150, 30));
            using var teal = new SolidBrush(Color.FromArgb(20, 145, 130));
            g.FillRectangle(orange, 400, 680, 300, 100);
            g.FillRectangle(teal, 800, 680, 300, 100);
        }

        var screen = new GameScreen(new PixelImage(bmp), [], new GameTextReader(), default);
        Assert.True(screen.HasLeavePrompt());
        Assert.NotNull(screen.ConfirmLeave());
    }

    [Fact]
    public void BackButtonIncludesIconRegionAboveTextLabel()
    {
        using var bmp = new Bitmap(1500, 1166);
        TextWord[][] lines = [[new TextWord("返回", new Rectangle(112, 88, 40, 19))]];
        var screen = new GameScreen(new PixelImage(bmp), lines);
        Assert.Equal(new Rectangle(112, 69, 40, 38), screen.Back());
    }

    [Fact]
    public void PlanRollbackStepsJumpsByHalfThenKeepsGrowing()
    {
        var (classic, classicTarget) = DeadEndMemory.PlanRollbackSteps(40, 0, GameMode.DailyClassic);
        var (timed, timedTarget) = DeadEndMemory.PlanRollbackSteps(40, 0, GameMode.MatchAttack);
        Assert.Equal((20, 20), (classic, classicTarget));
        Assert.Equal((classic, classicTarget), (timed, timedTarget));

        var (second, secondTarget) = DeadEndMemory.PlanRollbackSteps(40, classicTarget, GameMode.DailyClassic);
        Assert.Equal(30, second);
        Assert.Equal(30, secondTarget);
        var (third, thirdTarget) = DeadEndMemory.PlanRollbackSteps(40, secondTarget, GameMode.DailyClassic);
        Assert.Equal(40, third);
        Assert.True(thirdTarget >= 45);
    }

    [Fact]
    public void RepeatedUndosRestartTwiceWhenTilePatternsWereRecorded()
    {
        Assert.True(GamePlayer.ShouldRestartAfterUndos(restartsUsed: 0));
        Assert.True(GamePlayer.ShouldRestartAfterUndos(restartsUsed: 9));
        Assert.False(GamePlayer.ShouldRestartAfterUndos(restartsUsed: 10));
        Assert.False(GamePlayer.ShouldRestartAfterUndos(restartsUsed: 3, restartLimit: 3));
    }

    [Fact]
    public void NoMovesDialogContinuesInsteadOfEndingTheGame()
    {
        using var bitmap = new Bitmap(1482, 1151);
        var screen = new GameScreen(new PixelImage(bitmap),
        [
            [new TextWord("没有更多的匹配", new Rectangle(520, 430, 360, 48))],
            [new TextWord("继续游戏", new Rectangle(430, 680, 250, 56)), new TextWord("结束游戏", new Rectangle(760, 680, 250, 56))]
        ]);
        Assert.Equal("没有更多的匹配", screen.BlockingPrompt);
        Assert.Equal(new Rectangle(430, 680, 250, 56), screen.ContinueGame());
        Assert.Equal(new Rectangle(760, 680, 250, 56), screen.EndGame());
        Assert.Equal(screen.EndGame(), screen.LeaveDeadEnd());
        Assert.False(screen.HasLeavePrompt());
        Assert.Null(screen.ConfirmLeave());
    }

    [Fact]
    public void LeavePromptOnTealPanelNeverReturnsLeaveDeadEnd()
    {
        using var bitmap = new Bitmap(1482, 1151);
        using (var g = Graphics.FromImage(bitmap)) g.Clear(Color.FromArgb(20, 150, 144));
        bitmap.SetPixel(bitmap.Width / 2, bitmap.Height * 42 / 100, Color.White);
        var screen = new GameScreen(new PixelImage(bitmap),
        [
            [new TextWord("每日挑战", new Rectangle(480, 410, 220, 52))],
            [new TextWord("此操作将会放弃目前的游戏。确定要这样做吗？", new Rectangle(480, 500, 620, 42))],
            [new TextWord("确定", new Rectangle(440, 690, 220, 60)), new TextWord("取消", new Rectangle(820, 690, 220, 60))]
        ]);
        Assert.True(screen.HasLeavePrompt());
        Assert.NotNull(screen.ConfirmLeave());
        Assert.Null(screen.LeaveDeadEnd());
    }

    [Fact]
    public void DeadEndMemoryRecordsPairedTilesAndUpDownLeftRightNeighborsAndReplansPath()
    {
        var boardArea = new Rectangle(0, 180, 1500, 820);
        float[] MakeUniquePattern(int band)
        {
            var p = new float[22 * 28 * 3];
            for (int y = 4 + band * 3; y < 8 + band * 3; y++)
            for (int x = 4; x < 18; x++)
            {
                int idx = (y * 22 + x) * 3;
                p[idx + (band % 3)] = -140;
            }
            return p;
        }
        float[] patPair = MakeUniquePattern(0);
        float[] patCover = MakeUniquePattern(1);
        float[] patLeft = MakeUniquePattern(2);
        float[] patRight = MakeUniquePattern(3);
        float[] patUp = MakeUniquePattern(4);
        float[] patDown = MakeUniquePattern(5);

        // Dead-end board at zoomed-in 66px scale:
        // Stranded pair: freePartner at (360, 560) and trappedPartner at (750, 560),
        // surrounded by 5 distinct-pattern neighbors (top cover, left, right, up, down).
        const int dw = 66, dh = 89;
        var freePartner = new Face(new Rectangle(360, 560, dw, dh), FaceKind.Regular, true, patPair, 150);
        var trappedPartner = new Face(new Rectangle(750, 560, dw, dh), FaceKind.Regular, false, patPair, 110);
        var topCover = new Face(new Rectangle(754, 562, dw, dh), FaceKind.Regular, true, patCover, 155);
        var leftBlocker = new Face(new Rectangle(750 - dw - 4, 560, dw, dh), FaceKind.Regular, true, patLeft, 150);
        var rightBlocker = new Face(new Rectangle(750 + dw + 4, 560, dw, dh), FaceKind.Regular, true, patRight, 150);
        var upNeighbor = new Face(new Rectangle(750, 560 - dh - 4, dw, dh), FaceKind.Regular, true, patUp, 150);
        var downNeighbor = new Face(new Rectangle(750, 560 + dh + 4, dw, dh), FaceKind.Regular, true, patDown, 150);

        var deadBoard = new BoardView(Theme.Tranquility,
            [freePartner, trappedPartner, topCover, leftBlocker, rightBlocker, upNeighbor, downNeighbor], dw);

        // Distraction pair far away in top-left/top-right corners (unrelated to bottleneck).
        var distA = new Point(260, 320);
        var distB = new Point(1220, 320);

        var memory = new DeadEndMemory();
        memory.RecordDeadEnd(deadBoard, boardArea, GameMode.DailyClassic, [(distA, distB)]);
        Assert.True(memory.HasRecords);
        Assert.Equal(2, memory.LastPairedTileCount);
        Assert.Equal(5, memory.LastRelatedTileCount);

        // Rolled-back board at zoomed-out 52px scale:
        // Two equal free pairs: (1) far distraction pair, (2) excavation pair sitting on the bottleneck's left/cover slots.
        const int rw = 52, rh = 70;
        Point rbDistA = DeadEndMemory.Denormalize(DeadEndMemory.Normalize(distA, boardArea, dw).X,
            DeadEndMemory.Normalize(distA, boardArea, dw).Y, boardArea, rw);
        Point rbDistB = DeadEndMemory.Denormalize(DeadEndMemory.Normalize(distB, boardArea, dw).X,
            DeadEndMemory.Normalize(distB, boardArea, dw).Y, boardArea, rw);
        Point rbCover = DeadEndMemory.Denormalize(DeadEndMemory.Normalize(topCover.Center, boardArea, dw).X,
            DeadEndMemory.Normalize(topCover.Center, boardArea, dw).Y, boardArea, rw);
        Point rbLeft = DeadEndMemory.Denormalize(DeadEndMemory.Normalize(leftBlocker.Center, boardArea, dw).X,
            DeadEndMemory.Normalize(leftBlocker.Center, boardArea, dw).Y, boardArea, rw);

        var d1 = new Face(new Rectangle(rbDistA.X - rw / 2, rbDistA.Y - rh / 2, rw, rh), FaceKind.Regular, true, patRight, 150);
        var d2 = new Face(new Rectangle(rbDistB.X - rw / 2, rbDistB.Y - rh / 2, rw, rh), FaceKind.Regular, true, patRight, 150);
        var e1 = new Face(new Rectangle(rbCover.X - rw / 2, rbCover.Y - rh / 2, rw, rh), FaceKind.Regular, true, patCover, 150);
        var e2 = new Face(new Rectangle(rbLeft.X - rw / 2, rbLeft.Y - rh / 2, rw, rh), FaceKind.Regular, true, patCover, 150);

        var rolledBackBoard = new BoardView(Theme.Tranquility, [d1, d2, e1, e2], rw);
        Move[] replanned = MovePlanner.Find(rolledBackBoard, GameMode.DailyClassic, default, deadEnds: memory, boardArea: boardArea);
        Assert.Equal(2, replanned.Length);
        Assert.Equal((e1.Center, e2.Center), (replanned[0].A, replanned[0].B));
    }

    [Fact]
    public void DeadEndRecordsVisibleSingletonAsAHighPriorityRetryTarget()
    {
        var boardArea = new Rectangle(0, 0, 600, 600);
        float[] pattern = new float[22 * 28 * 3];
        var singleton = new Face(new Rectangle(80, 300, 40, 54), FaceKind.Regular, true, pattern, 150);
        var flowerA = new Face(new Rectangle(220, 300, 40, 54), FaceKind.Green, true, pattern, 150);
        var flowerB = new Face(new Rectangle(360, 300, 40, 54), FaceKind.Green, true, pattern, 150);
        var board = new BoardView(Theme.Tranquility, [singleton, flowerA, flowerB], 40);
        var memory = new DeadEndMemory();

        memory.RecordDeadEnd(board, boardArea, GameMode.DailyClassic);

        Assert.True(memory.ScoreTile(singleton, board, boardArea)
            > memory.ScoreTile(flowerA, board, boardArea));
    }

    [Fact]
    public void DeadEndHoldsMatchingPairForUnmatchedSingletonUntilItsSlotIsUnlocked()
    {
        var boardArea = new Rectangle(0, 0, 800, 800);
        float[] heldPattern = new float[22 * 28 * 3];
        for (int y = 3; y < 25; y++)
        for (int x = 4; x < 18; x++)
        {
            int i = (y * 22 + x) * 3;
            heldPattern[i] = -140;
            heldPattern[i + 1] = -120;
            heldPattern[i + 2] = -100;
        }

        var singleton = new Face(new Rectangle(700, 650, 40, 54), FaceKind.Regular, true, heldPattern, 150);
        var flowerA = new Face(new Rectangle(160, 160, 40, 54), FaceKind.Green, true, heldPattern, 150);
        var flowerB = new Face(new Rectangle(300, 160, 40, 54), FaceKind.Green, true, heldPattern, 150);
        var deadEnd = new BoardView(Theme.Tranquility, [singleton, flowerA, flowerB], 40);
        var memory = new DeadEndMemory();
        memory.RecordDeadEnd(deadEnd, boardArea, GameMode.DailyClassic);

        var heldA = new Face(new Rectangle(120, 500, 40, 54), FaceKind.Regular, true, heldPattern, 150);
        var heldB = new Face(new Rectangle(260, 500, 40, 54), FaceKind.Regular, true, heldPattern, 150);
        var otherA = new Face(new Rectangle(120, 620, 40, 54), FaceKind.Green, true, heldPattern, 150);
        var otherB = new Face(new Rectangle(260, 620, 40, 54), FaceKind.Green, true, heldPattern, 150);
        Move[] moves = MovePlanner.Find(new BoardView(Theme.Tranquility,
            [heldA, heldB, otherA, otherB], 40), GameMode.DailyClassic, default,
            recovery: true, deadEnds: memory, boardArea: boardArea);

        int heldScore = memory.ScoreMove(new Move(heldA, heldB, 0, false, 0),
            new BoardView(Theme.Tranquility, [heldA, heldB], 40), boardArea);
        int otherScore = memory.ScoreMove(new Move(otherA, otherB, 0, true, 0),
            new BoardView(Theme.Tranquility, [otherA, otherB], 40), boardArea);
        Assert.True(heldScore < -400);
        Assert.True(heldScore < otherScore);
        Assert.Equal(2, moves.Length);
        Assert.Equal((otherA.Center, otherB.Center), (moves[0].A, moves[0].B));
    }

    [Fact]
    public void SimdCompareMatchesScalarReferenceAndLowerBoundNeverFalseRejects()
    {
        static double ScalarCompare(float[] first, float[] second, bool suitOnly = false)
        {
            const int columns = 22, rows = 28, expected = columns * rows * 3;
            if (first.Length < expected || second.Length < expected) return double.PositiveInfinity;
            double best = double.PositiveInfinity;
            int startY = suitOnly ? 13 : 2, startX = suitOnly ? 7 : 2;
            for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                double error = 0, energy = 0;
                double topError = 0, topEnergy = 0, botError = 0, botEnergy = 0;
                for (int y = startY; y < rows - 2; y++)
                {
                    int rowA = y * columns, rowB = (y + dy) * columns + dx;
                    double rErr = 0, rEn = 0;
                    for (int x = startX; x < columns - 2; x++)
                    {
                        int ia = (rowA + x) * 3, ib = (rowB + x) * 3;
                        float a0 = first[ia], b0 = second[ib];
                        float a1 = first[ia + 1], b1 = second[ib + 1];
                        float a2 = first[ia + 2], b2 = second[ib + 2];
                        float d0 = a0 - b0, d1 = a1 - b1, d2 = a2 - b2;
                        rErr += d0 * d0 + d1 * d1 + d2 * d2;
                        rEn += a0 * a0 + b0 * b0 + a1 * a1 + b1 * b1 + a2 * a2 + b2 * b2;
                    }
                    error += rErr;
                    energy += rEn;
                    if (!suitOnly)
                    {
                        if (y < 14) { topError += rErr; topEnergy += rEn; }
                        else { botError += rErr; botEnergy += rEn; }
                    }
                }
                if (energy > 135_000)
                {
                    double score = error / energy;
                    if (!suitOnly)
                    {
                        if (topEnergy > 28_000) score = Math.Max(score, (topError / topEnergy) * .72);
                        if (botEnergy > 28_000) score = Math.Max(score, (botError / botEnergy) * .72);
                    }
                    if (score < best) best = score;
                }
            }
            return best;
        }

        var rng = new Random(12345);
        var patterns = new float[16][];
        for (int k = 0; k < patterns.Length; k++)
        {
            var p = new float[22 * 28 * 3];
            for (int y = 0; y < 28; y++)
            for (int x = 0; x < 22; x++)
            {
                int idx = (y * 22 + x) * 3;
                if (k % 2 == 0 && (x + y + k) % 3 == 0)
                {
                    p[idx] = -140f + rng.Next(-20, 21);
                    p[idx + 1] = -60f + rng.Next(-20, 21);
                    p[idx + 2] = -20f + rng.Next(-15, 16);
                }
                else if (k % 2 == 1)
                {
                    // Shifted copy of previous pattern with small noise to test non-zero shifts
                    int sx = Math.Clamp(x + (k % 5) - 2, 0, 21);
                    int sy = Math.Clamp(y + ((k / 2) % 5) - 2, 0, 27);
                    int src = (sy * 22 + sx) * 3;
                    p[idx] = patterns[k - 1][src] + rng.Next(-12, 13);
                    p[idx + 1] = patterns[k - 1][src + 1] + rng.Next(-12, 13);
                    p[idx + 2] = patterns[k - 1][src + 2] + rng.Next(-12, 13);
                }
            }
            patterns[k] = p;
        }

        var stats = patterns.Select(BoardReader.BuildPatternStats).ToArray();
        double[] limits = [.15, .175, .195, .255, .31];
        for (int i = 0; i < patterns.Length; i++)
        for (int j = 0; j < patterns.Length; j++)
        {
            double expected = ScalarCompare(patterns[i], patterns[j], suitOnly: false);
            double actual = BoardReader.Compare(patterns[i], patterns[j], suitOnly: false);
            if (double.IsPositiveInfinity(expected))
                Assert.True(double.IsPositiveInfinity(actual));
            else
                Assert.True(Math.Abs(expected - actual) < 1e-4, $"Mismatch ({i},{j}): expected {expected}, actual {actual}");

            double expectedSuit = ScalarCompare(patterns[i], patterns[j], suitOnly: true);
            double actualSuit = BoardReader.Compare(patterns[i], patterns[j], suitOnly: true);
            if (double.IsPositiveInfinity(expectedSuit))
                Assert.True(double.IsPositiveInfinity(actualSuit));
            else
                Assert.True(Math.Abs(expectedSuit - actualSuit) < 1e-4, $"Suit mismatch ({i},{j}): expected {expectedSuit}, actual {actualSuit}");

            foreach (double limit in limits)
            {
                bool canBe = BoardReader.CanBeWithin(in stats[i], in stats[j], limit);
                if (actual <= limit)
                    Assert.True(canBe, $"CanBeWithin falsely rejected ({i},{j}) with actual={actual:0.0000} <= limit={limit:0.0000}");

                double within = BoardReader.CompareWithin(patterns[i], patterns[j], limit);
                Assert.Equal(actual <= limit, within <= limit);
            }
        }
    }

    [Fact]
    public void PixelImage24bppFastPathMatches32bppIdentically()
    {
        using var bmp32 = new Bitmap(67, 53, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var bmp24 = new Bitmap(67, 53, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        void Draw(Bitmap b)
        {
            using var g = Graphics.FromImage(b);
            g.Clear(Color.FromArgb(24, 58, 92));
            using var b1 = new SolidBrush(Color.FromArgb(215, 180, 65));
            using var b2 = new SolidBrush(Color.FromArgb(40, 190, 120));
            g.FillRectangle(b1, 5, 7, 29, 31);
            g.FillEllipse(b2, 22, 14, 35, 27);
        }
        Draw(bmp32);
        Draw(bmp24);

        var img32 = new PixelImage(bmp32);
        var img24 = new PixelImage(bmp24);
        for (int y = 0; y < 53; y++)
        for (int x = 0; x < 67; x++)
        {
            Assert.Equal(img32[x, y], img24[x, y]);
            Assert.Equal(img24[x, y], img24.GetUnchecked(x, y));
        }
    }

    [Fact]
    public void FullBoardReadAndPlanSucceedsOnLargeMultiTileBoard()
    {
        using var bmp = new Bitmap(1500, 1166, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(40, 65, 100));
            const int tw = 62, th = 84;
            for (int row = 0; row < 6; row++)
            for (int col = 0; col < 10; col++)
            {
                int tx = 220 + col * 68;
                int ty = 240 + row * 88;
                bool free = col == 0 || col == 9 || row == 0 || row == 5;
                using var bevel = new SolidBrush(Color.FromArgb(140, 82, 52));
                g.FillRectangle(bevel, tx + 4, ty + 4, tw + 2, th + 3);
                using var face = new SolidBrush(free ? Color.FromArgb(232, 232, 232) : Color.FromArgb(150, 150, 150));
                g.FillRectangle(face, tx, ty, tw, th);
                int kind = (row * 10 + col) % 12;
                using var ink = new SolidBrush(kind % 3 == 0 ? Color.FromArgb(190, 50, 50)
                    : kind % 3 == 1 ? Color.FromArgb(40, 130, 60) : Color.FromArgb(40, 80, 160));
                g.FillEllipse(ink, tx + 10 + (kind % 4) * 8, ty + 14 + (kind / 4) * 14, 22, 24);
            }
        }

        var boardRect = new Rectangle(0, 195, 1500, 808);
        var view = new BoardReader().Read(new PixelImage(bmp), boardRect, Theme.Tranquility, TileStyle.Standard, default);
        Assert.True(view.Faces.Length >= 40, $"Expected >= 40 detected faces, got {view.Faces.Length}");
        Move[] moves = MovePlanner.Find(view, GameMode.MatchAttack, default, boardArea: boardRect);
        Assert.NotEmpty(moves);
    }

    [Fact]
    [Trait("Requires", "WindowsOcr")]
    public void HudReaderFastCounterDigitsPathReadsMatchAndScoreAttackAndRejectsMissingPanel()
    {
        const int w = 1500, h = 1166;
        const int themeY = 60;
        int stripY = themeY + w * 46 / 1000;
        int progressY = stripY + w / 100;
        var reader = new HudReader();

        // MatchAttack mid-game read via CounterDigits.ReadRatio path (including '/' inside .463..0.537).
        using (var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(30, 55, 85));
                using var font = new Font("Segoe UI", 26, FontStyle.Bold, GraphicsUnit.Pixel);
                g.DrawString("1200", font, Brushes.White, w * .315f, stripY - 14);
                g.DrawString("1 / 34", font, Brushes.White, w * .472f, progressY - 14);
            }
            var prev = new Hud(GameMode.MatchAttack, null, null, 1100, 0, 34, new Rectangle(0, 195, w, 808), themeY);
            Hud? next = reader.Read(new PixelImage(bmp), GameMode.MatchAttack, default, prev);
            Assert.NotNull(next);
            Assert.Equal(1, next!.Progress);
            Assert.Equal(34, next.Target);
            Assert.Equal(1200, next.Score);
        }

        // ScoreAttack without daily score panel (e.g., win screen) must still return null.
        using (var winBmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(winBmp)) g.Clear(Color.FromArgb(20, 40, 70));
            var prevScore = new Hud(GameMode.ScoreAttack, null, null, 2000, 2000, 4500, new Rectangle(0, 195, w, 808), themeY);
            Assert.Null(reader.Read(new PixelImage(winBmp), GameMode.ScoreAttack, default, prevScore));

            // GoldenTiles and MatchAttack must also return null on a blank/win screen even when previous.Target is non-null.
            var prevGold = new Hud(GameMode.GoldenTiles, null, null, 1200, 1, 2, new Rectangle(0, 195, w, 808), themeY);
            Assert.Null(reader.Read(new PixelImage(winBmp), GameMode.GoldenTiles, default, prevGold));
            var prevMatch = new Hud(GameMode.MatchAttack, null, null, 1200, 30, 34, new Rectangle(0, 195, w, 808), themeY);
            Assert.Null(reader.Read(new PixelImage(winBmp), GameMode.MatchAttack, default, prevMatch));
        }

        // ScoreAttack WITH golden score panel and red progress bar (~20% filled) must fall back to ReadScoreFill
        // even when digits are obscured, both with previous != null and with previous == null + above-ad goal text.
        using (var saBmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(saBmp))
            {
                g.Clear(Color.FromArgb(20, 40, 70));
                int toolbarY = themeY - w * 29 / 1000;
                using var toolbarBrush = new SolidBrush(Color.FromArgb(75, 115, 60));
                g.FillRectangle(toolbarBrush, 0, 0, w, toolbarY);
                using var goldBrush = new SolidBrush(Color.FromArgb(215, 165, 65));
                using var darkBrush = new SolidBrush(Color.FromArgb(40, 28, 12));
                using var redBrush = new SolidBrush(Color.FromArgb(220, 58, 32));
                g.FillRectangle(goldBrush, w * 240 / 1000, stripY - 22, w * 520 / 1000, 44);
                int barLeft = w * 365 / 1000, barRight = w * 489 / 1000;
                g.FillRectangle(darkBrush, barLeft, stripY - 12, barRight - barLeft, 24);
                g.FillRectangle(redBrush, barLeft, stripY - 10, (barRight - barLeft) * 20 / 100, 20);
            }
            var prevScore = new Hud(GameMode.ScoreAttack, null, null, 500, 500, 3000, new Rectangle(0, 195, w, 808), themeY);
            Hud? liveRead = reader.Read(new PixelImage(saBmp), GameMode.ScoreAttack, default, prevScore);
            Assert.NotNull(liveRead);
            Assert.Equal(3000, liveRead!.Target);
            Assert.NotNull(liveRead.Score);
            Assert.InRange(liveRead.Score!.Value, 480, 720);

            // Also confirm panel-only ScoreAttack frame without digits or previous still returns non-null (never crashes HUD verify).
            using (var adBmp = (Bitmap)saBmp.Clone())
            {
                using (var g = Graphics.FromImage(adBmp))
                {
                    using var barBrush = new SolidBrush(Color.FromArgb(180, 70, 55));
                    g.FillRectangle(barBrush, 0, h - 140, w, 46);
                    using var font = new Font("Microsoft YaHei UI", 24, FontStyle.Bold, GraphicsUnit.Pixel);
                    g.DrawString("目标 在 3:10 时间内得 3,100 点!", font, Brushes.White, 40, h - 134);
                }
                Hud? coldRead = reader.Read(new PixelImage(adBmp), GameMode.ScoreAttack, default);
                Assert.NotNull(coldRead);
                Assert.Equal(3100, coldRead!.Target);
                Assert.NotNull(coldRead.Score);
                Assert.InRange(coldRead.Score!.Value, 500, 750);
            }
        }
    }

    [Theory]
    [InlineData("challengecomplete", "GoldenTiles", true)]
    [InlineData("challengewon", "MatchAttack", true)]
    [InlineData("挑战完成", "DailyClassic", true)]
    [InlineData("挑戰完成", "DailyClassic", true)]
    [InlineData("挑战成功", "ScoreAttack", true)]
    [InlineData("收集奖励", "GoldenTiles", true)]
    [InlineData("收集獎勵", "GoldenTiles", true)]
    [InlineData("升级您达到了12级", "GoldenTiles", true)]
    [InlineData("真棒你已经赢取了银奖徽章", "DailyClassic", true)]
    [InlineData("获得徽章", "LightningTiles", true)]
    [InlineData("挑战失败收集奖励", "GoldenTiles", false)]
    [InlineData("挑战未完成", "DailyClassic", false)]
    [InlineData("挑戰未完成", "DailyClassic", false)]
    [InlineData("youwon", "Classic", true)]
    [InlineData("你贏了", "Classic", true)]
    [InlineData("收集奖励", "Classic", false)]
    [InlineData("升级您达到了12级", "Classic", false)]
    public void HudReaderIsWinTextCoversDailyRewardsAndRejectsFailures(string normalized, string mode, bool expected)
        => Assert.Equal(expected, HudReader.IsWinText(normalized, Enum.Parse<GameMode>(mode)));

    [Fact]
    public void GamePlayerIsGoalCompletionMoveDetectsAllDailyModes()
    {
        var rect = new Rectangle(0, 100, 1000, 600);
        // GoldenTiles: completes by progress target, special move from target-1, or exact model reaching 0 gold left.
        var goldLive = new Hud(GameMode.GoldenTiles, null, null, 1000, 1, 2, rect, 50);
        Assert.False(GamePlayer.IsGoalCompletionMove(GameMode.GoldenTiles, goldLive, goldLive, false, 2, 40, 10, 144));
        Assert.True(GamePlayer.IsGoalCompletionMove(GameMode.GoldenTiles, goldLive, goldLive with { Progress = 2 }, false, 2, 40, 10, 144));
        Assert.True(GamePlayer.IsGoalCompletionMove(GameMode.GoldenTiles, goldLive, goldLive, true, 2, 40, 10, 144));
        Assert.True(GamePlayer.IsGoalCompletionMove(GameMode.GoldenTiles, goldLive with { Progress = 0 }, goldLive with { Progress = 0 }, true, 0, 40, 10, 144));
        Assert.False(GamePlayer.IsGoalCompletionMove(GameMode.GoldenTiles, goldLive with { Progress = 0 }, goldLive with { Progress = 0 }, true, -1, 40, 10, 144));

        // MatchAttack: completes when next >= target or live >= target - 1.
        var matchLive = new Hud(GameMode.MatchAttack, null, null, 500, 33, 34, rect, 50);
        Assert.True(GamePlayer.IsGoalCompletionMove(GameMode.MatchAttack, matchLive, matchLive, false, -1, 20, 0, 0));
        Assert.False(GamePlayer.IsGoalCompletionMove(GameMode.MatchAttack, matchLive with { Progress = 32 }, matchLive with { Progress = 32 }, false, -1, 20, 0, 0));
        Assert.True(GamePlayer.IsGoalCompletionMove(GameMode.MatchAttack, matchLive with { Progress = 32 }, matchLive with { Progress = 34 }, false, -1, 20, 0, 0));

        // ScoreAttack: completes when score >= target.
        var scoreLive = new Hud(GameMode.ScoreAttack, null, null, 3900, 3900, 4000, rect, 50);
        Assert.False(GamePlayer.IsGoalCompletionMove(GameMode.ScoreAttack, scoreLive, scoreLive, false, -1, 20, 0, 0));
        Assert.True(GamePlayer.IsGoalCompletionMove(GameMode.ScoreAttack, scoreLive, scoreLive with { Score = 4000 }, false, -1, 20, 0, 0));

        // LightningTiles: completes when last counter clears on a special move.
        var ltLive = new Hud(GameMode.LightningTiles, null, null, 500, null, null, rect, 50)
        {
            Counters = [new LightningCounter(10, 5)]
        };
        var ltNext = ltLive with { Counters = [] };
        Assert.True(GamePlayer.IsGoalCompletionMove(GameMode.LightningTiles, ltLive, ltNext, true, -1, 20, 0, 0));
        Assert.False(GamePlayer.IsGoalCompletionMove(GameMode.LightningTiles, ltLive, ltNext, false, -1, 20, 0, 0));

        // DailyClassic: completes at <= 2 visible faces or when all model tiles removed.
        var dc = new Hud(GameMode.DailyClassic, null, null, 500, null, null, rect, 50);
        Assert.True(GamePlayer.IsGoalCompletionMove(GameMode.DailyClassic, dc, dc, false, -1, 2, 0, 0));
        Assert.True(GamePlayer.IsGoalCompletionMove(GameMode.DailyClassic, dc, dc, false, -1, 10, 144, 144));
        Assert.False(GamePlayer.IsGoalCompletionMove(GameMode.DailyClassic, dc, dc, false, -1, 10, 140, 144));
    }

    [Fact]
    public void MatchAttackAcceptedRequiresProgressIncreaseAndLightningSameProgressIgnoresRollingScore()
    {
        var matchBefore = new Hud(GameMode.MatchAttack, null, null, 6, 4, 41, Rectangle.Empty, 0);
        // Rolling score increase alone (6 -> 34) without Progress advancing must NOT confirm a new match.
        Assert.False(GamePlayer.Accepted(matchBefore, matchBefore with { Score = 34 }));
        Assert.True(GamePlayer.Accepted(matchBefore, matchBefore with { Score = 34, Progress = 5 }));

        var ltBefore = new Hud(GameMode.LightningTiles, null, null, 1078, null, null, Rectangle.Empty, 0)
        {
            Counters = [new LightningCounter(4, 42), new LightningCounter(99, 60)]
        };
        // Rolling score increase (1078 -> 1200) with identical counters is still the same board progress.
        Assert.True(GamePlayer.SameProgress(ltBefore, ltBefore with { Score = 1200 }));
        // Decremented counter is NOT the same progress.
        Assert.False(GamePlayer.SameProgress(ltBefore, ltBefore with
        {
            Counters = [new LightningCounter(4, 41), new LightningCounter(99, 59)]
        }));

        // ScoreAttack rolling score increase (472 -> 500) with same target is still the same progress,
        // while a regression or target change is not.
        var scoreBefore = new Hud(GameMode.ScoreAttack, null, null, 472, 472, 4200, Rectangle.Empty, 0);
        Assert.True(GamePlayer.SameProgress(scoreBefore with { Score = 500, Progress = 500 }, scoreBefore));
        Assert.False(GamePlayer.SameProgress(scoreBefore with { Score = 400, Progress = 400 }, scoreBefore));
        Assert.False(GamePlayer.SameProgress(scoreBefore with { Target = 5100 }, scoreBefore));
    }

    [Fact]
    public void CoveredDarkLightningRemainsUnavailableEvenWhenBrightCoverEntersBottomGlowRegion()
    {
        var counter = new LightningCounter(214, 43);
        var coveredLt = new Face(new Rectangle(200, 100, 76, 102), FaceKind.Lightning, true, [], 140) { Lightning = counter };
        var brightCover = new Face(new Rectangle(192, 168, 76, 102), FaceKind.Regular, true, [], 190);
        var dimRegular = new Face(new Rectangle(40, 100, 76, 102), FaceKind.Regular, false, [], 120);
        using var bmp = new Bitmap(400, 320);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(30, 45, 79));
            using var darkLt = new SolidBrush(Color.FromArgb(35, 48, 68));
            using var brightFace = new SolidBrush(Color.FromArgb(232, 232, 232));
            using var dimFace = new SolidBrush(Color.FromArgb(120, 120, 120));
            g.FillRectangle(darkLt, coveredLt.Bounds);
            g.FillRectangle(brightFace, brightCover.Bounds);
            g.FillRectangle(dimFace, dimRegular.Bounds);
        }

        Assert.False(BoardReader.IsLightningAvailable(coveredLt, [coveredLt, brightCover, dimRegular], new PixelImage(bmp)));
    }

    [Fact]
    public void PartiallyCoveredDarkTileStaysUnavailableAndDoesNotBecomeGhostAmber()
    {
        using var bmp = new Bitmap(900, 600, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(40, 60, 100));
            const int tw = 60, th = 82;
            using var darkBrush = new SolidBrush(Color.FromArgb(148, 148, 148));
            using var brightBrush = new SolidBrush(Color.FromArgb(232, 232, 232));
            using var amberBrush = new SolidBrush(Color.FromArgb(240, 158, 52));
            using var inkBrush = new SolidBrush(Color.FromArgb(40, 75, 145));

            // Two unoccluded bright reference tiles so board has clear bright/dark bands
            g.FillRectangle(brightBrush, 120, 200, tw, th);
            g.FillEllipse(inkBrush, 136, 224, 26, 32);
            g.FillRectangle(brightBrush, 200, 200, tw, th);
            g.FillEllipse(inkBrush, 216, 224, 26, 32);

            // Dark tile at (340, 200) whose bottom-right corner is covered by a bright tile at (368, 224)
            g.FillRectangle(darkBrush, 340, 200, tw, th);
            g.FillEllipse(inkBrush, 352, 216, 20, 24);
            g.FillRectangle(brightBrush, 368, 224, tw, th);
            g.FillEllipse(inkBrush, 384, 248, 26, 32);

            // Dark regular tile at (540, 268) whose top 20% is covered by a bright Amber tile at (540, 200)
            g.FillRectangle(darkBrush, 540, 268, tw, th);
            g.FillEllipse(inkBrush, 558, 304, 24, 28);
            g.FillRectangle(amberBrush, 540, 200, tw, th);
            g.FillEllipse(inkBrush, 558, 224, 24, 24);
        }

        var view = new BoardReader().Read(new PixelImage(bmp), new Rectangle(0, 80, 900, 500),
            Theme.Tranquility, TileStyle.Standard, default, allowGold: false);
        // The partially covered dark regular tile at (340, 200) must NOT be Available.
        foreach (Face f in view.Faces.Where(f => Math.Abs(f.Bounds.X - 340) < 12 && Math.Abs(f.Bounds.Y - 200) < 12))
            Assert.False(f.Available, $"Covered dark tile at {f.Bounds} was falsely marked Available.");
        // The dark regular tile under the bright Amber tile must NOT be marked bright Amber.
        foreach (Face f in view.Faces.Where(f => Math.Abs(f.Bounds.X - 540) < 12 && Math.Abs(f.Bounds.Y - 268) < 16))
            Assert.False(f.Kind == FaceKind.Amber && f.Available, $"Dark tile under Amber at {f.Bounds} became ghost bright Amber.");
    }

    [Fact]
    public void ChromaConsistencyRejectsFiveVsSixBambooAndTopHalfRejectsTwoVsThreeCharacter()
    {
        // 5-Bamboo (green sticks + red middle stick) vs 6-Bamboo (all green sticks)
        var sixBam = new float[22 * 28 * 3];
        var fiveBam = new float[22 * 28 * 3];
        for (int y = 4; y <= 23; y++)
        for (int x = 4; x <= 17; x++)
        {
            if (x is 5 or 6 or 15 or 16)
            {
                int idx = (y * 22 + x) * 3;
                sixBam[idx] = fiveBam[idx] = -140;
                sixBam[idx + 1] = fiveBam[idx + 1] = -30;
                sixBam[idx + 2] = fiveBam[idx + 2] = -140;
            }
            else if (x is 10 or 11 && y is >= 6 and <= 20)
            {
                int idx = (y * 22 + x) * 3;
                // sixBam has green center stick, fiveBam has red center stick
                sixBam[idx] = -140; sixBam[idx + 1] = -30; sixBam[idx + 2] = -140;
                fiveBam[idx] = -25; fiveBam[idx + 1] = -150; fiveBam[idx + 2] = -150;
            }
        }
        var s6 = BoardReader.BuildPatternStats(sixBam);
        var s5 = BoardReader.BuildPatternStats(fiveBam);
        Assert.False(BoardReader.HasConsistentChroma(in s6, in s5));
        var f6 = MakeFace(100, FaceKind.Regular, true, sixBam);
        var f5 = MakeFace(200, FaceKind.Regular, true, fiveBam);
        Assert.Empty(MovePlanner.Find(new BoardView(Theme.Tranquility, [f6, f5], 40), GameMode.MatchAttack, default));

        // 二萬 vs 三萬: identical red bottom '萬', different top blue strokes
        var twoWan = new float[22 * 28 * 3];
        var threeWan = new float[22 * 28 * 3];
        for (int y = 14; y <= 24; y++)
        for (int x = 5; x <= 16; x++)
        {
            int idx = (y * 22 + x) * 3;
            twoWan[idx] = threeWan[idx] = -20;
            twoWan[idx + 1] = threeWan[idx + 1] = -160;
            twoWan[idx + 2] = threeWan[idx + 2] = -160;
        }
        for (int x = 6; x <= 15; x++)
        {
            foreach (int y in new[] { 4, 11 })
            {
                int idx = (y * 22 + x) * 3;
                twoWan[idx] = -130; twoWan[idx + 1] = -110; twoWan[idx + 2] = -30;
            }
            foreach (int y in new[] { 3, 7, 11 })
            {
                int idx = (y * 22 + x) * 3;
                threeWan[idx] = -130; threeWan[idx + 1] = -110; threeWan[idx + 2] = -30;
            }
        }
        Assert.True(BoardReader.CompareTopHalf(twoWan, threeWan) > .165);
        var f2 = MakeFace(100, FaceKind.Regular, true, twoWan);
        var f3 = MakeFace(200, FaceKind.Regular, true, threeWan);
        Assert.Empty(MovePlanner.Find(new BoardView(Theme.Tranquility, [f2, f3], 40), GameMode.ScoreAttack, default));
    }

    [Fact]
    public void LooksLikeSameFaceToleratesSmallDriftingPetalButDetectsTileRemoval()
    {
        var rect = new Rectangle(40, 40, 64, 88);
        var face = new Face(rect, FaceKind.Regular, true, [], 190);
        using var cleanBmp = new Bitmap(160, 160, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var petalBmp = new Bitmap(160, 160, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var goneBmp = new Bitmap(160, 160, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        void DrawTile(Bitmap b)
        {
            using var g = Graphics.FromImage(b);
            g.Clear(Color.FromArgb(40, 65, 100));
            using var white = new SolidBrush(Color.FromArgb(232, 232, 232));
            using var ink = new SolidBrush(Color.FromArgb(40, 75, 145));
            g.FillRectangle(white, rect);
            g.FillEllipse(ink, rect.X + 16, rect.Y + 22, 32, 42);
        }
        DrawTile(cleanBmp);
        DrawTile(petalBmp);
        using (var g = Graphics.FromImage(petalBmp))
        {
            using var pink = new SolidBrush(Color.FromArgb(255, 130, 175));
            g.FillEllipse(pink, rect.X + 20, rect.Y + 30, 18, 16);
        }
        using (var g = Graphics.FromImage(goneBmp))
            g.Clear(Color.FromArgb(40, 65, 100));

        var clean = new PixelImage(cleanBmp);
        var petal = new PixelImage(petalBmp);
        var gone = new PixelImage(goneBmp);
        Assert.True(GamePlayer.LooksLikeSameFace(clean, petal, face));
        Assert.False(GamePlayer.LooksLikeSameFace(clean, gone, face));
    }

    [Fact]
    public void OneDotWithRedInBothHalvesIsNotRejectedByCharacterTopHalfGuard()
    {
        // 1-Dot has heavy red ink in BOTH top and bottom halves (TopRedInk >= 25, BotRedInk >= 35),
        // unlike Character (萬) tiles whose red ink is concentrated in the bottom half.
        var dotA = new float[22 * 28 * 3];
        var dotB = new float[dotA.Length];
        for (int y = 6; y <= 23; y++)
        for (int x = 5; x <= 16; x++)
        {
            int idx = (y * 22 + x) * 3;
            dotA[idx] = dotB[idx] = -20;
            dotA[idx + 1] = dotB[idx + 1] = -155;
            dotA[idx + 2] = dotB[idx + 2] = -155;
        }
        // Perturb top-half shading enough that overall Compare is ~0.16 and CompareTopHalf > 0.185.
        for (int y = 6; y <= 11; y++)
        for (int x = 6; x <= 14; x++)
        {
            int idx = (y * 22 + x) * 3;
            dotB[idx] = -130;
            dotB[idx + 1] = -85;
            dotB[idx + 2] = -20;
        }

        double dist = BoardReader.Compare(dotA, dotB);
        double topDist = BoardReader.CompareTopHalf(dotA, dotB);
        Assert.InRange(dist, .08, .195);
        Assert.True(topDist > .185, $"Expected CompareTopHalf > 0.185, got {topDist:0.0000}");

        var fA = MakeFace(100, FaceKind.Regular, true, dotA);
        var fB = MakeFace(200, FaceKind.Regular, true, dotB);
        Move[] moves = MovePlanner.Find(new BoardView(Theme.Tranquility, [fA, fB], 40), GameMode.LightningTiles, default);
        Assert.Single(moves);
    }

    [Fact]
    public void RefineRegularBoundsRecoversBevelShadowedLayerOneTileAndDropsPhantom()
    {
        using var bmp = new Bitmap(900, 620, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(40, 65, 100));
            const int tw = 74, th = 100;

            void DrawWan3(int x, int y, bool darkTopShadow)
            {
                using var face = new SolidBrush(Color.FromArgb(232, 232, 232));
                g.FillRectangle(face, x, y, tw, th);
                if (darkTopShadow)
                {
                    using var shadow = new SolidBrush(Color.FromArgb(45, 35, 35));
                    g.FillRectangle(shadow, x, y - 14, tw, 14);
                    using var soft = new SolidBrush(Color.FromArgb(145, 145, 145));
                    g.FillRectangle(soft, x, y, tw, 8);
                }
                using var blue = new SolidBrush(Color.FromArgb(30, 65, 130));
                using var red = new SolidBrush(Color.FromArgb(185, 45, 45));
                g.FillRectangle(blue, x + 16, y + 16, 42, 7);
                g.FillRectangle(blue, x + 20, y + 29, 34, 7);
                g.FillRectangle(blue, x + 14, y + 42, 46, 7);
                g.FillRectangle(red, x + 16, y + 58, 42, 30);
            }

            // Reference bright Layer-2 tiles so FacePalette establishes nominal 74x100 scale.
            void DrawRefTile(int x, int y, Color inkColor)
            {
                using var bevel = new SolidBrush(Color.FromArgb(135, 78, 48));
                g.FillRectangle(bevel, x + 4, y + 4, tw + 2, th + 3);
                using var face = new SolidBrush(Color.FromArgb(234, 234, 234));
                g.FillRectangle(face, x, y, tw, th);
                using var ink = new SolidBrush(inkColor);
                g.FillEllipse(ink, x + 18, y + 24, 38, 50);
            }

            // Two reference Shape=190 tiles on the right + a Layer-2 tile directly below the Layer-1 tile.
            DrawRefTile(620, 140, Color.FromArgb(35, 125, 55));
            DrawRefTile(720, 140, Color.FromArgb(35, 125, 55));
            // Layer-1 三萬 at (240, 260) with dark bevel shadow above and Layer-2 tile overlapping its bottom 8px.
            DrawWan3(240, 260, darkTopShadow: true);
            DrawRefTile(226, 352, Color.FromArgb(165, 55, 125));
            // Partner 三萬 elsewhere on the board.
            using (var bevel = new SolidBrush(Color.FromArgb(135, 78, 48)))
                g.FillRectangle(bevel, 444, 264, tw + 2, th + 3);
            DrawWan3(440, 260, darkTopShadow: false);
        }

        var boardRect = new Rectangle(0, 80, 900, 520);
        BoardView board = new BoardReader().Read(new PixelImage(bmp), boardRect, Theme.Tranquility, TileStyle.Standard, default);
        Move[] moves = MovePlanner.Find(board, GameMode.LightningTiles, default, boardArea: boardRect);
        Assert.Contains(moves, m =>
            (Math.Abs(m.A.X - 277) <= 14 && Math.Abs(m.A.Y - 310) <= 14 && Math.Abs(m.B.X - 477) <= 14 && Math.Abs(m.B.Y - 310) <= 14)
            || (Math.Abs(m.B.X - 277) <= 14 && Math.Abs(m.B.Y - 310) <= 14 && Math.Abs(m.A.X - 477) <= 14 && Math.Abs(m.A.Y - 310) <= 14));
        // Ensure no phantom face straddling the seam between (240,260) and (226,352).
        Assert.DoesNotContain(board.Faces, f => f.Available && f.Bounds.X is >= 220 and <= 265 && f.Bounds.Y is >= 295 and <= 335);
    }

    [Fact]
    public void RestoredFaceMatchToleratesPetalNoise()
    {
        var rect = new Rectangle(40, 40, 64, 88);
        var face = new Face(rect, FaceKind.Regular, true, [], 190);
        using var cleanBmp = new Bitmap(160, 160, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var petalBmp = new Bitmap(160, 160, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var goneBmp = new Bitmap(160, 160, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        void DrawTile(Bitmap b)
        {
            using var g = Graphics.FromImage(b);
            g.Clear(Color.FromArgb(40, 65, 100));
            using var white = new SolidBrush(Color.FromArgb(232, 232, 232));
            using var ink = new SolidBrush(Color.FromArgb(40, 75, 145));
            g.FillRectangle(white, rect);
            g.FillEllipse(ink, rect.X + 16, rect.Y + 22, 32, 42);
        }
        DrawTile(cleanBmp);
        DrawTile(petalBmp);
        using (var g = Graphics.FromImage(petalBmp))
        {
            // Bright pink petal hitting ~6 of 49 sample points (pushing mean diff > 28 while trimmed diff stays <= 20).
            using var pink = new SolidBrush(Color.FromArgb(255, 60, 180));
            g.FillRectangle(pink, rect.X + 12, rect.Y + 18, 22, 28);
        }
        using (var g = Graphics.FromImage(goneBmp))
            g.Clear(Color.FromArgb(40, 65, 100));

        var clean = new PixelImage(cleanBmp);
        var petal = new PixelImage(petalBmp);
        var gone = new PixelImage(goneBmp);
        var prior = new Rgb[49];
        for (int y = 1; y <= 7; y++)
        for (int x = 1; x <= 7; x++)
            prior[(y - 1) * 7 + x - 1] = clean[rect.Left + rect.Width * x / 8, rect.Top + rect.Height * y / 8];

        Assert.True(GamePlayer.IsRestoredFaceMatch(petal, face, prior));
        Assert.False(GamePlayer.IsRestoredFaceMatch(gone, face, prior));
    }

    [Fact]
    [Trait("Requires", "WindowsOcr")]
    public void WarmGoldLightningMatchesItsCounter()
    {
        var counter = new LightningCounter(42, 19);
        using var bmp = new Bitmap(420, 280);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(20, 40, 70));
            using var top = new SolidBrush(Color.FromArgb(90, 70, 20));
            using var glow = new SolidBrush(Color.FromArgb(156, 128, 56));
            g.FillRectangle(top, 40, 40, 64, 40);
            g.FillRectangle(glow, 40, 80, 64, 46);
            g.FillRectangle(Brushes.White, 46, 46, 16, 12);

            using var white = new SolidBrush(Color.FromArgb(232, 232, 232));
            g.FillRectangle(white, 200, 40, 64, 86);
        }

        var image = new PixelImage(bmp);
        var rect = new Rectangle(40, 40, 64, 86);
        Assert.Equal(-1, LightningReader.FaceHue(image, rect));
        Assert.InRange(LightningReader.FaceHue(image, rect, allowWarmMetal: true), 30, 55);
        Assert.Equal(counter, LightningReader.ReadTile(image, rect, [counter], new GameTextReader(), default));
        Assert.Null(LightningReader.ReadTile(image, new Rectangle(200, 40, 64, 86), [counter], new GameTextReader(), default));

        BoardView board = new BoardReader().Read(image, new Rectangle(0, 0, 420, 280),
            Theme.Tranquility, TileStyle.Standard, default, lightning: [counter]);
        Face gold = Assert.Single(board.Faces, face => face.Kind == FaceKind.Lightning);
        Assert.Equal(19, gold.Lightning?.MovesLeft);
        Assert.Equal(42, gold.Lightning?.Hue);
    }

    [Fact]
    public void WildcardPairWithHigherScoreOutranksPenalizedRegularPair()
    {
        var boardArea = new Rectangle(0, 0, 800, 800);
        float[] pat = new float[22 * 28 * 3];
        for (int i = 0; i < 300; i += 3) pat[i] = -140;

        // Dead end left a singleton 二萬 at (700, 650).
        var deadSingleton = new Face(new Rectangle(700, 650, 40, 54), FaceKind.Regular, true, pat, 150) { Name = "二萬", NameScore = .95f };
        var memory = new DeadEndMemory();
        memory.RecordDeadEnd(new BoardView(Theme.Tranquility, [deadSingleton], 40), boardArea, GameMode.DailyClassic);

        // Retry board has named 二萬 pair (distance 0.04) and flower pair (distance 0.09).
        var wanA = new Face(new Rectangle(120, 400, 40, 54), FaceKind.Regular, true, pat, 150) { Name = "二萬", NameScore = .95f };
        var wanB = new Face(new Rectangle(260, 400, 40, 54), FaceKind.Regular, true, pat, 150) { Name = "二萬", NameScore = .95f };
        var flowerA = new Face(new Rectangle(120, 560, 40, 54), FaceKind.Green, true, pat, 150) { Name = "菊", NameScore = .95f };
        var flowerB = new Face(new Rectangle(260, 560, 40, 54), FaceKind.Green, true, pat, 150) { Name = "梅", NameScore = .95f };

        Move[] moves = MovePlanner.Find(
            new BoardView(Theme.Tranquility, [wanA, wanB, flowerA, flowerB], 40),
            GameMode.DailyClassic, default, recovery: true, deadEnds: memory, boardArea: boardArea);

        Assert.Equal(2, moves.Length);
        Assert.Equal((flowerA.Center, flowerB.Center), (moves[0].A, moves[0].B));
    }

    [Fact]
    public void OrderRecordedRoutesDoesNotPreferOldConfirmedDeadEndMoveOverUntriedMove()
    {
        var boardArea = new Rectangle(0, 0, 600, 600);
        var a1 = MakeFace(40, FaceKind.Regular, true, []) with { Name = "一筒", NameScore = .9f };
        var a2 = MakeFace(140, FaceKind.Regular, true, []) with { Name = "一筒", NameScore = .9f };
        var b1 = MakeFace(240, FaceKind.Regular, true, []) with { Name = "二筒", NameScore = .9f };
        var b2 = MakeFace(340, FaceKind.Regular, true, []) with { Name = "二筒", NameScore = .9f };
        var board = new BoardView(Theme.Tranquility, [a1, a2, b1, b2], 40);
        var oldMove = new Move(a1, a2, .04, false, 10);
        var untriedMove = new Move(b1, b2, .04, false, 20);

        var memory = new DeadEndMemory();
        string state = memory.ObserveState(board, boardArea, GameMode.DailyClassic);
        memory.RecordMoveOutcome(state, oldMove, board, boardArea, confirmed: true, GameMode.DailyClassic);

        // Passing [untriedMove, oldMove] must keep untriedMove first (confirmedEdges must not boost oldMove).
        Move[] ordered = memory.OrderRecordedRoutes(state, [untriedMove, oldMove], board, boardArea, GameMode.DailyClassic);
        Assert.Equal((untriedMove.A, untriedMove.B), (ordered[0].A, ordered[0].B));

        // Recording oldMove as a failedChoice must push it behind untriedMove even if passed first.
        memory.RecordFailedChoice(state, oldMove, board, boardArea, GameMode.DailyClassic);
        Move[] afterFail = memory.OrderRecordedRoutes(state, [oldMove, untriedMove], board, boardArea, GameMode.DailyClassic);
        Assert.Equal((untriedMove.A, untriedMove.B), (afterFail[0].A, afterFail[0].B));
    }

    [Fact]
    public void OrderAfterReopeningDemotesFailedChoiceEvenWithoutSharedSlotAlternative()
    {
        var boardArea = new Rectangle(0, 0, 600, 600);
        var wanA = MakeFace(40, FaceKind.Regular, true, []) with { Name = "二萬", NameScore = .95f };
        var wanB = MakeFace(140, FaceKind.Regular, true, []) with { Name = "二萬", NameScore = .95f };
        var flwA = MakeFace(240, FaceKind.Green, true, []);
        var flwB = MakeFace(340, FaceKind.Green, true, []);
        var board = new BoardView(Theme.Tranquility, [wanA, wanB, flwA, flwB], 40);
        var failedWan = new Move(wanA, wanB, .04, false, 100);
        var flowerMove = new Move(flwA, flwB, .09, false, 10);

        var memory = new DeadEndMemory();
        string state = memory.ObserveState(board, boardArea, GameMode.DailyClassic);
        memory.RecordFailedChoice(state, failedWan, board, boardArea, GameMode.DailyClassic);

        Move[] reordered = memory.OrderAfterReopening(state, [failedWan, flowerMove], board, boardArea, GameMode.DailyClassic);
        Assert.Equal((flowerMove.A, flowerMove.B), (reordered[0].A, reordered[0].B));
        Assert.Equal((failedWan.A, failedWan.B), (reordered[1].A, reordered[1].B));
    }

    [Fact]
    public void StateKeyIgnoresPixelNoiseOnNamedRegularAndWildcardTiles()
    {
        var area = new Rectangle(0, 0, 600, 600);
        float[] patA = new float[22 * 28 * 3];
        float[] patB = new float[22 * 28 * 3];
        for (int i = 0; i < patB.Length; i += 3) patB[i] = -120;

        var boardA = new BoardView(Theme.Tranquility,
        [
            MakeFace(40, FaceKind.Regular, true, patA) with { Name = "北", NameScore = .92f },
            MakeFace(140, FaceKind.Green, true, patA),
            MakeFace(240, FaceKind.Amber, true, patA)
        ], 40);
        var boardB = new BoardView(Theme.Tranquility,
        [
            MakeFace(40, FaceKind.Regular, true, patB) with { Name = "北", NameScore = .88f },
            MakeFace(140, FaceKind.Green, true, patB),
            MakeFace(240, FaceKind.Amber, true, patB)
        ], 40);

        var memory = new DeadEndMemory();
        Assert.Equal(
            memory.ObserveState(boardA, area, GameMode.DailyClassic),
            memory.ObserveState(boardB, area, GameMode.DailyClassic));
    }

    [Fact]
    public void DeadEndBacktrackingPropagatesPastExhaustedBranchesToEarlierPivot()
    {
        var area = new Rectangle(0, 0, 800, 800);
        var hud = new Hud(GameMode.DailyClassic, 12, 2, null, null, null, area, 0);
        var a1 = MakeFace(40, FaceKind.Regular, true, []) with { Name = "一筒", NameScore = .9f };
        var a2 = MakeFace(120, FaceKind.Regular, true, []) with { Name = "一筒", NameScore = .9f };
        var b1 = MakeFace(200, FaceKind.Regular, true, []) with { Name = "二萬", NameScore = .9f };
        var b2 = MakeFace(280, FaceKind.Regular, true, []) with { Name = "二萬", NameScore = .9f };
        var c1 = MakeFace(360, FaceKind.Green, true, []);
        var c2 = MakeFace(440, FaceKind.Green, true, []);
        var d1 = MakeFace(520, FaceKind.Regular, true, []) with { Name = "三筒", NameScore = .9f };
        var d2 = MakeFace(600, FaceKind.Regular, true, []) with { Name = "三筒", NameScore = .9f };

        var rootMove = new Move(a1, a2, .04, false, 10);
        var pivotTaken = new Move(b1, b2, .04, false, 10);
        var pivotAlt = new Move(c1, c2, .09, false, 5); // Non-SharesSlot alternative!
        var forcedTail = new Move(d1, d2, .04, false, 5); // Only candidate -> exhausted after trying!

        var root = new GamePlayer.Branch(hud, [rootMove], 40) { StateKey = "s0", BoardArea = area };
        root.RecordAttempt(rootMove);
        var pivot = new GamePlayer.Branch(hud, [pivotTaken, pivotAlt], 40) { StateKey = "s1", BoardArea = area };
        pivot.RecordAttempt(pivotTaken);
        var tail = new GamePlayer.Branch(hud, [forcedTail], 40) { StateKey = "s2", BoardArea = area };
        tail.RecordAttempt(forcedTail);
        var deadLeaf = new GamePlayer.Branch(hud, [], 40) { StateKey = "s3", BoardArea = area };

        var history = new Stack<GamePlayer.Branch>();
        history.Push(root);
        history.Push(pivot);
        history.Push(tail);
        history.Push(deadLeaf);

        var memory = new DeadEndMemory();
        var recorded = GamePlayer.RecordFailedFrontier(memory, history, maxChoices: 1);

        // Propagation must pass through exhausted tail (s2) to mark pivotTaken at s1 too!
        Assert.True(memory.IsStateExhausted("s3"));
        Assert.True(memory.IsStateExhausted("s2"));
        Assert.False(memory.IsStateExhausted("s1"));
        Assert.True(memory.IsFailedChoice("s1", pivotTaken, 40, area, GameMode.DailyClassic));
        Assert.Contains(pivotTaken, recorded);
        // SearchRoute should only keep the prefix before pivot (s0 -> rootMove), NOT pivotTaken or forcedTail.
        Assert.Equal(1, memory.SearchRouteCount);
    }

    [Fact]
    public void OfflineDealSolverSolvesVerticalTwinDeadlockAfterFirstPassDeadEnd()
    {
        // Reproduce the exact 2026-12-19 DailyClassic vertical-twin trap:
        // - Early free pair: 二萬_A (100,200) and 二萬_B (200,200)
        // - Free 東_1 (100,400)
        // - Bottom-right stack: flower_1 (500,400) covers 二萬_C (502,402), and flower_2 (600,400) is free.
        // - Hidden underneath 二萬_C (unrevealed on Pass 1!): 二萬_D (504,404) and 東_2 (504,412)
        // On Pass 1, solver takes 二萬_A + 二萬_B early, then flower_1 + flower_2 -> reveals 二萬_C,
        // hits dead end with 二萬_C and 東_1 stranded (二萬_D and 東_2 are still hidden!).
        var area = new Rectangle(0, 0, 800, 600);
        const int tw = 40, th = 54;
        Face Tile(int x, int y, FaceKind kind, string? name, bool avail = true, double shape = 190)
            => new(new Rectangle(x, y, tw, th), kind, avail, [], shape) { Name = name, NameScore = name is null ? 0f : .95f };

        var wanA = Tile(100, 200, FaceKind.Regular, "二萬");
        var wanB = Tile(200, 200, FaceKind.Regular, "二萬");
        var east1 = Tile(100, 400, FaceKind.Regular, "東");
        var flw1 = Tile(500, 400, FaceKind.Green, null);
        var flw2 = Tile(620, 400, FaceKind.Green, null);
        var wanC = Tile(502, 402, FaceKind.Regular, "二萬");
        var wanD = Tile(504, 404, FaceKind.Regular, "二萬");
        var east2 = Tile(506, 408, FaceKind.Regular, "東");

        var model = new KnownBoardModel();
        var pass1 = model.StartRun();

        // Pass 1, Step 0: initial visible board (wanC, wanD, east2 hidden under flw1/wanC).
        var initBoard = new BoardView(Theme.Tranquility, [wanA, wanB, east1, flw1, flw2], tw);
        pass1.ObserveBoard(initBoard, area, GameMode.DailyClassic);

        // Pass 1, Move 1: mistakenly eliminate wanA + wanB.
        pass1.RecordConfirmedMove(new Move(wanA, wanB, .04, false, 0), initBoard, area);
        var afterWan = new BoardView(Theme.Tranquility, [east1, flw1, flw2], tw);
        pass1.ObserveBoard(afterWan, area, GameMode.DailyClassic);

        // Pass 1, Move 2: eliminate flw1 + flw2 -> uncovers wanC!
        pass1.RecordConfirmedMove(new Move(flw1, flw2, .09, false, 0), afterWan, area);
        var deadBoard = new BoardView(Theme.Tranquility, [east1, wanC], tw);
        pass1.ObserveBoard(deadBoard, area, GameMode.DailyClassic);

        // Pass 1 hits dead end with east1 and wanC stranded (wanD and east2 still hidden!).
        pass1.MarkDeadEnd(deadBoard, area);

        // Pass 2: restart from initial board. Even BEFORE wanD & east2 are known,
        // OfflineDealSolver must refuse to pair wanA+wanB, clear flw1+flw2 first, and pair wanC!
        var pass2 = model.StartRun();
        pass2.ObserveBoard(initBoard, area, GameMode.DailyClassic);
        OfflinePlan? plan = OfflineDealSolver.Solve(model, pass2.BuildRemovedMask(), GameMode.DailyClassic);

        Assert.NotNull(plan);
        Assert.True(plan!.UnlockedAllDeadEnds);
        Assert.True(plan.Steps.Length >= 2);
        // First step MUST clear the flowers to uncover wanC, NOT consume wanA+wanB!
        var firstTileA = model.Tiles[plan.Steps[0].FirstId];
        var firstTileB = model.Tiles[plan.Steps[0].SecondId];
        Assert.Equal(FaceKind.Green, firstTileA.Kind);
        Assert.Equal(FaceKind.Green, firstTileB.Kind);

        // Second step MUST clear wanC (paired with wanA or wanB).
        var secondTileA = model.Tiles[plan.Steps[1].FirstId];
        var secondTileB = model.Tiles[plan.Steps[1].SecondId];
        Assert.Equal("二萬", secondTileA.Name);
        Assert.Equal("二萬", secondTileB.Name);
        Assert.True(secondTileA.WasDeadEndTile || secondTileB.WasDeadEndTile);

        // Now execute those two steps on Pass 2 -> wanD and east2 are revealed underneath wanC!
        pass2.RecordConfirmedMove(new Move(flw1, flw2, .09, false, 0), initBoard, area);
        var pass2Mid = new BoardView(Theme.Tranquility, [wanA, wanB, east1, wanC], tw);
        pass2.ObserveBoard(pass2Mid, area, GameMode.DailyClassic);
        pass2.RecordConfirmedMove(new Move(wanA, wanC, .04, false, 0), pass2Mid, area);
        var pass2Revealed = new BoardView(Theme.Tranquility, [wanB, east1, wanD, east2], tw);
        pass2.ObserveBoard(pass2Revealed, area, GameMode.DailyClassic);

        // Re-solve with the revealed hidden tiles -> must find a 100% FullClear!
        OfflinePlan? finishPlan = OfflineDealSolver.Solve(model, pass2.BuildRemovedMask(), GameMode.DailyClassic);
        Assert.NotNull(finishPlan);
        Assert.True(finishPlan!.FullClear);
        Assert.Equal(2, finishPlan.Steps.Length);
    }

    [Fact]
    public void KnownBoardModelSurvivesDeadEndMemoryReloadAndResetsOnDifferentDeal()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mahjong-model-{Guid.NewGuid():N}.json");
        try
        {
            var area = new Rectangle(0, 0, 800, 600);
            const int tw = 40, th = 54;
            Face[] dealA = Enumerable.Range(0, 8)
                .Select(i => new Face(new Rectangle(60 + i * 70, 200, tw, th), FaceKind.Regular, true, [], 190)
                {
                    Name = i < 4 ? "一筒" : "二筒",
                    NameScore = .95f
                }).ToArray();

            var memory = new DeadEndMemory(path);
            var run = memory.BoardModel.StartRun();
            run.ObserveBoard(new BoardView(Theme.Tranquility, dealA, tw), area, GameMode.DailyClassic);
            run.MarkDeadEnd(new BoardView(Theme.Tranquility, [dealA[0]], tw), area);
            memory.Save();

            var reloaded = DeadEndMemory.Load(path);
            Assert.True(reloaded.HasBoardModel);
            Assert.Equal(8, reloaded.BoardModel.Tiles.Count);
            Assert.Equal(1, reloaded.BoardModel.DeadEndCount);
            Assert.Contains(reloaded.BoardModel.Tiles, t => t.WasDeadEndTile);

            // Observing a completely different initial deal resets the model automatically.
            Face[] dealB = Enumerable.Range(0, 8)
                .Select(i => new Face(new Rectangle(60 + i * 70, 420, tw, th), FaceKind.Green, true, [], 190))
                .ToArray();
            var newRun = reloaded.BoardModel.StartRun();
            newRun.ObserveBoard(new BoardView(Theme.Tranquility, dealB, tw), area, GameMode.DailyClassic);
            Assert.Equal(0, reloaded.BoardModel.DeadEndCount);
            Assert.All(reloaded.BoardModel.Tiles, t => Assert.Equal(FaceKind.Green, t.Kind));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void ContinueWarningIsOnlyAllowedInLightningModeAndNeverOnDeadEndCard()
    {
        Assert.True(GamePlayer.ShouldContinueWarning(GameMode.LightningTiles, looksLikeNoMovesPanel: true, confirmedDeadEnd: false));
        Assert.False(GamePlayer.ShouldContinueWarning(GameMode.LightningTiles, looksLikeNoMovesPanel: true, confirmedDeadEnd: true));
        Assert.False(GamePlayer.ShouldContinueWarning(GameMode.LightningTiles, looksLikeNoMovesPanel: false, confirmedDeadEnd: false));
        Assert.False(GamePlayer.ShouldContinueWarning(GameMode.DailyClassic, looksLikeNoMovesPanel: true, confirmedDeadEnd: false));
        Assert.False(GamePlayer.ShouldContinueWarning(GameMode.Classic, looksLikeNoMovesPanel: true, confirmedDeadEnd: false));
        Assert.False(GamePlayer.ShouldContinueWarning(GameMode.GoldenTiles, looksLikeNoMovesPanel: true, confirmedDeadEnd: false));
        Assert.False(GamePlayer.ShouldContinueWarning(GameMode.MatchAttack, looksLikeNoMovesPanel: true, confirmedDeadEnd: false));
        Assert.False(GamePlayer.ShouldContinueWarning(GameMode.ScoreAttack, looksLikeNoMovesPanel: true, confirmedDeadEnd: false));
    }

    [Fact]
    public void ShadowedWanTileWithStrongMarginIsAccepted()
    {
        Assert.True(TileReader.IsConfidentWanTop(bestTop: 0.41f, secondTop: 0.24f, bestFine: 0.54f, dense: false));
        Assert.True(TileReader.IsConfidentWanTop(bestTop: 0.42f, secondTop: 0.26f, bestFine: 0.57f, dense: true));
        Assert.False(TileReader.IsConfidentWanTop(bestTop: 0.41f, secondTop: 0.34f, bestFine: 0.54f, dense: false));
        Assert.False(TileReader.IsConfidentWanTop(bestTop: 0.41f, secondTop: 0.24f, bestFine: 0.42f, dense: false));
        Assert.True(TileReader.IsConfidentWanTop(bestTop: 0.50f, secondTop: 0.41f, bestFine: 0.48f, dense: false));
        Assert.False(TileReader.IsConfidentWanTop(bestTop: 0.50f, secondTop: 0.44f, bestFine: 0.48f, dense: false));
        Assert.True(TileReader.IsConfidentWanTop(bestTop: 0.50f, secondTop: 0.45f, bestFine: 0.48f, dense: true));
    }

    [Fact]
    public void SixWanGlyphTriggersTallWanRankWhileOneWanBarDoesNot()
    {
        using var bmp = new Bitmap(58, 79);
        using var g = Graphics.FromImage(bmp);
        using var blue = new SolidBrush(Color.FromArgb(20, 40, 110));
        var bounds = new Rectangle(0, 0, 58, 79);

        // Single thin horizontal stroke (一萬) -> NOT tall.
        g.Clear(Color.WhiteSmoke);
        g.FillRectangle(blue, 14, 20, 30, 5);
        Assert.False(TileReader.HasTallWanRank(new PixelImage(bmp), bounds));

        // Top dot + horizontal bar + bottom legs (六萬) -> tall!
        g.Clear(Color.WhiteSmoke);
        g.FillRectangle(blue, 26, 10, 6, 5);
        g.FillRectangle(blue, 12, 18, 34, 4);
        g.FillRectangle(blue, 16, 26, 6, 6);
        g.FillRectangle(blue, 36, 26, 6, 6);
        Assert.True(TileReader.HasTallWanRank(new PixelImage(bmp), bounds));
    }

    [Fact]
    public void AllTilesRecognizedAcrossFourDirectionShadowsAndOcclusions()
    {
        var templates = TileReader.LoadTemplatesForTest(Theme.Tranquility, large: false);
        if (templates is null) return;
        Assert.Equal(42, templates.Length);

        const int tw = 74, th = 100;
        const int tx = 110, ty = 110;
        var tileRect = new Rectangle(tx, ty, tw, th);

        static void DrawTemplate(Bitmap bmp, (string Name, FaceKind Kind, int Width, int Height, byte[] Rgb) tpl, Rectangle dst)
        {
            for (int y = 0; y < dst.Height; y++)
            {
                int sy = Math.Clamp((int)((y + 0.5) * tpl.Height / dst.Height), 0, tpl.Height - 1);
                for (int x = 0; x < dst.Width; x++)
                {
                    int sx = Math.Clamp((int)((x + 0.5) * tpl.Width / dst.Width), 0, tpl.Width - 1);
                    int idx = (sy * tpl.Width + sx) * 3;
                    bmp.SetPixel(dst.X + x, dst.Y + y, Color.FromArgb(tpl.Rgb[idx], tpl.Rgb[idx + 1], tpl.Rgb[idx + 2]));
                }
            }
        }

        static void ApplyBevelShadow(Bitmap bmp, Rectangle dst, int dir)
        {
            int depthY = (int)Math.Round(dst.Height * 0.11);
            int depthX = (int)Math.Round(dst.Width * 0.11);
            if (dir == 0 || dir == 1) // Top or Bottom
            {
                for (int d = 0; d < depthY; d++)
                {
                    double mult = 0.42 + 0.30 * d / Math.Max(1, depthY - 1);
                    int y = dir == 0 ? dst.Top + d : dst.Bottom - 1 - d;
                    for (int x = dst.Left; x < dst.Right; x++)
                    {
                        Color c = bmp.GetPixel(x, y);
                        bmp.SetPixel(x, y, Color.FromArgb(
                            (int)(c.R * mult), (int)(c.G * mult), (int)(c.B * mult)));
                    }
                }
            }
            else // Left or Right
            {
                for (int d = 0; d < depthX; d++)
                {
                    double mult = 0.42 + 0.30 * d / Math.Max(1, depthX - 1);
                    int x = dir == 2 ? dst.Left + d : dst.Right - 1 - d;
                    for (int y = dst.Top; y < dst.Bottom; y++)
                    {
                        Color c = bmp.GetPixel(x, y);
                        bmp.SetPixel(x, y, Color.FromArgb(
                            (int)(c.R * mult), (int)(c.G * mult), (int)(c.B * mult)));
                    }
                }
            }
        }

        string[] dirNames = ["Top", "Bottom", "Left", "Right"];
        int cleanOk = 0, cleanWrong = 0;
        int shadowOk = 0, shadowWrong = 0;
        int occOk = 0, occWrong = 0;
        int upperOk = 0, upperWrong = 0;
        var issues = new List<string>();

        using var bmp = new Bitmap(320, 320, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);

        // Suite 1: Clean baseline (42 tiles)
        for (int i = 0; i < templates.Length; i++)
        {
            var tpl = templates[i];
            g.Clear(Color.FromArgb(40, 65, 100));
            DrawTemplate(bmp, tpl, tileRect);
            var faces = new List<Face> { new(tileRect, tpl.Kind, true, [], 190) };
            TileReader.Assign(new PixelImage(bmp), faces, Theme.Tranquility, TileStyle.Standard);
            if (faces[0].Name == tpl.Name) cleanOk++;
            else
            {
                if (faces[0].Name is not null) cleanWrong++;
                issues.Add($"Clean {tpl.Name} -> {faces[0].Name ?? "<null>"}");
            }
        }

        // Suite 2: 4-direction dark bevel shadow (42 x 4 = 168 cases)
        for (int i = 0; i < templates.Length; i++)
        {
            var tpl = templates[i];
            for (int dir = 0; dir < 4; dir++)
            {
                g.Clear(Color.FromArgb(40, 65, 100));
                DrawTemplate(bmp, tpl, tileRect);
                ApplyBevelShadow(bmp, tileRect, dir);
                var faces = new List<Face> { new(tileRect, tpl.Kind, true, [], 182) };
                TileReader.Assign(new PixelImage(bmp), faces, Theme.Tranquility, TileStyle.Standard);
                if (faces[0].Name == tpl.Name) shadowOk++;
                else
                {
                    if (faces[0].Name is not null) shadowWrong++;
                    issues.Add($"Shadow-{dirNames[dir]} {tpl.Name} -> {faces[0].Name ?? "<null>"}");
                }
            }
        }

        // Suite 3: 4-direction adjacent higher-tile occlusion (14% overlap + 3px seam shadow, 42 x 4 = 168 cases)
        int ovY = (int)Math.Round(th * 0.14);
        int ovX = (int)Math.Round(tw * 0.14);
        for (int i = 0; i < templates.Length; i++)
        {
            var tpl = templates[i];
            var occTpl = templates[(i + 15) % templates.Length];
            for (int dir = 0; dir < 4; dir++)
            {
                Rectangle occRect = dir switch
                {
                    0 => new Rectangle(tx, ty - th + ovY, tw, th),       // Top occluder
                    1 => new Rectangle(tx, ty + th - ovY, tw, th),       // Bottom occluder
                    2 => new Rectangle(tx - tw + ovX, ty, tw, th),       // Left occluder
                    _ => new Rectangle(tx + tw - ovX, ty, tw, th)        // Right occluder
                };

                g.Clear(Color.FromArgb(40, 65, 100));
                DrawTemplate(bmp, tpl, tileRect);
                // 3px dark drop shadow cast by the higher occluder just past its seam
                using (var seam = new SolidBrush(Color.FromArgb(65, 55, 50)))
                {
                    if (dir == 0) g.FillRectangle(seam, tileRect.Left, occRect.Bottom, tileRect.Width, 3);
                    else if (dir == 1) g.FillRectangle(seam, tileRect.Left, occRect.Top - 3, tileRect.Width, 3);
                    else if (dir == 2) g.FillRectangle(seam, occRect.Right, tileRect.Top, 3, tileRect.Height);
                    else g.FillRectangle(seam, occRect.Left - 3, tileRect.Top, 3, tileRect.Height);
                }
                DrawTemplate(bmp, occTpl, occRect);

                var faces = new List<Face>
                {
                    new(tileRect, tpl.Kind, true, [], 175),
                    new(occRect, occTpl.Kind, true, [], 190)
                };
                TileReader.Assign(new PixelImage(bmp), faces, Theme.Tranquility, TileStyle.Standard);

                if (faces[0].Name == tpl.Name) occOk++;
                else
                {
                    if (faces[0].Name is not null) occWrong++;
                    issues.Add($"Occl-{dirNames[dir]} {tpl.Name} -> {faces[0].Name ?? "<null>"}");
                }
                if (faces[1].Name == occTpl.Name) upperOk++;
                else
                {
                    if (faces[1].Name is not null) upperWrong++;
                    issues.Add($"Upper-{dirNames[dir]} {occTpl.Name} (over {tpl.Name}) -> {faces[1].Name ?? "<null>"}");
                }
            }
        }

        string summary = $"Clean={cleanOk}/42 (wrong={cleanWrong}), Shadow={shadowOk}/168 (wrong={shadowWrong}), " +
            $"Occl={occOk}/168 (wrong={occWrong}), Upper={upperOk}/168 (wrong={upperWrong}). " +
            (issues.Count > 0 ? "Issues: " + string.Join("; ", issues.Take(20)) : "");
        Assert.True(cleanOk == 42 && cleanWrong == 0, summary);
        Assert.True(shadowWrong == 0, summary);
        Assert.True(occWrong == 0, summary);
        Assert.True(upperOk == 168 && upperWrong == 0, summary);
        Assert.True(shadowOk >= 164, summary);
        Assert.True(occOk >= 160, summary);
    }

    [Fact]
    public void RefineRegularBoundsHandlesLeftAndRightOcclusion()
    {
        using var bmp = new Bitmap(900, 620, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(40, 65, 100));
            const int tw = 74, th = 100;

            void DrawTile(int x, int y, Color inkColor, bool raised)
            {
                if (raised)
                {
                    using var bevel = new SolidBrush(Color.FromArgb(135, 78, 48));
                    g.FillRectangle(bevel, x + 4, y + 4, tw + 2, th + 3);
                }
                using var face = new SolidBrush(Color.FromArgb(234, 234, 234));
                g.FillRectangle(face, x, y, tw, th);
                using var ink = new SolidBrush(inkColor);
                g.FillEllipse(ink, x + 18, y + 24, 38, 50);
            }

            // Reference Shape=190 tiles so FacePalette establishes nominal 74x100 scale.
            DrawTile(620, 140, Color.FromArgb(35, 125, 55), raised: true);
            DrawTile(720, 140, Color.FromArgb(35, 125, 55), raised: true);

            // Target lower-layer tile at (240, 260) with a raised tile overlapping its left edge by 10px.
            DrawTile(240, 260, Color.FromArgb(180, 40, 40), raised: false);
            DrawTile(176, 256, Color.FromArgb(35, 75, 155), raised: true);

            // Partner tile elsewhere on the board with a raised tile overlapping its right edge by 10px.
            DrawTile(440, 260, Color.FromArgb(180, 40, 40), raised: false);
            DrawTile(504, 256, Color.FromArgb(35, 75, 155), raised: true);
        }

        var boardRect = new Rectangle(0, 80, 900, 520);
        BoardView board = new BoardReader().Read(new PixelImage(bmp), boardRect, Theme.Tranquility, TileStyle.Standard, default);
        Move[] moves = MovePlanner.Find(board, GameMode.LightningTiles, default, boardArea: boardRect);
        Assert.Contains(moves, m =>
            (Math.Abs(m.A.X - 277) <= 16 && Math.Abs(m.A.Y - 310) <= 16 && Math.Abs(m.B.X - 477) <= 16 && Math.Abs(m.B.Y - 310) <= 16)
            || (Math.Abs(m.B.X - 277) <= 16 && Math.Abs(m.B.Y - 310) <= 16 && Math.Abs(m.A.X - 477) <= 16 && Math.Abs(m.A.Y - 310) <= 16));
    }

    [Fact]
    public void ShrunkenBrightTileFromLeftShadowAndBottomOcclusionIsDetectedAndPaired()
    {
        using var bmp = new Bitmap(900, 620, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(40, 65, 100));
            const int tw = 74, th = 100;

            void DrawTile(int x, int y, Color inkColor, bool raised, bool leftShadow = false)
            {
                if (raised)
                {
                    using var bevel = new SolidBrush(Color.FromArgb(135, 78, 48));
                    g.FillRectangle(bevel, x + 4, y + 4, tw + 2, th + 3);
                }
                using var face = new SolidBrush(Color.FromArgb(234, 234, 234));
                g.FillRectangle(face, x, y, tw, th);
                if (leftShadow)
                {
                    using var sh = new SolidBrush(Color.FromArgb(95, 85, 80));
                    g.FillRectangle(sh, x, y, 15, th);
                }
                using var ink = new SolidBrush(inkColor);
                g.FillRectangle(ink, x + 20, y + 20, 34, 12);
                g.FillRectangle(ink, x + 28, y + 42, 18, 36);
            }

            // Reference Shape=190 tiles so FacePalette establishes nominal 74x100 scale.
            DrawTile(620, 140, Color.FromArgb(35, 125, 55), raised: true);
            DrawTile(720, 140, Color.FromArgb(35, 125, 55), raised: true);

            // Target lower-layer tile at (240, 260) with BOTH a 15px left bevel shadow (shrinking width to 59 < 74-9)
            // AND a raised tile overlapping its bottom 14px (shrinking height to 86).
            DrawTile(240, 260, Color.FromArgb(180, 40, 40), raised: false, leftShadow: true);
            DrawTile(226, 346, Color.FromArgb(35, 75, 155), raised: true);

            // Clean partner tile at (460, 260).
            DrawTile(460, 260, Color.FromArgb(180, 40, 40), raised: true);
        }

        var boardRect = new Rectangle(0, 80, 900, 520);
        BoardView board = new BoardReader().Read(new PixelImage(bmp), boardRect, Theme.Tranquility, TileStyle.Standard, default);
        Face? recovered = board.Faces.FirstOrDefault(f =>
            f.Available && Math.Abs(f.Center.X - 277) <= 14 && Math.Abs(f.Center.Y - 310) <= 14);
        Assert.NotNull(recovered);
        Assert.InRange(recovered!.Bounds.Width, 70, 78);
        Assert.InRange(recovered.Bounds.Height, 96, 104);

        Move[] moves = MovePlanner.Find(board, GameMode.LightningTiles, default, boardArea: boardRect);
        Assert.Contains(moves, m =>
            (Math.Abs(m.A.X - 277) <= 16 && Math.Abs(m.A.Y - 310) <= 16 && Math.Abs(m.B.X - 497) <= 16 && Math.Abs(m.B.Y - 310) <= 16)
            || (Math.Abs(m.B.X - 277) <= 16 && Math.Abs(m.B.Y - 310) <= 16 && Math.Abs(m.A.X - 497) <= 16 && Math.Abs(m.A.Y - 310) <= 16));
    }

    [Fact]
    public void BrightSeasonBelowDimmedRegularTileIsNotShadowedBySeamPhantom()
    {
        using var bmp = new Bitmap(900, 620, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(40, 65, 100));
            const int tw = 60, th = 82;

            void DrawRegular(int x, int y, bool bright, Color inkColor)
            {
                using var face = new SolidBrush(bright ? Color.FromArgb(234, 234, 234) : Color.FromArgb(142, 142, 142));
                g.FillRectangle(face, x, y, tw, th);
                using var ink = new SolidBrush(inkColor);
                g.FillEllipse(ink, x + 16, y + 20, 28, 38);
            }

            void DrawSeason(int x, int y, Color artColor)
            {
                using var bevel = new SolidBrush(Color.FromArgb(130, 72, 36));
                g.FillRectangle(bevel, x + 3, y + 3, tw + 2, th + 3);
                using var amber = new SolidBrush(Color.FromArgb(244, 160, 60));
                g.FillRectangle(amber, x, y, tw, th);
                using var art = new SolidBrush(artColor);
                g.FillEllipse(art, x + 16, y + 24, 28, 32);
            }

            // Reference bright tiles to establish 60x82 nominal scale.
            DrawRegular(120, 140, bright: true, Color.FromArgb(35, 125, 55));
            DrawRegular(200, 140, bright: true, Color.FromArgb(35, 125, 55));

            // Dimmed regular tile directly above a raised bright Amber season tile (slight vertical overlap).
            DrawRegular(360, 200, bright: false, Color.FromArgb(45, 45, 70));
            DrawSeason(358, 274, Color.FromArgb(40, 130, 35));

            // Partner bright Amber season tile elsewhere on the board.
            DrawSeason(580, 200, Color.FromArgb(25, 80, 165));
        }

        var boardRect = new Rectangle(0, 80, 900, 520);
        BoardView board = new BoardReader().Read(new PixelImage(bmp), boardRect,
            Theme.Tranquility, TileStyle.Standard, default, allowGold: false);

        Face[] brightAmbers = board.Faces.Where(f => f.Kind == FaceKind.Amber && f.Available).ToArray();
        Assert.Equal(2, brightAmbers.Length);
        Assert.DoesNotContain(board.Faces, f => f.Kind == FaceKind.Regular && Math.Abs(f.Bounds.X - 358) <= 12 && f.Bounds.Y is >= 235 and <= 295);

        Move[] moves = MovePlanner.Find(board, GameMode.MatchAttack, default, boardArea: boardRect);
        Assert.Contains(moves, m => m.First.Kind == FaceKind.Amber && m.Second.Kind == FaceKind.Amber && m.Distance <= 0.10);
    }

    [Fact]
    public void TemplateArbitrationScoresRealTileFarAboveSeamPhantom()
    {
        var templates = TileReader.LoadTemplatesForTest(Theme.Tranquility, large: false);
        if (templates is null) return;
        var oneDot = templates.First(t => t.Name == "一筒");
        var spring = templates.First(t => t.Name == "春");

        const int tw = 60, th = 82;
        using var bmp = new Bitmap(260, 300, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
            g.Clear(Color.FromArgb(40, 65, 100));

        static void Blit(Bitmap b, (string Name, FaceKind Kind, int Width, int Height, byte[] Rgb) tpl, Rectangle dst, double mult)
        {
            for (int y = 0; y < dst.Height; y++)
            {
                int sy = Math.Clamp((int)((y + 0.5) * tpl.Height / dst.Height), 0, tpl.Height - 1);
                for (int x = 0; x < dst.Width; x++)
                {
                    int sx = Math.Clamp((int)((x + 0.5) * tpl.Width / dst.Width), 0, tpl.Width - 1);
                    int idx = (sy * tpl.Width + sx) * 3;
                    b.SetPixel(dst.X + x, dst.Y + y, Color.FromArgb(
                        (int)(tpl.Rgb[idx] * mult), (int)(tpl.Rgb[idx + 1] * mult), (int)(tpl.Rgb[idx + 2] * mult)));
                }
            }
        }

        // Dimmed 一筒 above bright 春 (overlapping seam).
        Blit(bmp, oneDot, new Rectangle(90, 60, tw, th), 0.62);
        Blit(bmp, spring, new Rectangle(88, 134, tw, th), 1.0);

        var img = new PixelImage(bmp);
        float realSpring = TileReader.QuickTemplateScore(img, new Rectangle(88, 134, tw, th), FaceKind.Amber, Theme.Tranquility, TileStyle.Standard);
        float seamPhantom = TileReader.QuickTemplateScore(img, new Rectangle(86, 112, tw + 4, th + 6), FaceKind.Regular, Theme.Tranquility, TileStyle.Standard);

        Assert.True(realSpring >= 0.70f, $"Expected real Spring >= 0.70, got {realSpring:0.000}");
        Assert.True(seamPhantom < 0.45f, $"Expected seam phantom < 0.45, got {seamPhantom:0.000}");
        Assert.True(realSpring >= seamPhantom + 0.25f, $"Expected gap >= 0.25, got real={realSpring:0.000} vs phantom={seamPhantom:0.000}");
    }

    [Fact]
    public void ResidualTemplateScanRecoversTwoSideOccludedTileWithZeroPhantoms()
    {
        var templates = TileReader.LoadTemplatesForTest(Theme.Tranquility, large: false);
        if (templates is null) return;
        var sixWan = templates.First(t => t.Name == "六萬");
        var leftOcc = templates.First(t => t.Name == "夏");
        var botOcc = templates.First(t => t.Name == "發");

        const int tw = 74, th = 100;
        var targetRect = new Rectangle(240, 160, tw, th);
        var leftRect = new Rectangle(240 - tw + 12, 156, tw, th);
        var botRect = new Rectangle(232, 160 + th - 15, tw, th);

        using var bmp = new Bitmap(560, 420, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp))
            g.Clear(Color.FromArgb(40, 65, 100));

        static void Blit(Bitmap b, (string Name, FaceKind Kind, int Width, int Height, byte[] Rgb) tpl, Rectangle dst)
        {
            for (int y = 0; y < dst.Height; y++)
            {
                int sy = Math.Clamp((int)((y + 0.5) * tpl.Height / dst.Height), 0, tpl.Height - 1);
                for (int x = 0; x < dst.Width; x++)
                {
                    int sx = Math.Clamp((int)((x + 0.5) * tpl.Width / dst.Width), 0, tpl.Width - 1);
                    int idx = (sy * tpl.Width + sx) * 3;
                    b.SetPixel(dst.X + x, dst.Y + y, Color.FromArgb(tpl.Rgb[idx], tpl.Rgb[idx + 1], tpl.Rgb[idx + 2]));
                }
            }
        }

        Blit(bmp, sixWan, targetRect);
        Blit(bmp, leftOcc, leftRect);
        Blit(bmp, botOcc, botRect);

        var img = new PixelImage(bmp);
        var boardArea = new Rectangle(0, 40, 560, 360);
        var area = Rectangle.Inflate(boardArea, -8, -8);
        var existing = new List<Face>
        {
            new(leftRect, FaceKind.Amber, true, [], 188) { Name = "夏" },
            new(botRect, FaceKind.Regular, true, [], 190) { Name = "發" }
        };

        List<Face> recovered = TileReader.ScanResidualTiles(img, area, boardArea, tw, th, existing,
            Theme.Tranquility, TileStyle.Standard, allowGold: false, default);

        Assert.Single(recovered);
        Assert.Equal("六萬", recovered[0].Name);
        Assert.True(recovered[0].Available);
        Assert.InRange(Math.Abs(recovered[0].Center.X - (targetRect.X + tw / 2)), 0, 5);
        Assert.InRange(Math.Abs(recovered[0].Center.Y - (targetRect.Y + th / 2)), 0, 5);
    }

    [Fact]
    public void LocalUnresolvedScreenshotsRegressionSuite()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mahjong-sweep", "unresolved");
        if (!Directory.Exists(dir)) return;

        var reader = new BoardReader();

        string springShot = Path.Combine(dir, "unresolved-20260331-134818-180.png");
        if (File.Exists(springShot))
        {
            using var bmp = new Bitmap(springShot);
            var img = new PixelImage(bmp);
            var area = new Rectangle(0, (int)(bmp.Height * 0.14), bmp.Width, (int)(bmp.Height * 0.72));
            foreach (bool rec in new[] { false, true })
            {
                BoardView board = reader.Read(img, area, Theme.Tranquility, TileStyle.Standard, default, recovery: rec, allowGold: false);
                Move[] moves = MovePlanner.Find(board, GameMode.MatchAttack, default, boardArea: area);
                Assert.Contains(moves, m => m.First.Kind == FaceKind.Amber && m.Second.Kind == FaceKind.Amber && m.Distance <= 0.10);
                Assert.DoesNotContain(board.Faces, f => f.Kind == FaceKind.Regular && Math.Abs(f.Bounds.X - 553) <= 8 && Math.Abs(f.Bounds.Y - 326) <= 8);
            }
        }

        string sixWanShot = Path.Combine(dir, "unresolved-20261130-174032-085.png");
        if (File.Exists(sixWanShot))
        {
            using var bmp = new Bitmap(sixWanShot);
            var img = new PixelImage(bmp);
            var area = new Rectangle(0, (int)(bmp.Height * 0.14), bmp.Width, (int)(bmp.Height * 0.72));
            var counters = LightningReader.ReadCounters(img, (int)(bmp.Height * 0.145), new GameTextReader(), default);
            foreach (bool rec in new[] { false, true })
            {
                BoardView board = reader.Read(img, area, Theme.Tranquility, TileStyle.Standard, default, lightning: counters, recovery: rec, allowGold: false);
                Move[] moves = MovePlanner.Find(board, GameMode.LightningTiles, default, boardArea: area);
                Assert.Contains(moves, m => m.First.Name == "六萬" && m.Second.Name == "六萬" && m.Distance <= 0.08);
            }
        }

        string wanShot = Path.Combine(dir, "unresolved-20261221-164841-054.png");
        if (File.Exists(wanShot))
        {
            using var bmp = new Bitmap(wanShot);
            var img = new PixelImage(bmp);
            var area = new Rectangle(0, 0, bmp.Width, bmp.Height);
            BoardView board = reader.Read(img, area, Theme.Tranquility, TileStyle.Standard, default, allowGold: false);
            Move[] moves = MovePlanner.Find(board, GameMode.MatchAttack, default, boardArea: area);
            Assert.Contains(moves, m => m.First.Name == "五萬" && m.Second.Name == "五萬" && m.Distance <= 0.08);
            Assert.Contains(moves, m => m.First.Name == "三萬" && m.Second.Name == "三萬" && m.Distance <= 0.08);
        }

        string mar07Score = Path.Combine(dir, "unresolved-20260331-090559-768.png");
        if (File.Exists(mar07Score))
        {
            using var bmp = new Bitmap(mar07Score);
            var img = new PixelImage(bmp);
            var area = new Rectangle(0, (int)(bmp.Height * 0.14), bmp.Width, (int)(bmp.Height * 0.72));
            BoardView board = reader.Read(img, area, Theme.Tranquility, TileStyle.Standard, default, allowGold: false);
            Move[] moves = MovePlanner.Find(board, GameMode.ScoreAttack, default, boardArea: area);
            Assert.Contains(moves, m => m.First.Name == "三萬" && m.Second.Name == "三萬" && m.Distance <= 0.08);
        }

        string modalShot = Path.Combine(dir, "unresolved-20260331-221858-781.png");
        if (File.Exists(modalShot))
        {
            using var bmp = new Bitmap(modalShot);
            var img = new PixelImage(bmp);
            Assert.NotNull(GameScreen.StartButton(img));
            Assert.Null(new HudReader().Read(img, GameMode.MatchAttack, default));
            GameScreen screen = GameScreen.Read(new GameTextReader(), img, default);
            Assert.Equal(GameMode.GoldenTiles, screen.StartChallengeMode());
        }

        string mar07LiveThreeWan = Path.Combine(dir, "unresolved-20260331-095832-951.png");
        if (File.Exists(mar07LiveThreeWan))
        {
            using var bmp = new Bitmap(mar07LiveThreeWan);
            var img = new PixelImage(bmp);
            var area = new Rectangle(0, (int)(bmp.Height * 0.14), bmp.Width, (int)(bmp.Height * 0.72));
            BoardView board = reader.Read(img, area, Theme.Tranquility, TileStyle.Standard, default, allowGold: false);
            Move[] moves = MovePlanner.Find(board, GameMode.ScoreAttack, default, boardArea: area);
            Assert.Contains(moves, m => !m.Uncertain && m.First.Name == "三萬" && m.Second.Name == "三萬" && m.Distance <= 0.08);
        }

        string mar07LiveFlower = Path.Combine(dir, "unresolved-20260331-095929-561.png");
        if (File.Exists(mar07LiveFlower))
        {
            using var bmp = new Bitmap(mar07LiveFlower);
            var img = new PixelImage(bmp);
            var area = new Rectangle(0, (int)(bmp.Height * 0.14), bmp.Width, (int)(bmp.Height * 0.72));
            BoardView board = reader.Read(img, area, Theme.Tranquility, TileStyle.Standard, default, allowGold: false);
            Move[] moves = MovePlanner.Find(board, GameMode.ScoreAttack, default, boardArea: area);
            Assert.Contains(moves, m => !m.Uncertain && m.First.Kind == FaceKind.Green && m.Second.Kind == FaceKind.Green && m.Distance <= 0.10);
            Assert.Contains(board.Faces, f => f.Available && f.Name == "三萬" && Math.Abs(f.Bounds.X - 1057) <= 8);
        }
    }

    [Fact]
    public void ClassifySimpleWanSeparatesOneTwoThreeFromEachOtherAndOtherWanTiles()
    {
        var templates = TileReader.LoadTemplatesForTest(Theme.Tranquility, large: false);
        if (templates is null) return;

        foreach (var (name, _, w, h, rgb) in templates)
        {
            if (!name.EndsWith('萬')) continue;
            using var bmp = new Bitmap(w, h);
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 3;
                bmp.SetPixel(x, y, Color.FromArgb(rgb[i], rgb[i + 1], rgb[i + 2]));
            }
            string? classified = TileReader.ClassifySimpleWan(new PixelImage(bmp), new Rectangle(0, 0, w, h));
            string? expected = name is "一萬" or "二萬" or "三萬" ? name : null;
            Assert.Equal(expected, classified);
        }
    }

    [Fact]
    public void SuspectBlockedPairsSkipsSandwichedAndConflictingNamedDarkTiles()
    {
        var pat = new float[22 * 28 * 3];
        // Sandwiched dark tile between left (x=40) and right (x=120) neighbors.
        var leftNeighbor = MakeFace(40, FaceKind.Regular, true, pat) with { Name = "白", NameScore = .90f };
        var sandwichedDark = MakeFace(80, FaceKind.Regular, false, pat) with { Name = "白", NameScore = .90f };
        var rightNeighbor = MakeFace(120, FaceKind.Regular, true, pat) with { Name = "東", NameScore = .90f };
        // Isolated dark tile with a conflicting name.
        var isolatedOther = MakeFace(240, FaceKind.Regular, false, pat) with { Name = "七筒", NameScore = .90f };

        Move[] moves = MovePlanner.Find(
            new BoardView(Theme.Tranquility, [leftNeighbor, sandwichedDark, rightNeighbor, isolatedOther], 40),
            GameMode.ScoreAttack, default, recovery: true);

        Assert.DoesNotContain(moves, m => m.First == sandwichedDark || m.Second == sandwichedDark);
        Assert.DoesNotContain(moves, m => m.First == isolatedOther || m.Second == isolatedOther);
    }

    [Fact]
    public void DeadEndMemoryCompactsStateCandidatesAndSkipsRedundantWrites()
    {
        string path = Path.Combine(Path.GetTempPath(), $"mahjong-compact-{Guid.NewGuid():N}.json");
        try
        {
            Rectangle area = new(0, 0, 800, 600);
            float[] pat = new float[22 * 28 * 3];
            Face a = MakeFace(60, FaceKind.Regular, true, pat) with { Name = "一萬", NameScore = .95f };
            Face b = MakeFace(160, FaceKind.Regular, true, pat) with { Name = "一萬", NameScore = .95f };
            var board = new BoardView(Theme.Tranquility, [a, b], 40);
            var move = new Move(a, b, .04, false, 2);

            var memory = new DeadEndMemory(path);
            string state = memory.ObserveState(board, area, GameMode.DailyClassic);
            memory.RecordCandidates(state, [move], board, area, GameMode.DailyClassic);
            memory.RecordMoveOutcome(state, move, board, area, confirmed: true, GameMode.DailyClassic);

            // Repeat identical calls should not alter state or re-bloat the file.
            string jsonBefore = File.ReadAllText(path);
            memory.ObserveState(board, area, GameMode.DailyClassic);
            memory.RecordCandidates(state, [move], board, area, GameMode.DailyClassic);
            memory.RecordMoveOutcome(state, move, board, area, confirmed: true, GameMode.DailyClassic);
            string jsonAfter = File.ReadAllText(path);
            Assert.Equal(jsonBefore, jsonAfter);

            // StateCandidates values must store compact MoveKey, not repeat full stateKey.
            using (var doc = System.Text.Json.JsonDocument.Parse(jsonAfter))
            {
                var arr = doc.RootElement.GetProperty("StateCandidates").GetProperty(state);
                Assert.Equal(1, arr.GetArrayLength());
                string cand = arr[0].GetString()!;
                Assert.DoesNotContain(state, cand, StringComparison.Ordinal);
                Assert.StartsWith("DailyClassic|", cand, StringComparison.Ordinal);
            }

            // Legacy full-edge StateCandidates entries must compact automatically on reload + save.
            string legacyEdge = memory.EdgeKeyFor(state, move, 40, area, GameMode.DailyClassic);
            var jsonOpts = new System.Text.Json.JsonSerializerOptions
            {
                TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
            };
            string legacyJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                ObservedStates = new[] { state },
                FailedEdges = Array.Empty<string>(),
                ConfirmedEdges = Array.Empty<string>(),
                StateCandidates = new Dictionary<string, string[]> { [state] = [legacyEdge] },
                FailedChoices = Array.Empty<string>(),
                SearchFrontier = Array.Empty<string>(),
                SearchRoute = Array.Empty<string>()
            }, jsonOpts);
            File.WriteAllText(path, legacyJson);
            var reloaded = DeadEndMemory.Load(path);
            reloaded.Save();
            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)))
            {
                string compacted = doc.RootElement.GetProperty("StateCandidates").GetProperty(state)[0].GetString()!;
                Assert.DoesNotContain(state, compacted, StringComparison.Ordinal);
                Assert.StartsWith("DailyClassic|", compacted, StringComparison.Ordinal);
            }
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void CanPairAcrossStaggeredOverlapAllowsHorizontalAdjacentLayerAndRejectsStacks()
    {
        var left = new Face(new Rectangle(485, 542, 58, 78), FaceKind.Regular, true, [], 190);
        var rightAdj = new Face(new Rectangle(528, 557, 58, 78), FaceKind.Regular, true, [], 190);
        var stacked = new Face(new Rectangle(495, 552, 58, 78), FaceKind.Regular, true, [], 190);

        Assert.True(MovePlanner.CanPairAcrossStaggeredOverlap(left, rightAdj, 58));
        Assert.False(MovePlanner.CanPairAcrossStaggeredOverlap(left, stacked, 58));
    }

    [Fact]
    public void LooksLikeGoldFaceToleratesSingleEngravedPointAndRejectsAmberSeason()
    {
        using var goldBmp = new Bitmap(80, 100);
        using (var g = Graphics.FromImage(goldBmp))
        {
            g.Clear(Color.FromArgb(245, 212, 95));
            // Dark engraved line right at c4 (0.56, 0.09) => (44, 9)
            using var brush = new SolidBrush(Color.FromArgb(165, 107, 15));
            g.FillRectangle(brush, 38, 5, 14, 10);
        }
        Assert.True(BoardReader.LooksLikeGoldFace(new PixelImage(goldBmp), new Rectangle(0, 0, 80, 100)));

        using var amberBmp = new Bitmap(80, 100);
        using (var g = Graphics.FromImage(amberBmp))
            g.Clear(Color.FromArgb(244, 155, 60));
        Assert.False(BoardReader.LooksLikeGoldFace(new PixelImage(amberBmp), new Rectangle(0, 0, 80, 100)));
    }

    [Fact]
    public void KnownBoardModelIgnoresSingleFrameGhostAndTileWidthJitter()
    {
        var area = new Rectangle(0, 0, 1480, 800);
        Face Make(int x, int y, int w, FaceKind kind, string? name = null)
            => new(new Rectangle(x, y, w, (int)Math.Round(w * 1.35)), kind, true, [], 190)
            {
                Name = name,
                NameScore = name is null ? 0f : .95f
            };

        var left1 = Make(200, 360, 60, FaceKind.Regular, "一萬");
        var left2 = Make(280, 360, 60, FaceKind.Regular, "一萬");
        var farRight = Make(1120, 360, 60, FaceKind.Regular, "九筒");

        var model = new KnownBoardModel();
        var run = model.StartRun();

        var initBoard = new BoardView(Theme.Tranquility, [left1, left2, farRight], 60);
        run.ObserveBoard(initBoard, area, GameMode.GoldenTiles);
        Assert.Equal(3, model.Tiles.Count);

        // Confirm a move so RemovedIds is non-empty.
        run.RecordConfirmedMove(new Move(left1, left2, .05, false, 0), initBoard, area);

        // Frame 1: TileWidth jitters +10% (60 -> 66) AND a mid-flight ghost Gold tile appears in bottom-right corridor,
        // plus a genuinely stationary missed tile appears at (520, 260).
        var farRightJitter = Make(1120, 360, 66, FaceKind.Regular, "九筒");
        var flyingGhostGold = Make(1210, 690, 66, FaceKind.Gold);
        var missedStationary = Make(520, 260, 66, FaceKind.Regular, "東");
        run.ObserveBoard(new BoardView(Theme.Tranquility, [farRightJitter, flyingGhostGold, missedStationary], 66), area, GameMode.GoldenTiles);

        // Neither the jittered outer tile nor the single-frame flying ghost should be added!
        Assert.Equal(3, model.Tiles.Count);
        Assert.DoesNotContain(model.Tiles, t => t.Kind == FaceKind.Gold);

        // Frame 2: flying ghost is gone, while the stationary missed tile persists -> stationary tile is confirmed.
        run.ObserveBoard(new BoardView(Theme.Tranquility, [farRightJitter, missedStationary], 66), area, GameMode.GoldenTiles);
        Assert.Equal(4, model.Tiles.Count);
        Assert.Contains(model.Tiles, t => t.Name == "東");
        Assert.DoesNotContain(model.Tiles, t => t.Kind == FaceKind.Gold);
        Assert.Single(model.Tiles, t => t.Name == "九筒");
    }

    [Fact]
    public void OfflineDealSolverGoldenTilesTargetsRemainingPairsEvenWithExtraOddGoldTile()
    {
        var model = new KnownBoardModel();
        // 4 reachable Gold tiles (2 pairs) + 1 extra unreachable odd Gold tile (covered by a singleton regular tile).
        model.Tiles.Add(new KnownTile { Id = 0, NormX = -2, NormY = 0, Kind = FaceKind.Gold, ConfirmedPlayable = true });
        model.Tiles.Add(new KnownTile { Id = 1, NormX = -1, NormY = 0, Kind = FaceKind.Gold, ConfirmedPlayable = true });
        model.Tiles.Add(new KnownTile { Id = 2, NormX = 1, NormY = 0, Kind = FaceKind.Gold, ConfirmedPlayable = true });
        model.Tiles.Add(new KnownTile { Id = 3, NormX = 2, NormY = 0, Kind = FaceKind.Gold, ConfirmedPlayable = true });
        model.Tiles.Add(new KnownTile { Id = 4, NormX = 5, NormY = 2, Kind = FaceKind.Regular, Name = "東", NameScore = .95f, ConfirmedPlayable = true });
        model.Tiles.Add(new KnownTile { Id = 5, NormX = 5, NormY = 2, Kind = FaceKind.Gold, CoveredBy = [4], ConfirmedPlayable = false });

        OfflinePlan? plan = OfflineDealSolver.Solve(
            model,
            Mask192.Empty,
            GameMode.GoldenTiles,
            goldenRemainingPairs: 2);

        Assert.NotNull(plan);
        Assert.True(plan!.UnlockedAllDeadEnds);
        Assert.Equal(4, plan.ClearedMustClearCount);
        Assert.Equal(4, plan.TotalMustClearCount);
        Assert.Equal(2, plan.Steps.Length);
    }

    [Fact]
    public void OfflineDealSolverScoreAttackPrefersLongerSameSuitComboStreak()
    {
        var model = new KnownBoardModel();
        // 3 pairs of Character (一萬, 二萬, 三萬) and 3 pairs of Dot (一筒, 二筒, 三筒), all free.
        string[] names = ["一筒", "一筒", "二筒", "二筒", "三筒", "三筒", "一萬", "一萬", "二萬", "二萬", "三萬", "三萬"];
        for (int i = 0; i < names.Length; i++)
        {
            model.Tiles.Add(new KnownTile
            {
                Id = i,
                NormX = -5 + i * 2,
                NormY = 0,
                Kind = FaceKind.Regular,
                Name = names[i],
                NameScore = .95f,
                ConfirmedPlayable = true
            });
        }

        OfflinePlan? plan = OfflineDealSolver.Solve(
            model,
            Mask192.Empty,
            GameMode.ScoreAttack,
            initialScoreSuit: MovePlanner.SuitGroup.Character,
            initialScoreStreak: 1);

        Assert.NotNull(plan);
        Assert.Equal(6, plan!.Steps.Length);
        // First 3 steps must continue the active Character suit chain consecutively.
        for (int s = 0; s < 3; s++)
        {
            var tA = model.Tiles[plan.Steps[s].FirstId];
            var tB = model.Tiles[plan.Steps[s].SecondId];
            Assert.Equal(MovePlanner.SuitGroup.Character, MovePlanner.ClassifySuitByName(tA.Name, tA.Kind));
            Assert.Equal(MovePlanner.SuitGroup.Character, MovePlanner.ClassifySuitByName(tB.Name, tB.Kind));
        }
        // Remaining 3 steps must chain Dot consecutively.
        for (int s = 3; s < 6; s++)
        {
            var tA = model.Tiles[plan.Steps[s].FirstId];
            var tB = model.Tiles[plan.Steps[s].SecondId];
            Assert.Equal(MovePlanner.SuitGroup.Dot, MovePlanner.ClassifySuitByName(tA.Name, tA.Kind));
            Assert.Equal(MovePlanner.SuitGroup.Dot, MovePlanner.ClassifySuitByName(tB.Name, tB.Kind));
        }
    }

    [Fact]
    public void MovePlannerClassifySuitUsesRecognizedTileName()
    {
        Face Named(string name, FaceKind kind = FaceKind.Regular)
            => new(new Rectangle(0, 0, 50, 68), kind, true, [], 190) { Name = name, NameScore = .85f };

        Assert.Equal(MovePlanner.SuitGroup.Character, MovePlanner.ClassifySuit(Named("一萬")));
        Assert.Equal(MovePlanner.SuitGroup.Dot, MovePlanner.ClassifySuit(Named("五筒")));
        Assert.Equal(MovePlanner.SuitGroup.Bamboo, MovePlanner.ClassifySuit(Named("一条")));
        Assert.Equal(MovePlanner.SuitGroup.Wind, MovePlanner.ClassifySuit(Named("東")));
        Assert.Equal(MovePlanner.SuitGroup.Dragon, MovePlanner.ClassifySuit(Named("白")));
        Assert.Equal(MovePlanner.SuitGroup.Flower, MovePlanner.ClassifySuit(Named("兰", FaceKind.Green)));
        Assert.Equal(MovePlanner.SuitGroup.Season, MovePlanner.ClassifySuit(Named("春", FaceKind.Amber)));
    }

    private static Face MakeFace(int x, FaceKind kind, bool available, float[] pattern)
        => new(new Rectangle(x, 200, 40, 54), kind, available, pattern, 100);
}
