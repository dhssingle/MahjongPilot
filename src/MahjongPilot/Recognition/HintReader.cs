using System.Drawing;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal static class HintReader
{
    public static Rectangle[] Find(PixelImage before, PixelImage after, Rectangle board, int tileWidth)
    {
        if (tileWidth <= 0) return [];
        int step = Math.Max(1, tileWidth / 24);
        int columns = board.Width / step, rows = board.Height / step;
        var mask = new bool[columns * rows];
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < columns; x++)
        {
            int px = board.X + x * step, py = board.Y + y * step;
            Rgb old = before[px, py], cue = after[px, py];
            bool yellowGlow = cue.Lightness > 144 && cue.Red >= cue.Blue - 6
                && Yellow(cue) - Yellow(old) > 23 && old.Difference(cue) > 24;
            // Orange season tiles become paler as the yellow glow intensifies.
            bool brightenedSeason = old.Red > 160 && old.Red > old.Blue + 35
                && cue.Red > 195 && cue.Green > 145 && cue.Green > cue.Blue + 16
                && cue.Green - old.Green >= 9 && cue.Blue - old.Blue >= 16;
            mask[y * columns + x] = yellowGlow || brightenedSeason;
        }

        var results = new List<Rectangle>();
        var joined = new List<Rectangle>();
        var pending = new Queue<(int X, int Y)>();
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < columns; x++)
        {
            if (!mask[y * columns + x]) continue;
            int left = x, right = x, top = y, bottom = y, count = 0;
            Push(x, y);
            while (pending.TryDequeue(out var pixel))
            {
                count++;
                left = Math.Min(left, pixel.X);
                right = Math.Max(right, pixel.X);
                top = Math.Min(top, pixel.Y);
                bottom = Math.Max(bottom, pixel.Y);
                Push(pixel.X - 1, pixel.Y);
                Push(pixel.X + 1, pixel.Y);
                Push(pixel.X, pixel.Y - 1);
                Push(pixel.X, pixel.Y + 1);
            }

            var rect = Rectangle.FromLTRB(board.X + left * step, board.Y + top * step,
                board.X + (right + 1) * step, board.Y + (bottom + 1) * step);
            if (BoardReader.InControlArea(rect, board)) continue;
            if (count * step * step >= tileWidth * tileWidth * .24 && rect.Width >= tileWidth * .48
                && rect.Height >= tileWidth * .57 && rect.Width <= tileWidth * 1.35 && rect.Height <= tileWidth * 1.9)
                results.Add(rect);
            else if (count * step * step >= rect.Width * rect.Height * .55
                && TrySplitTouchingHighlights(rect, tileWidth) is { } pair)
                joined.AddRange(pair);
        }

        // Neighboring free tiles can light up as one component when their borders touch.
        if (results.Count == 0 && joined.Count == 2) return joined.ToArray();
        if (results.Count != 2 || joined.Count != 0) return [];
        Point first = GameScreen.Center(results[0]), second = GameScreen.Center(results[1]);
        // The tile design can cut one glow into disconnected pieces with nearly the same center.
        if (Math.Abs(first.X - second.X) < tileWidth * .45 && Math.Abs(first.Y - second.Y) < tileWidth * .60) return [];
        return results.OrderBy(r => r.X).ToArray();

        void Push(int x, int y)
        {
            if ((uint)x >= columns || (uint)y >= rows || !mask[y * columns + x]) return;
            mask[y * columns + x] = false;
            pending.Enqueue((x, y));
        }
    }

    private static Rectangle[]? TrySplitTouchingHighlights(Rectangle rect, int tileWidth)
    {
        double width = rect.Width / (double)tileWidth, height = rect.Height / (double)tileWidth;
        if (width is >= .72 and <= 1.28 && height is >= 2.3 and <= 3.1)
        {
            int middle = rect.Top + rect.Height / 2;
            return [Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, middle),
                Rectangle.FromLTRB(rect.Left, middle, rect.Right, rect.Bottom)];
        }
        if (width is >= 1.7 and <= 2.35 && height is >= 1.05 and <= 1.55)
        {
            int middle = rect.Left + rect.Width / 2;
            return [Rectangle.FromLTRB(rect.Left, rect.Top, middle, rect.Bottom),
                Rectangle.FromLTRB(middle, rect.Top, rect.Right, rect.Bottom)];
        }
        return null;
    }

    private static int Yellow(Rgb p) => (p.Red + p.Green) / 2 - p.Blue;
}
