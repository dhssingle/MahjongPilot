using System.Drawing;
using System.Globalization;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal enum ChallengeAvailability { Unknown, Pending, Completed, Unavailable }

internal sealed record CalendarDay(DateOnly Date, ChallengeAvailability Availability, Rectangle Target);

internal sealed record ChallengeCard(GameMode Mode, string? Difficulty, ChallengeAvailability Availability, Rectangle Target);

internal static class ChallengeCalendar
{
    internal static readonly GameMode[] Modes =
    [
        GameMode.DailyClassic, GameMode.LightningTiles, GameMode.ScoreAttack, GameMode.GoldenTiles, GameMode.MatchAttack
    ];

    private static readonly string[] Weekdays = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
    private static readonly string[] MonthNames =
    [
        "一月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "十一月", "十二月"
    ];
    private static readonly (string Label, GameMode Mode)[] Cards =
    [
        ("经典", GameMode.DailyClassic),
        ("闪电牌", GameMode.LightningTiles),
        ("分数攻击", GameMode.ScoreAttack),
        ("金色牌", GameMode.GoldenTiles),
        ("匹配攻击", GameMode.MatchAttack)
    ];
    internal static readonly string[] Difficulties = ["简单", "中等", "困难", "专家", "大师"];

    private static readonly (double Rx, double Ry, string Key1, string Key2)[] CardAnchors =
    [
        (0.137, 0.461, "经典", "经"),
        (0.357, 0.461, "闪电", "闪"),
        (0.577, 0.461, "分数", "攻"),
        (0.250, 0.728, "金色", "金"),
        (0.469, 0.728, "匹配", "匹")
    ];

    internal static Rectangle? FindModeCard(GameScreen screen, GameMode mode)
    {
        Rectangle area = screen.Area(0.0, 0.15, 0.99, 0.97);
        for (int i = 0; i < Cards.Length; i++)
        {
            if (Cards[i].Mode != mode) continue;
            if (screen.Locate(Cards[i].Label, area) is { } exact) return exact;
            var anchor = CardAnchors[i];
            int cx = (int)Math.Round(screen.Image.Width * anchor.Rx);
            int cy = (int)Math.Round(screen.Image.Height * anchor.Ry);
            int halfW = Math.Max(90, screen.Image.Width * 12 / 100);
            int halfH = Math.Max(40, screen.Image.Height * 6 / 100);
            Rectangle probe = Rectangle.FromLTRB(
                Math.Max(0, cx - halfW), Math.Max(0, cy - halfH),
                Math.Min(screen.Image.Width, cx + halfW), Math.Min(screen.Image.Height, cy + halfH));
            bool named = screen.Contains(anchor.Key1, probe) || screen.Contains(anchor.Key2, probe);
            if (!named && screen.Reader is { } reader)
            {
                string txt = GameScreen.Clean(reader.ReadBrightText(screen.Image, probe, screen.Token));
                named = txt.Contains(anchor.Key1, StringComparison.Ordinal) || txt.Contains(anchor.Key2, StringComparison.Ordinal);
            }
            if (!named) return null;
            return new Rectangle(Math.Max(0, cx - halfW / 2), Math.Max(0, cy - halfH / 2), halfW, halfH);
        }
        return null;
    }

    internal static (Rectangle Target, ChallengeAvailability Availability)? FindModeCardStatus(GameScreen screen, GameMode mode)
    {
        if (FindModeCard(screen, mode) is not { } target) return null;
        return (target, ReadCardAvailability(screen, target, out _));
    }

    public static Rectangle? CalendarTab(GameScreen screen) => screen.HasDailyHeader() && screen.BlockingPrompt is null
        ? screen.Locate("日历", screen.Area(0.04, 0.12, 0.72, 0.32)) : null;

    public static CalendarDay[]? ReadDays(GameScreen screen, DateOnly today)
    {
        if (!screen.HasDailyHeader() || screen.BlockingPrompt is not null) return null;
        if (MonthHeading(screen) is { } heading && (heading.Year != today.Year || heading.Month != today.Month))
            return null;

        return ReadFromWeekdayLabels(screen, today) ?? ReadFromGridLines(screen, today);
    }

    private static CalendarDay[]? ReadFromWeekdayLabels(GameScreen screen, DateOnly today)
    {
        Rectangle header = screen.Area(0.02, 0.22, 0.78, 0.46);
        Rectangle?[] headings = Weekdays.Select(day => screen.Locate(day, header)).ToArray();
        var anchors = headings.Select((box, column) => (Box: box, Column: column))
            .Where(heading => heading.Box is not null).ToArray();
        if (anchors.Length < 5) return null;
        Point firstAnchor = GameScreen.Center(anchors[0].Box!.Value);
        Point lastAnchor = GameScreen.Center(anchors[^1].Box!.Value);
        int spacing = (lastAnchor.X - firstAnchor.X) / (anchors[^1].Column - anchors[0].Column);
        if (spacing < 40) return null;
        int[] centers = Enumerable.Range(0, 7)
            .Select(column => firstAnchor.X + (column - anchors[0].Column) * spacing).ToArray();
        if (centers[0] < 0 || centers[^1] >= screen.Image.Width
            || anchors.Any(anchor =>
            {
                Point actual = GameScreen.Center(anchor.Box!.Value);
                return Math.Abs(actual.X - centers[anchor.Column]) > spacing / 6
                    || Math.Abs(actual.Y - firstAnchor.Y) > spacing / 5;
            }))
            return null;

        return ReadGrid(screen, today, centers, anchors.Max(anchor => anchor.Box!.Value.Bottom) + 2, requireLabels: true);
    }

    private static CalendarDay[]? ReadFromGridLines(GameScreen screen, DateOnly today)
    {
        if (FindColumns(screen.Image) is not int[] centers) return null;
        int spacing = (centers[^1] - centers[0]) / 6;
        if (!WeekdaysAgree(screen, centers, spacing)) return null;
        return ReadGrid(screen, today, centers, screen.Image.Height * 28 / 100, requireLabels: false);
    }

    private static bool WeekdaysAgree(GameScreen screen, int[] centers, int spacing)
    {
        Rectangle header = screen.Area(0.02, 0.22, 0.78, 0.46);
        int seen = 0;
        for (int column = 0; column < Weekdays.Length; column++)
        {
            if (screen.Locate(Weekdays[column], header) is not Rectangle box) continue;
            seen++;
            if (Math.Abs(GameScreen.Center(box).X - centers[column]) > spacing / 3) return false;
        }
        return seen >= 1;
    }

    private static int[]? FindColumns(PixelImage image)
    {
        int y0 = image.Height * 36 / 100;
        int y1 = Math.Min(image.Height - 1, image.Height * 78 / 100);
        int x0 = image.Width * 2 / 100;
        int x1 = Math.Min(image.Width - 1, image.Width * 78 / 100);
        int samples = 0;
        var counts = new int[image.Width];
        for (int y = y0; y <= y1; y += 2)
        {
            samples++;
            for (int x = x0; x <= x1; x++)
                if (IsGridLine(image[x, y])) counts[x]++;
        }

        int minCount = Math.Max(8, samples * 45 / 100);
        var separators = new List<(int Left, int Right)>();
        int run = -1;
        for (int x = x0; x <= x1 + 1; x++)
        {
            bool hot = x <= x1 && counts[x] >= minCount;
            if (hot && run < 0) run = x;
            if (!hot && run >= 0)
            {
                if (x - run <= 40) separators.Add((run, x - 1));
                run = -1;
            }
        }

        var accepted = new List<int[]>();
        var centers = new List<int>();
        var widths = new List<int>();
        for (int index = 0; index + 1 <= separators.Count; index++)
        {
            bool column = index + 1 < separators.Count
                && separators[index + 1].Left - separators[index].Right - 1 is >= 90 and <= 180;
            if (column)
            {
                widths.Add(separators[index + 1].Left - separators[index].Right - 1);
                centers.Add((separators[index].Right + separators[index + 1].Left) / 2);
                continue;
            }
            if (centers.Count == 7)
            {
                int median = widths.OrderBy(width => width).ElementAt(3);
                if (widths.All(width => Math.Abs(width - median) <= median / 8))
                    accepted.Add(centers.ToArray());
            }
            centers.Clear();
            widths.Clear();
        }
        return accepted.Count == 1 ? accepted[0] : null;
    }

    private static CalendarDay[]? ReadGrid(GameScreen screen, DateOnly today, int[] centers, int startY, bool requireLabels)
    {
        int spacing = (centers[^1] - centers[0]) / 6;
        if (spacing < 40) return null;
        DateOnly first = new(today.Year, today.Month, 1);
        int days = DateTime.DaysInMonth(first.Year, first.Month);
        int offset = (int)first.DayOfWeek;
        int weeks = (offset + days + 6) / 7;
        Point[] points = centers.Select(x => new Point(x, startY)).ToArray();
        var rows = ReadRows(screen.Image, points, startY, spacing, weeks);
        if (rows.Count != weeks) return null;

        List<CalendarDay> result = [];
        int dateLabels = 0;
        for (int week = 0; week < weeks; week++)
        {
            var (top, bottom) = rows[week];
            if (Math.Abs(bottom - top - (rows[0].Bottom - rows[0].Top)) > spacing / 5) return null;
            int y = (top + bottom) / 2;
            for (int weekday = 0; weekday < centers.Length; weekday++)
            {
                int x = centers[weekday];
                int number = week * 7 + weekday - offset + 1;
                int half = spacing / 2;
                Rectangle cell = Rectangle.FromLTRB(Math.Max(0, x - half), top,
                    Math.Min(screen.Image.Width, x + half), bottom);
                ChallengeAvailability state = ReadDay(screen, cell, x, y);
                if (number < 1 || number > days)
                {
                    if (state != ChallengeAvailability.Unavailable) return null;
                    continue;
                }

                var date = first.AddDays(number - 1);
                Rectangle numberArea = Rectangle.FromLTRB(cell.Left, top, x, top + (bottom - top) / 2);
                if (screen.Locate(number.ToString(CultureInfo.InvariantCulture), numberArea) is not null) dateLabels++;
                if (date > today && state is ChallengeAvailability.Pending or ChallengeAvailability.Completed)
                    state = ChallengeAvailability.Unknown;
                if (date <= today && state == ChallengeAvailability.Unavailable)
                    state = ChallengeAvailability.Unknown;

                result.Add(new(date, state, new Rectangle(x - 3, y - 3, 6, 6)));
            }
        }

        return !requireLabels || dateLabels >= weeks ? result.ToArray() : null;
    }

    public static ChallengeCard[]? ReadCards(GameScreen screen, DateOnly selected, DateOnly today)
    {
        Rectangle? tab = CalendarTab(screen);
        if (tab is null || selected > today || selected.Year != today.Year || selected.Month != today.Month
            || !MatchesSelectedDate(screen, tab.Value, selected, today))
            return null;

        Rectangle area = screen.Area(0.02, 0.28, 0.78, 0.9);
        var found = Cards.Select(card => (card.Mode, Box: screen.Locate(card.Label, area))).ToArray();
        if (found.Any(card => card.Box is null) && screen.Reader is { } labelReader)
        {
            var cardAnchors = CardAnchors;
            int probeHalfW = Math.Max(75, screen.Image.Width * 7 / 100);
            int probeHalfH = Math.Max(22, screen.Image.Height * 24 / 1000);
            int labelH = Math.Max(26, screen.Image.Height * 26 / 1000);
            for (int i = 0; i < found.Length; i++)
            {
                if (found[i].Box is not null) continue;
                var anchor = cardAnchors[i];
                int cx = (int)Math.Round(screen.Image.Width * anchor.Rx);
                int cy = (int)Math.Round(screen.Image.Height * anchor.Ry);
                Rectangle probe = Rectangle.FromLTRB(
                    Math.Max(0, cx - probeHalfW), Math.Max(0, cy - probeHalfH),
                    Math.Min(screen.Image.Width, cx + probeHalfW), Math.Min(screen.Image.Height, cy + probeHalfH));
                string txt = GameScreen.Clean(labelReader.ReadBrightText(screen.Image, probe, screen.Token));
                if (txt.Contains(anchor.Key1, StringComparison.Ordinal) || txt.Contains(anchor.Key2, StringComparison.Ordinal))
                    found[i] = (found[i].Mode, new Rectangle(Math.Max(0, cx - probeHalfW / 2), Math.Max(0, cy - labelH / 2), probeHalfW, labelH));
            }
        }
        if (found.Any(card => card.Box is null)) return null;

        List<ChallengeCard> cards = [];
        foreach (var (mode, box) in found)
        {
            Rectangle label = box!.Value;
            ChallengeAvailability availability = ReadCardAvailability(screen, label, out string? difficulty);
            cards.Add(new(mode, difficulty, availability, label));
        }

        return cards.ToArray();
    }

    internal static ChallengeAvailability ReadCardAvailability(GameScreen screen, Rectangle label, out string? difficulty)
    {
        int halfW = Math.Max(80, screen.Image.Width * 10 / 100);
        int cardH = Math.Max(135, screen.Image.Height * 22 / 100);
        Point center = GameScreen.Center(label);
        Rectangle upper = Rectangle.FromLTRB(Math.Max(0, center.X - halfW), Math.Max(0, label.Top - cardH),
            Math.Min(screen.Image.Width, center.X + halfW), Math.Max(0, label.Top - 4));
        string[] matchedDifficulty = Difficulties.Where(name => screen.Locate(name, upper) is not null).ToArray();
        if (matchedDifficulty.Length == 0 && screen.Reader is { } reader)
        {
            Rectangle diffBox = Rectangle.FromLTRB(Math.Max(0, upper.Left - 14), Math.Max(0, upper.Top - 12),
                Math.Min(upper.Right, upper.Left + upper.Width * 58 / 100),
                Math.Min(upper.Bottom, upper.Top + upper.Height * 30 / 100));
            string diffText = GameScreen.Clean(reader.ReadBrightText(screen.Image, diffBox, screen.Token));
            matchedDifficulty = Difficulties.Where(name => diffText.Contains(name, StringComparison.Ordinal)).ToArray();
        }
        bool xp = screen.Contains("经验", upper) || screen.Locate("XP", upper) is not null;
        bool medal = HasMedal(screen.Image, upper);
        if (!xp && !medal)
        {
            xp = screen.Contains("经", upper);
            if (!xp && screen.Reader is { } xpReader)
            {
                Rectangle xpBox = Rectangle.FromLTRB(upper.Left, upper.Top + upper.Height * 12 / 100,
                    upper.Right, Math.Min(upper.Bottom, upper.Top + upper.Height * 50 / 100));
                string xpText = GameScreen.Clean(xpReader.ReadBrightText(screen.Image, xpBox, screen.Token));
                xp = xpText.Contains("经验", StringComparison.Ordinal) || xpText.Contains("经", StringComparison.Ordinal)
                    || xpText.Contains("XP", StringComparison.OrdinalIgnoreCase);
            }
        }
        difficulty = matchedDifficulty.Length == 1 ? matchedDifficulty[0] : null;
        return medal && !xp
            ? ChallengeAvailability.Completed
            : matchedDifficulty.Length == 1 && xp && !medal
                ? ChallengeAvailability.Pending
                : ChallengeAvailability.Unknown;
    }

    private static (int Year, int Month)? MonthHeading(GameScreen screen)
    {
        Rectangle band = screen.Area(0.12, 0.17, 0.75, 0.31);
        string text = string.Concat(screen.TextLines.SelectMany(line => line)
            .Where(word => band.Contains(GameScreen.Center(word.Bounds)))
            .Select(word => GameScreen.Clean(word.Text)));
        int year = 0;
        for (int index = 0; index + 3 < text.Length; index++)
        {
            if (int.TryParse(text.AsSpan(index, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                && value is >= 2000 and <= 2100)
                year = value;
        }
        for (int month = MonthNames.Length - 1; month >= 0; month--)
        {
            if (text.Contains(MonthNames[month], StringComparison.Ordinal) && year > 0)
                return (year, month + 1);
        }
        return null;
    }

    private static bool MatchesSelectedDate(GameScreen screen, Rectangle calendarTab, DateOnly selected, DateOnly today)
    {
        Rectangle tabs = Rectangle.FromLTRB(0, calendarTab.Top - calendarTab.Height * 2,
            calendarTab.Left, calendarTab.Bottom + 2);
        int matches = 0;
        foreach (TextWord[] line in screen.TextLines)
        {
            for (int index = 0; index < line.Length;)
            {
                if (!tabs.Contains(GameScreen.Center(line[index].Bounds)))
                {
                    index++;
                    continue;
                }
                DateOnly? observed = null;
                int matched = 0;
                string phrase = "";
                for (int length = 1; length <= 6 && index + length <= line.Length; length++)
                {
                    if (!tabs.Contains(GameScreen.Center(line[index + length - 1].Bounds))) break;
                    phrase += GameScreen.Clean(line[index + length - 1].Text);
                    if (ParseDateLabel(phrase, today) is { } parsed)
                    {
                        observed = parsed;
                        matched = length;
                    }
                }
                if (observed is null)
                {
                    index++;
                    continue;
                }
                if (observed != selected || ++matches > 1) return false;
                index += matched;
            }
        }
        if (matches == 1) return true;
        if (matches == 0 && screen.Reader is { } reader)
        {
            Rectangle tabBox = Rectangle.FromLTRB(
                Math.Max(0, screen.Image.Width * 2 / 100),
                Math.Max(0, calendarTab.Top - calendarTab.Height),
                Math.Max(1, calendarTab.Left - screen.Image.Width * 2 / 100),
                Math.Min(screen.Image.Height, calendarTab.Bottom + calendarTab.Height));
            string scaledText = GameScreen.Clean(reader.ReadScaledText(screen.Image, tabBox, screen.Token, scale: 2));
            if (ParseDateLabel(scaledText, today) == selected) return true;
            string tabText = GameScreen.Clean(reader.ReadBrightText(screen.Image, tabBox, screen.Token));
            if (ParseDateLabel(tabText, today) == selected) return true;
            // Full-screen OCR drops the selected day. The white glyphs themselves are enough.
            if (BrightTabLabel(screen.Image, tabBox) is { } ink)
            {
                Rectangle padded = Rectangle.Inflate(ink, 8, 6);
                padded.Intersect(new Rectangle(0, 0, screen.Image.Width, screen.Image.Height));
                string tight = GameScreen.Clean(reader.ReadScaledText(screen.Image, padded, screen.Token, scale: 3));
                if (ParseDateLabel(tight, today) == selected) return true;
            }
        }
        return false;
    }

    private static Rectangle? BrightTabLabel(PixelImage image, Rectangle box)
    {
        int left = box.Right, top = box.Bottom, right = box.Left, bottom = box.Top, count = 0;
        for (int y = box.Top; y < box.Bottom; y++)
        for (int x = box.Left; x < box.Right; x++)
        {
            Rgb pixel = image[x, y];
            if (Math.Min(pixel.Red, Math.Min(pixel.Green, pixel.Blue)) < 190) continue;
            count++;
            if (x < left) left = x;
            if (y < top) top = y;
            if (x + 1 > right) right = x + 1;
            if (y + 1 > bottom) bottom = y + 1;
        }
        int width = right - left, height = bottom - top;
        if (count < 40 || width < 12 || width > box.Width / 2 || height < 8 || height > 48) return null;
        return Rectangle.FromLTRB(left, top, right, bottom);
    }

    private static DateOnly? ParseDateLabel(string label, DateOnly today)
    {
        if (label.Equals("今天", StringComparison.Ordinal) || label.Equals("Today", StringComparison.OrdinalIgnoreCase))
            return today;
        for (int month = MonthNames.Length - 1; month >= 0; month--)
        {
            if (!label.StartsWith(MonthNames[month], StringComparison.Ordinal)) continue;
            string dayText = label[MonthNames[month].Length..].Trim().TrimEnd('日');
            if (int.TryParse(dayText, NumberStyles.None, CultureInfo.InvariantCulture, out int day)
                && day is >= 1 and <= 31)
                return new DateOnly(today.Year, month + 1, day);
            return null;
        }
        return null;
    }

    private static ChallengeAvailability ReadDay(GameScreen screen, Rectangle cell, int x, int y)
    {
        int? progress = Fraction(screen, cell);
        if (progress == 5) return ChallengeAvailability.Completed;
        if (progress is >= 0 and < 5) return ChallengeAvailability.Pending;
        if (BlueMarks(screen.Image, cell) >= 80) return ChallengeAvailability.Completed;
        return ReadTile(screen.Image[x, y]);
    }

    private static int? Fraction(GameScreen screen, Rectangle cell)
    {
        TextWord[] words = screen.TextLines.SelectMany(line => line)
            .Where(word => cell.Contains(GameScreen.Center(word.Bounds)))
            .OrderBy(word => word.Bounds.Left).ThenBy(word => word.Bounds.Top)
            .ToArray();
        for (int start = 0; start < words.Length; start++)
        {
            string phrase = "";
            for (int length = 1; length <= 4 && start + length <= words.Length; length++)
            {
                phrase += GameScreen.Clean(words[start + length - 1].Text);
                if (TryFraction(phrase, out int done)) return done;
            }
        }
        return null;
    }

    private static bool TryFraction(string text, out int done)
    {
        done = 0;
        string value = text.Replace('／', '/').Replace(" ", "");
        int slash = value.IndexOf('/');
        if (slash <= 0 || slash != value.LastIndexOf('/')) return false;
        return int.TryParse(value[..slash], NumberStyles.None, CultureInfo.InvariantCulture, out done)
            && int.TryParse(value[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int total)
            && total == 5 && done is >= 0 and <= 5;
    }

    private static int BlueMarks(PixelImage image, Rectangle cell)
    {
        int blue = 0;
        for (int y = cell.Top; y < cell.Bottom; y++)
        for (int x = cell.Left; x < cell.Right; x++)
        {
            Rgb color = image[x, y];
            if (color.Blue > 140 && color.Red < 80 && color.Blue > color.Green + 20) blue++;
        }
        return blue;
    }

    private static List<(int Top, int Bottom)> ReadRows(PixelImage image, Point[] centers, int startY, int spacing, int weeks)
    {
        List<(int Top, int Bottom)> rows = [];
        int top = -1;
        for (int y = startY; y < image.Height * 91 / 100 && rows.Count < weeks; y++)
        {
            bool tileRow = centers.Count(point => ReadTile(image[point.X, y]) != ChallengeAvailability.Unknown) >= 6;
            if (tileRow && top < 0) top = y;
            if (!tileRow && top >= 0)
            {
                if (y - top >= spacing / 4) rows.Add((top, y));
                top = -1;
            }
        }
        if (top >= 0 && rows.Count == weeks - 1 && rows.Count > 0)
        {
            int height = rows[0].Bottom - rows[0].Top;
            if (top + height <= image.Height) rows.Add((top, top + height));
        }
        return rows;
    }

    private static bool IsGridLine(Rgb color)
        => color.Red < 40 && color.Green is >= 49 and <= 78 && color.Blue is >= 45 and <= 90;

    private static ChallengeAvailability ReadTile(Rgb color)
    {
        if (color.Red < 50 && color.Green >= 85 && color.Blue >= 85 && Math.Abs(color.Green - color.Blue) <= 40)
            return ChallengeAvailability.Pending;
        if (color.Red >= 180 && color.Green is >= 130 and <= 220 && color.Blue < 90 && color.Red - color.Green >= 20)
            return ChallengeAvailability.Pending;
        if (color.Red < 30 && color.Green is >= 25 and <= 48 && color.Blue is >= 30 and <= 58)
            return ChallengeAvailability.Unavailable;
        return ChallengeAvailability.Unknown;
    }

    private static bool HasMedal(PixelImage image, Rectangle area)
    {
        if (area.Width < 8 || area.Height < 8) return false;
        int blue = 0;
        for (int y = area.Top; y < area.Bottom; y += 2)
        for (int x = area.Left; x < area.Right; x += 2)
        {
            Rgb color = image[x, y];
            if (color.Blue > 160 && color.Red < 45 && color.Blue > color.Green + 30) blue++;
        }
        return blue >= 30;
    }
}
