using System.Drawing;
using System.IO.Compression;
using System.Text;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;
using Xunit;

namespace MahjongPilot.Tests;

public sealed class PuzzleAndMcTests
{
    [Fact]
    public void UnwrapZipPayloadExtractsEmbeddedZipAfterAtad()
    {
        using var zipMs = new MemoryStream();
        using (var zip = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("puzzles/demo/demo.puzzle", CompressionLevel.Fastest);
            using var es = entry.Open();
            es.Write("hello-puzzle"u8);
        }
        byte[] zipBytes = zipMs.ToArray();

        using var wrapped = new MemoryStream();
        wrapped.Write("YFFI"u8);
        wrapped.Write(new byte[20]); // header padding
        wrapped.Write("IFLD"u8);
        wrapped.Write(BitConverter.GetBytes(0));
        wrapped.Write(BitConverter.GetBytes(zipBytes.Length + 12));
        wrapped.Write("ATAD"u8);
        wrapped.Write(BitConverter.GetBytes(0x00010001));
        wrapped.Write(BitConverter.GetBytes(zipBytes.Length));
        wrapped.Write(zipBytes);

        byte[] unwrapped = GameArchive.UnwrapZipPayload(wrapped.ToArray());
        byte[]? extracted = GameArchive.ReadEntry(unwrapped, "puzzles/demo/demo.puzzle");
        Assert.NotNull(extracted);
        Assert.Equal("hello-puzzle", Encoding.UTF8.GetString(extracted!));
    }

    [Fact]
    public void ParsesSyntheticPuzzleAndComputesExact3DTopology()
    {
        // Build a 4-slot mini pyramid:
        // slot 0: (2, 0, 0)  left
        // slot 1: (4, 0, 0)  middle (blocked left=0, right=2, covered by 3)
        // slot 2: (6, 0, 0)  right
        // slot 3: (4, 0, 1)  top (covers slot 1)
        byte[] data = BuildSyntheticPuzzle("easy", 10100, "puzzles/mini/preview", "Mini", 10, 4, 2,
        [
            (2, 0, 0, 0),
            (4, 0, 0, 0),
            (6, 0, 0, 0),
            (4, 0, 1, 0)
        ]);

        PuzzleLayout? layout = PuzzleLayout.Parse("puzzles/mini/mini.puzzle", data);
        Assert.NotNull(layout);
        Assert.Equal("mini", layout!.Key);
        Assert.Equal("Mini", layout.Title);
        Assert.Equal("easy", layout.Difficulty);
        Assert.Equal(4, layout.Slots.Length);

        Assert.Single(layout.CoveredBy[1], 3);
        Assert.Single(layout.CoversWhom[3], 1);
        Assert.Single(layout.LeftNeighbors[1], 0);
        Assert.Single(layout.RightNeighbors[1], 2);
        Assert.Equal(1, layout.TransitiveBuriedCount[3]);
        Assert.True(layout.InitiallyFree[0]);
        Assert.False(layout.InitiallyFree[1]);
        Assert.True(layout.InitiallyFree[2]);
        Assert.True(layout.InitiallyFree[3]);
    }

    [Fact]
    public void ParsesSyntheticMonthlyChallengeAndMapsSuitsAndLightningDeadlines()
    {
        byte[] mc = BuildSyntheticMc(2026, 4);
        MonthlyChallengeMonth? parsed = MonthlyChallengeArchive.Parse(mc);
        Assert.NotNull(parsed);
        Assert.Equal(2026, parsed!.Year);
        Assert.Equal(4, parsed.Month);
        Assert.Equal(2, parsed.Deals.Length);

        DailyChallengeDeal classic = parsed.Deals[0];
        Assert.Equal(new DateOnly(2026, 4, 1), classic.Date);
        Assert.Equal(GameMode.DailyClassic, classic.Mode);
        Assert.Equal("mini", classic.PuzzleKey);
        Assert.Equal(4, classic.Tiles.Length);
        Assert.Equal("一条", classic.Tiles[0].Name); // Suit 0, Rank 0 = Bamboo 1
        Assert.Equal("二筒", classic.Tiles[1].Name); // Suit 1, Rank 1 = Dot 2
        Assert.Equal("三萬", classic.Tiles[2].Name); // Suit 2, Rank 2 = Char 3
        Assert.Equal("北", classic.Tiles[3].Name);   // Suit 3, Rank 0 = North

        DailyChallengeDeal lt = parsed.Deals[1];
        Assert.Equal(GameMode.LightningTiles, lt.Mode);
        Assert.Equal(1, lt.SpecialPairCount);
        Assert.Equal(FaceKind.Lightning, lt.Tiles[0].Kind);
        Assert.Equal(0, lt.Tiles[0].LightningGroup);
        Assert.Equal(5, lt.Tiles[0].LightningMovesLeft);
        Assert.Equal(FaceKind.Lightning, lt.Tiles[1].Kind);
        Assert.Equal(0, lt.Tiles[1].LightningGroup);
        Assert.Equal(5, lt.Tiles[1].LightningMovesLeft);
    }

    [Fact]
    public void LayoutMatcherFitsMultiLayerProjectionWithJitterAndIdentifiesLayout()
    {
        var slotsA = new TileSlot[]
        {
            new(0, 2, 0, 0), new(1, 4, 0, 0), new(2, 6, 0, 0), new(3, 8, 0, 0),
            new(4, 2, 2, 0), new(5, 4, 2, 0), new(6, 6, 2, 0), new(7, 8, 2, 0),
            new(8, 4, 0, 1), new(9, 6, 0, 1), new(10, 4, 2, 1), new(11, 6, 2, 1)
        };
        var layoutA = PuzzleLayout.FromSlots("layout_a", "Layout A", "easy", 16, 8, 2, slotsA);

        var slotsB = new TileSlot[]
        {
            new(0, 0, 0, 0), new(1, 2, 4, 0), new(2, 6, 6, 0), new(3, 10, 8, 0),
            new(4, 14, 2, 0), new(5, 18, 6, 0), new(6, 4, 10, 0), new(7, 12, 12, 0),
            new(8, 2, 4, 1), new(9, 6, 6, 1), new(10, 10, 8, 1), new(11, 14, 2, 1)
        };
        var layoutB = PuzzleLayout.FromSlots("layout_b", "Layout B", "easy", 22, 14, 2, slotsB);

        var trueProj = new BoardProjection(200.0, 180.0, 34.5, 45.8, -6.2, -10.0, 64, 86);
        int[] visibleIds = [0, 3, 4, 7, 8, 9, 10, 11];
        int[] jitterX = [1, -1, 0, 1, -1, 0, 1, -1];
        int[] jitterY = [0, 1, -1, 0, 1, -1, 0, 1];
        var faces = new Face[visibleIds.Length];
        for (int i = 0; i < visibleIds.Length; i++)
        {
            TileSlot s = slotsA[visibleIds[i]];
            Rectangle rect = trueProj.ProjectBounds(s.X, s.Y, s.Z);
            rect.Offset(jitterX[i], jitterY[i]);
            faces[i] = new Face(rect, FaceKind.Regular, true, [], 190);
        }

        LayoutAlignment? fit = LayoutMatcher.FitKnownLayout(layoutA, faces, 64, 86);
        Assert.NotNull(fit);
        Assert.Equal(visibleIds.Length, fit!.FaceIndexBySlot.Count);
        Assert.True(fit.RmsError < 2.0, $"Expected RMS < 2.0, got {fit.RmsError}");
        for (int i = 0; i < visibleIds.Length; i++)
            Assert.Equal(visibleIds[i], fit.SlotByFaceIndex[i]);

        LayoutAlignment? identified = LayoutMatcher.IdentifyLayout(faces, 64, 86, expectedRemaining: 12,
            catalogOverride: [layoutB, layoutA]);
        Assert.NotNull(identified);
        Assert.Equal("layout_a", identified!.Layout.Key);
    }

    [Fact]
    public void OfflineDealSolverEnforcesLightningDeadlinesOnExact3DModel()
    {
        // 4 tiles: slots 0 & 1 are lightning pair (deadline = 2 moves), slots 2 & 3 are regular pair on top of 0 & 1.
        var deal = new DailyChallengeDeal(
            new DateOnly(2026, 4, 1), 0, "lt_test", GameMode.LightningTiles, "easy",
            1, 0, 0, 0, 10, 4, 2,
            [
                new DealTile(0, 2, 0, 0, 7, 0, FaceKind.Lightning, null, LightningGroup: 0, LightningMovesLeft: 2),
                new DealTile(1, 6, 0, 0, 7, 0, FaceKind.Lightning, null, LightningGroup: 0, LightningMovesLeft: 2),
                new DealTile(2, 2, 0, 1, 0, 0, FaceKind.Regular, "一条"),
                new DealTile(3, 6, 0, 1, 0, 0, FaceKind.Regular, "一条")
            ]);

        var model = new KnownBoardModel();
        model.SeedFromDailyDeal(deal, projection: null, Rectangle.Empty);
        Assert.True(model.HasExactTopology);
        Assert.True(model.IsFullDealSeeded);

        // Solvable in 2 moves: clear (2,3) at depth 0, then (0,1) at depth 1 (< deadline 2).
        OfflinePlan? plan = OfflineDealSolver.Solve(model, Mask192.Empty, GameMode.LightningTiles);
        Assert.NotNull(plan);
        Assert.True(plan!.UnlockedAllDeadEnds);
        Assert.Equal(2, plan.Steps.Length);

        // If deadline is 1, it explodes after clearing (2,3) at depth 1 (1 <= depth), so cannot unlock!
        var expiredDeal = deal with
        {
            Tiles =
            [
                deal.Tiles[0] with { LightningMovesLeft = 1 },
                deal.Tiles[1] with { LightningMovesLeft = 1 },
                deal.Tiles[2],
                deal.Tiles[3]
            ]
        };
        var expiredModel = new KnownBoardModel();
        expiredModel.SeedFromDailyDeal(expiredDeal, projection: null, Rectangle.Empty);
        OfflinePlan? expiredPlan = OfflineDealSolver.Solve(expiredModel, Mask192.Empty, GameMode.LightningTiles);
        Assert.True(expiredPlan is null || !expiredPlan.UnlockedAllDeadEnds);
    }

    [Fact]
    public void ParsesMcAssistAndEvalMcOptions()
    {
        Settings s = Settings.Parse(["--theme", "tranquility", "--mc-assist"]);
        Assert.True(s.McAssist);

        DailyCommand.Options daily = DailyCommand.Parse(["--all-unfinished", "--mc-assist"], new DateOnly(2026, 4, 10));
        Assert.True(daily.Settings.McAssist);

        McEvalCommand.Options m1 = McEvalCommand.Parse(["--month", "2026-01", "--mode", "daily-classic", "--pure-vision-sim"]);
        Assert.Equal((2026, 1), m1.Month);
        Assert.Equal(GameMode.DailyClassic, m1.Mode);
        Assert.True(m1.PureVisionSim);

        McEvalCommand.Options m2 = McEvalCommand.Parse(["--image", "board.png", "--date", "2026-01-08", "--mode", "golden-tiles"]);
        Assert.Equal("board.png", m2.ImagePath);
        Assert.Equal(new DateOnly(2026, 1, 8), m2.Date);
        Assert.Equal(GameMode.GoldenTiles, m2.Mode);
    }

    [Fact]
    public void LocalInstallIntegrationParsesPuzzlesMonthlyChallengeAndLightningAtlases()
    {
        PuzzleLayout[] layouts = PuzzleCatalog.GetAll();
        if (layouts.Length == 0) return; // Microsoft Mahjong not installed on this machine.

        Assert.True(layouts.Length >= 20);
        Assert.True(PuzzleCatalog.TryGetByKey("turtle", out PuzzleLayout? turtle));
        Assert.NotNull(turtle);
        Assert.Equal(144, turtle!.Slots.Length);

        var ltProfiles = LightningReader.LoadOfficialProfiles();
        Assert.True(ltProfiles.Length >= 4);

        if (MonthlyChallengeArchive.TryGetMonth(2026, 1, out MonthlyChallengeMonth? jan2026) && jan2026 is not null)
        {
            Assert.Equal(155, jan2026.Deals.Length);
            Assert.All(jan2026.Deals, d => Assert.True(d.Tiles.Length > 0));
        }
    }

    [Fact]
    public void OfflineDealSolverDetectsTransitiveCoverDeadlockAndForcesFreePair()
    {
        // Transitive cover self-lock: slot 0 (z=2) covers slot 1 (z=1) which covers slot 2 (z=0),
        // and slot 0's sole mate is slot 2.
        var locked = new DailyChallengeDeal(
            new DateOnly(2026, 4, 1), 0, "trans_lock", GameMode.DailyClassic, "easy",
            0, 0, 0, 0, 10, 4, 3,
            [
                new DealTile(0, 2, 0, 2, 0, 0, FaceKind.Regular, "一条"),
                new DealTile(1, 2, 0, 1, 1, 0, FaceKind.Regular, "一筒"),
                new DealTile(2, 2, 0, 0, 0, 0, FaceKind.Regular, "一条"),
                new DealTile(3, 6, 0, 0, 1, 0, FaceKind.Regular, "一筒")
            ]);
        var lockedModel = new KnownBoardModel();
        lockedModel.SeedFromDailyDeal(locked, projection: null, Rectangle.Empty);
        OfflinePlan? deadPlan = OfflineDealSolver.Solve(lockedModel, Mask192.Empty, GameMode.DailyClassic);
        Assert.True(deadPlan is null || !deadPlan.FullClear);

        // Forced free gold pair & mandatory-blocker deadlock in GoldenTiles:
        var goldLocked = new DailyChallengeDeal(
            new DateOnly(2026, 4, 1), 0, "gold_lock", GameMode.GoldenTiles, "easy",
            1, 0, 0, 0, 10, 4, 3,
            [
                new DealTile(0, 2, 0, 2, 0, 0, FaceKind.Regular, "一条"),
                new DealTile(1, 2, 0, 1, 0, 0, FaceKind.Regular, "一条"),
                new DealTile(2, 2, 0, 0, 8, 0, FaceKind.Gold, null),
                new DealTile(3, 6, 0, 0, 8, 0, FaceKind.Gold, null)
            ]);
        var goldModel = new KnownBoardModel();
        goldModel.SeedFromDailyDeal(goldLocked, projection: null, Rectangle.Empty);
        OfflinePlan? goldDead = OfflineDealSolver.Solve(goldModel, Mask192.Empty, GameMode.GoldenTiles, goldenRemainingPairs: 1);
        Assert.True(goldDead is null || !goldDead.UnlockedAllDeadEnds);
    }

    [Fact]
    public void LocalInstallSolvesAllApril2026AndProblemMay2026Deals()
    {
        if (!MonthlyChallengeArchive.TryGetMonth(2026, 4, out MonthlyChallengeMonth? apr) || apr is null)
            return;

        foreach (DailyChallengeDeal deal in apr.Deals)
        {
            var model = new KnownBoardModel();
            model.SeedFromDailyDeal(deal, projection: null, Rectangle.Empty);
            int? matchGoal = deal.Mode == GameMode.MatchAttack && deal.TargetMatches > 0 ? deal.TargetMatches : null;
            int? goldGoal = deal.Mode == GameMode.GoldenTiles && deal.SpecialPairCount > 0 ? deal.SpecialPairCount : null;
            OfflinePlan? plan = OfflineDealSolver.Solve(
                model, Mask192.Empty, deal.Mode,
                matchAttackRemainingPairs: matchGoal,
                maxStates: 150_000,
                maxMs: 10_000,
                goldenRemainingPairs: goldGoal);
            Assert.NotNull(plan);
            bool won = deal.Mode switch
            {
                GameMode.DailyClassic => plan!.FullClear,
                GameMode.GoldenTiles => plan!.UnlockedAllDeadEnds,
                GameMode.LightningTiles => plan!.UnlockedAllDeadEnds,
                GameMode.MatchAttack => plan!.FullClear || (matchGoal.HasValue && plan.Steps.Length >= matchGoal.Value),
                GameMode.ScoreAttack => plan!.Steps.Length >= 10,
                _ => plan!.FullClear
            };
            Assert.True(won, $"Failed {deal.Date:yyyy-MM-dd} {deal.Mode} ({deal.PuzzleKey}): steps={plan.Steps.Length}, must={plan.ClearedMustClearCount}/{plan.TotalMustClearCount}, states={plan.StatesExplored}");
        }

        if (MonthlyChallengeArchive.TryGetMonth(2026, 5, out MonthlyChallengeMonth? may) && may is not null)
        {
            foreach (DailyChallengeDeal deal in may.Deals.Where(d =>
                (d.Date.Day == 7 && d.Mode == GameMode.GoldenTiles)
                || (d.Date.Day == 11 && d.Mode == GameMode.LightningTiles)
                || (d.Date.Day == 24 && d.Mode == GameMode.GoldenTiles)))
            {
                var model = new KnownBoardModel();
                model.SeedFromDailyDeal(deal, projection: null, Rectangle.Empty);
                int? goldGoal = deal.Mode == GameMode.GoldenTiles && deal.SpecialPairCount > 0 ? deal.SpecialPairCount : null;
                OfflinePlan? plan = OfflineDealSolver.Solve(
                    model, Mask192.Empty, deal.Mode,
                    maxStates: 150_000,
                    maxMs: 10_000,
                    goldenRemainingPairs: goldGoal);
                Assert.NotNull(plan);
                Assert.True(plan!.UnlockedAllDeadEnds, $"Failed {deal.Date:yyyy-MM-dd} {deal.Mode} ({deal.PuzzleKey}): steps={plan.Steps.Length}, must={plan.ClearedMustClearCount}/{plan.TotalMustClearCount}, states={plan.StatesExplored}");
            }
        }
    }

    [Fact]
    public void OfflineDealSolverExitsEarlyWhenScoreAttackTargetReached()
    {
        // 12 matching bamboo pairs (24 tiles): streak quickly exceeds a modest target score.
        var tiles = new DealTile[24];
        for (int i = 0; i < 24; i++)
            tiles[i] = new DealTile(i, (i % 12) * 2, (i / 12) * 2, 0, 0, (byte)(i % 9), FaceKind.Regular, $"{new[] { "一", "二", "三", "四", "五", "六", "七", "八", "九" }[i % 9]}条");
        // Guarantee identical pairs side-by-side at ranks 0..5.
        for (int p = 0; p < 12; p++)
        {
            string name = $"{new[] { "一", "二", "三", "四", "五", "六", "七", "八", "九" }[p % 6]}条";
            tiles[p * 2] = new DealTile(p * 2, (p % 6) * 2, (p / 6) * 2, 0, 0, (byte)(p % 6), FaceKind.Regular, name);
            tiles[p * 2 + 1] = new DealTile(p * 2 + 1, (p % 6) * 2, (p / 6) * 2, 1, 0, (byte)(p % 6), FaceKind.Regular, name);
        }
        var deal = new DailyChallengeDeal(
            new DateOnly(2026, 4, 1), 0, "score_fast", GameMode.ScoreAttack, "easy",
            0, 180, 1000, 0, 14, 6, 2, tiles);
        var model = new KnownBoardModel();
        model.SeedFromDailyDeal(deal, projection: null, Rectangle.Empty);

        OfflinePlan? plan = OfflineDealSolver.Solve(
            model, Mask192.Empty, GameMode.ScoreAttack,
            maxStates: 50_000, maxMs: 500,
            scoreAttackTargetScore: 1000);
        Assert.NotNull(plan);
        Assert.True(plan!.UnlockedAllDeadEnds);
        Assert.True(plan.StatesExplored <= 3000, $"Expected bounded branch-and-bound <=3000 states, got {plan.StatesExplored}");
    }

    [Fact]
    public void OfflineDealSolverScoreAttackFindsShorterHighStreakPlan()
    {
        // Build a board with 6 bamboo pairs and 2 wind pairs (all free on z=0).
        // Starting with winds would break a streak; branch-and-bound must achieve target 1000 in 5 pairs.
        var tiles = new DealTile[16];
        string[] winds = ["東", "南"];
        for (int p = 0; p < 2; p++)
        {
            tiles[p * 4] = new DealTile(p * 4, p * 4, 0, 0, 3, (byte)p, FaceKind.Regular, winds[p]);
            tiles[p * 4 + 1] = new DealTile(p * 4 + 1, p * 4, 2, 0, 3, (byte)p, FaceKind.Regular, winds[p]);
            tiles[p * 4 + 2] = new DealTile(p * 4 + 2, p * 4 + 2, 0, 0, 0, (byte)p, FaceKind.Regular, $"{(p == 0 ? "一" : "二")}条");
            tiles[p * 4 + 3] = new DealTile(p * 4 + 3, p * 4 + 2, 2, 0, 0, (byte)p, FaceKind.Regular, $"{(p == 0 ? "一" : "二")}条");
        }
        for (int p = 0; p < 4; p++)
        {
            string name = $"{new[] { "三", "四", "五", "六" }[p]}条";
            int id = 8 + p * 2;
            tiles[id] = new DealTile(id, p * 2, 4, 0, 0, (byte)(p + 2), FaceKind.Regular, name);
            tiles[id + 1] = new DealTile(id + 1, p * 2, 6, 0, 0, (byte)(p + 2), FaceKind.Regular, name);
        }
        var deal = new DailyChallengeDeal(
            new DateOnly(2026, 6, 1), 0, "score_bnb", GameMode.ScoreAttack, "easy",
            0, 180, 1000, 0, 10, 8, 1, tiles);
        var model = new KnownBoardModel();
        model.SeedFromDailyDeal(deal, projection: null, Rectangle.Empty);

        OfflinePlan? plan = OfflineDealSolver.Solve(
            model, Mask192.Empty, GameMode.ScoreAttack,
            maxStates: 50_000, maxMs: 500,
            scoreAttackTargetScore: 1000);
        Assert.NotNull(plan);
        Assert.True(plan!.UnlockedAllDeadEnds);
        Assert.Equal(5, plan.Steps.Length);
    }

    [Fact]
    public void OfflineDealSolverScoreAttackDoesNotExitPrematurelyOnHighTarget()
    {
        // 12 matching bamboo pairs (24 tiles): aggressive chainScore reaches 3400 in 6 pairs
        // (100+250+400+550+700+850+1000 = 3850 in 7 pairs), while conservativeScore is only
        // 100+150+200+250+300+300+300 = 1600 (< 3000), so early-exit must NOT fire at 7 pairs.
        var tiles = new DealTile[24];
        for (int p = 0; p < 12; p++)
        {
            string name = $"{new[] { "一", "二", "三", "四", "五", "六" }[p % 6]}条";
            tiles[p * 2] = new DealTile(p * 2, (p % 6) * 2, (p / 6) * 2, 0, 0, (byte)(p % 6), FaceKind.Regular, name);
            tiles[p * 2 + 1] = new DealTile(p * 2 + 1, (p % 6) * 2, (p / 6) * 2, 1, 0, (byte)(p % 6), FaceKind.Regular, name);
        }
        var deal = new DailyChallengeDeal(
            new DateOnly(2026, 4, 1), 0, "score_high", GameMode.ScoreAttack, "easy",
            0, 180, 3000, 0, 14, 6, 2, tiles);
        var model = new KnownBoardModel();
        model.SeedFromDailyDeal(deal, projection: null, Rectangle.Empty);

        OfflinePlan? plan = OfflineDealSolver.Solve(
            model, Mask192.Empty, GameMode.ScoreAttack,
            maxStates: 50_000, maxMs: 500,
            scoreAttackTargetScore: 3000);
        Assert.NotNull(plan);
        Assert.True(plan!.Steps.Length > 7, $"Expected solver to keep playing past 7 pairs for target 3000, got {plan.Steps.Length}");
    }

    [Fact]
    public void DeadEndMemoryDeferPersistenceWritesOnlyOnFlush()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"mahjong-defer-{Guid.NewGuid():N}");
        string path = Path.Combine(dir, "route.json");
        try
        {
            var memory = new DeadEndMemory(path) { DeferPersistence = true };
            var face = new Face(new Rectangle(100, 100, 60, 80), FaceKind.Regular, true, [], 190) { Name = "一筒", NameScore = 0.9f };
            var board = new BoardView(Theme.Tranquility, [face], 60);
            memory.ObserveState(board, new Rectangle(0, 0, 800, 600), GameMode.DailyClassic);
            Assert.False(File.Exists(path));
            memory.Flush();
            Assert.True(File.Exists(path));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void CanUseMcFastLaneRequiresSeededWinningPlanAndRespectsGuards()
    {
        var winPlan = new OfflinePlan([(0, 1), (2, 3)], FullClear: true, UnlockedAllDeadEnds: false, 0, 0, 2, 1);
        var scoreWinPlan = new OfflinePlan([(0, 1), (2, 3)], FullClear: false, UnlockedAllDeadEnds: true, 0, 0, 2, 1);
        var partialPlan = new OfflinePlan([(0, 1)], FullClear: false, UnlockedAllDeadEnds: false, 0, 0, 2, 1);
        Assert.True(GamePlayer.CanUseMcFastLane(true, true, winPlan, 0, nearEnd: false, streak: 0, GameMode.DailyClassic));
        Assert.True(GamePlayer.CanUseMcFastLane(true, true, winPlan, 0, nearEnd: false, streak: 0, GameMode.GoldenTiles));
        Assert.True(GamePlayer.CanUseMcFastLane(true, true, winPlan, 0, nearEnd: false, streak: 0, GameMode.MatchAttack));
        Assert.True(GamePlayer.CanUseMcFastLane(true, true, scoreWinPlan, 0, nearEnd: false, streak: 0, GameMode.ScoreAttack));
        Assert.False(GamePlayer.CanUseMcFastLane(true, true, scoreWinPlan, 0, nearEnd: true, streak: 0, GameMode.ScoreAttack));
        Assert.False(GamePlayer.CanUseMcFastLane(true, true, winPlan, 0, nearEnd: false, streak: 0, GameMode.LightningTiles));
        Assert.False(GamePlayer.CanUseMcFastLane(false, true, winPlan, 0, nearEnd: false, streak: 0));
        Assert.False(GamePlayer.CanUseMcFastLane(true, false, winPlan, 0, nearEnd: false, streak: 0));
        Assert.False(GamePlayer.CanUseMcFastLane(true, true, partialPlan, 0, nearEnd: false, streak: 0));
        Assert.False(GamePlayer.CanUseMcFastLane(true, true, winPlan, 2, nearEnd: false, streak: 0));
        Assert.False(GamePlayer.CanUseMcFastLane(true, true, winPlan, 0, nearEnd: true, streak: 0));
        Assert.False(GamePlayer.CanUseMcFastLane(true, true, winPlan, 0, nearEnd: false, streak: 12));
    }

    [Fact]
    public void GetActiveModelBoundsDetectsOuterShrinkOnly()
    {
        var model = new KnownBoardModel();
        model.Tiles.Add(new KnownTile { Id = 0, GridX = 0, GridY = 2 });
        model.Tiles.Add(new KnownTile { Id = 1, GridX = 4, GridY = 2 });
        model.Tiles.Add(new KnownTile { Id = 2, GridX = 8, GridY = 2 });
        model.Tiles.Add(new KnownTile { Id = 3, GridX = 4, GridY = 6 });
        var tracker = model.StartRun();

        var initial = GamePlayer.GetActiveModelBounds(tracker);
        Assert.Equal((0, 8, 2, 6), initial);

        tracker.RemovedIds.Add(1);
        Assert.Equal(initial, GamePlayer.GetActiveModelBounds(tracker));

        tracker.RemovedIds.Add(0);
        Assert.Equal((4, 8, 2, 6), GamePlayer.GetActiveModelBounds(tracker));

        tracker.RemovedIds.Add(3);
        Assert.Equal((8, 8, 2, 2), GamePlayer.GetActiveModelBounds(tracker));
    }

    [Fact]
    public void BoardReaderKnownProjectionFallsBackCleanlyOnBlankImage()
    {
        var layout = PuzzleLayout.FromSlots("mini", "Mini", "easy", 10, 6, 1,
            [new(0, 2, 0, 0), new(1, 4, 0, 0), new(2, 6, 0, 0), new(3, 8, 0, 0)]);
        var proj = new BoardProjection(100, 100, 32, 42, -6, -10, 60, 80);
        using var bmp = new Bitmap(800, 600);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.DarkSlateBlue);
        var image = new MahjongPilot.Capture.PixelImage(bmp);
        BoardView view = new BoardReader().Read(image, new Rectangle(0, 80, 800, 500),
            Theme.Tranquility, TileStyle.Standard, default,
            knownLayout: layout, knownProjection: proj);
        Assert.Empty(view.Faces);
    }

    private static byte[] BuildSyntheticPuzzle(
        string difficulty, int orderId, string preview, string title,
        byte w, byte h, byte z, (byte X, byte Y, byte Z, byte F)[] slots)
    {
        using var body = new MemoryStream();
        WriteLenStr(body, difficulty);
        body.Write(BitConverter.GetBytes(orderId));
        WriteLenStr(body, preview);
        WriteLenStr(body, title);
        body.WriteByte(w);
        body.WriteByte(h);
        body.WriteByte(z);
        body.Write(BitConverter.GetBytes(slots.Length));
        foreach (var (sx, sy, sz, sf) in slots)
        {
            body.WriteByte(sx);
            body.WriteByte(sy);
            body.WriteByte(sz);
            body.WriteByte(sf);
        }
        body.Write(new byte[36]); // suit counts footer
        byte[] atadPayload = body.ToArray();

        using var ms = new MemoryStream();
        ms.Write("YFFI"u8);
        ms.Write(new byte[20]);
        ms.Write("ZZUP"u8);
        ms.Write(BitConverter.GetBytes(0));
        ms.Write(BitConverter.GetBytes(atadPayload.Length + 12));
        ms.Write("ATAD"u8);
        ms.Write(BitConverter.GetBytes(0x00010001));
        ms.Write(BitConverter.GetBytes(atadPayload.Length));
        ms.Write(atadPayload);
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticMc(ushort year, ushort month)
    {
        using var atad = new MemoryStream();
        atad.Write(BitConverter.GetBytes(year));
        atad.Write(BitConverter.GetBytes(month));
        atad.Write(BitConverter.GetBytes(1)); // 1 day
        atad.Write(BitConverter.GetBytes((ushort)0)); // startIdx
        atad.Write(BitConverter.GetBytes((ushort)2)); // count = 2 challenges
        atad.Write(BitConverter.GetBytes(2)); // chalCount = 2
        WriteLenStr(atad, "mini");
        WriteLenStr(atad, "lt_mini");
        atad.Write(BitConverter.GetBytes(1));
        atad.Write(BitConverter.GetBytes(1));
        byte[] atadBytes = atad.ToArray();

        using var fedg = new MemoryStream();
        WriteLenStr(fedg, "ClearBoard");
        WriteLenStr(fedg, "easy");
        fedg.Write(new byte[16]);
        WriteLenStr(fedg, "LightningTiles");
        WriteLenStr(fedg, "easy");
        fedg.Write(BitConverter.GetBytes(1)); // 1 special pair
        fedg.Write(new byte[12]);
        byte[] fedgBytes = fedg.ToArray();

        using var hcsb = new MemoryStream();
        // Board 0: 4 regular tiles
        hcsb.Write([10, 4, 1]);
        hcsb.Write(BitConverter.GetBytes(4));
        hcsb.Write([2, 0, 0, 0, 0]); // Suit 0 Rank 0 = 一条
        hcsb.Write([4, 0, 0, 1, 1]); // Suit 1 Rank 1 = 二筒
        hcsb.Write([6, 0, 0, 2, 2]); // Suit 2 Rank 2 = 三萬
        hcsb.Write([8, 0, 0, 3, 0]); // Suit 3 Rank 0 = 北
        hcsb.Write(BitConverter.GetBytes(0)); // 0 special

        // Board 1: 2 lightning tiles with deadline = 5
        hcsb.Write([10, 4, 1]);
        hcsb.Write(BitConverter.GetBytes(2));
        hcsb.Write([2, 0, 0, 7, 0]);
        hcsb.Write([6, 0, 0, 7, 0]);
        hcsb.Write(BitConverter.GetBytes(2)); // 2 special tiles
        hcsb.Write([2, 0, 0]); hcsb.Write(BitConverter.GetBytes(5));
        hcsb.Write([6, 0, 0]); hcsb.Write(BitConverter.GetBytes(5));
        byte[] hcsbBytes = hcsb.ToArray();

        using var ms = new MemoryStream();
        ms.Write("YFFI"u8);
        ms.Write(new byte[20]);
        ms.Write("LHCM"u8);
        ms.Write(BitConverter.GetBytes(0));
        ms.Write(BitConverter.GetBytes(atadBytes.Length + fedgBytes.Length + hcsbBytes.Length + 36));
        ms.Write("ATAD"u8); ms.Write(BitConverter.GetBytes(0x00010003)); ms.Write(BitConverter.GetBytes(atadBytes.Length)); ms.Write(atadBytes);
        ms.Write("FEDG"u8); ms.Write(BitConverter.GetBytes(0x00010000)); ms.Write(BitConverter.GetBytes(fedgBytes.Length)); ms.Write(fedgBytes);
        ms.Write("HCSB"u8); ms.Write(BitConverter.GetBytes(0x00010000)); ms.Write(BitConverter.GetBytes(hcsbBytes.Length)); ms.Write(hcsbBytes);
        return ms.ToArray();
    }

    private static void WriteLenStr(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        s.Write(BitConverter.GetBytes((ushort)bytes.Length));
        s.Write(bytes);
    }
}
