using System.Drawing;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal static class ClassicScreen
{
    public static bool IsSelection(GameScreen screen) => Has(screen, screen.Area(.11, .02, .45, .12),
        "选择牌局", "選擇牌局", "selectpuzzle", "choosepuzzle")
        || Find(screen, screen.Area(.11, .02, .45, .12), "Select Puzzle", "Choose Puzzle") is not null;

    public static Rectangle? DifficultyTab(GameScreen screen, ClassicDifficulty difficulty)
    {
        if (!IsSelection(screen)) return null;
        double x = .16 + .222 * (int)difficulty;
        string[] labels = difficulty switch
        {
            ClassicDifficulty.Easy => ["简单", "簡單", "Easy"],
            ClassicDifficulty.Medium => ["中等", "Medium"],
            ClassicDifficulty.Hard => ["困难", "困難", "Hard"],
            _ => ["专家", "專家", "Expert"]
        };
        var area = screen.Area(x - .13, .09, x + .12, .20);
        return Has(screen, area, labels) || Find(screen, area, labels) is not null
            ? screen.Area(x - .04, .14, x + .04, .17) : null;
    }

    public static bool Selected(GameScreen screen, ClassicDifficulty difficulty)
    {
        if (!IsSelection(screen)) return false;
        // The narrow gutter beside the cards keeps the active tab's color while scrolling.
        var (r, g, b) = Sample(screen.Image, .036, .5);
        return difficulty switch
        {
            ClassicDifficulty.Easy => g > r + 25 && g > b + 50,
            ClassicDifficulty.Medium => r >= g && r < g + 48 && g > b + 55,
            ClassicDifficulty.Hard => r > g + 50 && r > b + 50,
            ClassicDifficulty.Expert => b > g + 35 && r > g + 35,
            _ => false
        };
    }

    // Switching tabs preserves the scroll offset. Infer the first row's center
    // from recognized captions instead of assuming the grid starts at the top.
    public static (Rectangle? Card, int Scroll) LocateLayout(GameScreen screen, ClassicLayout layout)
    {
        if (!Selected(screen, layout.Difficulty)) return default;
        int width = screen.Image.Width, height = screen.Image.Height;
        var page = ClassicLayout.For(layout.Difficulty);
        const double pitch = .1547;
        var origins = new List<double>();
        foreach (var (caption, bottom) in CaptionRows(screen))
        {
            foreach (var item in page)
            {
                string name = item.Name.Replace(" ", "");
                // 螺旋 is shared by two rows. "Angles" is also part of "Triangles".
                if ((name.Length > 1 && name != "螺旋" && caption.Contains(name, StringComparison.Ordinal))
                    || (item.Key != "angles" && caption.Contains(item.Key.Replace("_", ""), StringComparison.OrdinalIgnoreCase)))
                    origins.Add(bottom - width * (.071 + pitch * item.Row));
            }
        }
        if (origins.Count < 2 || origins.Max() - origins.Min() > width * .02) return default;
        double y = (origins.Average() + width * pitch * layout.Row) / height;
        if (y < .25) return (null, 3);
        if (y > .91) return (null, -3);
        double x = .1134 + pitch * layout.Column;
        var card = screen.Area(x - .03, y - .024, x + .03, y + .024);
        // Reject empty cells in a partial last row or an incomplete download.
        Rgb background = Sample(screen.Image, .036, y);
        for (int px = card.Left; px < card.Right; px += 3)
            if (screen.Image[px, GameScreen.Center(card).Y].Difference(background) > 35)
                return (card, 0);
        return default;
    }

    private static IEnumerable<(string Caption, int Bottom)> CaptionRows(GameScreen screen)
    {
        // A horizontal strip of solid background follows each row of square cards.
        // Reading only the captions avoids treating the tile previews as text.
        var image = screen.Image;
        int width = image.Width, gap = 0;
        for (int y = image.Height / 4; y < image.Height * .98; y++)
        {
            Rgb gutter = image[(int)(.036 * width), y];
            int differences = 0;
            for (int x = (int)(width * .053); x < width * .944; x += Math.Max(1, width / 300))
                if (image[x, y].Difference(gutter) > 25 && ++differences > 4) break;
            if (differences > 4)
            {
                gap = 0;
                continue;
            }
            if (++gap != Math.Max(2, width / 120)) continue;
            int bottom = y - gap + 1;
            var strip = new Rectangle((int)(width * .046), bottom - (int)(width * .030),
                (int)(width * .91), (int)(width * .027));
            string caption = screen.Reader is { } reader
                ? reader.ReadScaledText(image, strip, screen.Token, scale: width <= 2000 ? 2 : 1)
                : string.Concat(screen.TextLines.SelectMany(line => line)
                    .Where(word => strip.Contains(GameScreen.Center(word.Bounds))).Select(word => word.Text));
            yield return (caption, bottom);
        }
    }

    public static Rectangle? Menu(GameScreen screen) => Find(screen, screen.Area(0, 0, .09, .13), "菜单", "選單", "menu");
    public static Rectangle? ClassicEntry(GameScreen screen) => Find(screen, screen.Area(0, .10, .95, .87), "经典牌局", "經典牌局", "classic");
    public static Rectangle? Restart(GameScreen screen)
    {
        Rectangle row = screen.Area(.041, .169, .19, .223);
        if (Find(screen, row, "重开牌局", "重開牌局", "restart", "newgame") is { } label) return label;
        // Busy boards can make full-window OCR drop the sidebar. Its solid black panel and plus glyph identify the restart row.
        Rgb panel = Sample(screen.Image, .22, .18);
        Rgb edge = Sample(screen.Image, .28, .20);
        Rgb plus = Sample(screen.Image, .024, .194);
        if (panel.Lightness < 12 && edge.Lightness < 12 && plus.Lightness > 220) return row;
        return null;
    }

    public static bool HasFreshClock(GameScreen screen)
    {
        Rectangle clock = screen.Area(.48, .03, .633, .104);
        string text = string.Concat(screen.TextLines.SelectMany(line => line)
            .Where(word => clock.Contains(GameScreen.Center(word.Bounds))).Select(word => word.Text));
        if (HasZeroTime(text)) return true;
        if (screen.Reader is { } reader && HasZeroTime(reader.Read(screen.Image, clock, screen.Token))) return true;
        return CounterDigits.Read(screen.Image, screen.Area(.547, .047, .616, .094)) == 0
            && CounterDigits.Read(screen.Image, screen.Area(.724, .047, .86, .094)) == 0;

        static bool HasZeroTime(string value)
        {
            string digits = string.Concat(GameScreen.Clean(value).Replace('O', '0').Where(char.IsDigit));
            return digits is "000" or "0000";
        }
    }

    public static Rectangle? LevelUp(GameScreen screen)
    {
        if (!Has(screen, screen.Area(.34, .175, .66, .34), "升级", "升級", "levelup")) return null;
        Rectangle ok = screen.Area(.42, .72, .575, .81);
        return Find(screen, ok, "确定", "確定", "ok") ?? (IsOrange(Sample(screen.Image, .46, .76)) ? ok : null);
    }

    public static Rectangle? ResultExit(GameScreen screen)
    {
        Rectangle footer = screen.Area(.09, .66, .69, .84);
        return Find(screen, footer, "选择牌局", "選擇牌局", "selectpuzzle", "choosepuzzle")
            ?? (Has(screen, footer, "任意位置跳过", "任意位置跳過", "clickanywhere", "tapanywhere")
                ? screen.Area(.33, .72, .42, .78) : null);
    }

    public static bool IsSecondChance(GameScreen screen)
        => Has(screen, screen.Area(.16, .38, .70, .55), "第二次机会", "第二次機會", "观看视频短片", "觀看影片", "secondchance");

    public static bool LooksLikeShuffleDialog(PixelImage image)
    {
        Rgb right = Sample(image, .60, .575);
        return IsOrange(Sample(image, .37, .575)) && right.Green > right.Red + 30 && right.Blue > right.Red + 20;
    }

    public static Rectangle? ShuffleConfirm(GameScreen screen)
    {
        if (IsSecondChance(screen) || !Has(screen, screen.Area(.16, .39, .67, .52),
                "重新洗牌", "洗牌机会", "洗牌機會", "reshuffle")) return null;
        return DialogButton(screen, accept: true);
    }

    public static Rectangle? DialogButton(GameScreen screen, bool accept)
    {
        Rectangle area = accept ? screen.Area(.27, .53, .53, .615) : screen.Area(.55, .53, .81, .615);
        if (accept)
            return Find(screen, area, "是", "yes") ?? (IsOrange(Sample(screen.Image, .37, .575)) ? area : null);
        Rgb fill = Sample(screen.Image, .60, .575);
        return Find(screen, area, "不谢谢", "不謝謝", "否", "nothanks", "no")
            ?? (fill.Green > fill.Red + 30 && fill.Blue > fill.Red + 20 ? area : null);
    }

    public static Point ShuffleButton(Rectangle board) => new(board.Left + board.Width * 56 / 1000, board.Bottom - board.Width * 71 / 1000);

    public static int? ShuffleStock(PixelImage image, Rectangle board)
        => CounterDigits.Read(image, new Rectangle(board.Left + board.Width * 111 / 1000,
            board.Bottom - board.Width * 64 / 1000, board.Width * 29 / 1000, board.Width * 32 / 1000));

    private static bool Has(GameScreen screen, Rectangle area, params string[] labels) => labels.Any(label => screen.Contains(label, area));

    private static Rectangle? Find(GameScreen screen, Rectangle area, params string[] labels)
    {
        foreach (string label in labels)
            if (screen.Locate(label, area) is { } found) return found;
        return null;
    }

    private static Rgb Sample(PixelImage image, double x, double y) => image[(int)(image.Width * x), (int)(image.Height * y)];
    private static bool IsOrange(Rgb color) => color.Red > 175 && color.Red - color.Blue > 110;
}
