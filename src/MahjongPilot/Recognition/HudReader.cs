using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal enum GameMode { Auto, Classic, DailyClassic, GoldenTiles, LightningTiles, MatchAttack, ScoreAttack }
internal sealed record NoMovesDialog(bool Present, Point? ContinueButton, bool UndoesLastPair = false);
internal sealed record Hud(GameMode Mode, int? Remaining, int? Matches, int? Score, int? Progress, int? Target,
    Rectangle Board, int ThemeSampleY)
{
    public LightningCounter[] Counters { get; init; } = [];

    public bool ReachedGoal => ChallengeModePolicy.For(Mode).HasReachedGoal(this);
}

internal sealed partial class HudReader
{
    private readonly GameTextReader text = new();

    public Hud? Read(PixelImage image, GameMode requested, CancellationToken token, Hud? previous = null)
    {
        GameArchive.Warm();
        int w = image.Width, h = image.Height;
        if (requested is GameMode.Auto or GameMode.Classic)
        {
            var header = new Rectangle(0, 0, w, Math.Min(h, w * 16 / 100));
            var upper = text.ReadWords(image, header, token).SelectMany(line => line)
                .Where(word => word.Bounds.Height >= w / 70 && word.Bounds.Top < w / 13)
                .OrderBy(word => word.Bounds.X).ToArray();
            var tileLabel = Find(upper, "tiles", "牌", "張", "张");
            var matchLabel = Find(upper, "matches", "匹");
            if (tileLabel is not null && matchLabel is not null)
            {
                int? tiles = NumberAfter(upper, tileLabel, w / 7);
                int? matches = NumberAfter(upper, matchLabel, w / 7, tileLabel.Bounds.Height);
                if (tiles is null or < 0 or > 400 || tiles % 2 != 0 || matches is null) return null;
                int y = tileLabel.Bounds.Y + tileLabel.Bounds.Height / 2;
                return new Hud(GameMode.Classic, tiles, matches, null, null, null,
                    Rectangle.FromLTRB(0, y + w / 33, w, ContentBottom(image)), y);
            }
        }
        if (requested == GameMode.Classic || h < w / 3) return null;
        if (previous is null && GameScreen.StartButton(image) is not null) return null;

        int bottom = ContentBottom(image);
        var footer = Rectangle.FromLTRB(0, Math.Max(0, bottom - w / 19), w * 7 / 10, bottom);
        string objective = previous is null ? text.Read(image, footer, token) : "";
        GameMode inferred = previous?.Mode ?? DailyBanner(image, bottom - w / 110);
        if (inferred == GameMode.Auto) inferred = InferDaily(objective);
        if (previous is null && (inferred == GameMode.Auto
            || ((requested == GameMode.ScoreAttack || inferred == GameMode.ScoreAttack) && ParseScoreGoal(objective) is null or < 500)))
        {
            var aboveAd = Rectangle.FromLTRB(0, Math.Max(0, bottom - w * 13 / 100), w * 7 / 10, Math.Max(0, bottom - w / 22));
            string extraObjective = text.Read(image, aboveAd, token);
            if (!string.IsNullOrWhiteSpace(extraObjective))
            {
                objective = string.IsNullOrWhiteSpace(objective) ? extraObjective : $"{objective} {extraObjective}";
                if (inferred == GameMode.Auto) inferred = InferDaily(objective);
            }
            if ((requested == GameMode.ScoreAttack || inferred == GameMode.ScoreAttack)
                && ParseScoreGoal(objective) is null or < 500)
            {
                string brightObjective = text.ReadBrightText(image, aboveAd, token);
                if (!string.IsNullOrWhiteSpace(brightObjective))
                {
                    objective = string.IsNullOrWhiteSpace(objective) ? brightObjective : $"{objective} {brightObjective}";
                    if (inferred == GameMode.Auto) inferred = InferDaily(objective);
                }
            }
        }
        GameMode mode = requested == GameMode.Auto ? inferred : requested;
        if (mode is GameMode.Auto or GameMode.Classic || (inferred != GameMode.Auto && inferred != mode)) return null;

        ChallengeModePolicy policy = ChallengeModePolicy.For(mode);
        int themeY = previous?.ThemeSampleY ?? (ToolbarTop(image) + w * 29 / 1000);
        int stripY = themeY + w * 46 / 1000;
        bool dailyScorePanel = policy.HasDailyScorePanel && HasDailyScorePanel(image, stripY);
        if (mode == GameMode.ScoreAttack && !dailyScorePanel) return null;

        LightningCounter[] counters = mode == GameMode.LightningTiles
            ? LightningReader.ReadCounters(image, stripY + w / 100, text, token) : [];

        int? value = null, target = null;
        bool counterRatioOk = false;
        string progressText = "";
        if (mode is GameMode.MatchAttack or GameMode.GoldenTiles)
        {
            progressText = ReadMatchOrGoldProgress(image, stripY, previous, token,
                out value, out target, out counterRatioOk);
        }
        else if (mode == GameMode.ScoreAttack)
        {
            progressText = ReadScoreProgress(image, stripY + w / 290, stripY, previous?.Target, token);
            (value, target) = ReadProgress(progressText);
            target ??= ParseTargetAfterSlash(progressText);
            if (target is < 100) { target = null; value = null; }
        }

        int? score = ReadStandardScore(image, policy, stripY, dailyScorePanel, counters.Length,
            counterRatioOk, previous, token);

        if (mode == GameMode.MatchAttack && previous?.Target is null)
            (value, target) = ApplyMatchGoal(objective, value, target);
        if (mode == GameMode.ScoreAttack && previous?.Target is null)
        {
            string goalText = CleanScoreGoalText(objective);
            Match goal = ScoreGoal().Match(Normalize(goalText).Replace('乙', '2'));
            if (goal.Success && ParseNumber(goal.Groups[1].Value) is >= 500 and var goalScore
                && (target is null || goalScore > target))
            {
                if (target != goalScore) value = null;
                target = goalScore;
            }
        }
        bool observedTarget = target.HasValue;
        target ??= previous?.Target;
        if (value is null && target.HasValue)
        {
            int slash = progressText.IndexOfAny(['/', '／']);
            if (slash >= 0)
            {
                int? partial = ParseNumber(progressText[..slash]);
                if (partial <= target) value = partial;
            }
        }
        if (previous?.Target is { } expected && target != expected)
        {
            target = expected;
            value = null;
            observedTarget = false;
        }
        if (mode == GameMode.MatchAttack && previous?.Progress is { } prior
            && value is { } observed && (observed < prior || observed > prior + 1))
            value = null;
        if (value is null && target is > 1 and <= 180 && mode is GameMode.MatchAttack or GameMode.GoldenTiles)
            value = ReadProgressFill(image, stripY + w / 100, target.Value);
        if (mode == GameMode.ScoreAttack)
            ApplyScoreAttackPostProcess(image, stripY, previous, target, ref value, out score);
        if (score is null && value is null && !observedTarget && counters.Length == 0 && !dailyScorePanel) return null;

        return new Hud(mode, null, null, score, value, target ?? previous?.Target,
            Rectangle.FromLTRB(0, stripY + w * 29 / 1000, w, bottom - w / 30), themeY) { Counters = counters };
    }

    private string ReadMatchOrGoldProgress(PixelImage image, int stripY, Hud? previous,
        CancellationToken token, out int? value, out int? target, out bool counterRatioOk)
    {
        int w = image.Width;
        int progressY = stripY + w / 100;
        string fastRatio = CounterDigits.ReadRatio(image, FieldBounds(image, .463, .537, progressY));
        var (fastVal, fastTarget) = ReadProgress(fastRatio);
        if (fastVal is >= 0 && fastTarget is > 0 and <= 200 && fastVal <= fastTarget
            && (previous?.Target is null || fastTarget == previous.Target)
            && (previous?.Progress is null || (fastVal >= previous.Progress && fastVal <= previous.Progress + 1)))
        {
            (value, target) = (fastVal, fastTarget);
            counterRatioOk = true;
            return fastRatio;
        }

        counterRatioOk = false;
        string progressText = ReadField(image, .463, .537, progressY, token);
        if (!Ratio().IsMatch(progressText))
            progressText = ReadField(image, .427, .573, progressY, token);
        (value, target) = ReadProgress(progressText);
        int? leftCount = CounterDigits.Read(image, FieldBounds(image, .451, .499, progressY));
        int? rightCount = CounterDigits.Read(image, FieldBounds(image, .503, .55, progressY));
        if (leftCount is >= 0 && rightCount is > 0 and <= 200 && leftCount <= rightCount
            && (previous?.Target is null || rightCount == previous.Target)
            && (target is null || rightCount == target)
            && (previous?.Progress is null || (leftCount >= previous.Progress && leftCount <= previous.Progress + 1)))
            (value, target) = (leftCount, rightCount);
        return progressText;
    }

    private int? ReadStandardScore(PixelImage image, ChallengeModePolicy policy, int stripY,
        bool dailyScorePanel, int counterCount, bool counterRatioOk, Hud? previous, CancellationToken token)
    {
        if (policy.ScoreField is not { } layout) return null;
        int scoreY = layout.YOffsetDivisor > 0 ? stripY + image.Width / layout.YOffsetDivisor : stripY;
        int? score = null;
        if (policy.AllowFastScore(dailyScorePanel, counterCount))
        {
            int? fastScore = CounterDigits.Read(image, FieldBounds(image, layout.Left, layout.Right, scoreY));
            if (fastScore is >= 0 && (previous?.Score is null || fastScore >= previous.Score))
                score = fastScore;
        }
        bool skipSlowScoreOcr = policy.Mode == GameMode.MatchAttack && previous is not null && counterRatioOk;
        if (score is null && !skipSlowScoreOcr)
            score = ParseNumber(ReadField(image, layout.Left, layout.Right, scoreY, token, digitsOnly: true));
        return score;
    }

    private static void ApplyScoreAttackPostProcess(PixelImage image, int stripY,
        Hud? previous, int? target, ref int? value, out int? score)
    {
        if (value is { } points && target is > 0 && !ScoreMatchesFill(image, stripY, points, target.Value))
            value = null;
        if (value is null && target is >= 100 && ReadScoreFill(image, stripY, target.Value) is { } filled)
        {
            value = previous?.Score is { } prevScore && filled < prevScore
                && prevScore - filled <= Math.Max(120, target.Value / 18)
                ? prevScore
                : filled;
        }
        score = value;
    }

    // A dead end is only the game card 「没有更多的匹配」. A missing pair on the board is not enough.
    internal static bool IsDeadEndPopup(PixelImage image, NoMovesDialog dialog)
        => dialog.UndoesLastPair || LooksLikeDeadEndCard(image);

    // 「没有更多的匹配」is a white heading on a teal panel. Its left button undoes the last pair.
    internal static bool LooksLikeDeadEndCard(PixelImage image)
    {
        int x = image.Width / 2;
        int headingY = image.Height * 42 / 100;
        if ((uint)x >= (uint)image.Width || (uint)headingY >= (uint)image.Height)
            return false;
        Rgb heading = image[x, headingY];
        bool white = heading.Red > 220 && heading.Green > 220 && heading.Blue > 220;
        return white && HasTealModalPanel(image);
    }

    // The dead-end card, or the lightning explosion card. Pixel check avoids OCR on every move.
    internal static bool LooksLikeNoMovesPanel(PixelImage image)
    {
        if (LooksLikeDeadEndCard(image)) return true;
        if (!HasDarkOrTealModalBackdrop(image)) return false;
        // 「闪电手牌即将爆炸」is a translucent card: the heading is not solid white, but the
        // continue button is warm and the end button is teal.
        int buttonY = image.Height * 62 / 100;
        if ((uint)buttonY >= (uint)image.Height) return false;
        Rgb resume = image[image.Width * 38 / 100, buttonY];
        Rgb end = image[image.Width * 62 / 100, buttonY];
        bool warmButton = resume.Red > 160 && resume.Green > 140 && resume.Blue > 120
            && resume.Red < 245 && resume.Red >= resume.Blue + 12
            && resume.Red - resume.Blue <= 65 && resume.Red - resume.Green <= 30;
        bool endButton = end.Green > 90 && end.Blue > 80 && end.Red < 80
            && end.Green > end.Red + 30 && end.Blue - end.Green <= 20;
        return warmButton && endButton;
    }

    private static bool IsModalTeal(Rgb p)
        => p.Green > 110 && p.Blue > 95 && p.Red < 85 && p.Green - p.Red >= 45 && p.Blue - p.Green <= 20;

    private static bool HasTealModalPanel(PixelImage image)
    {
        int w = image.Width, h = image.Height;
        if (w <= 0 || h <= 0) return false;
        int cx = w * 50 / 100, cy = h * 52 / 100;
        if ((uint)cx >= (uint)w || (uint)cy >= (uint)h || !IsModalTeal(image[cx, cy]))
            return false;
        int hits = 1;
        ReadOnlySpan<(int X, int Y)> points = [(20, 36), (50, 36), (80, 36), (20, 68), (80, 68)];
        foreach (var (px, py) in points)
        {
            int x = w * px / 100, y = h * py / 100;
            if ((uint)x < (uint)w && (uint)y < (uint)h && IsModalTeal(image[x, y]))
                hits++;
        }
        return hits >= 5;
    }

    private static bool HasDarkOrTealModalBackdrop(PixelImage image)
    {
        int w = image.Width, h = image.Height;
        if (w <= 0 || h <= 0) return false;
        int hits = 0;
        ReadOnlySpan<(int X, int Y)> corners = [(20, 36), (80, 36), (20, 68), (80, 68)];
        foreach (var (px, py) in corners)
        {
            int x = w * px / 100, y = h * py / 100;
            if ((uint)x >= (uint)w || (uint)y >= (uint)h) continue;
            Rgb p = image[x, y];
            if (p.Green >= 60 && p.Blue >= 60 && p.Red < 85 && p.Green - p.Red >= 30 && p.Blue - p.Green <= 20)
                hits++;
        }
        return hits >= 3;
    }

    public NoMovesDialog ReadNoMovesDialog(PixelImage image, CancellationToken token)
    {
        int w = image.Width, h = image.Height;
        var region = new Rectangle(w / 5, h * 28 / 100, w * 3 / 5, h * 46 / 100);
        var lines = text.ReadWords(image, region, token);
        return ParseNoMovesDialog(lines, w);
    }

    internal static NoMovesDialog ParseNoMovesDialog(IReadOnlyList<TextWord[]> lines, int imageWidth)
    {
        bool present = false;
        bool undoesLastPair = false;
        foreach (TextWord[] line in lines)
        {
            string heading = Normalize(string.Concat(line.Select(word => word.Text)));
            bool noMatches = heading.Contains("没有更多的匹配") || heading.Contains("nomorematches") || heading.Contains("nomoremoves");
            if (noMatches)
            {
                present = true;
                undoesLastPair = true;
            }
            else if (heading.Contains("即将爆炸") || heading.Contains("达到0值") || heading.Contains("abouttoexplode"))
                present = true;
        }
        if (!present) return new NoMovesDialog(false, null);

        foreach (TextWord word in lines.SelectMany(line => line))
        {
            string label = Normalize(word.Text);
            if (!label.Contains("继续游戏") && !label.Contains("continue")) continue;
            Rectangle control = word.Bounds;
            // A box that also covers 结束游戏 is the left button. On a dead-end card that button undoes.
            int width = control.Width > imageWidth / 3 ? control.Width / 3 : control.Width;
            return new NoMovesDialog(true, new Point(control.X + width / 2, control.Y + control.Height / 2), undoesLastPair);
        }
        return new NoMovesDialog(true, null, undoesLastPair);
    }

    public bool IsAutoCompleting(PixelImage image, GameMode mode, CancellationToken token)
    {
        if (!ChallengeModePolicy.For(mode).SupportsAutoCompleteCascade) return false;
        int w = image.Width, h = image.Height;
        var banner = new Rectangle(w * 28 / 100, h * 30 / 100, w * 44 / 100, h * 30 / 100);
        string raw = Normalize(text.Read(image, banner, token));
        if (raw.Contains("恭喜") || raw.Contains("congrat")) return true;
        string scaled = Normalize(text.ReadScaledText(image, banner, token, scale: 2));
        return scaled.Contains("恭喜") || scaled.Contains("congrat");
    }

    public bool IsWin(PixelImage image, GameMode mode, CancellationToken token)
    {
        int w = image.Width, h = image.Height;
        string result = Normalize(text.Read(image, new Rectangle(w / 10, h / 9, w * 8 / 10, h * 2 / 3), token));
        return IsWinText(result, mode);
    }

    internal static bool IsWinText(string normalized, GameMode mode)
    {
        if (normalized.Contains("challengecomplete") || normalized.Contains("challengewon")
            || normalized.Contains("挑战完成") || normalized.Contains("完成挑战") || normalized.Contains("挑战成功")
            || normalized.Contains("挑戰完成") || normalized.Contains("完成挑戰") || normalized.Contains("挑戰成功"))
            return true;
        if (mode == GameMode.Classic)
            return normalized.Contains("youwon") || normalized.Contains("puzzlecomplete")
                || normalized.Contains("你赢了") || normalized.Contains("你贏了") || normalized.Contains("牌局完成");
        if (normalized.Contains("挑战失败") || normalized.Contains("挑战未完成")
            || normalized.Contains("挑戰失敗") || normalized.Contains("挑戰未完成")
            || normalized.Contains("challengefailed") || normalized.Contains("challengenotcompleted"))
            return false;
        if (normalized.Contains("收集奖励") || normalized.Contains("收集獎勵") || normalized.Contains("collectreward"))
            return true;
        if (normalized.Contains("升级") && normalized.Contains("您达到了"))
            return true;
        return normalized.Contains("徽章")
            && (normalized.Contains("获得") || normalized.Contains("赢取")
                || normalized.Contains("铜奖") || normalized.Contains("银奖")
                || normalized.Contains("金奖") || normalized.Contains("钻石")
                || normalized.Contains("完美"));
    }

    private string ReadField(PixelImage image, double left, double right, int y, CancellationToken token, bool digitsOnly = false)
    {
        var region = FieldBounds(image, left, right, y);
        if (digitsOnly)
        {
            string direct = text.Read(image, region, token);
            if (ParseNumber(direct).HasValue) return direct;
        }
        string normalized = text.ReadNumeric(image, region, token);
        if (normalized.Length > 0) return normalized;
        if (digitsOnly && CounterDigits.Read(image, region) is { } digits)
            return digits.ToString(CultureInfo.InvariantCulture);
        return text.Read(image, region, token);
    }

    private string ReadScoreProgress(PixelImage image, int y, int stripY, int? expectedTarget, CancellationToken token)
    {
        var region = FieldBounds(image, .367, .489, y);
        if (expectedTarget is { } expTargetMid)
        {
            string fastDigits = CounterDigits.ReadRatio(image, region);
            var (fastV, fastT) = ReadProgress(fastDigits);
            if (fastV is >= 0 && fastV <= expTargetMid * 2
                && (fastT is null || fastT == expTargetMid)
                && ScoreMatchesFill(image, stripY, fastV.Value, expTargetMid))
                return $"{fastV.Value}/{expTargetMid}";

            // Mid-bar (4%..86%): the glowing bar edge often obscures OCR digits; skip 3x WinRT OCR
            // and let HudReader.Read estimate score directly from ReadScoreFill (<0.1ms).
            if (MeasureScoreFill(image, stripY) is >= 0.04 and < 0.86)
                return $"/{expTargetMid}";
        }

        string ocr = text.ReadNumeric(image, region, token, neutralInk: true);
        var (_, ocrTarget) = ReadProgress(ocr);
        ocrTarget ??= ParseTargetAfterSlash(ocr);
        if (ocrTarget >= 100 && (expectedTarget is null || ocrTarget == expectedTarget)) return ocr;

        int? ocrPartial = null;
        int ocrSlash = ocr.IndexOfAny(['/', '／']);
        if (ocrSlash >= 0) ocrPartial = ParseNumber(ocr[..ocrSlash]);
        if (expectedTarget is { } expTarget && ocrPartial is >= 0 && ocrPartial <= expTarget * 2
            && ScoreMatchesFill(image, stripY, ocrPartial.Value, expTarget))
            return $"{ocrPartial.Value}/{expTarget}";

        if (expectedTarget is null)
        {
            string digits = CounterDigits.ReadRatio(image, region);
            var (fastVal, fastTarget) = ReadProgress(digits);
            fastTarget ??= ParseTargetAfterSlash(digits);
            if (fastTarget >= 100 && (fastVal is null || ScoreMatchesFill(image, stripY, fastVal.Value, fastTarget.Value)))
                return digits;
        }

        string rawNum = text.ReadNumeric(image, region, token, neutralInk: false);
        var (rawVal, rawTarget) = ReadProgress(rawNum);
        rawTarget ??= ParseTargetAfterSlash(rawNum);
        int? resolvedTarget = expectedTarget ?? (rawTarget >= 100 ? rawTarget : null);
        if (resolvedTarget is { } tgt)
        {
            if (ocrPartial is >= 0 && ocrPartial <= tgt * 2 && ScoreMatchesFill(image, stripY, ocrPartial.Value, tgt))
                return $"{ocrPartial.Value}/{tgt}";
            if (rawVal is >= 0 && rawVal <= tgt * 2 && ScoreMatchesFill(image, stripY, rawVal.Value, tgt))
                return $"{rawVal.Value}/{tgt}";
        }
        if (rawTarget >= 100 && (expectedTarget is null || rawTarget == expectedTarget))
            return rawVal is >= 0 && ScoreMatchesFill(image, stripY, rawVal.Value, rawTarget.Value)
                ? $"{rawVal.Value}/{rawTarget.Value}"
                : $"/{rawTarget.Value}";

        string plain = text.Read(image, region, token);
        return plain.Length > 0 ? plain : ocr;
    }

    private static Rectangle FieldBounds(PixelImage image, double left, double right, int y)
    {
        int w = image.Width, halfHeight = w / 83;
        return Rectangle.FromLTRB((int)(w * left), y - halfHeight, (int)(w * right), y + halfHeight);
    }

    private static bool HasDailyScorePanel(PixelImage image, int y)
    {
        int count = 0;
        foreach (int x in new[] { 256, 280, 342, 581, 718, 741 })
        {
            Rgb p = image[image.Width * x / 1000, y];
            if (p.Red >= 155 && p.Green >= 90 && p.Red - p.Blue >= 48) count++;
        }
        return count >= 3;
    }

    private static double? MeasureScoreFill(PixelImage image, int center)
    {
        int w = image.Width, left = w * 365 / 1000, right = w * 489 / 1000;
        int end = left;
        for (int x = left; x < right; x++)
        {
            int red = 0;
            for (int row = -2; row <= 2; row++)
            {
                Rgb pixel = image[x, center + row * w / 260];
                if (pixel.Red > 155 && pixel.Red - pixel.Green > 65 && pixel.Red - pixel.Blue > 72) red++;
            }
            if (red >= 3) end = x;
        }
        if (end - left <= w / 220) return null;
        return (end - left) / (double)(right - left);
    }

    private static int? ReadScoreFill(PixelImage image, int center, int target)
        => target > 0 && MeasureScoreFill(image, center) is { } fill
            ? Math.Clamp((int)Math.Round(target * fill), 1, target - 1)
            : null;

    private static bool ScoreMatchesFill(PixelImage image, int center, int points, int target)
        => MeasureScoreFill(image, center) is not { } fill
            || Math.Abs(Math.Min(points / (double)target, 1) - fill) <= .045;

    private static int? ReadProgressFill(PixelImage image, int center, int target)
    {
        int w = image.Width, left = w * 423 / 1000, right = w * 577 / 1000;
        int last = left;
        for (int x = left; x < right; x++)
        {
            int red = 0;
            for (int dy = -w / 185; dy <= w / 185; dy += Math.Max(1, w / 450))
            {
                Rgb p = image[x, center + dy];
                if (p.Red > 155 && p.Red - p.Green > 48 && p.Green - p.Blue > 13) red++;
            }
            if (red >= 3) last = x;
        }
        if (last - left < w / 125) return null;
        return Math.Clamp((int)Math.Round(target * (last - left) / (double)(right - left)), 1, target - 1);
    }

    private static int ToolbarTop(PixelImage image)
    {
        int w = image.Width;
        int strongest = 0, top = 0;
        for (int y = 4; y <= w / 26; y++)
        {
            int difference = 0;
            for (int i = 2; i <= 8; i++)
                difference += image[w * i / 10, y - 3].Difference(image[w * i / 10, y + 1]);
            if (difference > strongest)
            {
                strongest = difference;
                top = y;
            }
        }
        return strongest > 420 ? top : 0;
    }

    private static int ContentBottom(PixelImage image)
    {
        for (int y = image.Height - 1; y > image.Height * .76; y--)
        {
            if (image[image.Width / 30, y].Lightness > 17 || image[image.Width * 29 / 30, y].Lightness > 17)
                return image.Height - y > image.Width / 28 ? y + 1 : image.Height;
        }
        return image.Height;
    }

    internal static GameMode InferDaily(string value)
    {
        string label = Normalize(value);
        if (label.Contains("lightning") || label.Contains("闪电")) return GameMode.LightningTiles;
        if (label.Contains("golden") || label.Contains("金色") || label.Contains("金牌")) return GameMode.GoldenTiles;
        if (label.Contains("cleartheboard") || label.Contains("clearall") || label.Contains("matchall") || label.Contains("清除所有") || label.Contains("桌面上所有的牌") || label.Contains("匹配所有"))
            return GameMode.DailyClassic;
        if (label.Contains("points") || label.Contains("分数") || label.Contains("分之前") || label.Contains("获得") && label.Contains("分"))
            return GameMode.ScoreAttack;
        if (label.Contains("pairs") || label.Contains("matches") || label.Contains("匹配")) return GameMode.MatchAttack;
        return GameMode.Auto;
    }

    private static GameMode DailyBanner(PixelImage image, int y)
    {
        int w = image.Width;
        var a = image[w * 8 / 10, y];
        var b = image[w * 9 / 10, y];
        if (a.Difference(b) > 10) return GameMode.Auto;
        return ClassifyBannerColor(a);
    }

    internal static GameMode ClassifyBannerColor(Rgb a)
    {
        int r = a.Red, g = a.Green, blue = a.Blue;
        if (r > 130 && r - g > 40 && g - blue > 33) return GameMode.GoldenTiles;
        if (blue > 115 && blue - g > 36 && r - g > 20) return GameMode.LightningTiles;
        if (r > 106 && r - g > 45 && Math.Abs(g - blue) < 35) return GameMode.ScoreAttack;
        if (g > 103 && g - r > 26 && g - blue > 36) return GameMode.MatchAttack;
        if (blue > 100 && g - r > 32 && Math.Abs(g - blue) < 28) return GameMode.DailyClassic;
        return GameMode.Auto;
    }

    internal static (int? Value, int? Target) ApplyMatchGoal(string objective, int? value, int? target)
    {
        Match goal = MatchGoal().Match(Normalize(objective));
        if (goal.Success && ParseNumber(goal.Groups[1].Value) is > 0 and var goalMatches)
        {
            if (target != goalMatches) value = null;
            target = goalMatches;
        }
        return (value, target);
    }

    internal static (int? Value, int? Target) ReadProgress(string text)
    {
        Match progress = Ratio().Match(text);
        return progress.Success ? (ParseNumber(progress.Groups[1].Value), ParseNumber(progress.Groups[2].Value))
            : (null, null);
    }

    private static string Normalize(string value) => string.Concat(value.ToLowerInvariant().Where(char.IsLetterOrDigit));

    private static TextWord? Find(IEnumerable<TextWord> words, params string[] names)
        => words.FirstOrDefault(w => names.Contains(Normalize(w.Text)));

    internal static int? NumberAfter(TextWord[] words, TextWord label, int limit, int minimumHeight = 0)
    {
        var row = words.Where(w => w.Bounds.X >= label.Bounds.Right && w.Bounds.X <= label.Bounds.Right + limit
                && Math.Abs(w.Bounds.Y - label.Bounds.Y) <= label.Bounds.Height / 3
                && w.Bounds.Height >= minimumHeight / 2)
            .OrderBy(w => w.Bounds.X);
        var digits = new System.Text.StringBuilder();
        int previousRight = 0;
        foreach (var word in row)
        {
            if (!ParseNumber(word.Text).HasValue)
            {
                if (digits.Length > 0) break;
                continue;
            }
            if (digits.Length > 0 && word.Bounds.Left - previousRight > label.Bounds.Height / 3) break;
            digits.Append(word.Text);
            previousRight = word.Bounds.Right;
        }
        return ParseNumber(digits.ToString());
    }

    private static string CleanScoreGoalText(string objective)
        => objective.Replace(",", "").Replace("，", "").Replace(".", "").Replace(" ", "");

    private static int? ParseScoreGoal(string objective)
    {
        Match goal = ScoreGoal().Match(Normalize(CleanScoreGoalText(objective)).Replace('乙', '2'));
        return goal.Success ? ParseNumber(goal.Groups[1].Value) : null;
    }

    private static int? ParseTargetAfterSlash(string text)
    {
        int slash = text.IndexOfAny(['/', '／']);
        if (slash < 0 || slash + 1 >= text.Length) return null;
        Match m = GroupedNumber().Match(text[(slash + 1)..]);
        return m.Success ? ParseNumber(m.Value) : null;
    }

    private static int? ParseNumber(string input)
    {
        string normalized = input.Trim().Replace(",", "").Replace("，", "").Replace("٬", "").Replace(".", "").Replace(" ", "").Replace('O', '0').Replace('o', '0');
        return int.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;
    }

    [GeneratedRegex(@"([0-9]+)(?:分|点|points)")]
    private static partial Regex ScoreGoal();

    [GeneratedRegex(@"([0-9]+)(?:.{0,2}匹配|对|matches|pairs)")]
    private static partial Regex MatchGoal();

    [GeneratedRegex(@"([0-9]+(?:(?:[,，.]\s*|\s)[0-9]{3})*)\s*[/／]\s*([0-9]+(?:(?:[,，.]\s*|\s)[0-9]{3})*)")]
    private static partial Regex Ratio();

    [GeneratedRegex(@"[0-9]+(?:(?:[,，.]\s*|\s)[0-9]{3})*")]
    private static partial Regex GroupedNumber();
}
