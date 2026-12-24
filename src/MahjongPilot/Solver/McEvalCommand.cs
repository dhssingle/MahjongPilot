using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal static class McEvalCommand
{
    private const string Usage = """
        Usage:
          MahjongPilot eval-mc --image <board.png> --date YYYY-MM-DD --mode MODE [--theme THEME] [--style STYLE]
          MahjongPilot eval-mc --dir <folder> [--theme THEME] [--style STYLE]
          MahjongPilot eval-mc --month YYYY-MM [--mode MODE] [--pure-vision-sim]
        """;

    private static readonly Regex FilePattern = new(
        @"^(?<date>\d{4}-\d{2}-\d{2})-(?<mode>[A-Za-z-]+)\.png$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal sealed record Options(
        string? ImagePath,
        string? DirectoryPath,
        DateOnly? Date,
        (int Year, int Month)? Month,
        GameMode Mode,
        Theme Theme,
        TileStyle Style,
        bool PureVisionSim);

    internal sealed record MismatchDetail(int SlotId, int X, int Y, int Z, string Expected, string Predicted, float Score);

    internal sealed record ImageEvalResult(
        string Image,
        DateOnly Date,
        GameMode Mode,
        string PuzzleKey,
        int RecognizedFaces,
        int MatchedSlots,
        double RmsErrorPx,
        int NameExactMatches,
        int NameTotal,
        double NameAccuracy,
        int KindExactMatches,
        double KindAccuracy,
        MismatchDetail[] Mismatches);

    internal sealed record ModeBenchSummary(
        GameMode Mode,
        int TotalDeals,
        int SolvedFullInfo,
        double FullInfoSolveRate,
        double AvgFullInfoMs,
        double AvgFullInfoStates,
        int? SolvedPureVisionSim = null,
        double? PureVisionSimRate = null);

    public static int Run(string[] args, TextWriter output, TextWriter messages, CancellationToken token)
    {
        if (args is ["--help" or "-h"] or [])
        {
            output.WriteLine(Usage);
            return 0;
        }

        Options opts = Parse(args);
        if (opts.Month is { } ym)
            return RunMonthBenchmark(ym.Year, ym.Month, opts.Mode, opts.PureVisionSim, output, messages, token);
        if (opts.ImagePath is not null)
        {
            ImageEvalResult? result = EvaluateImage(opts.ImagePath, opts.Date!.Value, opts.Mode, opts.Theme, opts.Style, messages, token);
            if (result is null) return 2;
            output.WriteLine(JsonSerializer.Serialize(result, JsonOptions));
            return 0;
        }
        if (opts.DirectoryPath is not null)
            return RunDirectoryAudit(opts.DirectoryPath, opts.Theme, opts.Style, output, messages, token);

        throw new ArgumentException(Usage);
    }

    internal static Options Parse(string[] args)
    {
        string? image = null, dir = null;
        DateOnly? date = null;
        (int Year, int Month)? month = null;
        GameMode mode = GameMode.Auto;
        Theme theme = Theme.Auto;
        TileStyle style = TileStyle.Standard;
        bool pureVisionSim = false;

        for (int i = 0; i < args.Length; i++)
        {
            string opt = args[i].ToLowerInvariant();
            switch (opt)
            {
                case "--pure-vision-sim":
                    pureVisionSim = true;
                    break;
                case "--image":
                    image = Next(args, ref i, opt);
                    break;
                case "--dir":
                    dir = Next(args, ref i, opt);
                    break;
                case "--date":
                {
                    string v = Next(args, ref i, opt);
                    if (!DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d))
                        throw new ArgumentException("--date must be formatted as YYYY-MM-DD.");
                    date = d;
                    break;
                }
                case "--month":
                {
                    string v = Next(args, ref i, opt);
                    if (!DateOnly.TryParseExact(v + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly m))
                        throw new ArgumentException("--month must be formatted as YYYY-MM.");
                    month = (m.Year, m.Month);
                    break;
                }
                case "--mode":
                    mode = ParseEnum<GameMode>(Next(args, ref i, opt));
                    break;
                case "--theme":
                    theme = ParseEnum<Theme>(Next(args, ref i, opt));
                    break;
                case "--style":
                    style = ParseEnum<TileStyle>(Next(args, ref i, opt));
                    break;
                default:
                    throw new ArgumentException($"Unknown option {opt}.");
            }
        }

        int modeCount = (image is not null ? 1 : 0) + (dir is not null ? 1 : 0) + (month.HasValue ? 1 : 0);
        if (modeCount != 1)
            throw new ArgumentException("Specify exactly one of --image, --dir, or --month.");
        if (image is not null && (!date.HasValue || mode == GameMode.Auto))
            throw new ArgumentException("--image requires both --date YYYY-MM-DD and --mode MODE.");

        return new Options(image, dir, date, month, mode, theme, style, pureVisionSim);

        static string Next(string[] a, ref int idx, string name)
            => ++idx < a.Length ? a[idx] : throw new ArgumentException($"Missing value for {name}.");

        static T ParseEnum<T>(string raw) where T : struct, Enum
        {
            string norm = raw.Replace("-", "");
            foreach (T val in Enum.GetValues<T>())
                if (val.ToString().Equals(norm, StringComparison.OrdinalIgnoreCase)) return val;
            throw new ArgumentException($"Unknown {typeof(T).Name} value {raw}.");
        }
    }

    private static int RunDirectoryAudit(
        string dir, Theme theme, TileStyle style,
        TextWriter output, TextWriter messages, CancellationToken token)
    {
        if (!Directory.Exists(dir))
            throw new ArgumentException($"Directory not found: {dir}");

        var results = new List<ImageEvalResult>();
        foreach (string file in Directory.EnumerateFiles(dir, "*.png").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            Match m = FilePattern.Match(Path.GetFileName(file));
            if (!m.Success) continue;
            if (!DateOnly.TryParseExact(m.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly date))
                continue;
            string modeNorm = m.Groups["mode"].Value.Replace("-", "");
            if (!Enum.TryParse(modeNorm, ignoreCase: true, out GameMode mode) || mode == GameMode.Auto)
                continue;

            if (EvaluateImage(file, date, mode, theme, style, messages, token) is { } res)
                results.Add(res);
        }

        int totalMatched = results.Sum(r => r.MatchedSlots);
        int totalNameTotal = results.Sum(r => r.NameTotal);
        int totalNameExact = results.Sum(r => r.NameExactMatches);
        int totalKindExact = results.Sum(r => r.KindExactMatches);

        var summary = new
        {
            Directory = dir,
            ImagesEvaluated = results.Count,
            TotalMatchedSlots = totalMatched,
            OverallNameAccuracy = totalNameTotal > 0 ? Math.Round(totalNameExact / (double)totalNameTotal, 4) : 0.0,
            OverallKindAccuracy = totalMatched > 0 ? Math.Round(totalKindExact / (double)totalMatched, 4) : 0.0,
            AvgRmsErrorPx = results.Count > 0 ? Math.Round(results.Average(r => r.RmsErrorPx), 2) : 0.0,
            Results = results
        };
        output.WriteLine(JsonSerializer.Serialize(summary, JsonOptions));
        return results.Count > 0 ? 0 : 2;
    }

    private static ImageEvalResult? EvaluateImage(
        string imagePath, DateOnly date, GameMode mode, Theme theme, TileStyle style,
        TextWriter messages, CancellationToken token)
    {
        if (!File.Exists(imagePath))
        {
            messages.WriteLine($"Image not found: {imagePath}");
            return null;
        }
        if (!MonthlyChallengeArchive.TryGetDeal(date, mode, out DailyChallengeDeal? deal) || deal is null)
        {
            messages.WriteLine($"No local .mc deal found for {date:yyyy-MM-dd} {mode}.");
            return null;
        }

        using var bitmap = new Bitmap(imagePath);
        var image = new PixelImage(bitmap);
        TileReader.Prefetch(theme, style);
        Hud? hud = new HudReader().Read(image, mode, token);
        if (hud is null)
        {
            messages.WriteLine($"Could not recognize HUD in {Path.GetFileName(imagePath)}.");
            return null;
        }

        PuzzleLayout layout = deal.ToPuzzleLayout();
        bool allowGold = mode == GameMode.GoldenTiles;
        BoardView board = new BoardReader().Read(image, hud.Board, theme, style, token,
            hud.ThemeSampleY, hud.Counters, allowGold: allowGold, knownLayout: layout);

        LayoutAlignment? align = LayoutMatcher.FitKnownLayout(layout, board.Faces, board.TileWidth, dealHint: deal);
        if (align is null)
        {
            messages.WriteLine($"Could not align {Path.GetFileName(imagePath)} to {deal.PuzzleKey} ({board.Faces.Length} faces).");
            return null;
        }

        int matched = 0, nameExact = 0, nameTotal = 0, kindExact = 0;
        var mismatches = new List<MismatchDetail>();

        for (int i = 0; i < board.Faces.Length; i++)
        {
            int sid = align.SlotByFaceIndex[i];
            if (sid < 0 || sid >= deal.Tiles.Length) continue;
            matched++;
            Face f = board.Faces[i];
            DealTile gt = deal.Tiles[sid];
            if (f.Kind == gt.Kind) kindExact++;
            if (gt.Kind == FaceKind.Regular && !string.IsNullOrEmpty(gt.Name))
            {
                nameTotal++;
                if (string.Equals(f.Name, gt.Name, StringComparison.Ordinal))
                {
                    nameExact++;
                }
                else
                {
                    mismatches.Add(new MismatchDetail(sid, gt.X, gt.Y, gt.Z, gt.Name,
                        f.Name ?? $"<{f.Kind}>", f.NameScore));
                }
            }
            else if (f.Kind != gt.Kind)
            {
                mismatches.Add(new MismatchDetail(sid, gt.X, gt.Y, gt.Z,
                    gt.Name ?? $"<{gt.Kind}>", f.Name ?? $"<{f.Kind}>", f.NameScore));
            }
        }

        return new ImageEvalResult(
            Path.GetFileName(imagePath),
            date,
            mode,
            deal.PuzzleKey,
            board.Faces.Length,
            matched,
            Math.Round(align.RmsError, 2),
            nameExact,
            nameTotal,
            nameTotal > 0 ? Math.Round(nameExact / (double)nameTotal, 4) : 1.0,
            kindExact,
            matched > 0 ? Math.Round(kindExact / (double)matched, 4) : 0.0,
            mismatches.ToArray());
    }

    private static int RunMonthBenchmark(
        int year, int month, GameMode filterMode, bool pureVisionSim,
        TextWriter output, TextWriter messages, CancellationToken token)
    {
        if (!MonthlyChallengeArchive.TryGetMonth(year, month, out MonthlyChallengeMonth? data) || data is null)
        {
            messages.WriteLine($"No local .mc archive found for {year:0000}-{month:00}.");
            return 2;
        }

        DailyChallengeDeal[] deals = filterMode == GameMode.Auto
            ? data.Deals
            : data.Deals.Where(d => d.Mode == filterMode).ToArray();

        var sw = Stopwatch.StartNew();
        var byMode = new List<ModeBenchSummary>();
        foreach (var group in deals.GroupBy(d => d.Mode).OrderBy(g => g.Key))
        {
            int total = 0, solvedFull = 0, solvedSim = 0;
            long totalMs = 0, totalStates = 0;
            foreach (DailyChallengeDeal deal in group)
            {
                token.ThrowIfCancellationRequested();
                total++;
                var model = new KnownBoardModel();
                model.SeedFromDailyDeal(deal, projection: null, Rectangle.Empty);
                int? matchGoal = deal.Mode == GameMode.MatchAttack && deal.TargetMatches > 0 ? deal.TargetMatches : null;
                int? goldGoal = deal.Mode == GameMode.GoldenTiles && deal.SpecialPairCount > 0 ? deal.SpecialPairCount : null;

                OfflinePlan? plan = OfflineDealSolver.Solve(
                    model, Mask192.Empty, deal.Mode,
                    matchAttackRemainingPairs: matchGoal,
                    token: token,
                    maxStates: 120_000,
                    maxMs: 400,
                    goldenRemainingPairs: goldGoal,
                    scoreAttackTargetScore: deal.Mode == GameMode.ScoreAttack && deal.TargetScore > 0 ? deal.TargetScore : null);

                if (plan is not null)
                {
                    totalMs += plan.ElapsedMs;
                    totalStates += plan.StatesExplored;
                    bool won = deal.Mode switch
                    {
                        GameMode.DailyClassic => plan.FullClear,
                        GameMode.GoldenTiles => plan.UnlockedAllDeadEnds,
                        GameMode.LightningTiles => plan.UnlockedAllDeadEnds,
                        GameMode.MatchAttack => plan.FullClear || (matchGoal.HasValue && plan.Steps.Length >= matchGoal.Value),
                        GameMode.ScoreAttack => deal.TargetScore > 0
                            ? EstimateScoreAttackChain(deal, plan.Steps) >= deal.TargetScore
                            : plan.Steps.Length >= 10,
                        _ => plan.FullClear
                    };
                    if (won) solvedFull++;
                }

                if (pureVisionSim && SimulatePureVisionGreedy(deal))
                    solvedSim++;
            }

            byMode.Add(new ModeBenchSummary(
                group.Key,
                total,
                solvedFull,
                total > 0 ? Math.Round(solvedFull / (double)total, 4) : 0,
                total > 0 ? Math.Round(totalMs / (double)total, 1) : 0,
                total > 0 ? Math.Round(totalStates / (double)total, 1) : 0,
                pureVisionSim ? solvedSim : null,
                pureVisionSim && total > 0 ? Math.Round(solvedSim / (double)total, 4) : null));
        }

        var report = new
        {
            Month = $"{year:0000}-{month:00}",
            TotalDeals = deals.Length,
            ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            Modes = byMode
        };
        output.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
        return 0;
    }

    private static bool SimulatePureVisionGreedy(DailyChallengeDeal deal)
    {
        PuzzleLayout layout = deal.ToPuzzleLayout();
        int n = deal.Tiles.Length;
        var removed = new bool[n];
        int moves = 0, goldPairs = 0, ltCleared = 0;
        int totalLt = deal.Tiles.Count(t => t.Kind == FaceKind.Lightning);

        while (true)
        {
            var free = new List<int>(32);
            for (int i = 0; i < n; i++)
                if (layout.IsFree(i, removed)) free.Add(i);

            int bestA = -1, bestB = -1, bestScore = int.MinValue;
            for (int i = 0; i < free.Count; i++)
            {
                int a = free[i];
                DealTile ta = deal.Tiles[a];
                for (int j = i + 1; j < free.Count; j++)
                {
                    int b = free[j];
                    DealTile tb = deal.Tiles[b];
                    if (!Compatible(ta, tb, deal.Mode)) continue;
                    int score = layout.Slots[a].Z * 3 + layout.Slots[b].Z * 3
                        + Math.Min(layout.TransitiveBuriedCount[a] * 2, 16)
                        + Math.Min(layout.TransitiveBuriedCount[b] * 2, 16);
                    if (ta.Kind == FaceKind.Gold && deal.Mode == GameMode.GoldenTiles) score += 2000;
                    if (ta.Kind == FaceKind.Lightning && deal.Mode == GameMode.LightningTiles)
                        score += 3000 - (ta.LightningMovesLeft ?? 100) * 10;
                    if (score > bestScore) { bestScore = score; bestA = a; bestB = b; }
                }
            }
            if (bestA < 0) break;
            removed[bestA] = true;
            removed[bestB] = true;
            moves++;
            if (deal.Tiles[bestA].Kind == FaceKind.Gold) goldPairs++;
            if (deal.Tiles[bestA].Kind == FaceKind.Lightning) ltCleared += 2;
            if (deal.Mode == GameMode.LightningTiles)
            {
                for (int i = 0; i < n; i++)
                    if (!removed[i] && deal.Tiles[i].Kind == FaceKind.Lightning
                        && deal.Tiles[i].LightningMovesLeft is { } dl && dl <= moves)
                        return false;
            }
            if (deal.Mode == GameMode.GoldenTiles && deal.SpecialPairCount > 0 && goldPairs >= deal.SpecialPairCount) return true;
            if (deal.Mode == GameMode.LightningTiles && totalLt > 0 && ltCleared >= totalLt) return true;
            if (deal.Mode == GameMode.MatchAttack && deal.TargetMatches > 0 && moves >= deal.TargetMatches) return true;
        }

        return deal.Mode switch
        {
            GameMode.DailyClassic => moves * 2 == n,
            GameMode.GoldenTiles => deal.SpecialPairCount > 0 && goldPairs >= deal.SpecialPairCount,
            GameMode.LightningTiles => totalLt > 0 && ltCleared >= totalLt,
            GameMode.MatchAttack => deal.TargetMatches > 0 && moves >= deal.TargetMatches,
            GameMode.ScoreAttack => moves >= 10,
            _ => moves * 2 == n
        };

        static bool Compatible(DealTile a, DealTile b, GameMode mode)
        {
            if (a.Kind != b.Kind) return false;
            return a.Kind switch
            {
                FaceKind.Gold => mode == GameMode.GoldenTiles,
                FaceKind.Amber or FaceKind.Green => true,
                FaceKind.Lightning => a.LightningGroup == b.LightningGroup,
                FaceKind.Regular => !string.IsNullOrEmpty(a.Name) && a.Name == b.Name,
                _ => false
            };
        }
    }

    private static int EstimateScoreAttackChain(DailyChallengeDeal deal, (int FirstId, int SecondId)[] steps)
    {
        var curSuit = MovePlanner.SuitGroup.Unknown;
        int streak = 0, total = 0;
        foreach (var (a, b) in steps)
        {
            if ((uint)a >= (uint)deal.Tiles.Length || (uint)b >= (uint)deal.Tiles.Length) continue;
            DealTile ta = deal.Tiles[a], tb = deal.Tiles[b];
            MovePlanner.SuitGroup sa = MovePlanner.ClassifySuitByName(ta.Name, ta.Kind);
            if (sa == MovePlanner.SuitGroup.Unknown) sa = MovePlanner.ClassifySuitByName(tb.Name, tb.Kind);
            if (sa == MovePlanner.SuitGroup.Unknown)
            {
                streak = 0;
                total += 80;
            }
            else
            {
                streak = sa == curSuit ? streak + 1 : 1;
                curSuit = sa;
                total += 100 + Math.Min(streak - 1, 7) * 150;
            }
        }
        return total;
    }
}
