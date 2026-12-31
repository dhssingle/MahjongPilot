using System.Drawing;
using System.Runtime.CompilerServices;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

// The bright frame around a playable tile remains visible even when a neighboring
// tile shares its top edge. Group it before attempting the general edge detector.
internal static class FacePalette
{
    public static List<Candidate> Find(PixelImage image, Rectangle area, Theme theme, int minWidth, int maxWidth,
        CancellationToken token, bool recovery = false, bool allowGold = true)
    {
        int width = area.Width, height = area.Height;
        var mask = new byte[width * height];
        bool inBounds = area.Left >= 0 && area.Top >= 0 && area.Right <= image.Width && area.Bottom <= image.Height;
        if (inBounds)
        {
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                int rowOff = y * width;
                int iy = area.Y + y;
                for (int x = 0; x < width; x++)
                    if (IsFace(image.GetUnchecked(area.X + x, iy), theme)) mask[rowOff + x] = 1;
            }
        }
        else
        {
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                int rowOff = y * width;
                for (int x = 0; x < width; x++)
                    if (IsFace(image[area.X + x, area.Y + y], theme)) mask[rowOff + x] = 1;
            }
        }

        var sum = Integral(mask, width, height);
        var result = new List<Candidate>();
        var shrunken = new List<Rectangle>();
        var queue = new int[mask.Length];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int start = y * width + x;
                if (mask[start] == 0) continue;
                int count = 0, left = x, right = x, top = y, bottom = y;
                Push(start);
                for (int head = 0; head < count; head++)
                {
                    int index = queue[head], px = index % width, py = index / width;
                    left = Math.Min(left, px);
                    right = Math.Max(right, px);
                    top = Math.Min(top, py);
                    bottom = Math.Max(bottom, py);
                    if (px > 0) Push(index - 1);
                    if (px + 1 < width) Push(index + 1);
                    if (py > 0) Push(index - width);
                    if (py + 1 < height) Push(index + width);
                }

                int w = right - left + 1, h = bottom - top + 1;
                if (w >= minWidth && w <= maxWidth && h >= w * 1.16 && h <= w * 1.62 && count >= w * h * .38)
                {
                    var face = new Rectangle(area.X + left, area.Y + top, w, h);
                    if (HasFrame(image, face, theme))
                        result.Add(new Candidate(face, FaceKind.Regular, true, 190));
                }
                else if (w >= Math.Max(12, minWidth * 2 / 3) && w <= maxWidth
                    && h >= w * .85 && h <= w * 2.15 && count >= w * h * .40)
                {
                    var face = new Rectangle(area.X + left, area.Y + top, w, h);
                    if (HasFrame(image, face, theme))
                        shrunken.Add(face);
                }

                void Push(int index)
                {
                    if (mask[index] == 0) return;
                    mask[index] = 0;
                    queue[count++] = index;
                }
            }
        }
        if (result.Count >= 2)
        {
            int nominal = result.Select(c => c.Bounds.Width).Order().ElementAt(result.Count / 2);
            if (theme == Theme.Underwater)
            {
                // Blue bevels often split off one or both sides of a bright tile.
                // Estimate the scale from intact frames before recovering clipped ones.
                var intact = result.Where(c => c.Bounds.Height <= c.Bounds.Width * 1.43
                    && c.Bounds.Width <= nominal * 1.4).Select(c => c.Bounds.Width).Order().ToArray();
                if (intact.Length >= 2) nominal = intact[intact.Length / 2];
            }
            double expectedHeight = nominal * 1.355;
            int widthPad = Math.Max(4, (int)Math.Ceiling(nominal * .09));
            double heightPad = Math.Max(5, nominal * .14);
            int minW = nominal - widthPad, maxW = nominal + widthPad;
            double minH = expectedHeight - heightPad, maxH = expectedHeight + heightPad;
            for (int i = 0; i < result.Count; i++)
            {
                Rectangle b = result[i].Bounds;
                // A tile clipped by an adjacent higher tile or bevel shadow shrinks below nominal;
                // demote below MinimumShape (81) so all full tiles (including Lightning/Wild) place first.
                if (b.Width < minW || b.Height < minH)
                    result[i] = result[i] with { Shape = 75 };
                // A tile sitting on bright gravel or next to another bright region can bleed
                // beyond nominal dimensions. Demote it so exact-size frame/edge fits win.
                else if (b.Width > maxW || b.Height > maxH)
                    result[i] = result[i] with { Shape = 95 };
            }
            for (int i = 0; i < shrunken.Count; i++)
            {
                Rectangle s = shrunken[i];
                if (s.Width >= nominal * .62 && s.Width <= maxW
                    && s.Height >= expectedHeight * .65 && s.Height <= maxH)
                    result.Add(new Candidate(s, FaceKind.Regular, true, 75));
            }
            byte[]? solidComponents = BuildOccupancyMask(area, result, 190);
            byte[]? wildBlockers = BuildOccupancyMask(area, result, 75);
            FindBrightWilds(image, area, theme, nominal, expectedHeight, wildBlockers, result, allowGold, token);
            RecoverFrames(sum, area, nominal, result, solidComponents, token, recovery);
        }
        return result;
    }

    private static void FindBrightWilds(PixelImage image, Rectangle area, Theme theme, int nominal, double expectedHeight,
        byte[]? solidComponents, List<Candidate> result, bool allowGold, CancellationToken token)
    {
        int width = area.Width, height = area.Height;
        if (width <= 0 || height <= 0) return;
        int widthPad = Math.Max(4, (int)Math.Ceiling(nominal * .10));
        double heightPad = Math.Max(5, nominal * .15);
        int minW = (int)Math.Floor(nominal * .75), maxW = nominal + widthPad;
        int minH = (int)Math.Floor(expectedHeight * .75), maxH = (int)Math.Ceiling(expectedHeight + heightPad);
        bool inBounds = area.Left >= 0 && area.Top >= 0 && area.Right <= image.Width && area.Bottom <= image.Height;
        var mask = new byte[width * height];
        var queue = new int[mask.Length];

        ReadOnlySpan<FaceKind> wildKinds = [FaceKind.Amber, FaceKind.Green];
        for (int wi = 0; wi < wildKinds.Length; wi++)
        {
            FaceKind wildKind = wildKinds[wi];
            Array.Clear(mask);
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                int rowOff = y * width;
                int iy = area.Y + y;
                for (int x = 0; x < width; x++)
                {
                    int idx = rowOff + x;
                    if (solidComponents is not null && solidComponents[idx] != 0) continue;
                    Rgb p = inBounds ? image.GetUnchecked(area.X + x, iy) : image[area.X + x, iy];
                    // The olive bevel can connect adjacent shells into one double-width component.
                    if (theme == Theme.Underwater && wildKind == FaceKind.Green && p.Lightness < 116) continue;
                    if (BoardReader.Classify(p, theme) == (wildKind, true))
                        mask[idx] = 1;
                }
            }

            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < width; x++)
                {
                    int start = y * width + x;
                    if (mask[start] == 0) continue;
                    int count = 0, left = x, right = x, top = y, bottom = y;
                    Push(start);
                    for (int head = 0; head < count; head++)
                    {
                        int index = queue[head], px = index % width, py = index / width;
                        left = Math.Min(left, px);
                        right = Math.Max(right, px);
                        top = Math.Min(top, py);
                        bottom = Math.Max(bottom, py);
                        if (px > 0) Push(index - 1);
                        if (px + 1 < width) Push(index + 1);
                        if (py > 0) Push(index - width);
                        if (py + 1 < height) Push(index + width);
                    }

                    int w = right - left + 1, h = bottom - top + 1;
                    if (w < minW || w > maxW || h < minH || h > maxH || count < w * h * .28)
                        continue;
                    var face = new Rectangle(area.X + left, area.Y + top, w, h);
                    if (!HasWildFrame(image, face, theme, wildKind)) continue;
                    if (!BoardReader.HasWildTileEdges(image, face)) continue;
                    if (allowGold && wildKind == FaceKind.Amber)
                    {
                        bool looksGold = BoardReader.LooksLikeGoldFace(image, face);
                        if (!looksGold && face.Height < expectedHeight - 3)
                        {
                            int fullH = (int)Math.Round(expectedHeight);
                            int expTop = Math.Max(area.Top, face.Bottom - fullH);
                            var expanded = new Rectangle(face.X, expTop, face.Width, Math.Min(fullH, area.Bottom - expTop));
                            looksGold = expanded.Height >= minH && BoardReader.LooksLikeGoldFace(image, expanded);
                        }
                        if (looksGold) continue;
                    }
                    result.Add(new Candidate(face, wildKind, true, 188));

                    void Push(int index)
                    {
                        if (mask[index] == 0) return;
                        mask[index] = 0;
                        queue[count++] = index;
                    }
                }
            }
        }
    }

    private static bool HasWildFrame(PixelImage image, Rectangle face, Theme theme, FaceKind wildKind)
    {
        int w = face.Width, h = face.Height;
        int topInset = h / 11, topRim = Math.Max(1, h / 22);
        int sideInset = w / 10, sideRim = Math.Max(1, w / 22);
        int top = 0, bottom = 0, left = 0, right = 0;
        bool inBounds = face.Left >= 0 && face.Top >= 0 && face.Right <= image.Width && face.Bottom <= image.Height;
        for (int i = 1; i <= 6; i++)
        {
            int x = face.X + w * i / 7, y = face.Y + h * i / 7;
            if (inBounds)
            {
                if (BoardReader.Classify(image.GetUnchecked(x, face.Y + topInset), theme).Kind == wildKind
                    || BoardReader.Classify(image.GetUnchecked(x, face.Y + topRim), theme).Kind == wildKind) top++;
                if (BoardReader.Classify(image.GetUnchecked(x, face.Bottom - 1 - topInset), theme).Kind == wildKind
                    || BoardReader.Classify(image.GetUnchecked(x, face.Bottom - 1 - topRim), theme).Kind == wildKind) bottom++;
                if (BoardReader.Classify(image.GetUnchecked(face.X + sideInset, y), theme).Kind == wildKind
                    || BoardReader.Classify(image.GetUnchecked(face.X + sideRim, y), theme).Kind == wildKind) left++;
                if (BoardReader.Classify(image.GetUnchecked(face.Right - 1 - sideInset, y), theme).Kind == wildKind
                    || BoardReader.Classify(image.GetUnchecked(face.Right - 1 - sideRim, y), theme).Kind == wildKind) right++;
            }
            else
            {
                if (BoardReader.Classify(image[x, face.Y + topInset], theme).Kind == wildKind
                    || BoardReader.Classify(image[x, face.Y + topRim], theme).Kind == wildKind) top++;
                if (BoardReader.Classify(image[x, face.Bottom - 1 - topInset], theme).Kind == wildKind
                    || BoardReader.Classify(image[x, face.Bottom - 1 - topRim], theme).Kind == wildKind) bottom++;
                if (BoardReader.Classify(image[face.X + sideInset, y], theme).Kind == wildKind
                    || BoardReader.Classify(image[face.X + sideRim, y], theme).Kind == wildKind) left++;
                if (BoardReader.Classify(image[face.Right - 1 - sideInset, y], theme).Kind == wildKind
                    || BoardReader.Classify(image[face.Right - 1 - sideRim, y], theme).Kind == wildKind) right++;
            }
        }
        int coveredSides = (top >= 2 ? 1 : 0) + (bottom >= 2 ? 1 : 0) + (left >= 2 ? 1 : 0) + (right >= 2 ? 1 : 0);
        return coveredSides >= 3 && top + bottom + left + right >= 9;
    }

    internal static byte[]? BuildOccupancyMask(Rectangle area, List<Candidate> candidates, double minShape)
    {
        int width = area.Width, height = area.Height;
        if (width <= 0 || height <= 0 || candidates.Count == 0) return null;
        int stride = width + 1;
        var diff = new int[stride * (height + 1)];
        bool any = false;
        for (int i = 0; i < candidates.Count; i++)
        {
            Candidate c = candidates[i];
            if (c.Shape < minShape) continue;
            int x0 = Math.Clamp(c.Bounds.Left - area.X, 0, width);
            int y0 = Math.Clamp(c.Bounds.Top - area.Y, 0, height);
            int x1 = Math.Clamp(c.Bounds.Right - area.X, 0, width);
            int y1 = Math.Clamp(c.Bounds.Bottom - area.Y, 0, height);
            if (x1 <= x0 || y1 <= y0) continue;
            diff[y0 * stride + x0]++;
            diff[y0 * stride + x1]--;
            diff[y1 * stride + x0]--;
            diff[y1 * stride + x1]++;
            any = true;
        }
        if (!any) return null;

        var mask = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            int running = 0;
            int dRow = y * stride;
            int mRow = y * width;
            for (int x = 0; x < width; x++)
            {
                running += diff[dRow + x];
                diff[dRow + x] = running;
                int val = y > 0 ? running + diff[(y - 1) * stride + x] : running;
                diff[dRow + x] = val;
                if (val > 0) mask[mRow + x] = 1;
            }
        }
        return mask;
    }

    private static int[] Integral(byte[] mask, int width, int height)
    {
        int stride = width + 1;
        var sum = new int[stride * (height + 1)];
        for (int y = 0; y < height; y++)
        {
            int row = 0;
            for (int x = 0; x < width; x++)
            {
                row += mask[y * width + x];
                sum[(y + 1) * stride + x + 1] = sum[y * stride + x + 1] + row;
            }
        }
        return sum;
    }

    private static void RecoverFrames(int[] sum, Rectangle area, int nominal, List<Candidate> result,
        byte[]? solidComponents, CancellationToken token, bool recovery)
    {
        int areaW = area.Width, areaH = area.Height;
        int stride = areaW + 1, step = Math.Max(1, nominal / 29);
        double topMin = recovery ? .49 : .59;
        double botMin = recovery ? .46 : .57;
        double sideMin = recovery ? .29 : .38;
        double sideSumMin = recovery ? 1.05 : 1.18;
        double ringMin = recovery ? 2.02 : 2.28;

        for (int w = nominal - step; w <= nominal + 2 * step; w += step)
        {
            int h = (int)Math.Round(w * 1.355);
            int rim = Math.Max(2, w / 16), lead = w / 7;
            int yEnd = areaH - h - rim;
            int xEnd = areaW - w - rim;
            if (yEnd <= rim || xEnd <= rim) continue;

            int yCount = (yEnd - rim + step - 1) / step;
            int halfW = w / 2, halfH = h / 2;
            if (areaH >= 160 && yCount >= 32)
            {
                int chunks = Math.Min(Environment.ProcessorCount, Math.Max(1, yCount / 16));
                var localLists = new List<Candidate>[chunks];
                Parallel.For(0, chunks, new ParallelOptions { CancellationToken = token }, chunk =>
                {
                    var local = new List<Candidate>();
                    int startIdx = chunk * yCount / chunks;
                    int endIdx = (chunk + 1) * yCount / chunks;
                    for (int yi = startIdx; yi < endIdx; yi++)
                    {
                        token.ThrowIfCancellationRequested();
                        int y = rim + yi * step;
                        ScanRow(y, w, h, rim, lead, xEnd, halfW, halfH, local);
                    }
                    localLists[chunk] = local;
                });
                for (int c = 0; c < chunks; c++)
                    if (localLists[c].Count > 0) result.AddRange(localLists[c]);
            }
            else
            {
                for (int y = rim; y < yEnd; y += step)
                {
                    token.ThrowIfCancellationRequested();
                    ScanRow(y, w, h, rim, lead, xEnd, halfW, halfH, result);
                }
            }
        }

        void ScanRow(int y, int w, int h, int rim, int lead, int xEnd, int halfW, int halfH, List<Candidate> target)
        {
            int centerRowOff = (y + halfH) * areaW;
            for (int x = rim; x < xEnd; x += step)
            {
                if (solidComponents is not null && solidComponents[centerRowOff + x + halfW] != 0)
                    continue;
                double top = Fraction(x + lead, y + rim, w - 2 * lead, rim);
                if (top < topMin) continue;
                double bottom = Fraction(x + lead, y + h - rim * 2, w - 2 * lead, rim);
                if (bottom < botMin) continue;
                double left = Fraction(x + rim, y + lead, rim, h - 2 * lead);
                double right = Fraction(x + w - rim * 2, y + lead, rim, h - 2 * lead);
                if (Math.Min(left, right) < sideMin || left + right < sideSumMin) continue;
                double above = Fraction(x + lead, y - rim, w - 2 * lead, rim);
                double below = Fraction(x + lead, y + h, w - 2 * lead, rim);
                double beside = Fraction(x - rim, y + lead, rim, h - 2 * lead)
                    + Fraction(x + w, y + lead, rim, h - 2 * lead);
                double ring = top + bottom + left + right - above - below - .67 * beside;
                if (ring < ringMin) continue;
                if (Fraction(x + lead, y + lead, w - 2 * lead, h - 2 * lead) > .94) continue;
                // Prefer complete connected faces over reconstructed frames.
                var face = new Rectangle(area.X + x, area.Y + y, w, h);
                // Keep the coverage ordering on a recovery pass when several reconstructions look nearly complete.
                double shape = recovery ? 173 + 4 * ring : Math.Min(189, 111 + 31 * ring);
                target.Add(new Candidate(face, FaceKind.Regular, true, shape));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        double Fraction(int x, int y, int width, int height)
        {
            int a = y * stride + x, b = a + height * stride;
            return (sum[b + width] - sum[b] - sum[a + width] + sum[a]) / (double)(width * height);
        }
    }

    private static bool HasFrame(PixelImage image, Rectangle face, Theme theme)
    {
        int w = face.Width, h = face.Height;
        int topInset = h / 11, topRim = Math.Max(1, h / 22);
        int sideInset = w / 10, sideRim = Math.Max(1, w / 22);
        int top = 0, bottom = 0, sides = 0;
        bool inBounds = face.Left >= 0 && face.Top >= 0 && face.Right <= image.Width && face.Bottom <= image.Height;
        for (int i = 1; i <= 6; i++)
        {
            int x = face.X + w * i / 7, y = face.Y + h * i / 7;
            if (inBounds)
            {
                if (IsFace(image.GetUnchecked(x, face.Y + topInset), theme) || IsFace(image.GetUnchecked(x, face.Y + topRim), theme)) top++;
                if (IsFace(image.GetUnchecked(x, face.Bottom - 1 - topInset), theme) || IsFace(image.GetUnchecked(x, face.Bottom - 1 - topRim), theme)) bottom++;
                if (IsFace(image.GetUnchecked(face.X + sideInset, y), theme) || IsFace(image.GetUnchecked(face.X + sideRim, y), theme)) sides++;
                if (IsFace(image.GetUnchecked(face.Right - 1 - sideInset, y), theme) || IsFace(image.GetUnchecked(face.Right - 1 - sideRim, y), theme)) sides++;
            }
            else
            {
                if (IsFace(image[x, face.Y + topInset], theme) || IsFace(image[x, face.Y + topRim], theme)) top++;
                if (IsFace(image[x, face.Bottom - 1 - topInset], theme) || IsFace(image[x, face.Bottom - 1 - topRim], theme)) bottom++;
                if (IsFace(image[face.X + sideInset, y], theme) || IsFace(image[face.X + sideRim, y], theme)) sides++;
                if (IsFace(image[face.Right - 1 - sideInset, y], theme) || IsFace(image[face.Right - 1 - sideRim, y], theme)) sides++;
            }
        }
        return top >= 3 && bottom >= 3 && sides >= 6;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsFace(Rgb p, Theme theme)
    {
        int r = p.Red, g = p.Green, b = p.Blue;
        return theme switch
        {
            Theme.AutumnGlade => r >= 197 && g >= 175 && r - g is >= 4 and <= 37 && g - b is >= 19 and <= 58,
            Theme.Tranquility => p.Lightness >= 184 && Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 17,
            Theme.Cosmos => r >= 165 && g >= 205 && b >= 213 && g - r is >= 9 and <= 52 && b - g is >= 0 and <= 28,
            Theme.Underwater => r >= 177 && g >= 201 && b >= 209 && g - r is >= 5 and <= 48 && b - g is >= 0 and <= 26,
            _ => false
        };
    }
}
