using System.Drawing;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal sealed class GameScreen(PixelImage image, TextWord[][] lines, GameTextReader? reader = null, CancellationToken token = default)
{
    private TextWord[][]? readingLines;

    public PixelImage Image { get; } = image;
    internal GameTextReader? Reader { get; } = reader;
    internal CancellationToken Token { get; } = token;

    // Full-screen OCR often emits one Chinese character per word, sometimes on separate lines.
    internal IReadOnlyList<TextWord[]> TextLines => readingLines ??= Regroup(lines);

    public string? BlockingPrompt => new[] { "显示可用手牌", "没有更多的匹配", "离开挑战" }
        .FirstOrDefault(label => Locate(label, Area(0.08, 0.08, 0.92, 0.86)) is not null);

    public static GameScreen Read(GameTextReader reader, PixelImage image, CancellationToken token)
        => new(image, reader.ReadWords(image, new Rectangle(0, 0, image.Width, image.Height), token), reader, token);

    public bool HasDailyHeader() => Locate("每日挑战", Area(0.04, 0, 0.62, 0.16)) is not null;

    public Rectangle? DailyEntry()
    {
        if (BlockingPrompt is not null || HasDailyHeader() || HasLeavePrompt()) return null;
        return Locate("每日挑战", Area(0, 0.14, 0.96, 0.9));
    }

    public Rectangle? Back() => Locate("返回", Area(0, 0, 0.22, 0.16)) is { } label
        ? new Rectangle(label.X, Math.Max(0, label.Y - label.Height), label.Width, label.Height * 2)
        : null;

    public Rectangle? RetryChallenge()
    {
        Rectangle heading = Area(.08, .13, .72, .35);
        Rectangle buttons = Area(.10, .68, .38, .80);
        bool failed = Contains("挑战未完成", heading) || Contains("挑戰未完成", heading)
            || Contains("挑战失败", heading) || Contains("挑戰失敗", heading)
            || Contains("ChallengeFailed", heading) || Contains("ChallengeNotCompleted", heading);
        if (!failed) return null;
        if ((Locate("再试一次", buttons) ?? Locate("再試一次", buttons) ?? Locate("Try Again", buttons)) is { } retry)
            return retry;

        Rgb retryFill = Image[Image.Width * 15 / 100, Image.Height * 75 / 100];
        Rgb homeFill = Image[Image.Width * 43 / 100, Image.Height * 75 / 100];
        return retryFill.Red > 170 && retryFill.Red - retryFill.Blue > 105
            && homeFill.Green > homeFill.Red + 35 && homeFill.Blue > homeFill.Red + 30 ? buttons : null;
    }

    public Rectangle? ResultDismiss()
    {
        Rectangle levelHeading = Area(0.28, 0.16, 0.72, 0.38);
        if (Contains("升级", levelHeading) && Contains("您达到了", levelHeading))
        {
            Rectangle levelButton = Area(0.39, 0.67, 0.61, 0.82);
            return Locate("确定", levelButton);
        }

        // Exclude the right-hand ad panel ("想要关闭广告？") by bounding to the modal dialog region.
        Rectangle area = Area(0.04, 0.10, 0.72, 0.86);
        bool hasHeading = Locate("挑战完成", area) is not null
            || Locate("完成挑战", area) is not null
            || Locate("挑战成功", area) is not null
            || Locate("挑战失败", area) is not null
            || Locate("你赢了", area) is not null
            || Locate("你贏了", area) is not null
            || Locate("获得徽章", area) is not null
            || Locate("月度徽章", area) is not null
            || AwardedBadge(area)
            || Contains("挑战成功", area)
            || Contains("挑战完成", area)
            || Contains("挑战未完成", area)
            || Contains("挑战失败", area)
            || Contains("时间已耗尽", area);
        if (!hasHeading) return null;
        foreach (string label in new[] { "收集奖励", "主页", "返回每日挑战", "继续", "确定", "下一关", "好的", "关闭", "跳过", "完成" })
        {
            if (Locate(label, area) is { } button) return button;
        }
        if (Contains("任意位置跳过", area) || Contains("跳过", area))
            return Area(0.28, 0.70, 0.48, 0.78);
        return null;
    }

    // 「已获得银奖徽章」puts the tier between 获得 and 徽章, so an exact 获得徽章 span misses it.
    // 铜奖、金奖、钻石 and 完美 use the same sentence.
    private bool AwardedBadge(Rectangle area)
    {
        foreach (TextWord[] line in TextLines)
        {
            string text = string.Concat(line.Where(word => area.Contains(Center(word.Bounds))).Select(word => Clean(word.Text)));
            if (!text.Contains("徽章", StringComparison.Ordinal)) continue;
            if (text.Contains("获得", StringComparison.Ordinal) || text.Contains("赢取", StringComparison.Ordinal)
                || text.Contains("铜奖", StringComparison.Ordinal) || text.Contains("银奖", StringComparison.Ordinal)
                || text.Contains("金奖", StringComparison.Ordinal) || text.Contains("钻石", StringComparison.Ordinal)
                || text.Contains("完美", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public bool IsWinResult()
    {
        if (RetryChallenge() is not null || ResultDismiss() is null) return false;
        Rectangle area = Area(0.04, 0.10, 0.72, 0.86);
        return !Contains("挑战失败", area) && !Contains("挑战未完成", area)
            && !Contains("挑戰失敗", area) && !Contains("挑戰未完成", area)
            && !Contains("时间已耗尽", area) && !Contains("時間已耗盡", area);
    }

    public bool HasEarnedChallengeReward()
    {
        Rectangle area = Area(0.12, 0.25, 0.88, 0.72);
        if (ContainsEarnedText(area)) return true;
        if (Reader is { } reader && (Contains("奖励", area) || Contains("难度", area) || StartButton(Image) is not null))
        {
            string scaled = Clean(reader.ReadScaledText(Image, Area(0.20, 0.34, 0.80, 0.62), Token, scale: 2));
            return ContainsEarnedSubstring(scaled);
        }
        return false;

        bool ContainsEarnedText(Rectangle box)
            => Contains("已经挣得", box) || Contains("已經掙得", box)
                || Contains("已挣得", box) || Contains("已掙得", box)
                || TextLines.SelectMany(line => line)
                    .Where(word => box.Contains(Center(word.Bounds)))
                    .Any(word => ContainsEarnedSubstring(Clean(word.Text)))
                || TextLines.Any(line => ContainsEarnedSubstring(string.Concat(
                    line.Where(word => box.Contains(Center(word.Bounds))).Select(word => Clean(word.Text)))));

        static bool ContainsEarnedSubstring(string value)
            => value.Contains("已经挣得", StringComparison.Ordinal)
                || value.Contains("已經掙得", StringComparison.Ordinal)
                || value.Contains("已挣得", StringComparison.Ordinal)
                || value.Contains("已掙得", StringComparison.Ordinal)
                || value.Contains("alreadyearned", StringComparison.OrdinalIgnoreCase);
    }

    public Rectangle? StartChallenge()
    {
        if (HasLeavePrompt() || BlockingPrompt == "没有更多的匹配") return null;
        Rectangle area = Area(0.12, 0.25, 0.88, 0.80);
        if (Locate("开始游戏", area) is { } exact) return exact;
        Rectangle leftButton = Area(0.18, 0.45, 0.56, 0.72);
        if (Locate("开始", leftButton) is { } startWord) return startWord;
        foreach (TextWord[] line in TextLines)
        {
            var words = line.Where(word => leftButton.Contains(Center(word.Bounds))).ToArray();
            if (words.Length == 0) continue;
            string joined = string.Concat(words.Select(word => Clean(word.Text)));
            if (joined.StartsWith("开始", StringComparison.Ordinal))
                return words.Select(word => word.Bounds).Aggregate(Rectangle.Union);
        }
        if (Contains("正在加载", area) || Contains("正在加載", area))
            return StartButton(Image);
        if (Contains("难度", area) || Contains("奖励", area))
            return StartButton(Image) ?? FallbackStartChallenge() ?? leftButton;
        return FallbackStartChallenge();
    }

    // The intro card uses an orange 开始游戏 button beside a teal 取消 button. Full-screen OCR
    // often drops that modal, so the button row itself is enough to find it.
    internal static Rectangle? StartButton(PixelImage image)
    {
        int w = image.Width, h = image.Height;
        for (int ratio = 48; ratio <= 74; ratio += 3)
        {
            int y = h * ratio / 100;
            if ((uint)y >= (uint)h) continue;
            // A single summer tile and the blue board can match both center pixels.
            // Require broad fills on the same row, allowing gaps for the white labels.
            int warm = 0, teal = 0;
            for (int offset = -8; offset <= 8; offset += 2)
            {
                Rgb start = image[w * (37 + offset) / 100, y];
                Rgb cancel = image[w * (63 + offset) / 100, y];
                if (start.Red > 175 && start.Green > 100 && start.Blue < 90 && start.Red - start.Blue > 100) warm++;
                if (cancel.Green > 90 && cancel.Blue > 80 && cancel.Red < 90 && cancel.Green - cancel.Red > 25) teal++;
            }
            if (warm < 5 || teal < 5) continue;
            int top = h * Math.Max(0, ratio - 4) / 100;
            int bottom = Math.Min(h - 1, h * (ratio + 5) / 100);
            return Rectangle.FromLTRB(w * 26 / 100, top, w * 49 / 100, bottom);
        }
        return null;
    }

    private Rectangle? FallbackStartChallenge()
    {
        if (StartButton(Image) is not { } leftButton || Reader is not { } reader) return null;
        string scaled = Clean(reader.ReadScaledText(Image, leftButton, Token, scale: 2));
        if (scaled.Contains("开始", StringComparison.Ordinal) || scaled.Contains("难度", StringComparison.Ordinal))
            return leftButton;
        Rectangle card = Area(0.2, 0.2, 0.8, 0.58);
        string cardText = Clean(reader.ReadScaledText(Image, card, Token, scale: 2));
        return cardText.Contains("难度", StringComparison.Ordinal) || cardText.Contains("奖励", StringComparison.Ordinal)
            || cardText.Contains("开始", StringComparison.Ordinal) ? leftButton : null;
    }

    public Rectangle? CancelStartChallenge()
    {
        if (Locate("取消", Area(0.45, 0.45, 0.85, 0.78)) is { } cancel) return cancel;
        if (StartButton(Image) is { } start)
            return new Rectangle(Image.Width * 52 / 100, start.Top, Image.Width * 24 / 100, start.Height);
        return null;
    }

    public GameMode StartChallengeMode()
    {
        if (StartChallenge() is null && StartButton(Image) is null) return GameMode.Auto;
        Rectangle ribbon = Area(0.10, 0.22, 0.85, 0.36);
        string joined = string.Concat(TextLines
            .SelectMany(line => line)
            .Where(word => ribbon.Contains(Center(word.Bounds)))
            .Select(word => Clean(word.Text)));
        GameMode fromText = InferStartModeText(joined);
        if (fromText != GameMode.Auto) return fromText;

        if (Reader is { } reader)
        {
            string scaled = Clean(reader.ReadScaledText(Image, ribbon, Token, scale: 2));
            GameMode fromScaled = InferStartModeText(scaled);
            if (fromScaled != GameMode.Auto) return fromScaled;
        }

        int y = Image.Height * 275 / 1000;
        if ((uint)y < (uint)Image.Height)
        {
            GameMode left = HudReader.ClassifyBannerColor(Image[Image.Width * 15 / 100, y]);
            GameMode right = HudReader.ClassifyBannerColor(Image[Image.Width * 85 / 100, y]);
            if (left != GameMode.Auto && left == right) return left;
            if (left != GameMode.Auto) return left;
            if (right != GameMode.Auto) return right;
        }
        return GameMode.Auto;
    }

    private static GameMode InferStartModeText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return GameMode.Auto;
        if (text.Contains("经典", StringComparison.Ordinal) || text.Contains("經典", StringComparison.Ordinal))
            return GameMode.DailyClassic;
        if (text.Contains("闪电", StringComparison.Ordinal) || text.Contains("閃電", StringComparison.Ordinal))
            return GameMode.LightningTiles;
        if (text.Contains("分数", StringComparison.Ordinal) || text.Contains("分數", StringComparison.Ordinal))
            return GameMode.ScoreAttack;
        if (text.Contains("金色", StringComparison.Ordinal))
            return GameMode.GoldenTiles;
        if (text.Contains("匹配攻击", StringComparison.Ordinal) || text.Contains("配对攻击", StringComparison.Ordinal))
            return GameMode.MatchAttack;
        return HudReader.InferDaily(text);
    }

    public Rectangle? ContinueGame() => Locate("继续游戏", Area(0.12, 0.28, 0.7, 0.78));

    public Rectangle? EndGame() => Locate("结束游戏", Area(0.40, 0.45, 0.90, 0.85));

    // 「继续游戏」on the no-matches card undoes the last pair. Leave through 「结束游戏」.
    public Rectangle? LeaveDeadEnd()
    {
        if (HasLeavePrompt() || Locate("取消", Area(0.45, 0.45, 0.85, 0.80)) is not null) return null;
        if (BlockingPrompt != "没有更多的匹配" && !HudReader.LooksLikeDeadEndCard(Image)) return null;
        return EndGame() ?? Area(0.52, 0.58, 0.74, 0.68);
    }

    public bool HasLeavePrompt()
    {
        if (BlockingPrompt == "离开挑战" || Contains("离开挑战", Area(0.15, 0.25, 0.85, 0.55))) return true;
        Rectangle notice = Area(0.22, 0.33, 0.82, 0.54);
        if (Contains("放弃当前", notice) || Contains("放弃目前", notice) || Contains("确定要这样做", notice)) return true;
        if (Reader is { } reader)
        {
            Rgb fill = Image[Image.Width * 34 / 100, Image.Height * 63 / 100];
            Rgb cancel = Image[Image.Width * 62 / 100, Image.Height * 63 / 100];
            if (fill.Red > 165 && fill.Red - fill.Blue > 90 && cancel.Green - cancel.Red > 20)
            {
                string scaled = Clean(reader.ReadScaledText(Image, notice, Token, scale: 2));
                if (scaled.Contains("放弃", StringComparison.Ordinal)
                    || scaled.Contains("确定要", StringComparison.Ordinal)
                    || scaled.Contains("离开", StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public Rectangle? ConfirmLeave()
    {
        Rectangle area = Area(0.12, 0.28, 0.88, 0.82);
        if (HasLeavePrompt())
        {
            Rectangle leftButton = Area(0.26, 0.56, 0.53, 0.70);
            if (Locate("确定", leftButton) is { } confirm) return confirm;
            if (Locate("确定", area) is { } areaConfirm) return areaConfirm;
            Rgb fill = Image[Image.Width * 34 / 100, Image.Height * 63 / 100];
            Rgb cancel = Image[Image.Width * 62 / 100, Image.Height * 63 / 100];
            if (fill.Red > 165 && fill.Red - fill.Blue > 90 && cancel.Green - cancel.Red > 27)
                return leftButton;
        }
        if (Locate("取消", area) is not null || Contains("取消", area))
            return Locate("确定", area);
        if (Locate("否", area) is not null)
            return Locate("是", area);
        return null;
    }

    public Rectangle Area(double left, double top, double right, double bottom)
        => Rectangle.FromLTRB((int)(Image.Width * left), (int)(Image.Height * top),
            (int)(Image.Width * right), (int)(Image.Height * bottom));

    public Rectangle? Locate(string label, Rectangle area)
    {
        using var matches = Matches(label, area).GetEnumerator();
        if (!matches.MoveNext()) return null;
        Rectangle first = matches.Current;
        return matches.MoveNext() ? null : first;
    }

    public IEnumerable<Rectangle> Matches(string label, Rectangle area)
    {
        string[] wanted = label.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (TextWord[] line in TextLines)
        {
            for (int start = 0; start + wanted.Length <= line.Length; start++)
            {
                if (TrySpan(line, start, wanted.Length, area, wanted, out Rectangle box))
                    yield return box;
            }

            if (wanted.Length != 1) continue;
            int maxJoin = Math.Min(8, wanted[0].Length);
            for (int start = 0; start < line.Length; start++)
            {
                for (int length = 2; length <= maxJoin && start + length <= line.Length; length++)
                {
                    if (TrySpan(line, start, length, area, wanted, out Rectangle box))
                        yield return box;
                }
            }
        }
    }

    public bool Contains(string label, Rectangle area)
    {
        foreach (TextWord[] line in TextLines)
        {
            TextWord[] inside = line.Where(word => area.Contains(Center(word.Bounds))).ToArray();
            if (inside.Any(word => Clean(word.Text).Contains(label, StringComparison.Ordinal))) return true;
            if (string.Concat(inside.Select(word => Clean(word.Text))).Contains(label, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    public static Point Center(Rectangle box) => new(box.X + box.Width / 2, box.Y + box.Height / 2);

    private static TextWord[][] Regroup(TextWord[][] source)
    {
        var words = source.SelectMany(line => line).OrderBy(word => word.Bounds.Top).ThenBy(word => word.Bounds.Left).ToArray();
        var rows = new List<List<TextWord>>();
        foreach (TextWord word in words)
        {
            List<TextWord>? row = rows.Count > 0 && Close(rows[^1], word) ? rows[^1] : null;
            if (row is null) rows.Add([word]);
            else row.Add(word);
        }
        return rows.Select(row => row.OrderBy(item => item.Bounds.Left).ToArray()).ToArray();

        static bool Close(List<TextWord> row, TextWord word)
        {
            int height = Math.Max(word.Bounds.Height, row.Max(item => item.Bounds.Height));
            return Math.Abs(Center(word.Bounds).Y - Center(row[0].Bounds).Y) <= height / 2;
        }
    }

    public static string Clean(string text)
    {
        text = text.Trim().Trim('\u200e', '\u200f', '\u202a', '\u202c', '\u202d', '!', '！', '?', ':', '.', ',', '，', '。', '、');
        if (!text.Any(character => character is >= '０' and <= '９')) return text;
        return string.Create(text.Length, text, static (buffer, source) =>
        {
            for (int index = 0; index < source.Length; index++)
                buffer[index] = source[index] is >= '０' and <= '９' ? (char)('0' + source[index] - '０') : source[index];
        });
    }

    private static bool TrySpan(TextWord[] line, int start, int length, Rectangle area, string[] wanted, out Rectangle box)
    {
        box = line[start].Bounds;
        var words = new string[length];
        for (int offset = 0; offset < length; offset++)
        {
            TextWord word = line[start + offset];
            if (!area.Contains(Center(word.Bounds))) return false;
            words[offset] = Clean(word.Text);
            box = Rectangle.Union(box, word.Bounds);
        }

        if (words.Any(string.IsNullOrWhiteSpace)) return false;
        if (wanted.Length == 1)
            return string.Concat(words).Equals(wanted[0], StringComparison.OrdinalIgnoreCase);
        return length == wanted.Length && words.Zip(wanted).All(pair =>
            pair.First.Equals(pair.Second, StringComparison.OrdinalIgnoreCase));
    }
}
