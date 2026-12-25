using System.Drawing;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;
using Xunit;

namespace MahjongPilot.Tests;

public sealed class ModeIsolationAndModalTests
{
    private static readonly GameMode[] AllDailyModes =
    [
        GameMode.DailyClassic,
        GameMode.GoldenTiles,
        GameMode.LightningTiles,
        GameMode.MatchAttack,
        GameMode.ScoreAttack
    ];

    private static Bitmap Solid(int w, int h, Color fill)
    {
        var bmp = new Bitmap(w, h);
        using var g = Graphics.FromImage(bmp);
        g.Clear(fill);
        return bmp;
    }

    [Fact]
    public void EachGameModeHasADistinctPolicyWithExpectedCapabilities()
    {
        var modes = new[]
        {
            GameMode.Classic,
            GameMode.DailyClassic,
            GameMode.GoldenTiles,
            GameMode.LightningTiles,
            GameMode.MatchAttack,
            GameMode.ScoreAttack
        };
        var policyTypes = modes.Select(m => ChallengeModePolicy.For(m).GetType()).ToHashSet();
        Assert.Equal(modes.Length, policyTypes.Count);

        // AllowGoldFaces
        Assert.False(ChallengeModePolicy.For(GameMode.Classic).AllowGoldFaces);
        Assert.False(ChallengeModePolicy.For(GameMode.DailyClassic).AllowGoldFaces);
        Assert.True(ChallengeModePolicy.For(GameMode.GoldenTiles).AllowGoldFaces);
        Assert.False(ChallengeModePolicy.For(GameMode.LightningTiles).AllowGoldFaces);
        Assert.False(ChallengeModePolicy.For(GameMode.MatchAttack).AllowGoldFaces);
        Assert.False(ChallengeModePolicy.For(GameMode.ScoreAttack).AllowGoldFaces);

        // IsTimed
        Assert.False(ChallengeModePolicy.For(GameMode.Classic).IsTimed);
        Assert.False(ChallengeModePolicy.For(GameMode.DailyClassic).IsTimed);
        Assert.False(ChallengeModePolicy.For(GameMode.GoldenTiles).IsTimed);
        Assert.True(ChallengeModePolicy.For(GameMode.LightningTiles).IsTimed);
        Assert.True(ChallengeModePolicy.For(GameMode.MatchAttack).IsTimed);
        Assert.True(ChallengeModePolicy.For(GameMode.ScoreAttack).IsTimed);

        // UsesFastLane
        Assert.True(ChallengeModePolicy.For(GameMode.DailyClassic).UsesFastLane);
        Assert.True(ChallengeModePolicy.For(GameMode.GoldenTiles).UsesFastLane);
        Assert.False(ChallengeModePolicy.For(GameMode.LightningTiles).UsesFastLane);
        Assert.True(ChallengeModePolicy.For(GameMode.MatchAttack).UsesFastLane);
        Assert.True(ChallengeModePolicy.For(GameMode.ScoreAttack).UsesFastLane);

        // HasLightningWarningPopup (only LightningTiles)
        Assert.True(ChallengeModePolicy.For(GameMode.LightningTiles).HasLightningWarningPopup);
        foreach (GameMode m in modes.Where(x => x != GameMode.LightningTiles))
            Assert.False(ChallengeModePolicy.For(m).HasLightningWarningPopup);

        // SupportsAutoCompleteCascade
        Assert.True(ChallengeModePolicy.For(GameMode.Classic).SupportsAutoCompleteCascade);
        Assert.True(ChallengeModePolicy.For(GameMode.DailyClassic).SupportsAutoCompleteCascade);
        Assert.False(ChallengeModePolicy.For(GameMode.GoldenTiles).SupportsAutoCompleteCascade);
        Assert.False(ChallengeModePolicy.For(GameMode.LightningTiles).SupportsAutoCompleteCascade);
        Assert.False(ChallengeModePolicy.For(GameMode.MatchAttack).SupportsAutoCompleteCascade);
        Assert.False(ChallengeModePolicy.For(GameMode.ScoreAttack).SupportsAutoCompleteCascade);

        // HasDailyScorePanel
        Assert.True(ChallengeModePolicy.For(GameMode.DailyClassic).HasDailyScorePanel);
        Assert.True(ChallengeModePolicy.For(GameMode.ScoreAttack).HasDailyScorePanel);
        Assert.False(ChallengeModePolicy.For(GameMode.GoldenTiles).HasDailyScorePanel);
        Assert.False(ChallengeModePolicy.For(GameMode.LightningTiles).HasDailyScorePanel);
        Assert.False(ChallengeModePolicy.For(GameMode.MatchAttack).HasDailyScorePanel);

        // ScoreField layouts
        Assert.Null(ChallengeModePolicy.For(GameMode.Classic).ScoreField);
        Assert.Null(ChallengeModePolicy.For(GameMode.ScoreAttack).ScoreField);
        Assert.Equal(new ScoreFieldLayout(0.387, 0.469, 290), ChallengeModePolicy.For(GameMode.DailyClassic).ScoreField);
        Assert.Equal(new ScoreFieldLayout(0.257, 0.337, 0), ChallengeModePolicy.For(GameMode.LightningTiles).ScoreField);
        Assert.Equal(new ScoreFieldLayout(0.308, 0.385, 0), ChallengeModePolicy.For(GameMode.GoldenTiles).ScoreField);
        Assert.Equal(new ScoreFieldLayout(0.308, 0.385, 0), ChallengeModePolicy.For(GameMode.MatchAttack).ScoreField);
    }

    [Fact]
    public void PolicyRulesAreIsolatedPerMode()
    {
        var board = new Rectangle(0, 180, 1482, 900);

        // ScoreAttack MC target override affects ONLY ScoreAttack.
        var deal = new DailyChallengeDeal(
            new DateOnly(2026, 6, 14), IndexInDay: 2, PuzzleKey: "owl",
            GameMode.ScoreAttack, "困难", SpecialPairCount: 0, TimeLimitSeconds: 180,
            TargetScore: 5000, TargetMatches: 0, Width: 12, Height: 8, Layers: 4, Tiles: []);
        foreach (GameMode mode in AllDailyModes)
        {
            var start = new Hud(mode, null, null, 0, 0, 3000, board, 80);
            int rereadCalls = 0;
            Hud updated = ChallengeModePolicy.For(mode).ApplyMcStartupOverrides(start, deal, h =>
            {
                rereadCalls++;
                return h;
            });
            if (mode == GameMode.ScoreAttack)
            {
                Assert.Equal(5000, updated.Target);
                Assert.Equal(1, rereadCalls);
            }
            else
            {
                Assert.Equal(3000, updated.Target);
                Assert.Equal(0, rereadCalls);
            }
        }

        // Lightning counter decrement affects LightningTiles AcceptedMove / SameProgress only.
        var beforeLightning = new Hud(GameMode.LightningTiles, null, null, 100, null, null, board, 80)
        {
            Counters = [new LightningCounter(120, 3)]
        };
        var afterLightning = new Hud(GameMode.LightningTiles, null, null, 100, null, null, board, 80)
        {
            Counters = [new LightningCounter(120, 2)]
        };
        Assert.False(ChallengeModePolicy.For(GameMode.LightningTiles).SameProgress(beforeLightning, afterLightning));
        Assert.True(ChallengeModePolicy.For(GameMode.LightningTiles).AcceptedMove(beforeLightning, afterLightning));

        var beforeDaily = new Hud(GameMode.DailyClassic, null, null, 100, null, null, board, 80)
        {
            Counters = beforeLightning.Counters
        };
        var afterDaily = new Hud(GameMode.DailyClassic, null, null, 100, null, null, board, 80)
        {
            Counters = afterLightning.Counters
        };
        Assert.True(ChallengeModePolicy.For(GameMode.DailyClassic).SameProgress(beforeDaily, afterDaily));
        Assert.False(ChallengeModePolicy.For(GameMode.DailyClassic).AcceptedMove(beforeDaily, afterDaily));

        // ExhaustedStateScoreLimit matches per-mode semantics.
        var hudBase = new Hud(GameMode.DailyClassic, null, null, 0, 3, 5, board, 80);
        Assert.Equal(0, ChallengeModePolicy.For(GameMode.DailyClassic).ExhaustedStateScoreLimit(hudBase, false));
        Assert.Equal(3, ChallengeModePolicy.For(GameMode.GoldenTiles).ExhaustedStateScoreLimit(hudBase, false));
        Assert.Equal(4, ChallengeModePolicy.For(GameMode.GoldenTiles).ExhaustedStateScoreLimit(hudBase, true));
        Assert.Equal(4, ChallengeModePolicy.For(GameMode.MatchAttack).ExhaustedStateScoreLimit(hudBase, false));
        Assert.Null(ChallengeModePolicy.For(GameMode.ScoreAttack).ExhaustedStateScoreLimit(hudBase, false));
        Assert.Equal(2, ChallengeModePolicy.For(GameMode.LightningTiles).ExhaustedStateScoreLimit(beforeLightning, false));
        Assert.Null(ChallengeModePolicy.For(GameMode.LightningTiles).ExhaustedStateScoreLimit(beforeLightning, true));
    }

    [Fact]
    public void ScreenModalClassifierEnforcesPrecedenceAndMutualExclusion()
    {
        // 1. WinResult beats StartChallenge / DeadEnd / LeavePrompt.
        using (var winBmp = Solid(1482, 1151, Color.FromArgb(20, 150, 144)))
        {
            winBmp.SetPixel(winBmp.Width / 2, winBmp.Height * 42 / 100, Color.White);
            var winScreen = new GameScreen(new PixelImage(winBmp),
            [
                [new("挑战完成", new(520, 300, 260, 50))],
                [new("收集奖励", new(460, 720, 220, 60))],
                [new("离开挑战", new(520, 420, 220, 44))],
                [new("开始游戏", new(480, 600, 220, 55))],
                [new("没有更多的匹配", new(520, 460, 280, 44))]
            ]);
            ScreenModal modal = ScreenModalClassifier.Classify(winScreen, null, GameMode.GoldenTiles, CancellationToken.None);
            Assert.Equal(ScreenModalKind.WinResult, modal.Kind);
            Assert.Equal(new Rectangle(460, 720, 220, 60), modal.PrimaryAction);
        }

        // 2. EarnedReward (2026-04-17 post-win card) never classifies as StartChallenge.
        using (var earnedBmp = Solid(1482, 1151, Color.FromArgb(25, 40, 70)))
        {
            var earnedScreen = new GameScreen(new PixelImage(earnedBmp),
            [
                [new("奖励：已经挣得", new(480, 480, 360, 44))],
                [new("开始游戏", new(460, 650, 220, 58)), new("取消", new(780, 650, 200, 58))]
            ]);
            ScreenModal modal = ScreenModalClassifier.Classify(earnedScreen, null, GameMode.GoldenTiles, CancellationToken.None);
            Assert.Equal(ScreenModalKind.EarnedReward, modal.Kind);
            Assert.Equal(new Rectangle(780, 650, 200, 58), modal.SecondaryAction);
        }

        // 3. LeavePrompt (2026-06-14 GoldenTiles) never becomes DeadEnd / LightningWarning / StartChallenge across all 5 modes.
        using (var leaveBmp = Solid(1482, 1151, Color.FromArgb(20, 150, 144)))
        {
            leaveBmp.SetPixel(leaveBmp.Width / 2, leaveBmp.Height * 42 / 100, Color.White);
            leaveBmp.SetPixel(leaveBmp.Width * 38 / 100, leaveBmp.Height * 62 / 100, Color.White);
            leaveBmp.SetPixel(leaveBmp.Width * 62 / 100, leaveBmp.Height * 62 / 100, Color.FromArgb(0, 117, 107));
            var leaveScreen = new GameScreen(new PixelImage(leaveBmp),
            [
                [new("每日挑战", new(480, 410, 220, 52))],
                [new("此操作将会放弃目前的游戏。确定要这样做吗？", new(480, 500, 620, 42))],
                [new("确定", new(440, 690, 220, 60)), new("取消", new(820, 690, 220, 60))]
            ]);
            foreach (GameMode mode in AllDailyModes)
            {
                ScreenModal modal = ScreenModalClassifier.Classify(leaveScreen, null, mode, CancellationToken.None);
                Assert.Equal(ScreenModalKind.LeavePrompt, modal.Kind);
                Assert.Equal(new Rectangle(440, 690, 220, 60), modal.PrimaryAction);
            }
        }

        // 3b. LeavePrompt with orange 确定 button face (233, 173, 93) at C#-truncated (38%, 62%) never triggers NoMovesPanel.
        using (var orangeLeaveBmp = Solid(1482, 1151, Color.FromArgb(20, 150, 144)))
        {
            orangeLeaveBmp.SetPixel(orangeLeaveBmp.Width * 38 / 100, orangeLeaveBmp.Height * 62 / 100, Color.FromArgb(233, 173, 93));
            orangeLeaveBmp.SetPixel(orangeLeaveBmp.Width * 62 / 100, orangeLeaveBmp.Height * 62 / 100, Color.FromArgb(0, 114, 104));
            var orangeImg = new PixelImage(orangeLeaveBmp);
            Assert.False(HudReader.LooksLikeDeadEndCard(orangeImg));
            Assert.False(HudReader.LooksLikeNoMovesPanel(orangeImg));
        }

        // 4. DeadEnd (没有更多的匹配) classifies as DeadEnd with SecondaryAction = 结束游戏 across all 5 modes.
        using (var deadBmp = Solid(1482, 1151, Color.FromArgb(25, 140, 134)))
        {
            var deadScreen = new GameScreen(new PixelImage(deadBmp),
            [
                [new("没有更多的匹配", new(520, 430, 360, 48))],
                [new("继续游戏", new(430, 680, 250, 56)), new("结束游戏", new(760, 680, 250, 56))]
            ]);
            foreach (GameMode mode in AllDailyModes)
            {
                ScreenModal modal = ScreenModalClassifier.Classify(deadScreen, null, mode, CancellationToken.None);
                Assert.Equal(ScreenModalKind.DeadEnd, modal.Kind);
                Assert.Equal(new Rectangle(760, 680, 250, 56), modal.SecondaryAction);
            }
        }

        // 5. LightningWarning explosion card classifies as LightningWarning ONLY for LightningTiles.
        using (var explosionBmp = Solid(1482, 1151, Color.FromArgb(12, 75, 75)))
        {
            explosionBmp.SetPixel(explosionBmp.Width * 38 / 100, explosionBmp.Height * 62 / 100, Color.FromArgb(205, 199, 172));
            explosionBmp.SetPixel(explosionBmp.Width * 62 / 100, explosionBmp.Height * 62 / 100, Color.FromArgb(11, 107, 100));
            var expScreen = new GameScreen(new PixelImage(explosionBmp), []);
            Assert.Equal(ScreenModalKind.LightningWarning,
                ScreenModalClassifier.Classify(expScreen, null, GameMode.LightningTiles, CancellationToken.None).Kind);
            foreach (GameMode mode in AllDailyModes.Where(m => m != GameMode.LightningTiles))
            {
                ScreenModalKind kind = ScreenModalClassifier.Classify(expScreen, null, mode, CancellationToken.None).Kind;
                Assert.NotEqual(ScreenModalKind.LightningWarning, kind);
            }
        }

        // 6. Active blue-cloth board (2026-06-14-MatchAttack.png) classifies as None across all 5 modes.
        using (var blueBmp = Solid(1482, 1151, Color.FromArgb(41, 60, 107)))
        {
            blueBmp.SetPixel(blueBmp.Width / 2, blueBmp.Height * 42 / 100, Color.FromArgb(223, 224, 223));
            blueBmp.SetPixel(blueBmp.Width / 2, blueBmp.Height * 52 / 100, Color.FromArgb(71, 116, 173));
            var boardScreen = new GameScreen(new PixelImage(blueBmp), []);
            foreach (GameMode mode in AllDailyModes)
                Assert.Equal(ScreenModalKind.None,
                    ScreenModalClassifier.Classify(boardScreen, null, mode, CancellationToken.None).Kind);
        }

        // 7. FailRetry exposes Retry as PrimaryAction and 主页 as SecondaryAction.
        using (var failBmp = Solid(1482, 1151, Color.FromArgb(20, 35, 65)))
        {
            var failScreen = new GameScreen(new PixelImage(failBmp),
            [
                [new("挑战未完成", new(400, 260, 260, 50))],
                [new("再试一次", new(220, 840, 220, 60)), new("主页", new(520, 840, 180, 60))]
            ]);
            ScreenModal modal = ScreenModalClassifier.Classify(failScreen, null, GameMode.ScoreAttack, CancellationToken.None);
            Assert.Equal(ScreenModalKind.FailRetry, modal.Kind);
            Assert.Equal(new Rectangle(220, 840, 220, 60), modal.PrimaryAction);
            Assert.Equal(new Rectangle(520, 840, 180, 60), modal.SecondaryAction);
        }

        // 8. StartChallenge beats heuristic DeadEnd when panel is teal with white pixel at (50%, 42%).
        using (var startTealBmp = Solid(1482, 1151, Color.FromArgb(20, 150, 144)))
        {
            startTealBmp.SetPixel(startTealBmp.Width / 2, startTealBmp.Height * 42 / 100, Color.White);
            var startTealScreen = new GameScreen(new PixelImage(startTealBmp),
            [
                [new("难度：困难", new(480, 420, 260, 44))],
                [new("开始游戏", new(460, 650, 220, 58))]
            ]);
            ScreenModal modal = ScreenModalClassifier.Classify(startTealScreen, null, GameMode.GoldenTiles, CancellationToken.None);
            Assert.Equal(ScreenModalKind.StartChallenge, modal.Kind);
            Assert.Equal(new Rectangle(460, 650, 220, 58), modal.PrimaryAction);
        }
    }

    [Fact]
    public void SelectDismissButtonFallsBackWhenCancelIsMissingOrStartMatchesLoosely()
    {
        // Case A: "时间已耗尽" + "奖励" + "主页" classifies loosely as StartChallenge, must click "主页".
        using (var timeoutBmp = Solid(1482, 1151, Color.FromArgb(25, 40, 70)))
        {
            var timeoutScreen = new GameScreen(new PixelImage(timeoutBmp),
            [
                [new("时间已耗尽", new(380, 280, 260, 48))],
                [new("奖励", new(420, 460, 120, 42))],
                [new("主页", new(520, 800, 180, 58))]
            ]);
            Assert.Equal(ScreenModalKind.StartChallenge,
                ScreenModalClassifier.Classify(timeoutScreen, null, GameMode.Auto, CancellationToken.None).Kind);
            Assert.Equal(new Rectangle(520, 800, 180, 58),
                GameNavigator.SelectDismissButton(timeoutScreen, allowLeave: true, CancellationToken.None));
            Assert.Equal(new Rectangle(520, 800, 180, 58),
                GameNavigator.SelectDismissButton(timeoutScreen, allowLeave: false, CancellationToken.None));
        }

        // Case B: "奖励：已经挣得" + "返回" without "取消" must fall back to Back() when allowLeave is true.
        using (var earnedNoCancelBmp = Solid(1482, 1151, Color.FromArgb(25, 40, 70)))
        {
            var earnedScreen = new GameScreen(new PixelImage(earnedNoCancelBmp),
            [
                [new("返回", new(80, 55, 80, 32))],
                [new("奖励：已经挣得", new(480, 480, 360, 44))]
            ]);
            Assert.Equal(earnedScreen.Back(),
                GameNavigator.SelectDismissButton(earnedScreen, allowLeave: true, CancellationToken.None));
            Assert.Null(GameNavigator.SelectDismissButton(earnedScreen, allowLeave: false, CancellationToken.None));
        }

        // Case C: Normal StartChallenge with "取消" still clicks "取消".
        using (var startBmp = Solid(1482, 1151, Color.FromArgb(25, 40, 70)))
        {
            var startScreen = new GameScreen(new PixelImage(startBmp),
            [
                [new("难度：中等", new(480, 420, 220, 44))],
                [new("开始游戏", new(460, 650, 220, 58)), new("取消", new(780, 650, 200, 58))]
            ]);
            Assert.Equal(new Rectangle(780, 650, 200, 58),
                GameNavigator.SelectDismissButton(startScreen, allowLeave: true, CancellationToken.None));
        }
    }

    [Fact]
    public void SavedJune14ScreenshotsNeverTriggerPixelNoMovesOrDeadEndGuards()
    {
        // Always assert deterministic 1482x1151 models of both June 14 screenshots.
        using (var goldenModel = Solid(1482, 1151, Color.FromArgb(20, 150, 144)))
        {
            goldenModel.SetPixel(goldenModel.Width * 38 / 100, goldenModel.Height * 62 / 100, Color.FromArgb(233, 173, 93));
            goldenModel.SetPixel(goldenModel.Width * 62 / 100, goldenModel.Height * 62 / 100, Color.FromArgb(0, 114, 104));
            var img = new PixelImage(goldenModel);
            Assert.False(HudReader.LooksLikeDeadEndCard(img));
            Assert.False(HudReader.LooksLikeNoMovesPanel(img));
        }

        using (var matchModel = Solid(1482, 1151, Color.FromArgb(41, 60, 107)))
        {
            matchModel.SetPixel(matchModel.Width / 2, matchModel.Height * 42 / 100, Color.FromArgb(223, 224, 223));
            matchModel.SetPixel(matchModel.Width / 2, matchModel.Height * 52 / 100, Color.FromArgb(71, 116, 173));
            var img = new PixelImage(matchModel);
            Assert.False(HudReader.LooksLikeDeadEndCard(img));
            Assert.False(HudReader.LooksLikeNoMovesPanel(img));
        }

        // Also validate the real local PNGs when present on disk.
        string dailyDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MahjongPilot", "daily");
        foreach (string name in new[] { "2026-06-14-GoldenTiles.png", "2026-06-14-MatchAttack.png" })
        {
            string path = Path.Combine(dailyDir, name);
            if (!File.Exists(path)) continue;
            using var bmp = new Bitmap(path);
            var img = new PixelImage(bmp);
            Assert.False(HudReader.LooksLikeDeadEndCard(img));
            Assert.False(HudReader.LooksLikeNoMovesPanel(img));
        }
    }
}
