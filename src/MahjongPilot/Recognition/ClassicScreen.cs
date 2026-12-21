using System.Drawing;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal static class ClassicScreen
{
    internal static readonly string[] ExpertLayouts =
    ["战士", "流动", "半球", "楔子", "龙", "复杂", "鳄鱼", "荆棘", "小孔",
        "金字塔", "幻觉", "波浪", "痛苦", "球体", "旗帜", "飘浮", "连接", "浅碟"];

    public static bool IsSelection(GameScreen screen) => Has(screen, screen.Area(.11, .03, .45, .12),
        "选择牌局", "選擇牌局", "selectpuzzle", "choosepuzzle");

    public static Rectangle? ExpertTab(GameScreen screen)
        => IsSelection(screen) && Has(screen, screen.Area(.68, .115, .95, .205), "专家", "專家", "expert")
            ? screen.Area(.745, .147, .91, .19) : null;

    public static bool ExpertSelected(GameScreen screen)
    {
        if (ExpertTab(screen) is null) return false;
        Rgb background = Sample(screen.Image, .068, .851);
        return background.Blue > background.Green + 35 && background.Red > background.Green + 35;
    }

    public static Rectangle? ExpertLayout(GameScreen screen, int index)
    {
        if (!ExpertSelected(screen)) return null;
        double x = .1134 + .1547 * (index % 6);
        // The cards are square. The gap and card sizes scale with window width.
        double y = .222 + screen.Image.Width / (double)screen.Image.Height * (.067 + .155 * (index / 6));
        return screen.Area(x - .03, y - .024, x + .03, y + .024);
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
