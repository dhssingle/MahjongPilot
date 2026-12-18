using System.Drawing;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal static class UndoTray
{
    public static Point Button(Rectangle board)
        => new(board.X + board.Width * 918 / 1000, board.Bottom - board.Width * 14 / 1000);

    // The open list shows six pairs: the newest at the top and the oldest in the well.
    internal const int VisiblePage = 6;

    // Rows sit one tile apart. Newest is the top row; older pairs are below it.
    // A 1482px-wide client measures 104px between row tops. Stepping 75/1000 (111px)
    // from a gap walks a deep click off the face.
    internal static int RowPitch(Rectangle board) => Math.Max(1, board.Width * 70 / 1000);

    internal static Point SlotCenter(Rectangle board, int top, int index = 0)
    {
        Rectangle slot = Slot(board, index, top);
        return new Point(slot.X + slot.Width / 2, slot.Y + slot.Height / 2);
    }

    // The open list leaves the green well empty, and a wheel there zooms the board.
    // Land on the right thumbnail of a visible history row, clear of the playfield.
    internal static Point WheelAnchor(Rectangle board, int rowTop)
        => SlotCenter(board, rowTop, 1);

    // The wheel zooms when it lands on the blue board. A history tile differs from that blue.
    internal static bool FaceUnder(PixelImage image, Rectangle board, Point point)
    {
        if ((uint)point.X >= (uint)image.Width || (uint)point.Y >= (uint)image.Height) return false;
        Rectangle slot = Slot(board, 0);
        int backgroundX = Math.Clamp(slot.X - slot.Width, 0, image.Width - 1);
        int backgroundY = Math.Clamp(point.Y, 0, image.Height - 1);
        Rgb background = image[backgroundX, backgroundY];
        int differ = 0;
        for (int y = -3; y <= 3; y++)
        for (int x = -3; x <= 3; x++)
        {
            int px = point.X + x, py = point.Y + y;
            if ((uint)px >= (uint)image.Width || (uint)py >= (uint)image.Height) continue;
            if (image[px, py].Difference(background) > 32) differ++;
        }
        return differ >= 12;
    }

    internal static bool BoardShifted(PixelImage before, PixelImage after, Rectangle board)
    {
        int changed = 0;
        for (int y = 3; y <= 6; y++)
        for (int x = 2; x <= 5; x++)
        {
            var left = before[board.X + board.Width * x / 10, board.Y + board.Height * y / 10];
            var right = after[board.X + board.Width * x / 10, board.Y + board.Height * y / 10];
            if (left.Difference(right) > 24) changed++;
        }
        return changed >= 8;
    }

    // One wheel notch brings in about one older row. `depth` 1 is the newest pair.
    internal static int NotchesToReach(int depth, int visibleRows)
        => Math.Max(0, depth - Math.Max(visibleRows, 1));

    internal static Rectangle Slot(Rectangle board, int index, int? top = null)
    {
        int width = board.Width;
        return new Rectangle(board.X + width * (869 + index * 50) / 1000,
            top ?? board.Bottom - width * 103 / 1000, width * 46 / 1000, width * 67 / 1000);
    }

    // Compare both thumbnails. The history displays newest first, even when all
    // six rows are occupied or consecutive moves matched the same design.
    public static Point? FindNewest(PixelImage collapsed, PixelImage expanded, Rectangle board)
    {
        var first = Slot(board, 0);
        var second = Slot(board, 1);
        int bestTop = -1, firstMatchTop = -1;
        double best = 18;
        // The newest pair can stay in the button slot. Older pairs, when shown, sit above it.
        for (int y = Math.Max(board.Top, first.Y - first.Height * 6); y <= first.Y; y++)
        {
            if (firstMatchTop >= 0 && y > firstMatchTop + first.Height / 3) break;
            var a = first with { Y = y };
            var b = second with { Y = y };
            double left = Difference(collapsed, first, expanded, a);
            double right = Difference(collapsed, second, expanded, b);
            if (left > 22 || right > 22 || (left + right) / 2 > best - .15) continue;
            best = (left + right) / 2;
            bestTop = y;
            if (firstMatchTop < 0) firstMatchTop = y;
        }
        if (bestTop >= 0) return new Point(first.X + first.Width / 2, bestTop + first.Height / 2);

        // One pair can stay in the button slot. Opening the tray repaints that slot
        // even when the pair does not move up with an older row.
        double slotLeft = Difference(collapsed, first, expanded, first);
        double slotRight = Difference(collapsed, second, expanded, second);
        if ((slotLeft < 9 && slotRight < 9) || (slotLeft > 22 && slotRight > 22))
            return new Point(first.X + first.Width / 2, first.Y + first.Height / 2);
        return null;
    }

    // Tops of the open history, newest first. Clicking row `depth` (1 = newest)
    // restores that pair and every newer pair above it.
    public static int[] RowTops(PixelImage collapsed, PixelImage expanded, Rectangle board)
    {
        Point? newest = FindNewest(collapsed, expanded, board);
        if (newest is null) return BandTops(collapsed, expanded, board);
        Rectangle probe = Slot(board, 0);
        int top = newest.Value.Y - probe.Height / 2;
        int pitch = RowPitch(board);
        // The oldest visible pair sits in the button well, level with the collapsed slot.
        // Stopping half a slot above that well dropped the row and sent the wheel
        // looking for it. A wheel on the board zooms the tiles.
        int lowest = probe.Y + probe.Height / 5;
        var tops = new List<int>();
        for (int i = 0; tops.Count < 8; i++)
        {
            int rowTop = top + i * pitch;
            if (rowTop > lowest) break;
            if (i > 0 && !RowChanged(collapsed, expanded, board, rowTop)) break;
            tops.Add(rowTop);
        }
        return tops.ToArray();
    }

    public static Point? ClickForDepth(PixelImage collapsed, PixelImage expanded, Rectangle board, int depth)
    {
        int[] tops = RowTops(collapsed, expanded, board);
        if (depth < 1 || depth > tops.Length) return null;
        return SlotCenter(board, tops[depth - 1]);
    }

    // After the list has been scrolled, the newest row may be gone. Match the pair itself.
    public static Point? ClickMatching(PixelImage image, Rectangle board, int[] tops, Move move, TileStyle style)
    {
        foreach (int top in tops)
            if (RowMatches(image, board, top, move, style))
                return SlotCenter(board, top);
        return null;
    }

    // Visible row 0 is the newest pair still on screen. One notch toward older pairs
    // hides that row, so a scrolled list's row `depth - scrolled - 1` is the pair that
    // undoes exactly `depth` steps. The same face can sit on a newer row; that row
    // must not be clicked in its place.
    internal static int VisibleIndex(int depth, int scrolledNotches) => depth - scrolledNotches - 1;

    internal static Point? ClickConfirmed(PixelImage image, Rectangle board, int[] tops, Move move, TileStyle style,
        int depth, int scrolledNotches)
    {
        int index = VisibleIndex(depth, scrolledNotches);
        if (index < 0 || index >= tops.Length) return null;
        if (!RowMatches(image, board, tops[index], move, style)) return null;
        return SlotCenter(board, tops[index]);
    }

    public static bool ListMoved(PixelImage before, PixelImage after, Rectangle board, int[] tops)
    {
        foreach (int top in tops)
            if (Difference(before, Slot(board, 0, top), after, Slot(board, 0, top)) > 12)
                return true;
        return false;
    }

    public static bool ContainsPair(PixelImage image, Rectangle board, Move move, TileStyle style)
    {
        if (move.First.Pattern.Length == 0 || move.Second.Pattern.Length == 0) return false;
        float[] a = BoardReader.ReadPattern(image, Slot(board, 0), style);
        float[] b = BoardReader.ReadPattern(image, Slot(board, 1), style);
        double direct = Math.Max(BoardReader.Compare(a, move.First.Pattern), BoardReader.Compare(b, move.Second.Pattern));
        double reversed = Math.Max(BoardReader.Compare(b, move.First.Pattern), BoardReader.Compare(a, move.Second.Pattern));
        return Math.Min(direct, reversed) < .24;
    }

    public static bool Changed(PixelImage before, PixelImage after, Rectangle board)
        => Difference(before, Slot(board, 0), after, Slot(board, 0))
            + Difference(before, Slot(board, 1), after, Slot(board, 1)) > 24;

    private static int[] BandTops(PixelImage collapsed, PixelImage expanded, Rectangle board)
    {
        Rectangle slot = Slot(board, 0);
        int start = Math.Max(board.Top, slot.Y - slot.Height * 6);
        int end = slot.Y - slot.Height / 2;
        var tops = new List<int>();
        int band = -1, run = 0;
        for (int y = start; y <= end; y++)
        {
            if (RowChanged(collapsed, expanded, board, y))
            {
                if (band < 0) band = y;
                run++;
                continue;
            }
            if (band >= 0 && run >= slot.Height / 3) tops.Add(band);
            band = -1;
            run = 0;
        }
        if (band >= 0 && run >= slot.Height / 3) tops.Add(band);
        return tops.ToArray();
    }

    private static bool RowChanged(PixelImage collapsed, PixelImage expanded, Rectangle board, int top)
        => Difference(collapsed, Slot(board, 0, top), expanded, Slot(board, 0, top)) > 18
            && Difference(collapsed, Slot(board, 1, top), expanded, Slot(board, 1, top)) > 18;

    private static bool RowMatches(PixelImage image, Rectangle board, int top, Move move, TileStyle style)
    {
        if (move.First.Pattern.Length == 0 || move.Second.Pattern.Length == 0) return false;
        float[] a = BoardReader.ReadPattern(image, Slot(board, 0, top), style);
        float[] b = BoardReader.ReadPattern(image, Slot(board, 1, top), style);
        double direct = Math.Max(BoardReader.Compare(a, move.First.Pattern), BoardReader.Compare(b, move.Second.Pattern));
        double reversed = Math.Max(BoardReader.Compare(b, move.First.Pattern), BoardReader.Compare(a, move.Second.Pattern));
        return Math.Min(direct, reversed) < .24;
    }

    private static double Difference(PixelImage before, Rectangle a, PixelImage after, Rectangle b)
    {
        int total = 0;
        for (int y = 1; y <= 6; y++)
        for (int x = 1; x <= 7; x++)
        {
            var p = before[a.X + a.Width * x / 8, a.Y + a.Height * y / 7];
            var q = after[b.X + b.Width * x / 8, b.Y + b.Height * y / 7];
            total += p.Difference(q);
        }
        return total / 42d;
    }
}
