using System.Drawing;
using System.Globalization;
using System.Numerics;
using System.Text;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal static class TileReader
{
    private static readonly string[] Names =
    [
        "",
        "一萬", "二萬", "三萬", "四萬", "五萬", "六萬", "七萬", "八萬", "九萬",
        "一条", "二条", "三条", "四条", "五条", "六条", "七条", "八条", "九条",
        "一筒", "二筒", "三筒", "四筒", "五筒", "六筒", "七筒", "八筒", "九筒",
        "北", "西", "南", "東",
        "梅", "兰", "菊", "竹",
        "夏", "冬", "秋", "春",
        "發", "中", "白"
    ];

    private const int SmallCols = 18;
    private const int SmallRows = 24;
    private static readonly object Gate = new();
    private static readonly Dictionary<(Theme Theme, bool Large), Template[]?> Cache = [];
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<FaceKey, (string? Name, float Score)> Named = new();

    public static void Prefetch(Theme theme, TileStyle style)
    {
        if (theme == Theme.Auto) return;
        ThreadPool.QueueUserWorkItem(_ => Load(theme, style == TileStyle.Large));
    }

    public static void Assign(PixelImage image, List<Face> faces, Theme theme, TileStyle style)
    {
        if (faces.Count == 0 || theme == Theme.Auto) return;
        Template[]? templates = Load(theme, style == TileStyle.Large);
        if (templates is null || templates.Length == 0) return;

        var named = new (string? Name, float Score)[faces.Count];
        Coverage boardCover = Coverage.Build(image, faces);
        Parallel.For(0, faces.Count, i =>
        {
            Face face = faces[i];
            if (face.Kind is FaceKind.Gold or FaceKind.Lightning or FaceKind.Dark) return;
            var key = new FaceKey(theme, style == TileStyle.Large, face.Bounds, face.Kind, Hash(image, face.Bounds));
            if (Named.TryGetValue(key, out var cached))
            {
                named[i] = cached;
                return;
            }
            var coverFace = boardCover.ForFace(face, i);
            var matched = MatchFast(image, coverFace, templates);
            if (matched.Name is null)
                matched = Match(image, coverFace, templates);
            named[i] = (matched.Name, matched.Score);
            if (Named.Count > 4096) Named.Clear();
            Named[key] = named[i];
        });

        for (int i = 0; i < faces.Count; i++)
        {
            if (named[i].Name is null) continue;
            Face face = faces[i];
            string? name = named[i].Name;
            if (theme == Theme.Tranquility && style != TileStyle.Large
                && name is not null && !name.EndsWith('萬')
                && LooksLikeWanInk(image, face.Bounds))
            {
                Coverage coverFace = boardCover.ForFace(face, i);
                var wanCandidates = CoarseWan(image, face.Bounds, templates);
                var verifiedWan = VerifyWan(image, coverFace, templates, wanCandidates);
                if (verifiedWan.Name is not null) name = verifiedWan.Name;
            }
            if (theme == Theme.Tranquility && style != TileStyle.Large && face.Available)
            {
                if (name == "六条" && HasNineBambooColors(image, face.Bounds)) name = "九条";
                if (name == "一萬" && HasTallWanRank(image, face.Bounds)) name = null;
            }
            if (name is not null) faces[i] = face with { Name = name, NameScore = named[i].Score };
        }
    }

    private static bool LooksLikeWanInk(PixelImage image, Rectangle face)
    {
        int topBlue = 0, bottomRed = 0;
        int top = face.Top + face.Height / 8;
        int middle = face.Top + face.Height / 2;
        int bottom = face.Bottom - face.Height / 8;
        for (int y = top; y < middle; y++)
        for (int x = face.Left + face.Width / 8; x < face.Right - face.Width / 8; x++)
        {
            Rgb p = image[x, y];
            if (p.Blue - p.Red >= 18 && p.Blue - p.Green >= 8) topBlue++;
        }
        for (int y = middle; y < bottom; y++)
        for (int x = face.Left + face.Width / 8; x < face.Right - face.Width / 8; x++)
        {
            Rgb p = image[x, y];
            if (p.Red - p.Green >= 22 && p.Red - p.Blue >= 22) bottomRed++;
        }
        return topBlue >= face.Width * 2 && bottomRed >= face.Width * 2;
    }

    // Tranquility's six bamboo uses green ink. The nine has ochre strokes in all three rows.
    internal static bool HasNineBambooColors(PixelImage image, Rectangle face)
    {
        Rectangle ink = Rectangle.FromLTRB(face.Left + face.Width / 8, face.Top + face.Height / 9,
            face.Right - face.Width / 8, face.Bottom - face.Height / 9);
        int bandArea = ink.Width * ink.Height / 3;
        if (bandArea < 100) return false;
        Span<int> ochre = stackalloc int[3];
        Span<int> green = stackalloc int[3];
        for (int y = ink.Top; y < ink.Bottom; y++)
        for (int x = ink.Left; x < ink.Right; x++)
        {
            Rgb p = image[x, y];
            int band = (y - ink.Top) * 3 / ink.Height;
            if (p.Red < 200 && p.Red - p.Green >= 10 && p.Red - p.Blue >= 49 && p.Green - p.Blue >= 30)
                ochre[band]++;
            if (p.Red < 185 && p.Green < 210 && p.Green - p.Red >= 10 && p.Green - p.Blue >= 28)
                green[band]++;
        }
        for (int band = 0; band < 3; band++)
            if (ochre[band] < bandArea * .09 || green[band] < bandArea * .15) return false;
        return true;
    }

    // The one character has a single horizontal stroke. Taller blue ink is evidence against that name.
    internal static bool HasTallWanRank(PixelImage image, Rectangle face)
    {
        int top = face.Bottom, bottom = face.Top;
        for (int y = face.Top + face.Height / 10; y < face.Top + face.Height * 48 / 100; y++)
        {
            int count = 0;
            for (int x = face.Left + face.Width / 6; x < face.Right - face.Width / 6; x++)
            {
                Rgb p = image[x, y];
                if (p.Red < 110 && p.Blue - p.Red >= 15 && p.Blue - p.Green >= 9) count++;
            }
            if (count < Math.Max(2, face.Width / 20)) continue;
            top = Math.Min(top, y);
            bottom = y;
        }
        return bottom - top >= face.Height * .20;
    }

    private static long Hash(PixelImage image, Rectangle bounds)
    {
        ulong hash = 1469598103934665603UL;
        int right = Math.Min(image.Width, bounds.Right);
        int bottom = Math.Min(image.Height, bounds.Bottom);
        for (int y = Math.Max(0, bounds.Top); y < bottom; y += 2)
        for (int x = Math.Max(0, bounds.Left); x < right; x += 2)
        {
            Rgb p = image.GetUnchecked(x, y);
            hash = (hash ^ p.Red) * 1099511628211UL;
            hash = (hash ^ p.Green) * 1099511628211UL;
            hash = (hash ^ p.Blue) * 1099511628211UL;
        }
        return (long)hash;
    }

    private readonly record struct FaceKey(Theme Theme, bool Large, Rectangle Bounds, FaceKind Kind, long Hash);

    private static (string? Name, float Score, bool Dense) MatchFast(PixelImage image, Coverage cover, Template[] templates)
    {
        Rectangle bounds = cover.Face;
        if (bounds.Width < 16 || bounds.Height < 20) return default;

        var coarse = CoarseScoresFast(image, bounds, templates, cover.Kind);
        if (coarse.Length == 0) return default;
        Array.Sort(coarse, (a, b) => b.Score.CompareTo(a.Score));

        int keep = Math.Min(6, coarse.Length);
        var refined = new (float Score, int Template, int X, int Y, int W, int H)[keep];
        for (int i = 0; i < keep; i++)
            refined[i] = FineScoreFast(image, cover, templates[coarse[i].Template], coarse[i]);
        Array.Sort(refined, (a, b) => b.Score.CompareTo(a.Score));

        bool wan = templates[refined[0].Template].Name.EndsWith('萬')
            || (keep > 1 && templates[refined[1].Template].Name.EndsWith('萬'));

        if (refined[0].Score < 0.40f) return (null, 0, wan);

        string bestName = templates[refined[0].Template].Name;
        float best = refined[0].Score;
        float second = refined.Length > 1 ? refined[1].Score : -1f;
        if (wan)
        {
            var wide = CoarseWan(image, bounds, templates);
            var verified = VerifyWan(image, cover, templates, wide.Length > 0 ? wide : coarse);
            if (verified.Name is null) return (null, 0, true);
            bestName = verified.Name;
            best = verified.Score;
        }
        else if (best < 0.40f || best - second < 0.012f)
        {
            return (null, 0, false);
        }

        if (!FitsKind(cover.Kind, bestName)) return (null, 0, wan);
        return (bestName, best, wan);
    }

    internal static bool IsConfidentWanTop(float bestTop, float secondTop, float bestFine, bool dense)
        => (bestTop >= 0.45f && bestTop - secondTop >= (dense ? 0.04f : 0.08f))
            || (bestTop >= 0.36f && bestTop - secondTop >= 0.12f && bestFine >= 0.50f);

    private static (string? Name, float Score) VerifyWan(PixelImage image, Coverage cover, Template[] templates,
        (float Score, int Template, int X, int Y, int W, int H)[] coarse)
    {
        float bestCoarse = float.NegativeInfinity;
        for (int i = 0; i < coarse.Length; i++)
            if (templates[coarse[i].Template].Name.EndsWith('萬') && coarse[i].Score > bestCoarse)
                bestCoarse = coarse[i].Score;

        float bestTop = float.NegativeInfinity;
        float secondTop = float.NegativeInfinity;
        float bestFine = float.NegativeInfinity;
        string? bestName = null;
        for (int i = 0; i < coarse.Length; i++)
        {
            Template template = templates[coarse[i].Template];
            if (!template.Name.EndsWith('萬') || coarse[i].Score < bestCoarse - 0.22f) continue;
            var fine = FineScoreFast(image, cover, template, coarse[i]);
            float topBest = TopHalfScore(image, template, fine);
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                var at = (fine.Score, fine.Template, fine.X + dx, fine.Y + dy, fine.W, fine.H);
                float top = TopHalfScore(image, template, at);
                if (top > topBest) topBest = top;
            }
            if (topBest > bestTop)
            {
                secondTop = bestTop;
                bestTop = topBest;
                bestFine = fine.Score;
                bestName = template.Name;
            }
            else if (topBest > secondTop)
            {
                secondTop = topBest;
            }
        }
        if (bestName is null || !IsConfidentWanTop(bestTop, secondTop, bestFine, dense: false)) return default;
        return (bestName, bestTop);
    }

    private static (float Score, int Template, int X, int Y, int W, int H)[] CoarseScoresFast(
        PixelImage image, Rectangle bounds, Template[] templates, FaceKind kind)
    {
        var index = new List<int>(templates.Length);
        for (int t = 0; t < templates.Length; t++)
            if (FitsKind(kind, templates[t].Name)) index.Add(t);
        if (index.Count == 0) return [];

        var best = new (float Score, int Template, int X, int Y, int W, int H)[index.Count];
        for (int i = 0; i < index.Count; i++)
            best[i] = (-2f, index[i], bounds.X, bounds.Y, bounds.Width, bounds.Height);

        const int cols = SmallCols, rows = SmallRows;
        Span<float> obs = stackalloc float[cols * rows * 3];
        for (int dy = -3; dy <= 3; dy += 3)
        for (int dx = -3; dx <= 3; dx += 3)
        {
            int x = bounds.X + dx, y = bounds.Y + dy;
            float energy = SampleSmall(image, x, y, bounds.Width, bounds.Height, obs);
            if (energy < 1e-3f) continue;
            for (int i = 0; i < index.Count; i++)
            {
                float score = ScoreSmall(obs, energy, templates[index[i]]);
                if (score > best[i].Score)
                    best[i] = (score, index[i], x, y, bounds.Width, bounds.Height);
            }
        }
        float top = -2f, next = -2f;
        for (int i = 0; i < best.Length; i++)
        {
            if (best[i].Score > top) { next = top; top = best[i].Score; }
            else if (best[i].Score > next) next = best[i].Score;
        }
        if (top >= 0.55f && top - next >= 0.04f)
            return best;

        ReadOnlySpan<float> scales = [0.92f, 1.00f, 1.08f];
        foreach (float scale in scales)
        {
            int tw = Math.Max(12, (int)Math.Round(bounds.Width * scale));
            int th = Math.Max(16, (int)Math.Round(bounds.Height * scale));
            for (int dy = -6; dy <= 6; dy += 3)
            for (int dx = -6; dx <= 6; dx += 3)
            {
                int x = bounds.X + (bounds.Width - tw) / 2 + dx;
                int y = bounds.Y + (bounds.Height - th) / 2 + dy;
                float energy = SampleSmall(image, x, y, tw, th, obs);
                if (energy < 1e-3f) continue;
                for (int i = 0; i < index.Count; i++)
                {
                    float score = ScoreSmall(obs, energy, templates[index[i]]);
                    if (score > best[i].Score)
                        best[i] = (score, index[i], x, y, tw, th);
                }
            }
        }
        return best;
    }

    private static (float Score, int Template, int X, int Y, int W, int H) FineScoreFast(
        PixelImage image, Coverage cover, Template template,
        (float Score, int Template, int X, int Y, int W, int H) hint)
    {
        float best = -2f;
        int bestX = hint.X, bestY = hint.Y, bestW = hint.W, bestH = hint.H;
        for (int tw = Math.Max(16, hint.W - 2); tw <= hint.W + 2; tw += 2)
        {
            int th = Math.Max(20, (int)Math.Round(tw * template.Height / (double)template.Width));
            byte[] scaled = template.Scale(tw, th);
            for (int y = hint.Y - 3; y <= hint.Y + 3; y += 2)
            for (int x = hint.X - 3; x <= hint.X + 3; x += 2)
            {
                float score = MaskedNccHalf(image, cover, x, y, tw, th, scaled);
                if (score > best)
                {
                    best = score;
                    bestX = x; bestY = y; bestW = tw; bestH = th;
                }
            }
        }
        for (int y = bestY - 1; y <= bestY + 1; y++)
        for (int x = bestX - 1; x <= bestX + 1; x++)
        {
            byte[] scaled = template.Scale(bestW, bestH);
            float score = MaskedNccHalf(image, cover, x, y, bestW, bestH, scaled);
            if (score > best)
            {
                best = score;
                bestX = x; bestY = y;
            }
        }
        return (best, hint.Template, bestX, bestY, bestW, bestH);
    }

    private static float MaskedNccHalf(PixelImage image, Coverage cover,
        int x, int y, int w, int h, byte[] scaled)
    {
        int sumR = 0, sumG = 0, sumB = 0, tR = 0, tG = 0, tB = 0;
        long sumRR = 0, sumGG = 0, sumBB = 0, tRR = 0, tGG = 0, tBB = 0, dot = 0;
        int count = 0;
        bool masked = cover.Masked;
        bool inside = x >= 0 && y >= 0 && x + w <= image.Width && y + h <= image.Height;
        byte[] raw = image.RawPixels;
        int stride = image.Stride;
        for (int row = 0; row < h; row += 2)
        for (int col = 0; col < w; col += 2)
        {
            int px = x + col, py = y + row;
            if (masked && cover.Contains(px, py)) continue;
            if (!inside && ((uint)px >= (uint)image.Width || (uint)py >= (uint)image.Height)) continue;
            int pi = py * stride + px * 3;
            int pb = raw[pi], pg = raw[pi + 1], pr = raw[pi + 2];
            int ti = (row * w + col) * 3;
            int tr = scaled[ti], tg = scaled[ti + 1], tb = scaled[ti + 2];
            sumR += pr; sumG += pg; sumB += pb;
            tR += tr; tG += tg; tB += tb;
            sumRR += pr * pr; sumGG += pg * pg; sumBB += pb * pb;
            tRR += tr * tr; tGG += tg * tg; tBB += tb * tb;
            dot += pr * tr + pg * tg + pb * tb;
            count++;
        }
        if (count < w * h * 0.12) return -1f;

        double obsEnergy = sumRR + sumGG + sumBB - (sumR * (double)sumR + sumG * (double)sumG + sumB * (double)sumB) / count;
        double tplEnergy = tRR + tGG + tBB - (tR * (double)tR + tG * (double)tG + tB * (double)tB) / count;
        double centered = dot - (sumR * (double)tR + sumG * (double)tG + sumB * (double)tB) / count;
        double denom = Math.Sqrt(Math.Max(0, obsEnergy) * Math.Max(0, tplEnergy));
        return denom < 1e-3 ? -1f : (float)(centered / denom);
    }

    private static (string? Name, float Score, bool Dense) Match(PixelImage image, Coverage cover, Template[] templates)
    {
        Rectangle bounds = cover.Face;
        if (bounds.Width < 16 || bounds.Height < 20) return default;

        var coarse = CoarseScores(image, bounds, templates, cover.Kind);
        if (coarse.Length == 0) return default;
        Array.Sort(coarse, (a, b) => b.Score.CompareTo(a.Score));

        int keep = Math.Min(5, coarse.Length);
        var refined = new (float Score, int Template, int X, int Y, int W, int H)[keep];
        for (int i = 0; i < keep; i++)
            refined[i] = FineScoreFast(image, cover, templates[coarse[i].Template], coarse[i]);
        Array.Sort(refined, (a, b) => b.Score.CompareTo(a.Score));
        bool dense = cover.Kind == FaceKind.Regular && (refined[0].Score < 0.55f || refined[0].Score - refined[1].Score < 0.03f
            || templates[refined[0].Template].Name.EndsWith('萬')
            || (refined.Length > 1 && templates[refined[1].Template].Name.EndsWith('萬'))
            || !FitsKind(cover.Kind, templates[refined[0].Template].Name));
        if (dense)
        {
            for (int i = 0; i < keep; i++)
            {
                int templateIndex = coarse[i].Template;
                refined[i] = FineScore(image, cover, templates[templateIndex], coarse[i], dense: true);
            }
            Array.Sort(refined, (a, b) => b.Score.CompareTo(a.Score));
        }

        if (refined[0].Score < 0.40f) return (null, 0, dense);

        int winner = 0;
        string bestName = templates[refined[0].Template].Name;
        float best = refined[0].Score;
        float second = refined.Length > 1 ? refined[1].Score : -1f;
        if (bestName.EndsWith('萬') || (refined.Length > 1 && templates[refined[1].Template].Name.EndsWith('萬')))
        {
            float bestTop = float.NegativeInfinity;
            float secondTop = float.NegativeInfinity;
            float bestFine = float.NegativeInfinity;
            for (int i = 0; i < refined.Length; i++)
            {
                string name = templates[refined[i].Template].Name;
                if (!name.EndsWith('萬')) continue;
                float top = TopHalfScore(image, templates[refined[i].Template], refined[i]);
                if (top > bestTop)
                {
                    secondTop = bestTop;
                    bestTop = top;
                    bestFine = refined[i].Score;
                    winner = i;
                }
                else if (top > secondTop)
                {
                    secondTop = top;
                }
            }
            if (!IsConfidentWanTop(bestTop, secondTop, bestFine, dense: true)) return (null, 0, dense);
            bestName = templates[refined[winner].Template].Name;
            best = bestTop;
        }
        else if (best < 0.40f || best - second < 0.012f)
        {
            return (null, 0, dense);
        }

        if (!FitsKind(cover.Kind, bestName)) return (null, 0, dense);
        return (bestName, best, dense);
    }

    private static bool FitsKind(FaceKind kind, string name)
    {
        bool flower = name is "梅" or "兰" or "菊" or "竹";
        bool season = name is "春" or "夏" or "秋" or "冬";
        return kind switch
        {
            FaceKind.Green => flower,
            FaceKind.Amber => season,
            FaceKind.Regular => !flower && !season,
            _ => false
        };
    }

    private static (float Score, int Template, int X, int Y, int W, int H)[] CoarseWan(
        PixelImage image, Rectangle bounds, Template[] templates)
    {
        var index = new List<int>(9);
        for (int t = 0; t < templates.Length; t++)
            if (templates[t].Name.EndsWith('萬')) index.Add(t);
        if (index.Count == 0) return [];

        var best = new (float Score, int Template, int X, int Y, int W, int H)[index.Count];
        for (int i = 0; i < index.Count; i++)
            best[i] = (-2f, index[i], bounds.X, bounds.Y, bounds.Width, bounds.Height);

        const int cols = SmallCols, rows = SmallRows;
        Span<float> obs = stackalloc float[cols * rows * 3];
        ReadOnlySpan<float> scales = [0.84f, 0.94f, 1.02f, 1.12f];
        foreach (float scale in scales)
        {
            int tw = Math.Max(12, (int)Math.Round(bounds.Width * scale));
            int th = Math.Max(16, (int)Math.Round(bounds.Height * scale));
            for (int dy = -10; dy <= 10; dy += 3)
            for (int dx = -8; dx <= 8; dx += 3)
            {
                int x = bounds.X + (bounds.Width - tw) / 2 + dx;
                int y = bounds.Y + (bounds.Height - th) / 2 + dy;
                float energy = SampleSmall(image, x, y, tw, th, obs);
                if (energy < 1e-3f) continue;
                for (int i = 0; i < index.Count; i++)
                {
                    float score = ScoreSmall(obs, energy, templates[index[i]]);
                    if (score > best[i].Score)
                        best[i] = (score, index[i], x, y, tw, th);
                }
            }
        }
        return best;
    }

    private static (float Score, int Template, int X, int Y, int W, int H)[] CoarseScores(
        PixelImage image, Rectangle bounds, Template[] templates, FaceKind kind)
    {
        var index = new List<int>(templates.Length);
        for (int t = 0; t < templates.Length; t++)
            if (FitsKind(kind, templates[t].Name)) index.Add(t);
        if (index.Count == 0) return [];

        var best = new (float Score, int Template, int X, int Y, int W, int H)[index.Count];
        for (int i = 0; i < index.Count; i++)
            best[i] = (-2f, index[i], bounds.X, bounds.Y, bounds.Width, bounds.Height);

        const int cols = SmallCols, rows = SmallRows;
        Span<float> obs = stackalloc float[cols * rows * 3];
        ReadOnlySpan<float> scales = [0.84f, 0.94f, 1.02f, 1.12f];
        foreach (float scale in scales)
        {
            int tw = Math.Max(12, (int)Math.Round(bounds.Width * scale));
            int th = Math.Max(16, (int)Math.Round(bounds.Height * scale));
            for (int dy = -10; dy <= 10; dy += 3)
            for (int dx = -8; dx <= 8; dx += 3)
            {
                int x = bounds.X + (bounds.Width - tw) / 2 + dx;
                int y = bounds.Y + (bounds.Height - th) / 2 + dy;
                float energy = SampleSmall(image, x, y, tw, th, obs);
                if (energy < 1e-3f) continue;
                for (int i = 0; i < index.Count; i++)
                {
                    float score = ScoreSmall(obs, energy, templates[index[i]]);
                    if (score > best[i].Score)
                        best[i] = (score, index[i], x, y, tw, th);
                }
            }
        }
        return best;
    }

    private static float SampleSmall(PixelImage image, int x, int y, int w, int h, Span<float> obs)
    {
        const int cols = SmallCols, rows = SmallRows;
        double sumR = 0, sumG = 0, sumB = 0;
        for (int row = 0; row < rows; row++)
        for (int col = 0; col < cols; col++)
        {
            int px = x + (col * 2 + 1) * w / (cols * 2);
            int py = y + (row * 2 + 1) * h / (rows * 2);
            Rgb p = (uint)px < (uint)image.Width && (uint)py < (uint)image.Height
                ? image.GetUnchecked(px, py) : image[px, py];
            int i = (row * cols + col) * 3;
            obs[i] = p.Red;
            obs[i + 1] = p.Green;
            obs[i + 2] = p.Blue;
            sumR += p.Red; sumG += p.Green; sumB += p.Blue;
        }

        float meanR = (float)(sumR / (cols * rows));
        float meanG = (float)(sumG / (cols * rows));
        float meanB = (float)(sumB / (cols * rows));
        double energy = 0;
        for (int i = 0; i < cols * rows; i++)
        {
            obs[i * 3] -= meanR;
            obs[i * 3 + 1] -= meanG;
            obs[i * 3 + 2] -= meanB;
            energy += obs[i * 3] * obs[i * 3] + obs[i * 3 + 1] * obs[i * 3 + 1] + obs[i * 3 + 2] * obs[i * 3 + 2];
        }
        return (float)energy;
    }

    private static float ScoreSmall(ReadOnlySpan<float> obs, float obsEnergy, Template template)
    {
        ReadOnlySpan<float> tpl = template.Small;
        double dot = 0;
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int width = Vector<float>.Count;
            var sum = Vector<float>.Zero;
            for (; i <= obs.Length - width; i += width)
                sum += new Vector<float>(obs.Slice(i, width)) * new Vector<float>(tpl.Slice(i, width));
            for (int lane = 0; lane < width; lane++)
                dot += sum[lane];
        }
        for (; i < obs.Length; i++)
            dot += obs[i] * tpl[i];
        double denom = Math.Sqrt(obsEnergy * template.SmallEnergy);
        return denom < 1e-3 ? -1f : (float)(dot / denom);
    }

    private static (float Score, int Template, int X, int Y, int W, int H) FineScore(
        PixelImage image, Coverage cover, Template template,
        (float Score, int Template, int X, int Y, int W, int H) hint, bool dense)
    {
        float best = -2f;
        int bestX = hint.X, bestY = hint.Y, bestW = hint.W, bestH = hint.H;
        int widthPad = dense ? 3 : 2;
        int step = dense ? 1 : 2;
        for (int tw = Math.Max(16, hint.W - widthPad); tw <= hint.W + widthPad; tw += step)
        {
            int th = Math.Max(20, (int)Math.Round(tw * template.Height / (double)template.Width));
            byte[] scaled = template.Scale(tw, th);
            for (int y = hint.Y - 4; y <= hint.Y + 4; y += step)
            for (int x = hint.X - 4; x <= hint.X + 4; x += step)
            {
                float score = MaskedNcc(image, cover, x, y, tw, th, scaled);
                if (score > best)
                {
                    best = score;
                    bestX = x; bestY = y; bestW = tw; bestH = th;
                }
            }
        }
        if (!dense)
        {
            for (int tw = Math.Max(16, bestW - 1); tw <= bestW + 1; tw++)
            {
                int th = Math.Max(20, (int)Math.Round(tw * template.Height / (double)template.Width));
                byte[] scaled = template.Scale(tw, th);
                for (int y = bestY - 1; y <= bestY + 1; y++)
                for (int x = bestX - 1; x <= bestX + 1; x++)
                {
                    float score = MaskedNcc(image, cover, x, y, tw, th, scaled);
                    if (score > best)
                    {
                        best = score;
                        bestX = x; bestY = y; bestW = tw; bestH = th;
                    }
                }
            }
        }
        return (best, hint.Template, bestX, bestY, bestW, bestH);
    }

    private static float TopHalfScore(PixelImage image, Template template,
        (float Score, int Template, int X, int Y, int W, int H) place)
    {
        int th = Math.Max(8, place.H / 2);
        byte[] scaled = template.Scale(place.W, place.H);
        return MaskedNcc(image, Coverage.None, place.X, place.Y, place.W, th, scaled);
    }

    private static float MaskedNcc(PixelImage image, Coverage cover,
        int x, int y, int w, int h, byte[] scaled)
    {
        double sumR = 0, sumG = 0, sumB = 0, tR = 0, tG = 0, tB = 0;
        double sumRR = 0, sumGG = 0, sumBB = 0, tRR = 0, tGG = 0, tBB = 0;
        double dot = 0;
        int count = 0;
        bool masked = cover.Masked;
        bool inside = x >= 0 && y >= 0 && x + w <= image.Width && y + h <= image.Height;
        for (int row = 0; row < h; row++)
        for (int col = 0; col < w; col++)
        {
            int px = x + col, py = y + row;
            if (masked && cover.Contains(px, py)) continue;
            if (!inside && (px < 0 || py < 0 || px >= image.Width || py >= image.Height)) continue;
            Rgb p = image.GetUnchecked(px, py);
            int ti = (row * w + col) * 3;
            int tr = scaled[ti], tg = scaled[ti + 1], tb = scaled[ti + 2];
            sumR += p.Red; sumG += p.Green; sumB += p.Blue;
            tR += tr; tG += tg; tB += tb;
            sumRR += p.Red * p.Red; sumGG += p.Green * p.Green; sumBB += p.Blue * p.Blue;
            tRR += tr * tr; tGG += tg * tg; tBB += tb * tb;
            dot += p.Red * tr + p.Green * tg + p.Blue * tb;
            count++;
        }
        if (count < w * h * 0.55) return -1f;

        double obsEnergy = sumRR + sumGG + sumBB - (sumR * sumR + sumG * sumG + sumB * sumB) / count;
        double tplEnergy = tRR + tGG + tBB - (tR * tR + tG * tG + tB * tB) / count;
        double centered = dot - (sumR * tR + sumG * tG + sumB * tB) / count;
        double denom = Math.Sqrt(Math.Max(0, obsEnergy) * Math.Max(0, tplEnergy));
        return denom < 1e-3 ? -1f : (float)(centered / denom);
    }

    private readonly struct Coverage
    {
        private readonly int[]? owner;
        private readonly int width;
        private readonly int height;

        private Coverage(int[]? owner, int width, int height)
        {
            this.owner = owner;
            this.width = width;
            this.height = height;
        }

        public static Coverage None => new(null, 0, 0);

        public Rectangle Face { get; private init; }
        public FaceKind Kind { get; private init; }

        public int Index { get; private init; } = -1;
        public bool Masked { get; private init; }

        public static Coverage Build(PixelImage image, List<Face> faces)
        {
            var owner = new int[image.Width * image.Height];
            Array.Fill(owner, -1);
            for (int i = 0; i < faces.Count; i++)
            {
                Rectangle other = faces[i].Bounds;
                int left = Math.Max(0, other.Left);
                int top = Math.Max(0, other.Top);
                int right = Math.Min(image.Width, other.Right);
                int bottom = Math.Min(image.Height, other.Bottom);
                for (int y = top; y < bottom; y++)
                for (int x = left; x < right; x++)
                {
                    int at = y * image.Width + x;
                    owner[at] = owner[at] == -1 ? i : -2;
                }
            }
            return new Coverage(owner, image.Width, image.Height);
        }

        public Coverage ForFace(Face face, int index)
        {
            bool masked = false;
            if (owner is not null)
            {
                Rectangle bounds = face.Bounds;
                int left = Math.Max(0, bounds.Left - 12);
                int top = Math.Max(0, bounds.Top - 12);
                int right = Math.Min(width, bounds.Right + 12);
                int bottom = Math.Min(height, bounds.Bottom + 12);
                for (int y = top; y < bottom && !masked; y++)
                for (int x = left; x < right; x++)
                {
                    int at = owner[y * width + x];
                    if (at != -1 && at != index) { masked = true; break; }
                }
            }
            return new Coverage(owner, width, height) { Face = face.Bounds, Kind = face.Kind, Index = index, Masked = masked };
        }

        public bool Contains(int x, int y)
        {
            if (owner is null || x < 0 || y < 0 || x >= width || y >= height) return false;
            int at = owner[y * width + x];
            return at != -1 && at != Index;
        }
    }

    private static Template[]? Load(Theme theme, bool large)
    {
        lock (Gate)
        {
            var key = (theme, large);
            if (Cache.TryGetValue(key, out Template[]? cached)) return cached;
            Template[]? built = Build(theme, large);
            Cache[key] = built;
            return built;
        }
    }

    private static Template[]? Build(Theme theme, bool large)
    {
        int themeIndex = theme switch
        {
            Theme.Underwater => 1,
            Theme.Tranquility => 2,
            Theme.AutumnGlade => 3,
            Theme.Cosmos => 4,
            _ => 0
        };
        if (themeIndex == 0) return null;

        byte[]? atlasBytes = GameArchive.Read($"tilesets/theme{themeIndex}/tiles/atlas0.dds");
        byte[]? indexBytes = GameArchive.Read($"tilesets/theme{themeIndex}/tiles/atlas.xatlasindex");
        if (atlasBytes is null || indexBytes is null) return null;
        if (!DecodeDxt5(atlasBytes, out int atlasW, out int atlasH, out byte[] atlas)) return null;

        Dictionary<string, AtlasItem> items = ParseAtlas(Encoding.UTF8.GetString(indexBytes));
        var templates = new List<Template>(42);
        for (int i = 1; i <= 42; i++)
        {
            string iconName = large ? $"icon_lp{i:00}" : $"icon{i:00}";
            if (!items.ContainsKey(iconName)) iconName = $"icon{i:00}";
            string blockName = i is >= 32 and <= 35 ? "block_wild01" : i is >= 36 and <= 39 ? "block_wild02" : "block_normal";
            if (!items.TryGetValue(iconName, out AtlasItem icon) || !items.TryGetValue(blockName, out AtlasItem block))
                continue;
            Template? template = Compose(atlas, atlasW, atlasH, block, icon, Names[i]);
            if (template is not null) templates.Add(template);
        }
        return templates.Count >= 30 ? templates.ToArray() : null;
    }

    private static Template? Compose(byte[] atlas, int atlasW, int atlasH, AtlasItem block, AtlasItem icon, string name)
    {
        int canvasW = Math.Max(block.SrcWidth, 1);
        int canvasH = Math.Max(block.SrcHeight, 1);
        var canvas = new byte[canvasW * canvasH * 4];
        Blit(atlas, atlasW, atlasH, block, canvas, canvasW, canvasH);
        Blit(atlas, atlasW, atlasH, icon, canvas, canvasW, canvasH);

        int blockX = Center(block.SrcWidth, block.OffsetX, block.Width);
        int blockY = Center(block.SrcHeight, block.OffsetY, block.Height);
        int left = blockX + 2;
        int top = blockY + 2;
        int right = blockX + block.Width - 10;
        int bottom = blockY + block.Height - 12;
        if (right - left < 16 || bottom - top < 20) return null;
        if (left < 0 || top < 0 || right > canvasW || bottom > canvasH) return null;

        int w = right - left, h = bottom - top;
        var rgb = new byte[w * h * 3];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            int src = ((top + y) * canvasW + left + x) * 4;
            int dst = (y * w + x) * 3;
            int a = canvas[src + 3];
            rgb[dst] = (byte)((canvas[src] * a + 245 * (255 - a)) / 255);
            rgb[dst + 1] = (byte)((canvas[src + 1] * a + 245 * (255 - a)) / 255);
            rgb[dst + 2] = (byte)((canvas[src + 2] * a + 245 * (255 - a)) / 255);
        }
        return new Template(name, w, h, rgb);
    }

    private static void Blit(byte[] atlas, int atlasW, int atlasH, AtlasItem item, byte[] canvas, int canvasW, int canvasH)
    {
        int dx = Center(item.SrcWidth, item.OffsetX, item.Width);
        int dy = Center(item.SrcHeight, item.OffsetY, item.Height);
        for (int y = 0; y < item.Height; y++)
        for (int x = 0; x < item.Width; x++)
        {
            int sx = item.X + x, sy = item.Y + y;
            int tx = dx + x, ty = dy + y;
            if (sx < 0 || sy < 0 || sx >= atlasW || sy >= atlasH) continue;
            if (tx < 0 || ty < 0 || tx >= canvasW || ty >= canvasH) continue;
            int si = (sy * atlasW + sx) * 4;
            int di = (ty * canvasW + tx) * 4;
            int a = atlas[si + 3];
            if (a == 0) continue;
            int inv = 255 - a;
            canvas[di] = (byte)((atlas[si] * a + canvas[di] * inv) / 255);
            canvas[di + 1] = (byte)((atlas[si + 1] * a + canvas[di + 1] * inv) / 255);
            canvas[di + 2] = (byte)((atlas[si + 2] * a + canvas[di + 2] * inv) / 255);
            canvas[di + 3] = (byte)(a + canvas[di + 3] * inv / 255);
        }
    }

    private static int Center(int src, float offset, int size)
        => (int)Math.Round(src / 2f + offset - size / 2f);

    private static Dictionary<string, AtlasItem> ParseAtlas(string xml)
    {
        var items = new Dictionary<string, AtlasItem>(StringComparer.OrdinalIgnoreCase);
        string[] blocks = xml.Split("<group type=\"Sgi::Graphics::Atlas::SubImage\">", StringSplitOptions.None);
        for (int i = 1; i < blocks.Length; i++)
        {
            string block = blocks[i];
            string? filename = ReadTag(block, "string", "filename");
            if (filename is null) continue;
            string key = filename.Replace('\\', '/').Split('/')[^1];
            items[key] = new AtlasItem(
                ReadInt(block, "x"), ReadInt(block, "y"),
                ReadInt(block, "width"), ReadInt(block, "height"),
                ReadFloat(block, "offsetX"), ReadFloat(block, "offsetY"),
                ReadInt(block, "srcWidth"), ReadInt(block, "srcHeight"));
        }
        return items;
    }

    private static string? ReadTag(string block, string tag, string name)
    {
        string open = $"<{tag} name=\"{name}\">";
        int start = block.IndexOf(open, StringComparison.Ordinal);
        if (start < 0) return null;
        start += open.Length;
        int end = block.IndexOf('<', start);
        return end < 0 ? null : block[start..end];
    }

    private static int ReadInt(string block, string name)
        => int.TryParse(ReadTag(block, "int", name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;

    private static float ReadFloat(string block, string name)
        => float.TryParse(ReadTag(block, "float", name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0;

    private static bool DecodeDxt5(byte[] dds, out int width, out int height, out byte[] rgba)
    {
        width = height = 0;
        rgba = [];
        if (dds.Length < 128 || dds[0] != (byte)'D' || dds[1] != (byte)'D' || dds[2] != (byte)'S' || dds[3] != (byte)' ')
            return false;
        height = BitConverter.ToInt32(dds, 12);
        width = BitConverter.ToInt32(dds, 16);
        if (width <= 0 || height <= 0 || width > 4096 || height > 4096) return false;
        if (dds[84] != (byte)'D' || dds[85] != (byte)'X' || dds[86] != (byte)'T' || dds[87] != (byte)'5')
            return false;

        int blocksX = (width + 3) / 4;
        int blocksY = (height + 3) / 4;
        int needed = 128 + blocksX * blocksY * 16;
        if (dds.Length < needed) return false;

        rgba = new byte[width * height * 4];
        Span<byte> alpha = stackalloc byte[8];
        Span<byte> colors = stackalloc byte[16];
        int offset = 128;
        for (int by = 0; by < blocksY; by++)
        for (int bx = 0; bx < blocksX; bx++)
        {
            byte a0 = dds[offset];
            byte a1 = dds[offset + 1];
            alpha[0] = a0;
            alpha[1] = a1;
            if (a0 > a1)
            {
                for (int i = 1; i <= 6; i++)
                    alpha[i + 1] = (byte)(((7 - i) * a0 + i * a1) / 7);
            }
            else
            {
                for (int i = 1; i <= 4; i++)
                    alpha[i + 1] = (byte)(((5 - i) * a0 + i * a1) / 5);
                alpha[6] = 0;
                alpha[7] = 255;
            }

            ulong alphaBits = 0;
            for (int i = 0; i < 6; i++)
                alphaBits |= (ulong)dds[offset + 2 + i] << (8 * i);

            ushort c0 = BitConverter.ToUInt16(dds, offset + 8);
            ushort c1 = BitConverter.ToUInt16(dds, offset + 10);
            Decode565(c0, colors, 0);
            Decode565(c1, colors, 4);
            for (int c = 0; c < 3; c++)
            {
                colors[8 + c] = (byte)((2 * colors[c] + colors[4 + c]) / 3);
                colors[12 + c] = (byte)((colors[c] + 2 * colors[4 + c]) / 3);
            }
            colors[11] = 255;
            colors[15] = 255;
            uint colorBits = BitConverter.ToUInt32(dds, offset + 12);
            offset += 16;

            for (int py = 0; py < 4; py++)
            for (int px = 0; px < 4; px++)
            {
                int x = bx * 4 + px, y = by * 4 + py;
                if (x >= width || y >= height) continue;
                int pixel = py * 4 + px;
                int alphaIndex = (int)((alphaBits >> (3 * pixel)) & 7);
                int colorIndex = (int)((colorBits >> (2 * pixel)) & 3);
                int dst = (y * width + x) * 4;
                rgba[dst] = colors[colorIndex * 4];
                rgba[dst + 1] = colors[colorIndex * 4 + 1];
                rgba[dst + 2] = colors[colorIndex * 4 + 2];
                rgba[dst + 3] = alpha[alphaIndex];
            }
        }
        return true;
    }

    private static void Decode565(ushort color, Span<byte> dest, int offset)
    {
        int r = (color >> 11) & 31;
        int g = (color >> 5) & 63;
        int b = color & 31;
        dest[offset] = (byte)((r << 3) | (r >> 2));
        dest[offset + 1] = (byte)((g << 2) | (g >> 4));
        dest[offset + 2] = (byte)((b << 3) | (b >> 2));
        dest[offset + 3] = 255;
    }

    private readonly record struct AtlasItem(int X, int Y, int Width, int Height, float OffsetX, float OffsetY, int SrcWidth, int SrcHeight);

    private sealed class Template
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(int W, int H), byte[]> scaled = [];

        public Template(string name, int width, int height, byte[] rgb)
        {
            Name = name;
            Width = width;
            Height = height;
            Rgb = rgb;
            Small = new float[SmallCols * SmallRows * 3];
            double sumR = 0, sumG = 0, sumB = 0;
            for (int row = 0; row < SmallRows; row++)
            for (int col = 0; col < SmallCols; col++)
            {
                int x0 = col * width / SmallCols, x1 = Math.Max(x0 + 1, (col + 1) * width / SmallCols);
                int y0 = row * height / SmallRows, y1 = Math.Max(y0 + 1, (row + 1) * height / SmallRows);
                int r = 0, g = 0, b = 0, n = 0;
                for (int y = y0; y < y1 && y < height; y++)
                for (int x = x0; x < x1 && x < width; x++)
                {
                    int i = (y * width + x) * 3;
                    r += rgb[i]; g += rgb[i + 1]; b += rgb[i + 2]; n++;
                }
                int o = (row * SmallCols + col) * 3;
                Small[o] = r / (float)n;
                Small[o + 1] = g / (float)n;
                Small[o + 2] = b / (float)n;
                sumR += Small[o]; sumG += Small[o + 1]; sumB += Small[o + 2];
            }
            float meanR = (float)(sumR / (SmallCols * SmallRows));
            float meanG = (float)(sumG / (SmallCols * SmallRows));
            float meanB = (float)(sumB / (SmallCols * SmallRows));
            double energy = 0;
            for (int i = 0; i < SmallCols * SmallRows; i++)
            {
                Small[i * 3] -= meanR;
                Small[i * 3 + 1] -= meanG;
                Small[i * 3 + 2] -= meanB;
                energy += Small[i * 3] * Small[i * 3] + Small[i * 3 + 1] * Small[i * 3 + 1] + Small[i * 3 + 2] * Small[i * 3 + 2];
            }
            SmallEnergy = energy;
        }

        public string Name { get; }
        public int Width { get; }
        public int Height { get; }
        public byte[] Rgb { get; }
        public float[] Small { get; }
        public double SmallEnergy { get; }

        public byte[] Scale(int width, int height)
        {
            if (scaled.TryGetValue((width, height), out byte[]? cached)) return cached;
            var dest = new byte[width * height * 3];
            for (int y = 0; y < height; y++)
            {
                float sy = (y + 0.5f) * Height / height - 0.5f;
                int y0 = Math.Clamp((int)Math.Floor(sy), 0, Height - 1);
                int y1 = Math.Min(Height - 1, y0 + 1);
                float fy = Math.Clamp(sy - y0, 0, 1);
                for (int x = 0; x < width; x++)
                {
                    float sx = (x + 0.5f) * Width / width - 0.5f;
                    int x0 = Math.Clamp((int)Math.Floor(sx), 0, Width - 1);
                    int x1 = Math.Min(Width - 1, x0 + 1);
                    float fx = Math.Clamp(sx - x0, 0, 1);
                    int d = (y * width + x) * 3;
                    for (int c = 0; c < 3; c++)
                    {
                        float v00 = Rgb[(y0 * Width + x0) * 3 + c];
                        float v10 = Rgb[(y0 * Width + x1) * 3 + c];
                        float v01 = Rgb[(y1 * Width + x0) * 3 + c];
                        float v11 = Rgb[(y1 * Width + x1) * 3 + c];
                        float v0 = v00 + (v10 - v00) * fx;
                        float v1 = v01 + (v11 - v01) * fx;
                        dest[d + c] = (byte)Math.Clamp((int)Math.Round(v0 + (v1 - v0) * fy), 0, 255);
                    }
                }
            }
            return scaled.GetOrAdd((width, height), dest);
        }
    }
}
