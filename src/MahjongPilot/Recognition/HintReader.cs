using System.Drawing;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal static class HintReader
{
    public static Rectangle[] Find(PixelImage before, PixelImage after, Rectangle board, int tileWidth)
    {
        int step = Math.Max(1, tileWidth / 24);
        int columns = board.Width / step, rows = board.Height / step;
        var mask = new bool[columns * rows];
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < columns; x++)
        {
            int px = board.X + x * step, py = board.Y + y * step;
            Rgb old = before[px, py], cue = after[px, py];
            mask[y * columns + x] = cue.Lightness > 144 && cue.Red >= cue.Blue - 6
                && Yellow(cue) - Yellow(old) > 23 && old.Difference(cue) > 24;
        }

        var results = new List<Rectangle>();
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
            if (count * step * step >= tileWidth * tileWidth * .24 && rect.Width >= tileWidth * .48
                && rect.Height >= tileWidth * .57 && rect.Width <= tileWidth * 1.35 && rect.Height <= tileWidth * 1.9
                && !BoardReader.InControlArea(rect, board))
                results.Add(rect);
        }

        return results.Count == 2 ? results.OrderBy(r => r.X).ToArray() : [];

        void Push(int x, int y)
        {
            if ((uint)x >= columns || (uint)y >= rows || !mask[y * columns + x]) return;
            mask[y * columns + x] = false;
            pending.Enqueue((x, y));
        }
    }

    private static int Yellow(Rgb p) => (p.Red + p.Green) / 2 - p.Blue;
}
