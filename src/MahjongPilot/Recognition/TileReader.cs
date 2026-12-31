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
            var coverFace = boardCover.ForFace(face, i);
            var key = new FaceKey(theme, style == TileStyle.Large, face.Bounds, face.Kind, face.Available, coverFace.MaskHash, Hash(image, face.Bounds));
            if (Named.TryGetValue(key, out var cached))
            {
                named[i] = cached;
                return;
            }
            bool excludeOneWan = theme == Theme.Tranquility && style != TileStyle.Large
                && face.Available && HasTallWanRank(image, face.Bounds, coverFace);
            var matched = MatchFast(image, coverFace, templates, excludeOneWan);
            if (matched.Name is null)
                matched = Match(image, coverFace, templates, excludeOneWan);
            if (matched.Name is null && face.Available)
                matched = MatchMaskedAll(image, coverFace, templates, excludeOneWan);
            named[i] = (matched.Name, matched.Score);
            if (Named.Count > 4096) Named.Clear();
            Named[key] = named[i];
        });

        for (int i = 0; i < faces.Count; i++)
        {
            Face face = faces[i];
            if (face.Kind is FaceKind.Gold or FaceKind.Lightning or FaceKind.Dark) continue;
            string? name = named[i].Name;
            float score = named[i].Score;
            Coverage? lazyCover = null;
            if (theme == Theme.Tranquility && style != TileStyle.Large
                && name is not null && !name.EndsWith('萬'))
            {
                lazyCover ??= boardCover.ForFace(face, i);
                if (LooksLikeWanInk(image, face.Bounds, lazyCover.Value))
                {
                    bool excludeOneWan = face.Available && HasTallWanRank(image, face.Bounds, lazyCover.Value);
                    var wanCandidates = CoarseWan(image, lazyCover.Value, templates);
                    var verifiedWan = VerifyWan(image, lazyCover.Value, templates, wanCandidates, excludeOneWan);
                    if (verifiedWan.Name is not null)
                    {
                        name = verifiedWan.Name;
                        score = verifiedWan.Score;
                    }
                }
            }
            if (theme == Theme.Tranquility && style != TileStyle.Large && face.Available)
            {
                if (face.Kind == FaceKind.Regular)
                {
                    bool isWanCandidate = name is not null && name.EndsWith('萬');
                    if (!isWanCandidate && name is null)
                    {
                        lazyCover ??= boardCover.ForFace(face, i);
                        isWanCandidate = LooksLikeWanInk(image, face.Bounds, lazyCover.Value);
                    }
                    if (isWanCandidate && (name is null || name is "一萬" or "二萬" or "三萬"))
                    {
                        lazyCover ??= boardCover.ForFace(face, i);
                        if (ClassifySimpleWan(image, face.Bounds, lazyCover.Value) is { } simpleWan)
                        {
                            name = simpleWan;
                            score = Math.Max(score, 0.78f);
                        }
                    }
                }
                if (name == "六条")
                {
                    lazyCover ??= boardCover.ForFace(face, i);
                    if (HasNineBambooColors(image, face.Bounds, lazyCover.Value)) name = "九条";
                }
                if (name == "一萬")
                {
                    lazyCover ??= boardCover.ForFace(face, i);
                    if (HasTallWanRank(image, face.Bounds, lazyCover.Value)) name = null;
                }
            }
            if (name is not null) faces[i] = face with { Name = name, NameScore = score };
        }
    }

    internal static (string Name, FaceKind Kind, int Width, int Height, byte[] Rgb)[]? LoadTemplatesForTest(Theme theme, bool large = false)
    {
        Template[]? templates = Load(theme, large);
        if (templates is null) return null;
        var result = new (string Name, FaceKind Kind, int Width, int Height, byte[] Rgb)[templates.Length];
        for (int i = 0; i < templates.Length; i++)
        {
            Template t = templates[i];
            FaceKind kind = t.Name is "梅" or "兰" or "菊" or "竹" ? FaceKind.Green
                : t.Name is "春" or "夏" or "秋" or "冬" ? FaceKind.Amber
                : FaceKind.Regular;
            result[i] = (t.Name, kind, t.Width, t.Height, t.Rgb);
        }
        return result;
    }

    internal static float QuickTemplateScore(PixelImage image, Rectangle bounds, FaceKind kind, Theme theme, TileStyle style)
    {
        if (theme == Theme.Auto || bounds.Width < 16 || bounds.Height < 20
            || kind is not (FaceKind.Regular or FaceKind.Amber or FaceKind.Green))
            return float.NaN;
        Template[]? templates = Load(theme, style == TileStyle.Large);
        if (templates is null || templates.Length == 0) return float.NaN;

        Span<float> obs = stackalloc float[SmallCols * SmallRows * 3];
        ReadOnlySpan<(int Dx, int Dy)> regShifts = [(0, 0), (-2, 0), (2, 0), (0, -2), (0, 2)];
        ReadOnlySpan<(int Dx, int Dy)> wildShifts = [(0, 0), (-2, 0), (2, 0), (0, -2), (0, 2), (0, -6), (0, 6)];
        ReadOnlySpan<(int Dx, int Dy)> shifts = kind == FaceKind.Regular ? regShifts : wildShifts;
        float best = -1f;
        for (int si = 0; si < shifts.Length; si++)
        {
            float energy = SampleSmall(image, Coverage.None, bounds.X + shifts[si].Dx, bounds.Y + shifts[si].Dy, bounds.Width, bounds.Height, obs);
            if (energy < 1e-3f) continue;
            for (int t = 0; t < templates.Length; t++)
            {
                if (!FitsKind(kind, templates[t].Name)) continue;
                float score = ScoreSmall(obs, energy, templates[t]);
                if (score > best) best = score;
            }
        }
        return best;
    }

    internal static List<Face> ScanResidualTiles(PixelImage image, Rectangle area, Rectangle boardArea,
        int tileW, int tileH, List<Face> existingFaces, Theme theme, TileStyle style, bool allowGold, CancellationToken token)
    {
        var recovered = new List<Face>();
        if (theme == Theme.Auto || tileW < 24 || tileH < 30) return recovered;
        Template[]? templates = Load(theme, style == TileStyle.Large);
        if (templates is null || templates.Length < 30) return recovered;

        var regIdx = new List<int>(34);
        var amberIdx = new List<int>(4);
        var greenIdx = new List<int>(4);
        for (int t = 0; t < templates.Length; t++)
        {
            if (FitsKind(FaceKind.Amber, templates[t].Name)) amberIdx.Add(t);
            else if (FitsKind(FaceKind.Green, templates[t].Name)) greenIdx.Add(t);
            else if (FitsKind(FaceKind.Regular, templates[t].Name)) regIdx.Add(t);
        }

        int stepX = Math.Max(4, tileW / 9);
        int stepY = Math.Max(4, tileH / 11);
        int xEnd = area.Right - tileW;
        int yEnd = area.Bottom - tileH;
        if (xEnd < area.Left || yEnd < area.Top) return recovered;

        int yCount = (yEnd - area.Top) / stepY + 1;
        int chunks = Math.Min(Environment.ProcessorCount, Math.Max(1, yCount / 6));
        var localHits = new List<(float Score, int Template, int X, int Y, FaceKind Kind)>[chunks];
        double tileArea = tileW * (double)tileH;

        Parallel.For(0, chunks, new ParallelOptions { CancellationToken = token }, chunk =>
        {
            var local = new List<(float Score, int Template, int X, int Y, FaceKind Kind)>();
            Span<float> obs = stackalloc float[SmallCols * SmallRows * 3];
            int yStartIdx = chunk * yCount / chunks;
            int yStopIdx = (chunk + 1) * yCount / chunks;
            for (int yi = yStartIdx; yi < yStopIdx; yi++)
            {
                token.ThrowIfCancellationRequested();
                int y = area.Top + yi * stepY;
                for (int x = area.Left; x <= xEnd; x += stepX)
                {
                    var rect = new Rectangle(x, y, tileW, tileH);
                    if (BoardReader.InControlArea(rect, boardArea) || BoardReader.SitsOnUndoTray(image, rect, boardArea))
                        continue;
                    if (MaxOverlap(existingFaces, rect, tileArea) > 0.30
                        || TotalOverlap(existingFaces, rect, tileArea) > 0.36)
                        continue;

                    FaceKind? kind = PrefilterBrightKind(image, rect, existingFaces, theme, allowGold);
                    if (kind is null) continue;

                    List<int> bucket = kind.Value switch
                    {
                        FaceKind.Amber => amberIdx,
                        FaceKind.Green => greenIdx,
                        _ => regIdx
                    };
                    if (bucket.Count == 0) continue;

                    Coverage cover = Coverage.ForResidual(image, rect, kind.Value, existingFaces);
                    float energy = SampleSmall(image, cover, x, y, tileW, tileH, obs);
                    if (energy < 1e-3f) continue;

                    float best = -1f;
                    int bestT = -1;
                    for (int bi = 0; bi < bucket.Count; bi++)
                    {
                        int t = bucket[bi];
                        float s = ScoreSmall(obs, energy, templates[t]);
                        if (s > best) { best = s; bestT = t; }
                    }
                    float coarseMin = kind.Value == FaceKind.Regular ? 0.48f : 0.34f;
                    if (best >= coarseMin && bestT >= 0)
                        local.Add((best, bestT, x, y, kind.Value));
                }
            }
            localHits[chunk] = local;
        });

        var hits = new List<(float Score, int Template, int X, int Y, FaceKind Kind)>();
        for (int c = 0; c < chunks; c++)
            if (localHits[c] is { Count: > 0 } l) hits.AddRange(l);
        if (hits.Count == 0) return recovered;

        hits.Sort((a, b) => b.Score.CompareTo(a.Score));
        var selected = new List<(float Score, int Template, int X, int Y, FaceKind Kind)>(10);
        for (int i = 0; i < hits.Count && selected.Count < 10; i++)
        {
            var h = hits[i];
            var hr = new Rectangle(h.X, h.Y, tileW, tileH);
            bool dup = false;
            for (int j = 0; j < selected.Count; j++)
            {
                var sr = new Rectangle(selected[j].X, selected[j].Y, tileW, tileH);
                Rectangle hit = Rectangle.Intersect(hr, sr);
                if (hit.Width > 0 && hit.Height > 0 && hit.Width * hit.Height / tileArea > 0.72)
                {
                    dup = true;
                    break;
                }
            }
            if (!dup) selected.Add(h);
        }

        var allFaces = new List<Face>(existingFaces.Count + selected.Count);
        allFaces.AddRange(existingFaces);
        int maxDW = Math.Max(6, tileW / 8);
        int maxDH = Math.Max(8, tileH / 8);

        for (int i = 0; i < selected.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var h = selected[i];
            var coarseRect = new Rectangle(h.X, h.Y, tileW, tileH);
            if (MaxOverlap(allFaces, coarseRect, tileArea) > 0.32) continue;

            Coverage cover = Coverage.ForResidual(image, coarseRect, h.Kind, allFaces);
            bool excludeOneWan = theme == Theme.Tranquility && style != TileStyle.Large
                && HasTallWanRank(image, coarseRect, cover);
            var matched = MatchFast(image, cover, templates, excludeOneWan);
            if (matched.Name is null)
                matched = Match(image, cover, templates, excludeOneWan);
            if (matched.Name is null && (h.Score >= 0.50f || h.Kind != FaceKind.Regular))
                matched = MatchMaskedAll(image, cover, templates, excludeOneWan);

            string? name = matched.Name;
            Rectangle snapped = matched.Bounds;
            if (name is null || snapped.Width < 16 || snapped.Height < 20) continue;
            if (Math.Abs(snapped.Width - tileW) > maxDW || Math.Abs(snapped.Height - tileH) > maxDH) continue;
            if (!boardArea.Contains(snapped)) continue;
            if (BoardReader.InControlArea(snapped, boardArea) || BoardReader.SitsOnUndoTray(image, snapped, boardArea)) continue;
            if (MaxOverlap(allFaces, snapped, snapped.Width * (double)snapped.Height) > 0.32) continue;

            FaceKind? verifiedKind = PrefilterBrightKind(image, snapped, allFaces, theme, allowGold);
            if (verifiedKind != h.Kind) continue;

            Coverage snappedCover = Coverage.ForResidual(image, snapped, h.Kind, allFaces);
            if (theme == Theme.Tranquility && style != TileStyle.Large && !name.EndsWith('萬')
                && LooksLikeWanInk(image, snapped, snappedCover))
            {
                var wanCandidates = CoarseWan(image, snappedCover, templates);
                var verifiedWan = VerifyWan(image, snappedCover, templates, wanCandidates, excludeOneWan, dense: true);
                if (verifiedWan.Name is not null) name = verifiedWan.Name;
            }
            if (theme == Theme.Tranquility && style != TileStyle.Large)
            {
                if (name == "六条" && HasNineBambooColors(image, snapped, snappedCover)) name = "九条";
                if (name == "一萬" && HasTallWanRank(image, snapped, snappedCover)) name = null;
            }
            if (name is null || !FitsKind(h.Kind, name)) continue;

            Template? winTemplate = null;
            for (int t = 0; t < templates.Length; t++)
                if (templates[t].Name == name) { winTemplate = templates[t]; break; }
            if (winTemplate is null) continue;

            byte[] scaled = winTemplate.Scale(snapped.Width, snapped.Height);
            float fullNcc = MaskedNcc(image, snappedCover, snapped.X, snapped.Y, snapped.Width, snapped.Height, scaled);
            float minNcc = h.Kind == FaceKind.Regular ? 0.54f : 0.42f;
            if (fullNcc < minNcc) continue;

            var face = new Face(snapped, h.Kind, true, BoardReader.ReadPattern(image, snapped, style), 160)
            {
                Name = name,
                NameScore = matched.Score
            };
            recovered.Add(face);
            allFaces.Add(face);
        }

        return recovered;

        static double TotalOverlap(List<Face> list, Rectangle rect, double rectArea)
        {
            double total = 0;
            for (int i = 0; i < list.Count; i++)
            {
                Rectangle hit = Rectangle.Intersect(list[i].Bounds, rect);
                if (hit.Width > 0 && hit.Height > 0)
                    total += hit.Width * (double)hit.Height / rectArea;
            }
            return total;
        }

        static double MaxOverlap(List<Face> list, Rectangle rect, double rectArea)
        {
            double max = 0;
            for (int i = 0; i < list.Count; i++)
            {
                Rectangle f = list[i].Bounds;
                Rectangle hit = Rectangle.Intersect(f, rect);
                if (hit.Width <= 0 || hit.Height <= 0) continue;
                double areaHit = hit.Width * (double)hit.Height;
                double ratio = Math.Max(areaHit / rectArea, areaHit / (f.Width * (double)f.Height));
                if (ratio > max) max = ratio;
            }
            return max;
        }

        static FaceKind? PrefilterBrightKind(PixelImage img, Rectangle rect, List<Face> faces, Theme th, bool goldAllowed)
        {
            ReadOnlySpan<int> pct = [14, 38, 62, 86];
            int valid = 0, brightReg = 0, brightAmber = 0, brightGreen = 0;
            for (int yi = 0; yi < pct.Length; yi++)
            {
                int py = rect.Top + rect.Height * pct[yi] / 100;
                if (py < 0 || py >= img.Height) continue;
                for (int xi = 0; xi < pct.Length; xi++)
                {
                    int px = rect.Left + rect.Width * pct[xi] / 100;
                    if (px < 0 || px >= img.Width) continue;
                    bool occluded = false;
                    for (int fi = 0; fi < faces.Count; fi++)
                        if (faces[fi].Bounds.Contains(px, py)) { occluded = true; break; }
                    if (occluded) continue;
                    valid++;
                    var (pk, avail) = BoardReader.Classify(img.GetUnchecked(px, py), th);
                    if (!avail) continue;
                    if (pk == FaceKind.Regular) brightReg++;
                    else if (pk == FaceKind.Amber) brightAmber++;
                    else if (pk == FaceKind.Green) brightGreen++;
                }
            }
            if (valid < 6) return null;
            if (brightAmber >= 3 && brightAmber >= brightReg && brightAmber >= brightGreen)
                return goldAllowed && BoardReader.LooksLikeGoldFace(img, rect) ? null : FaceKind.Amber;
            if (brightGreen >= 3 && brightGreen >= brightReg)
                return FaceKind.Green;
            if (brightReg >= 3)
                return FaceKind.Regular;
            return null;
        }
    }

    private static bool LooksLikeWanInk(PixelImage image, Rectangle face, Coverage cover)
    {
        int topBlue = 0, bottomRed = 0;
        int top = face.Top + face.Height / 8;
        int middle = face.Top + face.Height / 2;
        int bottom = face.Bottom - face.Height / 8;
        bool masked = cover.Masked;
        for (int y = top; y < middle; y++)
        for (int x = face.Left + face.Width / 8; x < face.Right - face.Width / 8; x++)
        {
            if (masked && cover.Contains(x, y)) continue;
            Rgb p = image[x, y];
            if (p.Blue - p.Red >= 18 && p.Blue - p.Green >= 8) topBlue++;
        }
        for (int y = middle; y < bottom; y++)
        for (int x = face.Left + face.Width / 8; x < face.Right - face.Width / 8; x++)
        {
            if (masked && cover.Contains(x, y)) continue;
            Rgb p = image[x, y];
            if (p.Red - p.Green >= 22 && p.Red - p.Blue >= 22) bottomRed++;
        }
        return topBlue >= face.Width * 2 && bottomRed >= face.Width * 2;
    }

    // Tranquility's six bamboo uses green ink. The nine has ochre strokes in all three rows.
    internal static bool HasNineBambooColors(PixelImage image, Rectangle face)
        => HasNineBambooColors(image, face, Coverage.None);

    private static bool HasNineBambooColors(PixelImage image, Rectangle face, Coverage cover)
    {
        Rectangle ink = Rectangle.FromLTRB(face.Left + face.Width / 8, face.Top + face.Height / 9,
            face.Right - face.Width / 8, face.Bottom - face.Height / 9);
        int bandArea = ink.Width * ink.Height / 3;
        if (bandArea < 100) return false;
        Span<int> ochre = stackalloc int[3];
        Span<int> green = stackalloc int[3];
        Span<int> valid = stackalloc int[3];
        bool masked = cover.Masked;
        for (int y = ink.Top; y < ink.Bottom; y++)
        for (int x = ink.Left; x < ink.Right; x++)
        {
            if (masked && cover.Contains(x, y)) continue;
            Rgb p = image[x, y];
            int band = (y - ink.Top) * 3 / ink.Height;
            valid[band]++;
            if (p.Red < 200 && p.Red - p.Green >= 10 && p.Red - p.Blue >= 49 && p.Green - p.Blue >= 30)
                ochre[band]++;
            if (p.Red < 185 && p.Green < 210 && p.Green - p.Red >= 10 && p.Green - p.Blue >= 28)
                green[band]++;
        }
        for (int band = 0; band < 3; band++)
        {
            int area = Math.Max(valid[band], bandArea / 2);
            if (ochre[band] < area * .09 || green[band] < area * .15) return false;
        }
        return true;
    }

    // Structural horizontal blue-ink bar classifier for Tranquility standard 一萬 / 二萬 / 三萬.
    internal static string? ClassifySimpleWan(PixelImage image, Rectangle face)
        => ClassifySimpleWan(image, face, Coverage.None);

    private static string? ClassifySimpleWan(PixelImage image, Rectangle face, Coverage cover)
    {
        if (face.Width < 20 || face.Height < 26) return null;
        int x0 = Math.Max(0, face.Left + face.Width * 14 / 100);
        int x1 = Math.Min(image.Width, face.Right - face.Width * 14 / 100);
        int y0 = Math.Max(0, face.Top + face.Height * 6 / 100);
        int y1 = Math.Min(image.Height, face.Top + face.Height * 50 / 100);
        if (x1 - x0 < 10 || y1 - y0 < 8) return null;

        bool masked = cover.Masked;
        int rows = y1 - y0;
        Span<int> rowCounts = rows <= 128 ? stackalloc int[rows] : new int[rows];
        int topMaskTotal = 0, topMaskHit = 0;
        int topMarginLumaSum = 0, topMarginCount = 0;
        int topCheckEnd = Math.Min(y1, face.Top + face.Height * 32 / 100);
        int marginStart = Math.Max(0, face.Top + face.Height * 4 / 100);
        int marginEnd = Math.Min(image.Height, face.Top + face.Height * 14 / 100);

        for (int y = marginStart; y < marginEnd; y++)
        for (int x = x0; x < x1; x += 2)
        {
            if (masked && cover.Contains(x, y)) continue;
            Rgb p = image[x, y];
            if (p.Red < 125 && p.Blue - p.Red >= 15 && p.Blue - p.Green >= 8) continue;
            topMarginLumaSum += p.Lightness;
            topMarginCount++;
        }

        for (int y = y0; y < y1; y++)
        {
            int count = 0;
            for (int x = x0; x < x1; x++)
            {
                if (y < topCheckEnd) topMaskTotal++;
                if (masked && cover.Contains(x, y))
                {
                    if (y < topCheckEnd) topMaskHit++;
                    continue;
                }
                Rgb p = image[x, y];
                if (p.Red < 125 && p.Blue - p.Red >= 15 && p.Blue - p.Green >= 8) count++;
            }
            rowCounts[y - y0] = count;
        }

        bool topOccluded = (topMaskTotal > 0 && topMaskHit * 5 >= topMaskTotal)
            || (topMarginCount >= 6 && topMarginLumaSum < topMarginCount * 165);

        int thr = Math.Max(2, face.Width / 14);
        int valleyMax = Math.Max(2, face.Width / 22);
        var bands = new List<(int StartRow, int EndRow, int Peak)>(4);
        int bStart = -1, bPeak = 0;
        for (int i = 0; i < rows; i++)
        {
            int c = rowCounts[i];
            bool isValley = bStart >= 0 && c <= valleyMax && c * 4 <= bPeak
                && i + 1 < rows && rowCounts[i + 1] > c && (i == 0 || rowCounts[i - 1] > c);
            if (c >= thr && !isValley)
            {
                if (bStart < 0) { bStart = i; bPeak = c; }
                else if (c > bPeak) bPeak = c;
            }
            else if (bStart >= 0)
            {
                bands.Add((y0 + bStart - face.Top, y0 + i - 1 - face.Top, bPeak));
                bStart = -1;
                bPeak = 0;
            }
        }
        if (bStart >= 0)
            bands.Add((y0 + bStart - face.Top, y0 + rows - 1 - face.Top, bPeak));

        if (bands.Count is < 1 or > 3) return null;
        for (int i = 0; i < bands.Count; i++)
            if (bands[i].EndRow - bands[i].StartRow + 1 > face.Height * 0.145) return null;

        var first = bands[0];
        var last = bands[^1];
        if (last.Peak < face.Width * 0.38 || last.EndRow > face.Height * 0.49) return null;
        int span = last.EndRow - first.StartRow + 1;

        if (bands.Count == 3)
        {
            if (first.Peak >= face.Width * 0.15 && bands[1].Peak >= face.Width * 0.15
                && span >= face.Height * 0.19 && span <= face.Height * 0.38)
                return "三萬";
            return null;
        }
        if (bands.Count == 2)
        {
            if (topOccluded) return null;
            int gap = last.StartRow - first.EndRow;
            if (first.Peak >= face.Width * 0.16 && last.Peak >= first.Peak * 1.18
                && gap >= Math.Max(2, (int)(face.Height * 0.035))
                && span >= face.Height * 0.16 && span <= face.Height * 0.34)
                return "二萬";
            return null;
        }
        if (topOccluded) return null;
        if (span <= face.Height * 0.13 && first.StartRow >= face.Height * 0.10 && last.EndRow <= face.Height * 0.28)
            return "一萬";
        return null;
    }

    // The one character has a single horizontal stroke. Taller blue ink is evidence against that name.
    internal static bool HasTallWanRank(PixelImage image, Rectangle face)
        => HasTallWanRank(image, face, Coverage.None);

    private static bool HasTallWanRank(PixelImage image, Rectangle face, Coverage cover)
    {
        int top = face.Bottom, bottom = face.Top;
        bool masked = cover.Masked;
        for (int y = face.Top + face.Height / 10; y < face.Top + face.Height * 48 / 100; y++)
        {
            int count = 0;
            for (int x = face.Left + face.Width / 6; x < face.Right - face.Width / 6; x++)
            {
                if (masked && cover.Contains(x, y)) continue;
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

    private readonly record struct FaceKey(Theme Theme, bool Large, Rectangle Bounds, FaceKind Kind, bool Available, long MaskHash, long Hash);

    private static (string? Name, float Score, bool Dense, Rectangle Bounds) MatchFast(PixelImage image, Coverage cover, Template[] templates, bool excludeOneWan = false)
    {
        Rectangle bounds = cover.Face;
        if (bounds.Width < 16 || bounds.Height < 20) return default;

        var coarse = CoarseScoresFast(image, cover, templates);
        if (coarse.Length == 0) return default;
        Array.Sort(coarse, (a, b) => b.Score.CompareTo(a.Score));

        int keep = Math.Min(6, coarse.Length);
        var refined = new (float Score, int Template, int X, int Y, int W, int H)[keep];
        for (int i = 0; i < keep; i++)
            refined[i] = FineScoreFast(image, cover, templates[coarse[i].Template], coarse[i]);
        Array.Sort(refined, (a, b) => b.Score.CompareTo(a.Score));

        bool wan = templates[refined[0].Template].HasWanGlyph
            || (keep > 1 && templates[refined[1].Template].HasWanGlyph);

        if (refined[0].Score < 0.40f) return (null, 0, wan, default);

        string bestName = templates[refined[0].Template].Name;
        float best = refined[0].Score;
        float second = refined.Length > 1 ? refined[1].Score : -1f;
        var bestBounds = new Rectangle(refined[0].X, refined[0].Y, refined[0].W, refined[0].H);
        if (wan)
        {
            var wide = CoarseWan(image, cover, templates);
            var verified = VerifyWan(image, cover, templates, wide.Length > 0 ? wide : coarse, excludeOneWan);
            if (verified.Name is null) return (null, 0, true, default);
            bestName = verified.Name;
            best = verified.Score;
            bestBounds = verified.Bounds;
        }
        else if (best < 0.40f || best - second < 0.012f)
        {
            return (null, 0, false, default);
        }

        if (!FitsKind(cover.Kind, bestName)) return (null, 0, wan, default);
        return (bestName, best, wan, bestBounds);
    }

    internal static bool IsConfidentWanTop(float bestTop, float secondTop, float bestFine, bool dense)
        => (bestTop >= 0.45f && bestTop - secondTop >= (dense ? 0.04f : 0.08f))
            || (bestTop >= 0.36f && bestTop - secondTop >= 0.12f && bestFine >= 0.50f);

    private static (string? Name, float Score, Rectangle Bounds) VerifyWan(PixelImage image, Coverage cover, Template[] templates,
        (float Score, int Template, int X, int Y, int W, int H)[] coarse, bool excludeOneWan = false, bool dense = false)
    {
        float bestCoarse = float.NegativeInfinity;
        for (int i = 0; i < coarse.Length; i++)
        {
            string name = templates[coarse[i].Template].Name;
            if (!name.EndsWith('萬') || (excludeOneWan && name == "一萬")) continue;
            if (coarse[i].Score > bestCoarse)
                bestCoarse = coarse[i].Score;
        }

        float bestTop = float.NegativeInfinity;
        float secondTop = float.NegativeInfinity;
        float bestFine = float.NegativeInfinity;
        string? bestName = null;
        Rectangle bestBounds = default;
        for (int i = 0; i < coarse.Length; i++)
        {
            Template template = templates[coarse[i].Template];
            if (!template.Name.EndsWith('萬') || (excludeOneWan && template.Name == "一萬")
                || coarse[i].Score < bestCoarse - 0.22f) continue;
            var fine = dense
                ? FineScore(image, cover, template, coarse[i], dense: true)
                : FineScoreFast(image, cover, template, coarse[i]);
            float topBest = TopHalfScore(image, cover, template, fine);
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;
                var at = (fine.Score, fine.Template, fine.X + dx, fine.Y + dy, fine.W, fine.H);
                float top = TopHalfScore(image, cover, template, at);
                if (top > topBest) topBest = top;
            }
            if (topBest > bestTop)
            {
                secondTop = bestTop;
                bestTop = topBest;
                bestFine = fine.Score;
                bestName = template.Name;
                bestBounds = new Rectangle(fine.X, fine.Y, fine.W, fine.H);
            }
            else if (topBest > secondTop)
            {
                secondTop = topBest;
            }
        }
        if (bestName is null || !IsConfidentWanTop(bestTop, secondTop, bestFine, dense)) return default;
        return (bestName, bestTop, bestBounds);
    }

    private static (float Score, int Template, int X, int Y, int W, int H)[] CoarseScoresFast(
        PixelImage image, Coverage cover, Template[] templates)
    {
        Rectangle bounds = cover.Face;
        var index = new List<int>(templates.Length);
        for (int t = 0; t < templates.Length; t++)
            if (FitsKind(cover.Kind, templates[t].Name)) index.Add(t);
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
            float energy = SampleSmall(image, cover, x, y, bounds.Width, bounds.Height, obs);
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
                float energy = SampleSmall(image, cover, x, y, tw, th, obs);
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

    private static (string? Name, float Score, bool Dense, Rectangle Bounds) Match(PixelImage image, Coverage cover, Template[] templates, bool excludeOneWan = false)
    {
        Rectangle bounds = cover.Face;
        if (bounds.Width < 16 || bounds.Height < 20) return default;

        var coarse = CoarseScores(image, cover, templates);
        if (coarse.Length == 0) return default;
        Array.Sort(coarse, (a, b) => b.Score.CompareTo(a.Score));

        int keep = Math.Min(5, coarse.Length);
        var refined = new (float Score, int Template, int X, int Y, int W, int H)[keep];
        for (int i = 0; i < keep; i++)
            refined[i] = FineScoreFast(image, cover, templates[coarse[i].Template], coarse[i]);
        Array.Sort(refined, (a, b) => b.Score.CompareTo(a.Score));
        bool dense = cover.Kind == FaceKind.Regular && (refined[0].Score < 0.55f || refined[0].Score - refined[1].Score < 0.03f
            || templates[refined[0].Template].HasWanGlyph
            || (refined.Length > 1 && templates[refined[1].Template].HasWanGlyph)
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

        if (refined[0].Score < 0.40f) return (null, 0, dense, default);

        int winner = 0;
        string bestName = templates[refined[0].Template].Name;
        float best = refined[0].Score;
        float second = refined.Length > 1 ? refined[1].Score : -1f;
        var bestBounds = new Rectangle(refined[winner].X, refined[winner].Y, refined[winner].W, refined[winner].H);
        if (templates[refined[0].Template].HasWanGlyph || (refined.Length > 1 && templates[refined[1].Template].HasWanGlyph))
        {
            var wide = CoarseWan(image, cover, templates);
            var verified = VerifyWan(image, cover, templates, wide.Length > 0 ? wide : coarse, excludeOneWan, dense: true);
            if (verified.Name is null) return (null, 0, dense, default);
            bestName = verified.Name;
            best = verified.Score;
            bestBounds = verified.Bounds;
        }
        else if (best < 0.40f || best - second < 0.012f)
        {
            return (null, 0, dense, default);
        }

        if (!FitsKind(cover.Kind, bestName)) return (null, 0, dense, default);
        return (bestName, best, dense, bestBounds);
    }

    private static (string? Name, float Score, bool Dense, Rectangle Bounds) MatchMaskedAll(
        PixelImage image, Coverage cover, Template[] templates, bool excludeOneWan = false)
    {
        Rectangle bounds = cover.Face;
        if (bounds.Width < 16 || bounds.Height < 20) return default;

        var coarse = CoarseScores(image, cover, templates);
        if (coarse.Length == 0) return default;

        var allFine = new List<(float Score, int Template, int X, int Y, int W, int H)>(coarse.Length);
        for (int i = 0; i < coarse.Length; i++)
        {
            string name = templates[coarse[i].Template].Name;
            if (excludeOneWan && name == "一萬") continue;
            allFine.Add(FineScoreFast(image, cover, templates[coarse[i].Template], coarse[i]));
        }
        if (allFine.Count == 0) return default;
        allFine.Sort((a, b) => b.Score.CompareTo(a.Score));

        int keep = Math.Min(6, allFine.Count);
        var refined = new (float Score, int Template, int X, int Y, int W, int H)[keep];
        for (int i = 0; i < keep; i++)
            refined[i] = FineScore(image, cover, templates[allFine[i].Template], allFine[i], dense: true);
        Array.Sort(refined, (a, b) => b.Score.CompareTo(a.Score));

        if (refined[0].Score < 0.40f) return (null, 0, true, default);

        string bestName = templates[refined[0].Template].Name;
        float best = refined[0].Score;
        float second = refined.Length > 1 ? refined[1].Score : -1f;
        var bestBounds = new Rectangle(refined[0].X, refined[0].Y, refined[0].W, refined[0].H);
        if (templates[refined[0].Template].HasWanGlyph || (refined.Length > 1 && templates[refined[1].Template].HasWanGlyph))
        {
            var wide = CoarseWan(image, cover, templates);
            var verified = VerifyWan(image, cover, templates, wide.Length > 0 ? wide : coarse, excludeOneWan, dense: true);
            if (verified.Name is null) return (null, 0, true, default);
            bestName = verified.Name;
            best = verified.Score;
            bestBounds = verified.Bounds;
        }
        else if (best < 0.40f || best - second < 0.012f)
        {
            return (null, 0, true, default);
        }

        if (!FitsKind(cover.Kind, bestName)) return (null, 0, true, default);
        return (bestName, best, true, bestBounds);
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
        PixelImage image, Coverage cover, Template[] templates)
    {
        Rectangle bounds = cover.Face;
        var index = new List<int>(9);
        for (int t = 0; t < templates.Length; t++)
            if (templates[t].Name.EndsWith('萬')) index.Add(t);
        if (index.Count == 0) return [];

        var best = new (float Score, int Template, int X, int Y, int W, int H)[index.Count];
        for (int i = 0; i < index.Count; i++)
            best[i] = (-2f, index[i], bounds.X, bounds.Y, bounds.Width, bounds.Height);

        const int cols = SmallCols, rows = SmallRows;
        Span<float> obs = stackalloc float[cols * rows * 3];
        double aspect = templates[index[0]].Height / (double)templates[index[0]].Width;
        bool clippedHeight = bounds.Height < bounds.Width * 1.26;
        ReadOnlySpan<float> scales = [0.84f, 0.94f, 1.02f, 1.12f];
        foreach (float scale in scales)
        {
            int tw = Math.Max(12, (int)Math.Round(bounds.Width * scale));
            int th = clippedHeight
                ? Math.Max(16, (int)Math.Round(tw * aspect))
                : Math.Max(16, (int)Math.Round(bounds.Height * scale));
            for (int dy = -10; dy <= 10; dy += 3)
            for (int dx = -8; dx <= 8; dx += 3)
            {
                int x = bounds.X + (bounds.Width - tw) / 2 + dx;
                int y = bounds.Y + (bounds.Height - th) / 2 + dy;
                Probe(image, cover, templates, index, best, obs, x, y, tw, th);
            }
            if (clippedHeight)
            {
                int bottomAnchor = bounds.Bottom - th;
                int topAnchor = bounds.Top;
                for (int dy = -6; dy <= 6; dy += 3)
                for (int dx = -6; dx <= 6; dx += 3)
                {
                    int x = bounds.X + (bounds.Width - tw) / 2 + dx;
                    Probe(image, cover, templates, index, best, obs, x, bottomAnchor + dy, tw, th);
                    Probe(image, cover, templates, index, best, obs, x, topAnchor + dy, tw, th);
                }
            }
        }
        return best;

        static void Probe(PixelImage img, Coverage cov, Template[] tpls, List<int> idx,
            (float Score, int Template, int X, int Y, int W, int H)[] bestArr, Span<float> buf,
            int x, int y, int tw, int th)
        {
            float energy = SampleSmall(img, cov, x, y, tw, th, buf);
            if (energy < 1e-3f) return;
            for (int i = 0; i < idx.Count; i++)
            {
                float score = ScoreSmall(buf, energy, tpls[idx[i]]);
                if (score > bestArr[i].Score)
                    bestArr[i] = (score, idx[i], x, y, tw, th);
            }
        }
    }

    private static (float Score, int Template, int X, int Y, int W, int H)[] CoarseScores(
        PixelImage image, Coverage cover, Template[] templates)
    {
        Rectangle bounds = cover.Face;
        var index = new List<int>(templates.Length);
        for (int t = 0; t < templates.Length; t++)
            if (FitsKind(cover.Kind, templates[t].Name)) index.Add(t);
        if (index.Count == 0) return [];

        var best = new (float Score, int Template, int X, int Y, int W, int H)[index.Count];
        for (int i = 0; i < index.Count; i++)
            best[i] = (-2f, index[i], bounds.X, bounds.Y, bounds.Width, bounds.Height);

        const int cols = SmallCols, rows = SmallRows;
        Span<float> obs = stackalloc float[cols * rows * 3];
        double aspect = templates[index[0]].Height / (double)templates[index[0]].Width;
        bool clippedHeight = bounds.Height < bounds.Width * 1.26;
        ReadOnlySpan<float> scales = [0.84f, 0.94f, 1.02f, 1.12f];
        foreach (float scale in scales)
        {
            int tw = Math.Max(12, (int)Math.Round(bounds.Width * scale));
            int th = clippedHeight
                ? Math.Max(16, (int)Math.Round(tw * aspect))
                : Math.Max(16, (int)Math.Round(bounds.Height * scale));
            for (int dy = -10; dy <= 10; dy += 3)
            for (int dx = -8; dx <= 8; dx += 3)
            {
                int x = bounds.X + (bounds.Width - tw) / 2 + dx;
                int y = bounds.Y + (bounds.Height - th) / 2 + dy;
                Probe(image, cover, templates, index, best, obs, x, y, tw, th);
            }
            if (clippedHeight)
            {
                int bottomAnchor = bounds.Bottom - th;
                int topAnchor = bounds.Top;
                for (int dy = -6; dy <= 6; dy += 3)
                for (int dx = -6; dx <= 6; dx += 3)
                {
                    int x = bounds.X + (bounds.Width - tw) / 2 + dx;
                    Probe(image, cover, templates, index, best, obs, x, bottomAnchor + dy, tw, th);
                    Probe(image, cover, templates, index, best, obs, x, topAnchor + dy, tw, th);
                }
            }
        }
        return best;

        static void Probe(PixelImage img, Coverage cov, Template[] tpls, List<int> idx,
            (float Score, int Template, int X, int Y, int W, int H)[] bestArr, Span<float> buf,
            int x, int y, int tw, int th)
        {
            float energy = SampleSmall(img, cov, x, y, tw, th, buf);
            if (energy < 1e-3f) return;
            for (int i = 0; i < idx.Count; i++)
            {
                float score = ScoreSmall(buf, energy, tpls[idx[i]]);
                if (score > bestArr[i].Score)
                    bestArr[i] = (score, idx[i], x, y, tw, th);
            }
        }
    }

    private static float SampleSmall(PixelImage image, Coverage cover, int x, int y, int w, int h, Span<float> obs)
    {
        const int cols = SmallCols, rows = SmallRows;
        if (!cover.Masked)
        {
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

        Span<bool> valid = stackalloc bool[cols * rows];
        double mSumR = 0, mSumG = 0, mSumB = 0;
        int validCount = 0;
        for (int row = 0; row < rows; row++)
        for (int col = 0; col < cols; col++)
        {
            int px = x + (col * 2 + 1) * w / (cols * 2);
            int py = y + (row * 2 + 1) * h / (rows * 2);
            int cell = row * cols + col;
            if (cover.Contains(px, py))
            {
                valid[cell] = false;
                continue;
            }
            Rgb p = (uint)px < (uint)image.Width && (uint)py < (uint)image.Height
                ? image.GetUnchecked(px, py) : image[px, py];
            int i = cell * 3;
            obs[i] = p.Red;
            obs[i + 1] = p.Green;
            obs[i + 2] = p.Blue;
            mSumR += p.Red; mSumG += p.Green; mSumB += p.Blue;
            valid[cell] = true;
            validCount++;
        }

        if (validCount < cols * rows * 45 / 100) return 0f;

        float mMeanR = (float)(mSumR / validCount);
        float mMeanG = (float)(mSumG / validCount);
        float mMeanB = (float)(mSumB / validCount);
        double mEnergy = 0;
        for (int i = 0; i < cols * rows; i++)
        {
            int o = i * 3;
            if (!valid[i])
            {
                obs[o] = 0f;
                obs[o + 1] = 0f;
                obs[o + 2] = 0f;
                continue;
            }
            obs[o] -= mMeanR;
            obs[o + 1] -= mMeanG;
            obs[o + 2] -= mMeanB;
            mEnergy += obs[o] * obs[o] + obs[o + 1] * obs[o + 1] + obs[o + 2] * obs[o + 2];
        }
        return (float)mEnergy;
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

    private static float TopHalfScore(PixelImage image, Coverage cover, Template template,
        (float Score, int Template, int X, int Y, int W, int H) place)
    {
        int th = Math.Max(8, place.H / 2);
        byte[] scaled = template.Scale(place.W, place.H);
        return MaskedNcc(image, cover, place.X, place.Y, place.W, th, scaled);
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
        private readonly PixelImage? image;
        private readonly List<Face>? faces;
        private readonly Rectangle[]? fullMasks;
        private readonly Rectangle[]? outsideMasks;

        private Coverage(PixelImage? image, List<Face>? faces, Rectangle[]? fullMasks, Rectangle[]? outsideMasks)
        {
            this.image = image;
            this.faces = faces;
            this.fullMasks = fullMasks;
            this.outsideMasks = outsideMasks;
        }

        public static Coverage None => default;

        public Rectangle Face { get; private init; }
        public FaceKind Kind { get; private init; }
        public bool Masked => (fullMasks is { Length: > 0 }) || (outsideMasks is { Length: > 0 });
        public long MaskHash { get; private init; }

        public static Coverage Build(PixelImage image, List<Face> faces)
            => new(image, faces, null, null);

        public static Coverage ForResidual(PixelImage image, Rectangle bounds, FaceKind kind, List<Face> existingFaces)
        {
            Rectangle search = Rectangle.Inflate(bounds, 12, 12);
            List<Rectangle>? full = null;
            List<Rectangle>? outside = null;
            for (int j = 0; j < existingFaces.Count; j++)
            {
                Rectangle ob = existingFaces[j].Bounds;
                if (!search.IntersectsWith(ob)) continue;
                Rectangle hit = Rectangle.Intersect(bounds, ob);
                if (hit.Width > 0 && hit.Height > 0)
                {
                    full ??= [];
                    full.Add(ob);
                }
                else
                {
                    outside ??= [];
                    outside.Add(ob);
                }
            }
            var dummyFace = new Face(bounds, kind, true, [], 160);
            DetectShadowStrips(image, dummyFace, ref full);
            return new Coverage(null, null, full is { Count: > 0 } ? full.ToArray() : null,
                outside is { Count: > 0 } ? outside.ToArray() : null)
            {
                Face = bounds,
                Kind = kind
            };
        }

        public Coverage ForFace(Face face, int index)
        {
            if (image is null || faces is null)
                return new Coverage(null, null, null, null) { Face = face.Bounds, Kind = face.Kind };

            Rectangle bounds = face.Bounds;
            Rectangle search = Rectangle.Inflate(bounds, 12, 12);
            List<Rectangle>? full = null;
            List<Rectangle>? outside = null;

            for (int j = 0; j < faces.Count; j++)
            {
                if (j == index) continue;
                Face other = faces[j];
                if (!search.IntersectsWith(other.Bounds)) continue;
                Rectangle hit = Rectangle.Intersect(bounds, other.Bounds);
                if (hit.Width > 0 && hit.Height > 0 && IsHigherOccluder(image, face, other))
                {
                    full ??= [];
                    full.Add(other.Bounds);
                }
                else
                {
                    outside ??= [];
                    outside.Add(other.Bounds);
                }
            }

            DetectShadowStrips(image, face, ref full);

            Rectangle[]? fullArr = full is { Count: > 0 } ? full.ToArray() : null;
            Rectangle[]? outArr = outside is { Count: > 0 } ? outside.ToArray() : null;
            ulong hash = 1469598103934665603UL;
            if (fullArr is not null)
            {
                for (int i = 0; i < fullArr.Length; i++)
                {
                    Rectangle r = fullArr[i];
                    hash = (hash ^ (uint)r.X) * 1099511628211UL;
                    hash = (hash ^ (uint)r.Y) * 1099511628211UL;
                    hash = (hash ^ (uint)r.Width) * 1099511628211UL;
                    hash = (hash ^ (uint)r.Height) * 1099511628211UL;
                }
            }

            return new Coverage(null, null, fullArr, outArr)
            {
                Face = bounds,
                Kind = face.Kind,
                MaskHash = (long)hash
            };
        }

        public bool Contains(int x, int y)
        {
            if (fullMasks is not null)
            {
                for (int i = 0; i < fullMasks.Length; i++)
                    if (fullMasks[i].Contains(x, y)) return true;
            }
            if (outsideMasks is not null && !Face.Contains(x, y))
            {
                for (int i = 0; i < outsideMasks.Length; i++)
                    if (outsideMasks[i].Contains(x, y)) return true;
            }
            return false;
        }

        private static bool IsHigherOccluder(PixelImage image, Face self, Face other)
        {
            if (other.Available && !self.Available) return true;
            if (!other.Available && self.Available) return false;
            if (other.Shape >= 185 && self.Shape < 185) return true;
            if (self.Shape >= 185 && other.Shape < 185) return false;
            if (other.Shape > self.Shape + 8) return true;
            if (self.Shape > other.Shape + 8) return false;
            double otherEdge = BoardReader.InteriorEdge(image, other.Bounds, self.Bounds);
            double selfEdge = BoardReader.InteriorEdge(image, self.Bounds, other.Bounds);
            return otherEdge >= 0 && selfEdge >= 0 && otherEdge > selfEdge + 6;
        }

        private static void DetectShadowStrips(PixelImage image, Face face, ref List<Rectangle>? full)
        {
            Rectangle b = face.Bounds;
            if (b.Width < 20 || b.Height < 24) return;
            if (face.Kind is not (FaceKind.Regular or FaceKind.Green or FaceKind.Amber)) return;

            int refL = 0;
            if (face.Kind == FaceKind.Regular)
            {
                var lumas = new List<int>(36);
                int x0 = Math.Max(0, b.Left + b.Width / 5);
                int x1 = Math.Min(image.Width, b.Right - b.Width / 5);
                int y0 = Math.Max(0, b.Top + b.Height / 5);
                int y1 = Math.Min(image.Height, b.Bottom - b.Height / 5);
                int stepX = Math.Max(1, (x1 - x0) / 6);
                int stepY = Math.Max(1, (y1 - y0) / 6);
                for (int y = y0; y < y1; y += stepY)
                for (int x = x0; x < x1; x += stepX)
                {
                    if (IsInsideAny(full, x, y)) continue;
                    lumas.Add(image.GetUnchecked(x, y).Lightness);
                }
                if (lumas.Count < 10) return;
                lumas.Sort();
                refL = lumas[lumas.Count * 3 / 4];
                if (refL < 120) return;
            }

            int maxY = Math.Clamp((int)Math.Round(b.Height * (face.Kind == FaceKind.Regular ? 0.14 : 0.12)), 3, 16);
            int maxX = Math.Clamp((int)Math.Round(b.Width * (face.Kind == FaceKind.Regular ? 0.14 : 0.12)), 3, 16);
            int darkThreshold = face.Kind == FaceKind.Regular ? refL - 42 : 85;
            bool isWild = face.Kind != FaceKind.Regular;

            int topInset = MeasureHorizontalStrip(image, b, full, maxY, fromTop: true, darkThreshold, isWild);
            int botInset = MeasureHorizontalStrip(image, b, full, maxY, fromTop: false, darkThreshold, isWild);
            int leftInset = MeasureVerticalStrip(image, b, full, maxX, fromLeft: true, darkThreshold, isWild);
            int rightInset = MeasureVerticalStrip(image, b, full, maxX, fromLeft: false, darkThreshold, isWild);

            if (topInset >= 2) { full ??= []; full.Add(new Rectangle(b.X, b.Y, b.Width, topInset)); }
            if (botInset >= 2) { full ??= []; full.Add(new Rectangle(b.X, b.Bottom - botInset, b.Width, botInset)); }
            if (leftInset >= 2) { full ??= []; full.Add(new Rectangle(b.X, b.Y, leftInset, b.Height)); }
            if (rightInset >= 2) { full ??= []; full.Add(new Rectangle(b.Right - rightInset, b.Y, rightInset, b.Height)); }
        }

        private static int MeasureHorizontalStrip(PixelImage image, Rectangle b, List<Rectangle>? occluders,
            int maxInset, bool fromTop, int darkThreshold, bool isWild)
        {
            int xStart = Math.Max(0, b.Left + b.Width * 15 / 100);
            int xEnd = Math.Min(image.Width, b.Right - b.Width * 15 / 100);
            int step = Math.Max(1, (xEnd - xStart) / 14);
            int inset = 0;
            for (int d = 0; d < maxInset; d++)
            {
                int y = fromTop ? b.Top + d : b.Bottom - 1 - d;
                if (y < 0 || y >= image.Height) break;
                int valid = 0, dark = 0;
                for (int x = xStart; x < xEnd; x += step)
                {
                    if (IsInsideAny(occluders, x, y)) continue;
                    valid++;
                    if (IsShadowPixel(image.GetUnchecked(x, y), darkThreshold, isWild)) dark++;
                }
                bool shadowed = valid >= 6 && dark * 100 >= valid * 65;
                if (shadowed)
                {
                    inset = d + 1;
                }
                else if (d == 0)
                {
                    // Allow 1px anti-aliasing edge at row 0 if row 1 is shadowed.
                    continue;
                }
                else
                {
                    break;
                }
            }
            return inset;
        }

        private static int MeasureVerticalStrip(PixelImage image, Rectangle b, List<Rectangle>? occluders,
            int maxInset, bool fromLeft, int darkThreshold, bool isWild)
        {
            int yStart = Math.Max(0, b.Top + b.Height * 15 / 100);
            int yEnd = Math.Min(image.Height, b.Bottom - b.Height * 15 / 100);
            int step = Math.Max(1, (yEnd - yStart) / 16);
            int inset = 0;
            for (int d = 0; d < maxInset; d++)
            {
                int x = fromLeft ? b.Left + d : b.Right - 1 - d;
                if (x < 0 || x >= image.Width) break;
                int valid = 0, dark = 0;
                for (int y = yStart; y < yEnd; y += step)
                {
                    if (IsInsideAny(occluders, x, y)) continue;
                    valid++;
                    if (IsShadowPixel(image.GetUnchecked(x, y), darkThreshold, isWild)) dark++;
                }
                bool shadowed = valid >= 6 && dark * 100 >= valid * 65;
                if (shadowed)
                {
                    inset = d + 1;
                }
                else if (d == 0)
                {
                    continue;
                }
                else
                {
                    break;
                }
            }
            return inset;
        }

        private static bool IsShadowPixel(Rgb p, int darkThreshold, bool isWild)
        {
            if (p.Lightness >= darkThreshold) return false;
            if (isWild)
            {
                int spread = Math.Max(p.Red, Math.Max(p.Green, p.Blue)) - Math.Min(p.Red, Math.Min(p.Green, p.Blue));
                return spread <= 55;
            }
            // Reject vivid blue/green/red tile ink so glyph strokes are never treated as bevel shadow.
            if (p.Blue - p.Red >= 22 && p.Blue - p.Green >= 10) return false;
            if (p.Green - p.Red >= 18 && p.Green - p.Blue >= 20) return false;
            if (p.Red - p.Green >= 32 && p.Red - p.Blue >= 32) return false;
            return true;
        }

        private static bool IsInsideAny(List<Rectangle>? rects, int x, int y)
        {
            if (rects is null) return false;
            for (int i = 0; i < rects.Count; i++)
                if (rects[i].Contains(x, y)) return true;
            return false;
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
            Template? template = Compose(atlas, atlasW, atlasH, block, icon, Names[i], theme);
            if (template is not null) templates.Add(template);
        }
        return templates.Count >= 30 ? templates.ToArray() : null;
    }

    private static Template? Compose(byte[] atlas, int atlasW, int atlasH, AtlasItem block, AtlasItem icon, string name, Theme theme)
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
        return new Template(name, w, h, rgb, theme);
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

    internal static Dictionary<string, AtlasItem> ParseAtlas(string xml)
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

    internal static bool DecodeDxt5(byte[] dds, out int width, out int height, out byte[] rgba)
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

    internal readonly record struct AtlasItem(int X, int Y, int Width, int Height, float OffsetX, float OffsetY, int SrcWidth, int SrcHeight);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Theme, float> BlockedDimCache = [];

    internal static float LoadBlockedDimAmount(Theme theme)
    {
        if (theme == Theme.Auto) return 0.3f;
        return BlockedDimCache.GetOrAdd(theme, static th =>
        {
            int idx = th switch
            {
                Theme.Underwater => 1,
                Theme.Tranquility => 2,
                Theme.AutumnGlade => 3,
                Theme.Cosmos => 4,
                _ => 0
            };
            if (idx == 0) return 0.3f;
            byte[]? bytes = GameArchive.Read($"tilesets/theme{idx}/theme{idx}.tileset");
            if (bytes is null) return 0.3f;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(bytes);
                if (doc.RootElement.TryGetProperty("blockedDimAmount", out var prop)
                    && prop.TryGetSingle(out float val) && val > 0.05f && val < 0.95f)
                    return val;
            }
            catch (System.Text.Json.JsonException) { }
            return 0.3f;
        });
    }

    private sealed class Template
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(int W, int H), byte[]> scaled = [];

        // Underwater uses marine icons even for entries whose internal names end in 萬.
        public bool HasWanGlyph { get; }

        public Template(string name, int width, int height, byte[] rgb, Theme theme)
        {
            Name = name;
            HasWanGlyph = theme != Theme.Underwater && name.EndsWith('萬');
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
