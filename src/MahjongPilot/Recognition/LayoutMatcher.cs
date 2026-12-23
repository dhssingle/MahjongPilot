using System.Drawing;

namespace MahjongPilot.Recognition;

internal readonly record struct BoardProjection(
    double X0, double Y0,
    double Sx, double Sy,
    double DzX, double DzY,
    int TileWidth, int TileHeight)
{
    public Point ProjectTopLeft(int x, int y, int z)
        => new((int)Math.Round(X0 + x * Sx + z * DzX), (int)Math.Round(Y0 + y * Sy + z * DzY));

    public Rectangle ProjectBounds(int x, int y, int z)
    {
        Point tl = ProjectTopLeft(x, y, z);
        return new Rectangle(tl.X, tl.Y, TileWidth, TileHeight);
    }

    public Point ProjectCenter(int x, int y, int z)
    {
        Point tl = ProjectTopLeft(x, y, z);
        return new Point(tl.X + TileWidth / 2, tl.Y + TileHeight / 2);
    }
}

internal sealed record LayoutAlignment(
    PuzzleLayout Layout,
    BoardProjection Projection,
    int[] SlotByFaceIndex,
    Dictionary<int, int> FaceIndexBySlot,
    double RmsError,
    double InlierRatio);

internal static class LayoutMatcher
{
    private const double PriorSxFactor = 0.539;
    private const double PriorSyFactor = 0.533;
    private const double PriorDzXFactor = -0.100;
    private const double PriorDzYFactor = -0.116;

    public static LayoutAlignment? FitKnownLayout(
        PuzzleLayout layout,
        Face[] faces,
        int tileWidth,
        int tileHeight = 0,
        bool[]? removedSlots = null,
        DailyChallengeDeal? dealHint = null)
    {
        if (layout.Slots.Length == 0 || faces.Length < 4 || tileWidth <= 0)
            return null;

        int nominalH = tileHeight > 0 ? tileHeight : (int)Math.Round(tileWidth * 1.355);
        double sx0 = tileWidth * PriorSxFactor;
        double sy0 = nominalH * PriorSyFactor;
        double dzx0 = tileWidth * PriorDzXFactor;
        double dzy0 = nominalH * PriorDzYFactor;

        var activeSlots = new List<int>(layout.Slots.Length);
        for (int i = 0; i < layout.Slots.Length; i++)
        {
            if (removedSlots is null || i >= removedSlots.Length || !removedSlots[i])
                activeSlots.Add(i);
        }
        if (activeSlots.Count < 4) return null;

        // Precompute active slot availability for tie-breaking.
        bool[] removedArr = removedSlots is not null && removedSlots.Length == layout.Slots.Length
            ? removedSlots
            : new bool[layout.Slots.Length];
        var slotFree = new bool[layout.Slots.Length];
        foreach (int s in activeSlots)
            slotFree[s] = layout.IsFree(s, removedArr);

        int[] anchorFaces = SelectAnchorFaces(faces, 8);
        int quant = Math.Max(4, tileWidth / 8);
        var seenHyp = new HashSet<(int Qx, int Qy)>();
        var hypotheses = new List<(double X0, double Y0, int Score)>(64);
        double coarseTol = Math.Max(10.0, tileWidth * 0.38);

        foreach (int fi in anchorFaces)
        {
            Face f = faces[fi];
            List<int> candSlots = FilterCandidateSlots(layout, activeSlots, f, dealHint);
            foreach (int si in candSlots)
            {
                TileSlot s = layout.Slots[si];
                double hx0 = f.Bounds.X - s.X * sx0 - s.Z * dzx0;
                double hy0 = f.Bounds.Y - s.Y * sy0 - s.Z * dzy0;
                var qKey = ((int)Math.Round(hx0 / quant), (int)Math.Round(hy0 / quant));
                if (!seenHyp.Add(qKey)) continue;

                int score = QuickScore(layout, activeSlots, faces, hx0, hy0, sx0, sy0, dzx0, dzy0, coarseTol, dealHint);
                if (score >= 4)
                    hypotheses.Add((hx0, hy0, score));
            }
        }

        if (hypotheses.Count == 0) return null;
        hypotheses.Sort(static (a, b) => b.Score.CompareTo(a.Score));

        LayoutAlignment? best = null;
        int refineCount = Math.Min(4, hypotheses.Count);
        double fineTol = Math.Max(9.0, tileWidth * 0.34);

        for (int h = 0; h < refineCount; h++)
        {
            var proj = new BoardProjection(hypotheses[h].X0, hypotheses[h].Y0, sx0, sy0, dzx0, dzy0, tileWidth, nominalH);
            int[]? slotByFace = null;
            Dictionary<int, int>? faceBySlot = null;
            double rms = double.PositiveInfinity;
            int matched = 0;

            for (int iter = 0; iter < 3; iter++)
            {
                double tol = iter == 0 ? coarseTol : fineTol;
                (slotByFace, faceBySlot, matched, rms) = AssignBijective(
                    layout, activeSlots, slotFree, faces, proj, tol, dealHint);
                if (matched < 4) break;
                if (iter < 2)
                    proj = RefineProjection(layout, faces, slotByFace, proj, tileWidth, nominalH);
            }

            if (slotByFace is null || faceBySlot is null || matched < 4) continue;
            double inlierRatio = matched / (double)faces.Length;
            var candidate = new LayoutAlignment(layout, proj, slotByFace, faceBySlot, rms, inlierRatio);
            if (best is null
                || candidate.FaceIndexBySlot.Count > best.FaceIndexBySlot.Count
                || (candidate.FaceIndexBySlot.Count == best.FaceIndexBySlot.Count && candidate.RmsError < best.RmsError))
            {
                best = candidate;
            }
        }

        if (best is null) return null;
        int minInliers = Math.Max(4, (int)Math.Ceiling(faces.Length * 0.65));
        if (best.FaceIndexBySlot.Count < minInliers || best.RmsError > tileWidth * 0.18)
            return null;
        return best;
    }

    public static LayoutAlignment? IdentifyLayout(
        Face[] faces,
        int tileWidth,
        int tileHeight = 0,
        int? expectedRemaining = null,
        string? preferredKey = null,
        IReadOnlyList<PuzzleLayout>? catalogOverride = null)
    {
        if (faces.Length < 6 || tileWidth <= 0) return null;
        int nominalH = tileHeight > 0 ? tileHeight : (int)Math.Round(tileWidth * 1.355);

        IReadOnlyList<PuzzleLayout> catalog = catalogOverride ?? PuzzleCatalog.GetAll();
        if (catalog.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(preferredKey))
        {
            string norm = PuzzleLayout.NormalizeKey(preferredKey);
            PuzzleLayout? pref = catalog.FirstOrDefault(l =>
                l.Key.Equals(norm, StringComparison.OrdinalIgnoreCase)
                || l.Title.Equals(preferredKey.Trim(), StringComparison.OrdinalIgnoreCase));
            if (pref is not null)
            {
                LayoutAlignment? prefFit = FitKnownLayout(pref, faces, tileWidth, nominalH);
                if (prefFit is not null && prefFit.InlierRatio >= 0.80 && prefFit.RmsError <= tileWidth * 0.14)
                    return prefFit;
            }
        }

        int minPx = int.MaxValue, maxPx = int.MinValue, minPy = int.MaxValue, maxPy = int.MinValue;
        for (int i = 0; i < faces.Length; i++)
        {
            Rectangle b = faces[i].Bounds;
            if (b.X < minPx) minPx = b.X;
            if (b.X > maxPx) maxPx = b.X;
            if (b.Y < minPy) minPy = b.Y;
            if (b.Y > maxPy) maxPy = b.Y;
        }
        double obsSpanX = maxPx - minPx;
        double obsSpanY = maxPy - minPy;

        // Order layouts: exact expectedRemaining first, then all others.
        var ordered = expectedRemaining.HasValue
            ? catalog.OrderByDescending(l => l.Slots.Length == expectedRemaining.Value).ToArray()
            : catalog;

        LayoutAlignment? best = null;
        double bestScore = double.NegativeInfinity;

        foreach (PuzzleLayout layout in ordered)
        {
            if (layout.Slots.Length < faces.Length) continue;
            double layoutSpanX = (layout.MaxX - layout.MinX) * tileWidth * PriorSxFactor + layout.Layers * tileWidth * 0.12;
            double layoutSpanY = (layout.MaxY - layout.MinY) * nominalH * PriorSyFactor + layout.Layers * nominalH * 0.14;
            if (layoutSpanX < obsSpanX * 0.72 || layoutSpanY < obsSpanY * 0.72)
                continue;

            LayoutAlignment? fit = FitKnownLayout(layout, faces, tileWidth, nominalH);
            if (fit is null || fit.InlierRatio < 0.80 || fit.RmsError > tileWidth * 0.14)
                continue;

            double score = fit.InlierRatio * 100.0 - fit.RmsError * 3.0
                + (expectedRemaining.HasValue && layout.Slots.Length == expectedRemaining.Value ? 15.0 : 0.0);
            if (score > bestScore)
            {
                bestScore = score;
                best = fit;
            }
            // Early exit on a near-perfect exact-count match.
            if (expectedRemaining.HasValue && layout.Slots.Length == expectedRemaining.Value
                && fit.InlierRatio >= 0.94 && fit.RmsError <= tileWidth * 0.06)
                break;
        }

        return best;
    }

    private static int[] SelectAnchorFaces(Face[] faces, int maxAnchors)
    {
        if (faces.Length <= maxAnchors)
            return Enumerable.Range(0, faces.Length).ToArray();

        // Pick spatially distributed faces, preferring Available and named/high-shape faces.
        var ranked = Enumerable.Range(0, faces.Length)
            .OrderByDescending(i => faces[i].Available)
            .ThenByDescending(i => !string.IsNullOrEmpty(faces[i].Name) && faces[i].NameScore >= 0.65f)
            .ThenByDescending(i => faces[i].Shape)
            .ToArray();

        var chosen = new List<int>(maxAnchors);
        // Always include extremes among top candidates.
        int pool = Math.Min(ranked.Length, 24);
        chosen.Add(ranked[0]);
        while (chosen.Count < maxAnchors)
        {
            int bestIdx = -1;
            double bestMinDist = -1;
            for (int r = 0; r < pool; r++)
            {
                int idx = ranked[r];
                if (chosen.Contains(idx)) continue;
                double minDist = double.PositiveInfinity;
                Point c = faces[idx].Center;
                foreach (int ch in chosen)
                {
                    Point p = faces[ch].Center;
                    double d = (c.X - p.X) * (double)(c.X - p.X) + (c.Y - p.Y) * (double)(c.Y - p.Y);
                    if (d < minDist) minDist = d;
                }
                if (minDist > bestMinDist)
                {
                    bestMinDist = minDist;
                    bestIdx = idx;
                }
            }
            if (bestIdx < 0) break;
            chosen.Add(bestIdx);
        }
        return chosen.ToArray();
    }

    private static List<int> FilterCandidateSlots(
        PuzzleLayout layout, List<int> activeSlots, Face face, DailyChallengeDeal? dealHint)
    {
        if (dealHint is not null && dealHint.Tiles.Length == layout.Slots.Length)
        {
            if (face.Kind == FaceKind.Regular && !string.IsNullOrEmpty(face.Name) && face.NameScore >= 0.65f)
            {
                var exact = new List<int>(8);
                foreach (int si in activeSlots)
                {
                    if (dealHint.Tiles[si].Kind == FaceKind.Regular
                        && string.Equals(dealHint.Tiles[si].Name, face.Name, StringComparison.Ordinal))
                        exact.Add(si);
                }
                if (exact.Count > 0) return exact;
            }
            else if (face.Kind is FaceKind.Amber or FaceKind.Green or FaceKind.Gold or FaceKind.Lightning)
            {
                var kindMatch = new List<int>(16);
                foreach (int si in activeSlots)
                {
                    if (dealHint.Tiles[si].Kind == face.Kind)
                        kindMatch.Add(si);
                }
                if (kindMatch.Count > 0) return kindMatch;
            }
        }
        return activeSlots;
    }

    private static int QuickScore(
        PuzzleLayout layout, List<int> activeSlots, Face[] faces,
        double x0, double y0, double sx, double sy, double dzx, double dzy,
        double tol, DailyChallengeDeal? dealHint)
    {
        double tolSq = tol * tol;
        int score = 0;
        for (int fi = 0; fi < faces.Length; fi++)
        {
            Face f = faces[fi];
            double fx = f.Bounds.X, fy = f.Bounds.Y;
            bool hit = false;
            bool nameHit = false;
            for (int k = 0; k < activeSlots.Count; k++)
            {
                int si = activeSlots[k];
                TileSlot s = layout.Slots[si];
                double dx = (x0 + s.X * sx + s.Z * dzx) - fx;
                if (Math.Abs(dx) > tol) continue;
                double dy = (y0 + s.Y * sy + s.Z * dzy) - fy;
                if (Math.Abs(dy) > tol) continue;
                if (dx * dx + dy * dy <= tolSq)
                {
                    hit = true;
                    if (dealHint is not null && si < dealHint.Tiles.Length
                        && !string.IsNullOrEmpty(f.Name)
                        && string.Equals(dealHint.Tiles[si].Name, f.Name, StringComparison.Ordinal))
                    {
                        nameHit = true;
                        break;
                    }
                }
            }
            if (hit) score += nameHit ? 2 : 1;
        }
        return score;
    }

    private static (int[] SlotByFace, Dictionary<int, int> FaceBySlot, int Matched, double Rms) AssignBijective(
        PuzzleLayout layout, List<int> activeSlots, bool[] slotFree, Face[] faces,
        BoardProjection proj, double tol, DailyChallengeDeal? dealHint)
    {
        double tolSq = tol * tol;
        var pairs = new List<(int FaceIdx, int SlotId, double Cost, double DistSq)>(faces.Length * 2);

        for (int fi = 0; fi < faces.Length; fi++)
        {
            Face f = faces[fi];
            double fx = f.Bounds.X, fy = f.Bounds.Y;
            for (int k = 0; k < activeSlots.Count; k++)
            {
                int si = activeSlots[k];
                TileSlot s = layout.Slots[si];
                double px = proj.X0 + s.X * proj.Sx + s.Z * proj.DzX;
                double py = proj.Y0 + s.Y * proj.Sy + s.Z * proj.DzY;
                double dx = px - fx;
                if (Math.Abs(dx) > tol) continue;
                double dy = py - fy;
                if (Math.Abs(dy) > tol) continue;
                double distSq = dx * dx + dy * dy;
                if (distSq > tolSq) continue;

                double cost = Math.Sqrt(distSq);
                if (dealHint is not null && si < dealHint.Tiles.Length)
                {
                    DealTile dt = dealHint.Tiles[si];
                    if (dt.Kind != f.Kind) cost += proj.TileWidth * 0.22;
                    else if (!string.IsNullOrEmpty(f.Name) && f.NameScore >= 0.60f && !string.IsNullOrEmpty(dt.Name))
                    {
                        if (string.Equals(dt.Name, f.Name, StringComparison.Ordinal))
                            cost -= proj.TileWidth * 0.14;
                        else
                            cost += proj.TileWidth * 0.18;
                    }
                }
                else if (f.Available && slotFree[si])
                {
                    cost -= 0.5;
                }
                pairs.Add((fi, si, cost, distSq));
            }
        }

        pairs.Sort(static (a, b) => a.Cost.CompareTo(b.Cost));

        var slotByFace = new int[faces.Length];
        Array.Fill(slotByFace, -1);
        var faceBySlot = new Dictionary<int, int>(faces.Length);
        double sumDistSq = 0;

        foreach (var (fi, si, _, distSq) in pairs)
        {
            if (slotByFace[fi] >= 0 || faceBySlot.ContainsKey(si)) continue;
            slotByFace[fi] = si;
            faceBySlot[si] = fi;
            sumDistSq += distSq;
        }

        int matched = faceBySlot.Count;
        double rms = matched > 0 ? Math.Sqrt(sumDistSq / matched) : double.PositiveInfinity;
        return (slotByFace, faceBySlot, matched, rms);
    }

    private static BoardProjection RefineProjection(
        PuzzleLayout layout, Face[] faces, int[] slotByFace,
        BoardProjection current, int tileWidth, int nominalH)
    {
        var xs = new List<(double Coord, double Z, double Target)>(faces.Length);
        var ys = new List<(double Coord, double Z, double Target)>(faces.Length);
        int firstZ = -1;
        bool multiZ = false;

        for (int fi = 0; fi < faces.Length; fi++)
        {
            int si = slotByFace[fi];
            if (si < 0) continue;
            TileSlot s = layout.Slots[si];
            if (firstZ < 0) firstZ = s.Z;
            else if (s.Z != firstZ) multiZ = true;
            xs.Add((s.X, s.Z, faces[fi].Bounds.X));
            ys.Add((s.Y, s.Z, faces[fi].Bounds.Y));
        }

        if (xs.Count < 4) return current;

        double x0 = current.X0, sx = current.Sx, dzx = current.DzX;
        double y0 = current.Y0, sy = current.Sy, dzy = current.DzY;

        if (multiZ && TrySolve3x3(xs, out double nx0, out double nsx, out double ndzx))
        {
            double clampedSx = Math.Clamp(nsx, tileWidth * 0.48, tileWidth * 0.60);
            double clampedDzx = Math.Clamp(ndzx, -tileWidth * 0.22, -tileWidth * 0.02);
            if (Math.Abs(clampedSx - nsx) < 1e-6 && Math.Abs(clampedDzx - ndzx) < 1e-6)
            {
                x0 = nx0; sx = clampedSx; dzx = clampedDzx;
            }
            else if (TrySolve2x2FixedZ(xs, dzx, out double fx0, out double fsx))
            {
                x0 = fx0; sx = Math.Clamp(fsx, tileWidth * 0.48, tileWidth * 0.60);
            }
        }
        else if (TrySolve2x2FixedZ(xs, dzx, out double fx0, out double fsx))
        {
            x0 = fx0;
            sx = Math.Clamp(fsx, tileWidth * 0.48, tileWidth * 0.60);
        }

        if (multiZ && TrySolve3x3(ys, out double ny0, out double nsy, out double ndzy))
        {
            double clampedSy = Math.Clamp(nsy, nominalH * 0.48, nominalH * 0.60);
            double clampedDzy = Math.Clamp(ndzy, -nominalH * 0.25, -nominalH * 0.04);
            if (Math.Abs(clampedSy - nsy) < 1e-6 && Math.Abs(clampedDzy - ndzy) < 1e-6)
            {
                y0 = ny0; sy = clampedSy; dzy = clampedDzy;
            }
            else if (TrySolve2x2FixedZ(ys, dzy, out double fy0, out double fsy))
            {
                y0 = fy0; sy = Math.Clamp(fsy, nominalH * 0.48, nominalH * 0.60);
            }
        }
        else if (TrySolve2x2FixedZ(ys, dzy, out double fy0, out double fsy))
        {
            y0 = fy0;
            sy = Math.Clamp(fsy, nominalH * 0.48, nominalH * 0.60);
        }

        return new BoardProjection(x0, y0, sx, sy, dzx, dzy, tileWidth, nominalH);
    }

    private static bool TrySolve2x2FixedZ(
        List<(double C, double Z, double T)> pts, double dz,
        out double b0, out double b1)
    {
        double n = pts.Count, sc = 0, scc = 0, st = 0, sct = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            double c = pts[i].C;
            double t = pts[i].T - pts[i].Z * dz;
            sc += c; scc += c * c; st += t; sct += c * t;
        }
        double det = n * scc - sc * sc;
        if (Math.Abs(det) < 1e-6) { b0 = b1 = 0; return false; }
        b0 = (st * scc - sc * sct) / det;
        b1 = (n * sct - sc * st) / det;
        return double.IsFinite(b0) && double.IsFinite(b1);
    }

    private static bool TrySolve3x3(
        List<(double C, double Z, double T)> pts,
        out double b0, out double b1, out double b2)
    {
        double a00 = pts.Count, a01 = 0, a02 = 0, a11 = 0, a12 = 0, a22 = 0;
        double r0 = 0, r1 = 0, r2 = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            double c = pts[i].C, z = pts[i].Z, t = pts[i].T;
            a01 += c; a02 += z;
            a11 += c * c; a12 += c * z; a22 += z * z;
            r0 += t; r1 += c * t; r2 += z * t;
        }
        double a10 = a01, a20 = a02, a21 = a12;
        double det = a00 * (a11 * a22 - a12 * a21)
            - a01 * (a10 * a22 - a12 * a20)
            + a02 * (a10 * a21 - a11 * a20);
        if (Math.Abs(det) < 1e-6) { b0 = b1 = b2 = 0; return false; }

        double d0 = r0 * (a11 * a22 - a12 * a21)
            - a01 * (r1 * a22 - a12 * r2)
            + a02 * (r1 * a21 - a11 * r2);
        double d1 = a00 * (r1 * a22 - a12 * r2)
            - r0 * (a10 * a22 - a12 * a20)
            + a02 * (a10 * r2 - r1 * a20);
        double d2 = a00 * (a11 * r2 - r1 * a21)
            - a01 * (a10 * r2 - r1 * a20)
            + r0 * (a10 * a21 - a11 * a20);

        b0 = d0 / det;
        b1 = d1 / det;
        b2 = d2 / det;
        return double.IsFinite(b0) && double.IsFinite(b1) && double.IsFinite(b2);
    }
}
