using System.Drawing;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal enum Theme { Auto, Tranquility, Underwater, AutumnGlade, Cosmos }
internal enum TileStyle { Auto, Standard, Large }
internal enum FaceKind { Regular, Amber, Green, Gold, Lightning, Dark }
internal sealed record Face(Rectangle Bounds, FaceKind Kind, bool Available, float[] Pattern, double Shape)
{
    public int? Rank { get; init; }
    public int? RankHue { get; init; }
    public LightningCounter? Lightning { get; init; }
    public string? Name { get; init; }
    public float NameScore { get; init; }
    public int? SlotId { get; init; }
    public (int X, int Y, int Z)? GridPos { get; init; }
    public Point Center => new(Bounds.X + Bounds.Width / 2, Bounds.Y + Bounds.Height / 2);
}
internal sealed record BoardView(Theme Theme, Face[] Faces, int TileWidth, LayoutAlignment? Alignment = null);
internal readonly record struct Candidate(Rectangle Bounds, FaceKind Kind, bool Available, double Shape, FaceKind FallbackKind = FaceKind.Dark);

internal sealed class BoardReader
{
    private GameTextReader? textReader;
    public BoardView Read(PixelImage image, Rectangle boardArea, Theme theme, TileStyle style, CancellationToken token, int hudCenter = -1, LightningCounter[]? lightning = null, bool recovery = false, bool allowGold = true, PuzzleLayout? knownLayout = null, bool[]? removedSlots = null, BoardProjection? knownProjection = null)
    {
        if (boardArea.Width < 90 || boardArea.Height < 90
            || !new Rectangle(0, 0, image.Width, image.Height).Contains(boardArea))
            throw new InvalidOperationException("The playable area is too small or outside the screenshot.");

        theme = theme == Theme.Auto ? GuessTheme(image, hudCenter < 0 ? boardArea.Top * 2 / 3 : hudCenter) : theme;
        TileReader.Prefetch(theme, style);

        if (knownLayout is not null && knownProjection is { TileWidth: > 0 } proj && !recovery && style != TileStyle.Large)
        {
            GameTextReader? fastText = lightning is { Length: > 0 } ? (textReader ??= new GameTextReader()) : null;
            if (TryReadFromKnownProjection(image, boardArea, theme, style, allowGold,
                knownLayout, proj, removedSlots, lightning, fastText, token) is { } directBoard)
            {
                return directBoard;
            }
        }
        var candidates = new List<Candidate>();
        int minWidth = Math.Max(14, image.Width / 52);
        int maxWidth = Math.Min(image.Width / 4, boardArea.Height / 3);
        int offset = Math.Max(1, image.Width / 850);
        int margin = Math.Max(4 * offset, image.Width / 90);
        var area = Rectangle.Inflate(boardArea, -margin, -4 * offset);

        var palette = FacePalette.Find(image, area, theme, minWidth, maxWidth, token, recovery, allowGold);
        palette.RemoveAll(face => InControlArea(face.Bounds, boardArea) || SitsOnUndoTray(image, face.Bounds, boardArea));
        candidates.AddRange(palette);

        bool hasPaletteScale = palette.Count >= 2;
        int knownWidth = hasPaletteScale ? PaletteWidth(palette) : 0;
        int knownTolerance = hasPaletteScale ? Math.Max(4, knownWidth / 8) : 0;
        int fitMinW = hasPaletteScale ? Math.Max(minWidth, knownWidth - knownTolerance) : minWidth;
        int fitMaxW = hasPaletteScale ? Math.Min(maxWidth, knownWidth + knownTolerance) : maxWidth;

        byte[]? solidMask = lightning is null or { Length: 0 }
            ? FacePalette.BuildOccupancyMask(area, palette, 185)
            : null;

        int edgeYEnd = area.Bottom - minWidth;
        int areaW = area.Width, areaH = area.Height;
        int edgeRows = edgeYEnd - area.Top;
        if (edgeRows >= 160)
        {
            int chunks = Math.Min(Environment.ProcessorCount, Math.Max(1, edgeRows / 32));
            var localLists = new List<Candidate>[chunks];
            Parallel.For(0, chunks, new ParallelOptions { CancellationToken = token }, chunk =>
            {
                var local = new List<Candidate>();
                int yStart = area.Top + chunk * edgeRows / chunks;
                int yStop = area.Top + (chunk + 1) * edgeRows / chunks;
                ScanHorizontalEdges(image, area, yStart, yStop, offset, minWidth, maxWidth, fitMinW, fitMaxW,
                    theme, local, token, lightning, allowGold, solidMask, areaW, areaH);
                localLists[chunk] = local;
            });
            for (int c = 0; c < chunks; c++)
                if (localLists[c].Count > 0) candidates.AddRange(localLists[c]);
        }
        else if (edgeRows > 0)
        {
            ScanHorizontalEdges(image, area, area.Top, edgeYEnd, offset, minWidth, maxWidth, fitMinW, fitMaxW,
                theme, candidates, token, lightning, allowGold, solidMask, areaW, areaH);
        }

        if (candidates.Count == 0) return new BoardView(theme, [], 0);
        int width = hasPaletteScale
            ? knownWidth
            : candidates.Select(c => c.Bounds.Width).Distinct()
                .MaxBy(w => candidates.Where(c => Math.Abs(c.Bounds.Width - w) <= Math.Max(2, w / 22))
                    .GroupBy(c => (c.Bounds.X / Math.Max(1, w / 3), c.Bounds.Y / Math.Max(1, w / 3)))
                    .Sum(g => g.Max(c => c.Shape)));
        int nominalHeight = hasPaletteScale ? PaletteHeight(palette, width) : (int)Math.Round(width * 1.355);
        RecoverJoinedEdges(image, area, width, theme, candidates, token, lightning, allowGold, solidMask);
        var faces = new List<Face>();
        var incumbentScores = new List<float>();
        GameTextReader? text = lightning is { Length: > 0 } ? (textReader ??= new GameTextReader()) : null;
        int widthTolerance = hasPaletteScale ? knownTolerance : Math.Max(3, width / 6);
        foreach (var candidate in candidates.OrderByDescending(c => c.Shape))
        {
            Rectangle bounds = candidate.Bounds;
            bool shrunkenRegular = hasPaletteScale && candidate.Kind == FaceKind.Regular && candidate.Available
                && candidate.Shape <= 95 && bounds.Width >= (int)Math.Floor(width * .62) && bounds.Width < width - widthTolerance;
            bool shrunkenWild = hasPaletteScale && candidate.Kind is FaceKind.Amber or FaceKind.Green
                && candidate.Available && candidate.Shape >= 185
                && bounds.Width >= (int)Math.Floor(width * .70) && bounds.Width < width - widthTolerance;
            if (!shrunkenRegular && !shrunkenWild && Math.Abs(bounds.Width - width) > widthTolerance) continue;
            if (InControlArea(bounds, boardArea) || SitsOnUndoTray(image, bounds, boardArea)) continue;

            int replaceIndex = -1;
            int overlapCount = 0;
            for (int fi = 0; fi < faces.Count; fi++)
            {
                if (Overlap(faces[fi].Bounds, bounds) > .42)
                {
                    overlapCount++;
                    replaceIndex = fi;
                }
            }
            Face? replacedIncumbent = null;
            if (overlapCount > 1) continue;
            if (overlapCount == 1)
            {
                Face inc = faces[replaceIndex];
                if (inc.Shape >= 185
                    || inc.Kind is not (FaceKind.Regular or FaceKind.Amber or FaceKind.Green)
                    || candidate.Kind is not (FaceKind.Regular or FaceKind.Amber or FaceKind.Green))
                    continue;
                if (Math.Abs(inc.Bounds.X - bounds.X) < 5 && Math.Abs(inc.Bounds.Y - bounds.Y) < 5
                    && inc.Kind == candidate.Kind && Math.Abs(inc.Bounds.Width - bounds.Width) < 4)
                    continue;
                replacedIncumbent = inc;
            }

            if (hasPaletteScale && candidate.Shape < 172 && candidate.Kind != FaceKind.Regular
                && (bounds.Width > width + 4 || bounds.Height > nominalHeight + 5))
                bounds = RefineBounds(image, bounds, width, nominalHeight, theme, lightning, allowGold);
            var counter = candidate.Kind == FaceKind.Lightning && text is not null
                ? LightningReader.ReadTile(image, bounds, lightning!, text, token) : null;
            if (ResolveCandidateKind(candidate, counter, theme) is not { } kind) continue;
            if (hasPaletteScale && candidate.Shape < 172 && kind == FaceKind.Regular)
            {
                if (candidate.Available || HasDarkTopWithBrightFace(image, bounds))
                {
                    if (Math.Abs(bounds.Width - width) >= 2
                        || Math.Abs(bounds.Height - nominalHeight) >= 3
                        || HasDarkTopStrip(image, bounds))
                    {
                        if (RefineRegularBounds(image, bounds, width, nominalHeight, faces, replacedIncumbent) is { } better)
                            bounds = better;
                        else if (shrunkenRegular)
                            continue;
                    }
                    bool blocked = false;
                    for (int fi = 0; fi < faces.Count; fi++)
                    {
                        if (fi == replaceIndex) continue;
                        Face f = faces[fi];
                        if ((candidate.Available && f.Shape >= 185 && Overlap(f.Bounds, bounds) > .30)
                            || Overlap(f.Bounds, bounds) > .42)
                        {
                            blocked = true;
                            break;
                        }
                    }
                    if (blocked) continue;
                }
                else if (bounds.Width > width + 4 || bounds.Height > nominalHeight + 5)
                {
                    bounds = RefineBounds(image, bounds, width, nominalHeight, theme, lightning, allowGold);
                }
            }

            if (replaceIndex >= 0)
            {
                if (kind is not (FaceKind.Regular or FaceKind.Amber or FaceKind.Green)) continue;
                bool otherConflict = false;
                for (int fi = 0; fi < faces.Count; fi++)
                {
                    if (fi == replaceIndex) continue;
                    if (Overlap(faces[fi].Bounds, bounds) > .42) { otherConflict = true; break; }
                }
                if (otherConflict) continue;

                float incScore = incumbentScores[replaceIndex];
                if (incScore == float.MinValue)
                {
                    incScore = TileReader.QuickTemplateScore(image, replacedIncumbent!.Bounds, replacedIncumbent.Kind, theme, style);
                    incumbentScores[replaceIndex] = incScore;
                }
                float candScore = TileReader.QuickTemplateScore(image, bounds, kind, theme, style);
                if (float.IsNaN(candScore) || float.IsNaN(incScore) || candScore < 0.56f || candScore < incScore + 0.14f)
                    continue;

                faces[replaceIndex] = new Face(bounds, kind, candidate.Available,
                    ReadPattern(image, bounds, style), candidate.Shape)
                {
                    Lightning = counter,
                    Rank = style == TileStyle.Large && kind == FaceKind.Regular && candidate.Available
                        ? CounterDigits.ReadRank(image, bounds) : null,
                    RankHue = style == TileStyle.Large && kind == FaceKind.Regular && candidate.Available
                        ? ReadRankHue(image, bounds) : null
                };
                incumbentScores[replaceIndex] = candScore;
                continue;
            }

            faces.Add(new Face(bounds, kind, candidate.Available,
                ReadPattern(image, bounds, style), candidate.Shape)
            {
                Lightning = counter,
                Rank = style == TileStyle.Large && kind == FaceKind.Regular && candidate.Available
                    ? CounterDigits.ReadRank(image, bounds) : null,
                RankHue = style == TileStyle.Large && kind == FaceKind.Regular && candidate.Available
                    ? ReadRankHue(image, bounds) : null
            });
            incumbentScores.Add(float.MinValue);
        }

        RefineBoardAvailability(image, faces, theme);
        foreach (int i in Enumerable.Range(0, faces.Count))
        {
            Face face = faces[i];
            if (face.Lightning is null) continue;
            faces[i] = face with { Available = IsLightningAvailable(face, faces, image) };
        }
        TileReader.Assign(image, faces, theme, style);
        if (hasPaletteScale && style != TileStyle.Large)
        {
            bool realigned = false;
            for (int i = 0; i < faces.Count; i++)
            {
                Face face = faces[i];
                if (face is not { Available: true, Kind: FaceKind.Regular, Shape: < 190 }) continue;
                if (face.Name is not null
                    && !OverlapsSameColumnBelow(face, faces, width, nominalHeight))
                    continue;
                if (RefineRegularBounds(image, face.Bounds, width, nominalHeight, faces, face) is not { } frame
                    || (Math.Abs(frame.X - face.Bounds.X) < 3 && Math.Abs(frame.Y - face.Bounds.Y) < 3)) continue;
                faces[i] = face with { Bounds = frame, Pattern = ReadPattern(image, frame, style), Name = null, NameScore = 0 };
                realigned = true;
            }
            if (theme == Theme.Underwater)
                realigned |= AlignUnderwaterFrames(image, boardArea, faces, style);
            if (realigned)
            {
                RefineBoardAvailability(image, faces, theme);
            }
            bool recoveredFlowers = recovery && theme == Theme.Tranquility && RecoverBrightFlowers(image, faces);
            bool recoveredResidual = false;
            if (recovery)
            {
                List<Face> residual = TileReader.ScanResidualTiles(image, area, boardArea, width, nominalHeight, faces, theme, style, allowGold, token);
                if (residual.Count > 0)
                {
                    faces.AddRange(residual);
                    RefineBoardAvailability(image, faces, theme);
                    recoveredResidual = true;
                }
            }
            if (realigned || recoveredFlowers || recoveredResidual) TileReader.Assign(image, faces, theme, style);
        }

        LayoutAlignment? alignment = null;
        if (knownLayout is not null && faces.Count >= 4 && width > 0)
        {
            alignment = ApplyLayoutRefinement(image, boardArea, width, nominalHeight, faces, theme, style,
                allowGold, knownLayout, removedSlots, lightning, text, token);
        }

        RemoveUnconfirmedFlowers(image, faces, theme, style);
        Face[] ordered = faces.OrderBy(f => f.Bounds.Y).ThenBy(f => f.Bounds.X).ToArray();
        if (alignment is not null)
        {
            // Remap SlotByFaceIndex / FaceIndexBySlot after sorting faces.
            var slotByOrdered = new int[ordered.Length];
            var faceBySlot = new Dictionary<int, int>(ordered.Length);
            for (int i = 0; i < ordered.Length; i++)
            {
                if (ordered[i].SlotId is { } sid)
                {
                    slotByOrdered[i] = sid;
                    faceBySlot[sid] = i;
                }
                else
                {
                    slotByOrdered[i] = -1;
                }
            }
            alignment = alignment with { SlotByFaceIndex = slotByOrdered, FaceIndexBySlot = faceBySlot };
        }
        return new BoardView(theme, ordered, width, alignment);
    }

    // On stacked underwater tiles, the pale lower bevel can be mistaken for the
    // next tile's top. Look for a dark-to-light transition across the whole rim.
    private static bool AlignUnderwaterFrames(PixelImage image, Rectangle area, List<Face> faces, TileStyle style)
    {
        bool changed = false;
        for (int i = 0; i < faces.Count; i++)
        {
            var face = faces[i];
            if (face is not { Kind: FaceKind.Regular, Available: true, Shape: < 190 }) continue;
            var bounds = face.Bounds;
            int radius = bounds.Height / 3;
            int top = bounds.Top, best = 4;
            for (int y = Math.Max(area.Top + 2, bounds.Top - radius);
                y <= Math.Min(area.Bottom - bounds.Height, bounds.Top + radius); y++)
            {
                int votes = 0;
                for (int j = 1; j <= 7; j++)
                {
                    int x = bounds.X + bounds.Width * j / 8;
                    Rgb p = image[x, y];
                    if (p.Lightness >= 200 && p.Lightness - image[x, y - 2].Lightness >= 32
                        && Classify(p, Theme.Underwater) == (FaceKind.Regular, true)) votes++;
                }
                if (votes <= best) continue;
                best = votes;
                top = y;
            }
            if (Math.Abs(top - bounds.Top) <= bounds.Height / 10) continue;
            var aligned = bounds with { Y = top };
            if (faces.Any(other => other != face && Overlap(other.Bounds, aligned) > .42)) continue;
            faces[i] = face with { Bounds = aligned, Pattern = ReadPattern(image, aligned, style), Name = null, NameScore = 0 };
            changed = true;
        }
        return changed;
    }

    internal static void RemoveUnconfirmedFlowers(PixelImage image, List<Face> faces, Theme theme, TileStyle style)
    {
        if (theme == Theme.Underwater && style != TileStyle.Large)
        {
            // The illuminated seabed can pass the cyan season-tile probe in an empty slot.
            faces.RemoveAll(face => face is { Kind: FaceKind.Amber or FaceKind.Green, Available: true, Name: null }
                && TileReader.QuickTemplateScore(image, face.Bounds, face.Kind, theme, style) < .40f);
            return;
        }
        if (theme != Theme.Tranquility || style == TileStyle.Large) return;

        // Grass visible through empty slots passes the green color probe. Keep the
        // pink/purple petals of partially covered tiles even when their names are unclear.
        // QuickTemplateScore returns NaN without the atlas, preserving visual-only play.
        faces.RemoveAll(face => face is { Kind: FaceKind.Green, Available: true, Name: null }
            && !HasPetals(face.Bounds)
            && TileReader.QuickTemplateScore(image, face.Bounds, face.Kind, theme, style) < .40f);

        bool HasPetals(Rectangle bounds)
        {
            int petals = 0;
            for (int y = 2; y <= 17; y++)
            for (int x = 2; x <= 17; x++)
            {
                Rgb pixel = image[bounds.X + bounds.Width * x / 20, bounds.Y + bounds.Height * y / 20];
                if (pixel.Red > 110 && pixel.Red > pixel.Green + 30 && pixel.Blue >= pixel.Green - 15
                    && ++petals >= 4) return true;
            }
            return false;
        }
    }

    private static LayoutAlignment? ApplyLayoutRefinement(
        PixelImage image, Rectangle boardArea, int width, int nominalHeight,
        List<Face> faces, Theme theme, TileStyle style, bool allowGold,
        PuzzleLayout layout, bool[]? removedSlots, LightningCounter[]? lightning,
        GameTextReader? text, CancellationToken token)
    {
        LayoutAlignment? alignment = LayoutMatcher.FitKnownLayout(layout, faces.ToArray(), width, nominalHeight, removedSlots);
        if (alignment is null) return null;

        var faceBySlot = new Dictionary<int, int>(alignment.FaceIndexBySlot);
        for (int i = 0; i < faces.Count; i++)
        {
            int sid = alignment.SlotByFaceIndex[i];
            if (sid >= 0)
            {
                TileSlot s = layout.Slots[sid];
                faces[i] = faces[i] with { SlotId = sid, GridPos = (s.X, s.Y, s.Z) };
            }
        }

        // Recover missing active exposed slots directly at their projected 3D coordinates.
        bool recoveredAny = false;
        var recoveredIndices = new List<int>();
        for (int sid = 0; sid < layout.Slots.Length; sid++)
        {
            if (faceBySlot.ContainsKey(sid)) continue;
            if (removedSlots is not null && sid < removedSlots.Length && removedSlots[sid]) continue;
            bool coveredByVisible = false;
            foreach (int cov in layout.CoveredBy[sid])
            {
                if (faceBySlot.ContainsKey(cov)
                    || (removedSlots is not null && cov < removedSlots.Length && !removedSlots[cov]))
                {
                    coveredByVisible = true;
                    break;
                }
            }
            if (coveredByVisible) continue;

            TileSlot s = layout.Slots[sid];
            Rectangle rect = alignment.Projection.ProjectBounds(s.X, s.Y, s.Z);
            if (!boardArea.Contains(rect) || InControlArea(rect, boardArea) || SitsOnUndoTray(image, rect, boardArea))
                continue;
            bool overlapsExisting = false;
            for (int fi = 0; fi < faces.Count; fi++)
            {
                if (Overlap(faces[fi].Bounds, rect) > 0.45) { overlapsExisting = true; break; }
            }
            if (overlapsExisting) continue;

            if (ProbeProjectedSlot(image, rect, theme, style, allowGold, lightning, text, token) is { } recovered)
            {
                int idx = faces.Count;
                faces.Add(recovered with { SlotId = sid, GridPos = (s.X, s.Y, s.Z) });
                faceBySlot[sid] = idx;
                recoveredIndices.Add(idx);
                recoveredAny = true;
            }
        }

        if (recoveredAny)
        {
            RefineBoardAvailability(image, faces, theme);
            TileReader.Assign(image, faces, theme, style);
            // Drop recovered regular tiles that failed template confirmation so we never hallucinate removed slots.
            for (int ri = recoveredIndices.Count - 1; ri >= 0; ri--)
            {
                int idx = recoveredIndices[ri];
                Face f = faces[idx];
                if (f.Kind == FaceKind.Regular && (string.IsNullOrEmpty(f.Name) || f.NameScore < 0.56f))
                {
                    if (f.SlotId is { } dropSid) faceBySlot.Remove(dropSid);
                    faces.RemoveAt(idx);
                }
            }
            // Rebuild faceBySlot indices if any removed.
            faceBySlot.Clear();
            for (int i = 0; i < faces.Count; i++)
                if (faces[i].SlotId is { } sid) faceBySlot[sid] = i;
        }

        // Enforce exact 3D cover occlusion: a tile covered by any visible higher-layer tile cannot be available.
        for (int i = 0; i < faces.Count; i++)
        {
            if (faces[i].SlotId is not { } sid || !faces[i].Available) continue;
            foreach (int cov in layout.CoveredBy[sid])
            {
                if (faceBySlot.ContainsKey(cov))
                {
                    faces[i] = faces[i] with { Available = false };
                    break;
                }
            }
        }

        return alignment;
    }

    private static BoardView? TryReadFromKnownProjection(
        PixelImage image, Rectangle boardArea, Theme theme, TileStyle style, bool allowGold,
        PuzzleLayout layout, BoardProjection proj, bool[]? removedSlots,
        LightningCounter[]? lightning, GameTextReader? text, CancellationToken token)
    {
        int n = layout.Slots.Length;
        var active = new bool[n];
        for (int i = 0; i < n; i++)
            active[i] = removedSlots is null || i >= removedSlots.Length || !removedSlots[i];

        var order = new List<int>(n);
        for (int i = 0; i < n; i++)
        {
            if (!active[i]) continue;
            TileSlot s = layout.Slots[i];
            bool exactCovered = false;
            foreach (int c in layout.CoveredBy[i])
            {
                if (active[c] && layout.Slots[c].X == s.X && layout.Slots[c].Y == s.Y)
                {
                    exactCovered = true;
                    break;
                }
            }
            if (!exactCovered) order.Add(i);
        }
        if (order.Count == 0) return null;

        // Visit higher Z first so exposed occlusion checks match rendered draw order.
        order.Sort((a, b) => layout.Slots[b].Z.CompareTo(layout.Slots[a].Z));

        var faces = new List<Face>(order.Count);
        var occluders = new List<Rectangle>(order.Count);
        foreach (int sid in order)
        {
            token.ThrowIfCancellationRequested();
            TileSlot s = layout.Slots[sid];
            Rectangle rect = proj.ProjectBounds(s.X, s.Y, s.Z);
            if (!boardArea.Contains(rect) || InControlArea(rect, boardArea) || SitsOnUndoTray(image, rect, boardArea))
                continue;

            if (ProbeProjectedSlotAny(image, rect, occluders, theme, style, allowGold, lightning, text, token) is { } face)
            {
                faces.Add(face with { SlotId = sid, GridPos = (s.X, s.Y, s.Z), Shape = 175 + s.Z * 5 });
                occluders.Add(rect);
            }
        }

        if (faces.Count < (order.Count <= 6 ? Math.Max(2, order.Count) : 4))
            return null;
        if (removedSlots is not null && Array.IndexOf(removedSlots, true) >= 0 && faces.Count < order.Count * 0.78)
            return null;

        RefineBoardAvailability(image, faces, theme);
        var presentSlots = new HashSet<int>(faces.Count);
        for (int i = 0; i < faces.Count; i++)
            if (faces[i].SlotId is { } sid) presentSlots.Add(sid);

        for (int i = 0; i < faces.Count; i++)
        {
            if (faces[i].SlotId is not { } sid || !faces[i].Available) continue;
            foreach (int cov in layout.CoveredBy[sid])
            {
                if (presentSlots.Contains(cov))
                {
                    faces[i] = faces[i] with { Available = false };
                    break;
                }
            }
        }

        TileReader.Assign(image, faces, theme, style);
        RemoveUnconfirmedFlowers(image, faces, theme, style);
        if (faces.Count < 2) return null;

        // Drift guard: if enough bright regular tiles were probed, confirm the template matcher agrees.
        int checkedReg = 0, namedReg = 0;
        for (int i = 0; i < faces.Count; i++)
        {
            Face f = faces[i];
            if (f.Available && f.Kind == FaceKind.Regular)
            {
                // A shifted marine icon may look like a different animal. Re-detect the frames
                // if the projected crop cannot establish a reliable match.
                if (theme == Theme.Underwater && f.NameScore < .45f) return null;
                checkedReg++;
                if (!string.IsNullOrEmpty(f.Name) && f.NameScore >= 0.55f) namedReg++;
            }
        }
        if (checkedReg >= 4 && namedReg * 4 < checkedReg * 3)
            return null;

        Face[] ordered = faces.OrderBy(f => f.Bounds.Y).ThenBy(f => f.Bounds.X).ToArray();
        var slotByOrdered = new int[ordered.Length];
        var faceBySlot = new Dictionary<int, int>(ordered.Length);
        for (int i = 0; i < ordered.Length; i++)
        {
            int sid = ordered[i].SlotId ?? -1;
            slotByOrdered[i] = sid;
            if (sid >= 0) faceBySlot[sid] = i;
        }
        var alignment = new LayoutAlignment(layout, proj, slotByOrdered, faceBySlot, 0, 1.0);
        return new BoardView(theme, ordered, proj.TileWidth, alignment);
    }

    private static Face? ProbeProjectedSlotAny(
        PixelImage image, Rectangle rect, List<Rectangle> occluders,
        Theme theme, TileStyle style, bool allowGold,
        LightningCounter[]? lightning, GameTextReader? text, CancellationToken token)
    {
        int valid = 0, regAny = 0, regBright = 0, amberAny = 0, amberBright = 0, greenAny = 0, greenBright = 0;
        for (int yi = 2; yi <= 8; yi += 2)
        for (int xi = 1; xi <= 7; xi += 2)
        {
            int px = rect.X + rect.Width * xi / 8;
            int py = rect.Y + rect.Height * yi / 10;
            if ((uint)px >= (uint)image.Width || (uint)py >= (uint)image.Height) continue;
            bool blocked = false;
            for (int oi = 0; oi < occluders.Count; oi++)
                if (occluders[oi].Contains(px, py)) { blocked = true; break; }
            if (blocked) continue;
            valid++;
            var (pk, avail) = Classify(image.GetUnchecked(px, py), theme);
            if (pk == FaceKind.Regular) { regAny++; if (avail) regBright++; }
            else if (pk == FaceKind.Amber) { amberAny++; if (avail) amberBright++; }
            else if (pk == FaceKind.Green) { greenAny++; if (avail) greenBright++; }
        }
        if (valid < 4) return null;

        if (lightning is { Length: > 0 } && text is not null && LightningReader.LooksLikeLightningFace(image, rect)
            && LightningReader.ReadTile(image, rect, lightning, text, token) is { } counter)
        {
            return new Face(rect, FaceKind.Lightning, true, ReadPattern(image, rect, style), 175) { Lightning = counter };
        }
        if (amberAny >= 4 && amberAny >= regAny && amberAny >= greenAny)
        {
            FaceKind k = allowGold && LooksLikeGoldFace(image, rect) ? FaceKind.Gold : FaceKind.Amber;
            return new Face(rect, k, amberBright * 2 >= amberAny, ReadPattern(image, rect, style), 175);
        }
        if (greenAny >= 4 && greenAny >= regAny)
            return new Face(rect, FaceKind.Green, greenBright * 2 >= greenAny, ReadPattern(image, rect, style), 175);
        if (regAny >= 4)
            return new Face(rect, FaceKind.Regular, regBright * 2 >= regAny, ReadPattern(image, rect, style), 175);
        return null;
    }

    private static Face? ProbeProjectedSlot(
        PixelImage image, Rectangle rect, Theme theme, TileStyle style, bool allowGold,
        LightningCounter[]? lightning, GameTextReader? text, CancellationToken token)
    {
        int brightReg = 0, brightAmber = 0, brightGreen = 0, total = 0;
        for (int yi = 2; yi <= 8; yi += 2)
        for (int xi = 2; xi <= 6; xi += 2)
        {
            int px = rect.X + rect.Width * xi / 8;
            int py = rect.Y + rect.Height * yi / 10;
            if ((uint)px >= (uint)image.Width || (uint)py >= (uint)image.Height) continue;
            total++;
            var (pk, avail) = Classify(image.GetUnchecked(px, py), theme);
            if (!avail) continue;
            if (pk == FaceKind.Regular) brightReg++;
            else if (pk == FaceKind.Amber) brightAmber++;
            else if (pk == FaceKind.Green) brightGreen++;
        }
        if (total < 6) return null;

        if (lightning is { Length: > 0 } && text is not null && LightningReader.LooksLikeLightningFace(image, rect)
            && LightningReader.ReadTile(image, rect, lightning, text, token) is { } counter)
        {
            return new Face(rect, FaceKind.Lightning, true, ReadPattern(image, rect, style), 175) { Lightning = counter };
        }
        if (brightAmber >= 5 && brightAmber >= brightReg && brightAmber >= brightGreen)
        {
            FaceKind k = allowGold && LooksLikeGoldFace(image, rect) ? FaceKind.Gold : FaceKind.Amber;
            return new Face(rect, k, true, ReadPattern(image, rect, style), 175);
        }
        if (brightGreen >= 5 && brightGreen >= brightReg)
            return new Face(rect, FaceKind.Green, true, ReadPattern(image, rect, style), 175);
        if (brightReg >= 6)
            return new Face(rect, FaceKind.Regular, true, ReadPattern(image, rect, style), 175);
        return null;
    }

    private static bool OverlapsSameColumnBelow(Face face, List<Face> faces, int width, int nominalHeight)
    {
        for (int i = 0; i < faces.Count; i++)
        {
            Face other = faces[i];
            if (ReferenceEquals(other, face)) continue;
            if (Math.Abs(other.Center.X - face.Center.X) <= width / 3
                && other.Bounds.Top > face.Bounds.Top + nominalHeight / 2
                && other.Bounds.Top < face.Bounds.Bottom - 5)
                return true;
        }
        return false;
    }

    private static bool RecoverBrightFlowers(PixelImage image, List<Face> faces)
    {
        bool updated = false;
        for (int i = 0; i < faces.Count; i++)
        {
            Face face = faces[i];
            if (face is not { Kind: FaceKind.Regular, Available: false }) continue;
            Rectangle b = face.Bounds;
            int green = 0;
            for (int yi = 3; yi <= 8; yi++)
            for (int xi = 2; xi <= 6; xi++)
            {
                Rgb pixel = image[b.X + b.Width * xi / 8, b.Y + b.Height * yi / 10];
                if (Classify(pixel, Theme.Tranquility) == (FaceKind.Green, true)) green++;
            }
            // A neighboring white tile can skew the detected kind, while the flower still fills most of the interior.
            if (green < 18) continue;
            faces[i] = face with { Kind = FaceKind.Green, Available = true, Name = null, NameScore = 0 };
            updated = true;
        }
        return updated;
    }

    private static void RefineBoardAvailability(PixelImage image, List<Face> faces, Theme theme)
    {
        int count = faces.Count;
        if (count == 0) return;

        int themeThreshold = theme == Theme.AutumnGlade ? 174 : 181;
        var coveredByUpper = new bool[count];
        var upperMasks = new List<Rectangle>[count];

        for (int i = 0; i < count; i++)
        {
            Face fi = faces[i];
            if (fi.Kind == FaceKind.Lightning) continue;
            List<Rectangle>? occluders = null;
            for (int j = 0; j < count; j++)
            {
                if (i == j) continue;
                Face fj = faces[j];
                Rectangle hit = Rectangle.Intersect(fi.Bounds, fj.Bounds);
                if (hit.Width <= 0 || hit.Height <= 0) continue;

                bool higherByShape = (fj.Shape >= 185 && fi.Shape < 185) || fj.Shape > fi.Shape + 5;
                if (higherByShape)
                {
                    occluders ??= [];
                    occluders.Add(fj.Bounds);
                }

                if (hit.Width > fi.Bounds.Width * .15 && hit.Height > fi.Bounds.Height * .15)
                {
                    if ((fj.Shape >= 185 && fi.Shape < 185)
                        || (fj.Shape > fi.Shape + 15
                            && InteriorEdge(image, fj.Bounds, fi.Bounds) > InteriorEdge(image, fi.Bounds, fj.Bounds) + 8))
                    {
                        coveredByUpper[i] = true;
                        occluders ??= [];
                        if (!occluders.Contains(fj.Bounds)) occluders.Add(fj.Bounds);
                    }
                }
            }
            upperMasks[i] = occluders ?? [];
        }

        // First pass: measure exposed (non-occluded) regular brightness p75 for board-wide bimodal split.
        var regP75s = new int[count];
        var regCounts = new int[count];
        var regBrightCounts = new int[count];
        var regDarkCounts = new int[count];
        var boardRegP75 = new List<int>(count);
        var lumaBuf = new List<int>(64);

        for (int i = 0; i < count; i++)
        {
            Face face = faces[i];
            if (face.Kind == FaceKind.Lightning) continue;
            Rectangle b = face.Bounds;
            if (b.Width < 8 || b.Height < 8) continue;

            List<Rectangle> occluders = upperMasks[i];
            lumaBuf.Clear();
            int brightReg = 0, darkReg = 0;
            for (int yi = 1; yi <= 9; yi++)
            {
                int py = b.Y + b.Height * yi / 10;
                for (int xi = 1; xi <= 7; xi++)
                {
                    int px = b.X + b.Width * xi / 8;
                    if (IsInsideAny(occluders, px, py)) continue;
                    Rgb p = image[px, py];
                    var (pk, pAvail) = Classify(p, theme);
                    if (pk == FaceKind.Regular)
                    {
                        lumaBuf.Add(p.Lightness);
                        if (pAvail) brightReg++; else darkReg++;
                    }
                }
            }
            regCounts[i] = lumaBuf.Count;
            regBrightCounts[i] = brightReg;
            regDarkCounts[i] = darkReg;
            if (lumaBuf.Count > 0)
            {
                lumaBuf.Sort();
                int p75 = lumaBuf[lumaBuf.Count * 3 / 4];
                regP75s[i] = p75;
                if (face.Kind == FaceKind.Regular && lumaBuf.Count >= 8)
                    boardRegP75.Add(p75);
            }
        }

        int regularSplit = themeThreshold;
        if (boardRegP75.Count >= 4)
        {
            boardRegP75.Sort();
            int bestGap = 0, lowVal = 0, highVal = 0;
            for (int k = 1; k < boardRegP75.Count; k++)
            {
                int gap = boardRegP75[k] - boardRegP75[k - 1];
                if (gap > bestGap)
                {
                    bestGap = gap;
                    lowVal = boardRegP75[k - 1];
                    highVal = boardRegP75[k];
                }
            }
            if (bestGap >= 28 && lowVal <= themeThreshold + 8 && highVal >= themeThreshold + 12)
                regularSplit = (int)Math.Round(lowVal + bestGap * 0.55);
        }

        // Second pass: refine Available (and ghost wild Kind) from exposed pixels only.
        for (int i = 0; i < count; i++)
        {
            Face face = faces[i];
            if (face.Kind == FaceKind.Lightning) continue;
            Rectangle b = face.Bounds;
            if (b.Width < 8 || b.Height < 8) continue;

            if (face.Kind == FaceKind.Regular)
            {
                int rc = regCounts[i], bc = regBrightCounts[i], dc = regDarkCounts[i], p75 = regP75s[i];
                if (coveredByUpper[i] && (rc < 6 || p75 < regularSplit + 12))
                {
                    if (face.Available) faces[i] = face with { Available = false };
                    continue;
                }
                if (face.Available && face.Shape < 185)
                {
                    if (rc >= 6 ? (p75 < regularSplit || bc < 4) : rc < 4)
                        faces[i] = face with { Available = false };
                }
                else if (!face.Available)
                {
                    if (rc >= 6 && p75 >= Math.Max(regularSplit + 6, themeThreshold + 10) && bc >= 6 && bc >= dc)
                        faces[i] = face with { Available = true };
                }
            }
            else if (face.Kind is FaceKind.Amber or FaceKind.Green)
            {
                List<Rectangle> occluders = upperMasks[i];
                int sameKind = 0, sameKindBright = 0;
                for (int yi = 1; yi <= 9; yi++)
                {
                    int py = b.Y + b.Height * yi / 10;
                    for (int xi = 1; xi <= 7; xi++)
                    {
                        int px = b.X + b.Width * xi / 8;
                        if (IsInsideAny(occluders, px, py)) continue;
                        var (pk, pAvail) = Classify(image[px, py], theme);
                        if (pk == face.Kind)
                        {
                            sameKind++;
                            if (pAvail) sameKindBright++;
                        }
                    }
                }
                if (sameKind < 4 && regCounts[i] >= 8)
                {
                    bool regAvail = !coveredByUpper[i] && regBrightCounts[i] >= 6 && regP75s[i] >= regularSplit;
                    faces[i] = face with { Kind = FaceKind.Regular, Available = regAvail };
                }
                else if (sameKind >= 4)
                {
                    bool wildAvail = !coveredByUpper[i] && sameKindBright * 2 >= sameKind;
                    if (wildAvail != face.Available) faces[i] = face with { Available = wildAvail };
                }
                else if (coveredByUpper[i] && face.Available)
                {
                    faces[i] = face with { Available = false };
                }
            }
            else if (face.Kind == FaceKind.Gold)
            {
                List<Rectangle> occluders = upperMasks[i];
                int goldPx = 0, brightGoldPx = 0;
                for (int yi = 1; yi <= 9; yi++)
                {
                    int py = b.Y + b.Height * yi / 10;
                    for (int xi = 1; xi <= 7; xi++)
                    {
                        int px = b.X + b.Width * xi / 8;
                        if (IsInsideAny(occluders, px, py)) continue;
                        Rgb c = image[px, py];
                        if (c.Red >= c.Green && c.Red - c.Green <= 55 && c.Green - c.Blue >= 58)
                        {
                            goldPx++;
                            if (c.Red >= 220 && c.Green >= 178) brightGoldPx++;
                        }
                    }
                }
                if (goldPx >= 4)
                {
                    bool goldAvail = !coveredByUpper[i] && brightGoldPx * 3 >= goldPx;
                    if (goldAvail != face.Available) faces[i] = face with { Available = goldAvail };
                }
                else if (coveredByUpper[i] && face.Available)
                {
                    faces[i] = face with { Available = false };
                }
            }
        }

        static bool IsInsideAny(List<Rectangle> rects, int x, int y)
        {
            for (int k = 0; k < rects.Count; k++)
                if (rects[k].Contains(x, y)) return true;
            return false;
        }
    }

    private static int PaletteWidth(List<Candidate> palette)
    {
        var components = palette.Where(c => c.Shape == 190).Select(c => c.Bounds.Width).Order().ToArray();
        var all = components.Length > 0 ? components : palette.Select(c => c.Bounds.Width).Order().ToArray();
        return all[all.Length / 2];
    }

    private static int PaletteHeight(List<Candidate> palette, int width)
    {
        var components = palette.Where(c => c.Shape == 190).Select(c => c.Bounds.Height).Order().ToArray();
        return components.Length > 0 ? components[components.Length / 2] : (int)Math.Round(width * 1.355);
    }

    private static void ScanHorizontalEdges(PixelImage image, Rectangle area, int yStart, int yStop,
        int offset, int minWidth, int maxWidth, int fitMinW, int fitMaxW, Theme theme, List<Candidate> target,
        CancellationToken token, LightningCounter[]? lightning, bool allowGold, byte[]? solidMask, int areaW, int areaH)
    {
        int gapLimit = 2 * offset + 1;
        double minSegLen = Math.Max(minWidth * .50, fitMinW / 1.53);
        int maxSegLen = Math.Min(maxWidth, (int)(fitMaxW / 1.02) + 1);
        for (int y = yStart; y < yStop; y++)
        {
            token.ThrowIfCancellationRequested();
            int start = -1, last = -1;
            int yAbove = y - offset;
            for (int x = area.Left; x <= area.Right; x++)
            {
                bool edge = x < area.Right && image.GetUnchecked(x, y).Difference(image.GetUnchecked(x, yAbove)) >= 28;
                if (edge)
                {
                    if (start < 0) start = x;
                    last = x;
                }
                if (start < 0 || (x < area.Right && x - last <= gapLimit)) continue;

                int length = last - start + 1;
                if (length >= minSegLen && length <= maxSegLen)
                {
                    int midX = (start + last) / 2;
                    int midY = y + length / 2;
                    if (!InsideSolid(solidMask, area, areaW, areaH, midX, midY))
                        Fit(image, area, start, last, y, fitMinW, fitMaxW, theme, target, lightning, allowGold);
                }
                start = -1;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool InsideSolid(byte[]? solidMask, Rectangle area, int areaW, int areaH, int x, int y)
    {
        if (solidMask is null) return false;
        int rx = x - area.X, ry = y - area.Y;
        return (uint)rx < (uint)areaW && (uint)ry < (uint)areaH && solidMask[ry * areaW + rx] != 0;
    }

    private static Rectangle RefineBounds(PixelImage image, Rectangle bounds, int targetW, int targetH,
        Theme theme, LightningCounter[]? lightning, bool allowGold)
    {
        int maxOx = Math.Max(0, bounds.Width - targetW);
        int maxOy = Math.Max(0, bounds.Height - targetH);
        Rectangle best = bounds;
        double bestShape = 0;
        for (int oy = 0; oy <= maxOy; oy += 2)
        for (int ox = 0; ox <= maxOx; ox += 2)
        {
            var probe = new Rectangle(bounds.X + ox, bounds.Y + oy, targetW, targetH);
            if (Measure(image, probe, theme, lightning, allowGold) is { } measured && measured.Shape > bestShape)
            {
                bestShape = measured.Shape;
                best = probe;
            }
        }
        return best;
    }

    private static bool HasDarkTopWithBrightFace(PixelImage image, Rectangle bounds)
    {
        if (!HasDarkTopStrip(image, bounds) || bounds.Height < 20) return false;
        int bright = 0;
        for (int yi = 5; yi <= 8; yi++)
        {
            int y = bounds.Y + bounds.Height * yi / 10;
            if (y < 0 || y >= image.Height) continue;
            for (int xi = 2; xi <= 8; xi += 2)
            {
                int x = bounds.X + bounds.Width * xi / 10;
                if (x >= 0 && x < image.Width && image.GetUnchecked(x, y).Lightness >= 185)
                    bright++;
            }
        }
        return bright >= 6;
    }

    private static bool HasDarkTopStrip(PixelImage image, Rectangle bounds)
    {
        int y = bounds.Y + 4;
        if (y < 0 || y >= image.Height || bounds.Width < 10) return false;
        int dark = 0;
        for (int i = 2; i <= 8; i++)
        {
            int x = bounds.X + bounds.Width * i / 10;
            if (x >= 0 && x < image.Width && image.GetUnchecked(x, y).Lightness < 105)
                dark++;
        }
        return dark >= 3;
    }

    private static Rectangle? RefineRegularBounds(PixelImage image, Rectangle orig, int targetW, int targetH,
        List<Face> acceptedFaces, Face? ignored = null)
    {
        int cx = orig.X + (orig.Width - targetW) / 2;
        int cy = orig.Y + (orig.Height - targetH) / 2;
        double bestScore = double.NegativeInfinity;
        int bestX = cx, bestY = cy;

        int padX = Math.Max(8, (targetW - orig.Width) / 2 + 8);
        int padTop = Math.Max(14, (targetH - orig.Height) / 2 + 8);
        int padBot = Math.Max(22, (targetH - orig.Height) / 2 + 12);
        for (int dy = -padTop; dy <= padBot; dy += 2)
        for (int dx = -padX; dx <= padX; dx += 2)
        {
            double score = ScoreProbe(cx + dx, cy + dy);
            if (score > bestScore)
            {
                bestScore = score;
                bestX = cx + dx;
                bestY = cy + dy;
            }
        }
        if (double.IsNegativeInfinity(bestScore)) return null;

        int coarseX = bestX, coarseY = bestY;
        for (int dy = -1; dy <= 1; dy++)
        for (int dx = -1; dx <= 1; dx++)
        {
            if (dx == 0 && dy == 0) continue;
            double score = ScoreProbe(coarseX + dx, coarseY + dy);
            if (score > bestScore)
            {
                bestScore = score;
                bestX = coarseX + dx;
                bestY = coarseY + dy;
            }
        }
        return new Rectangle(bestX, bestY, targetW, targetH);

        double ScoreProbe(int x, int y)
        {
            var r = new Rectangle(x, y, targetW, targetH);
            if (r.Left < 3 || r.Top < 3 || r.Right >= image.Width - 3 || r.Bottom >= image.Height - 3)
                return double.NegativeInfinity;

            bool topOccluded = false, botOccluded = false, leftOccluded = false, rightOccluded = false;
            for (int fi = 0; fi < acceptedFaces.Count; fi++)
            {
                Face f = acceptedFaces[fi];
                if (ReferenceEquals(f, ignored)) continue;
                if (f.Shape >= 185 && Overlap(f.Bounds, r) > .22)
                    return double.NegativeInfinity;
                if (f.Shape >= 185 || f.Kind is FaceKind.Amber or FaceKind.Green or FaceKind.Lightning)
                {
                    int overlapX = Math.Min(f.Bounds.Right, r.Right) - Math.Max(f.Bounds.Left, r.Left);
                    int overlapY = Math.Min(f.Bounds.Bottom, r.Bottom) - Math.Max(f.Bounds.Top, r.Top);
                    if (!botOccluded && f.Bounds.Top < r.Bottom && f.Bounds.Top >= r.Bottom - 22 && overlapX > targetW / 2)
                        botOccluded = true;
                    if (!topOccluded && f.Bounds.Bottom > r.Top && f.Bounds.Bottom <= r.Top + 22 && overlapX > targetW / 2)
                        topOccluded = true;
                    if (!leftOccluded && f.Bounds.Right > r.Left && f.Bounds.Right <= r.Left + 20 && overlapY > targetH / 2)
                        leftOccluded = true;
                    if (!rightOccluded && f.Bounds.Left < r.Right && f.Bounds.Left >= r.Right - 20 && overlapY > targetH / 2)
                        rightOccluded = true;
                }
            }

            int occludedSides = (topOccluded ? 1 : 0) + (botOccluded ? 1 : 0) + (leftOccluded ? 1 : 0) + (rightOccluded ? 1 : 0);
            if (occludedSides > 2) return double.NegativeInfinity;

            double top = Edge(image, r, Side.Top);
            if (!topOccluded && top < 18) return double.NegativeInfinity;
            double left = Edge(image, r, Side.Left);
            double right = Edge(image, r, Side.Right);
            double bot = Edge(image, r, Side.Bottom);
            if (!leftOccluded && !rightOccluded)
            {
                if (Math.Min(left, right) < 8 || Math.Max(left, right) < 24)
                    return double.NegativeInfinity;
            }
            else if (leftOccluded && !rightOccluded)
            {
                if (right < 20) return double.NegativeInfinity;
            }
            else if (rightOccluded && !leftOccluded)
            {
                if (left < 20) return double.NegativeInfinity;
            }
            else
            {
                if ((topOccluded ? 0 : top) + (botOccluded ? 0 : bot) < 34)
                    return double.NegativeInfinity;
            }
            if (!botOccluded && bot < 14) return double.NegativeInfinity;

            int topDark = 0, topBright = 0, rimBright = 0;
            int yTop1 = r.Y + 4, yTop2 = r.Y + 10, yBot = r.Bottom - 5;
            for (int i = 2; i <= 8; i++)
            {
                int px = r.X + targetW * i / 10;
                if (!topOccluded)
                {
                    int l1 = image.GetUnchecked(px, yTop1).Lightness;
                    int l2 = image.GetUnchecked(px, yTop2).Lightness;
                    if (l1 < 105) topDark++;
                    if (l2 < 115) topDark++;
                    if (l1 >= 145) topBright++;
                    if (l2 >= 165) topBright++;
                }
                if (!botOccluded && image.GetUnchecked(px, yBot).Lightness >= 145) rimBright++;
            }
            int xLeft = r.X + 4, xRight = r.Right - 5;
            for (int i = 2; i <= 8; i++)
            {
                int py = r.Y + targetH * i / 10;
                if (!leftOccluded && image.GetUnchecked(xLeft, py).Lightness >= 155) rimBright++;
                if (!rightOccluded && image.GetUnchecked(xRight, py).Lightness >= 155) rimBright++;
            }

            double topEff = topOccluded ? Math.Max(top, 28) : top;
            double botEff = botOccluded ? Math.Max(bot, 28) : bot;
            double leftEff = leftOccluded ? Math.Max(left, 26) : left;
            double rightEff = rightOccluded ? Math.Max(right, 26) : right;
            double shape = topEff * .30 + Math.Min(leftEff, rightEff) * .25 + Math.Max(leftEff, rightEff) * .20 + botEff * .25;
            return shape + (topBright + rimBright) * 3.5 - topDark * 12.0;
        }
    }

    internal static bool InControlArea(Rectangle face, Rectangle board)
    {
        int centerX = face.X + face.Width / 2 - board.X;
        bool nearBottom = face.Bottom > board.Bottom - board.Width * .124;
        return centerX < board.Width * .083 && face.Y > board.Top + board.Height * .29
            || nearBottom && (centerX < board.Width * .16 || centerX > board.Width * .845);
    }

    // The undo well is a green frame on the right. Tiles sitting in it, including
    // 春 and 夏, match any season still on the board and would be clicked first.
    internal static bool SitsOnUndoTray(PixelImage image, Rectangle face, Rectangle board)
    {
        int centerX = face.X + face.Width / 2 - board.X;
        if (centerX < board.Width * .80) return false;
        // The ornament is a thin green lip. A flower tile is green all the way down,
        // so a green middle keeps it on the board.
        int cap = GreenSamples(image, face, face.Y - 18, face.Y + 10);
        int above = GreenSamples(image, face, face.Y - 40, face.Y - 24);
        int middle = GreenSamples(image, face, face.Y + face.Height / 2 - 2, face.Y + face.Height / 2 + 2);
        return cap >= 2 && above == 0 && middle == 0;
    }

    private static int GreenSamples(PixelImage image, Rectangle face, int y0, int y1)
    {
        int count = 0;
        int[] xs = [face.X + face.Width / 5, face.X + face.Width / 2, face.Right - face.Width / 5];
        for (int y = y0; y <= y1; y += 3)
        {
            if ((uint)y >= (uint)image.Height) continue;
            foreach (int x in xs)
            {
                if ((uint)x >= (uint)image.Width) continue;
                Rgb p = image[x, y];
                if (p.Green > p.Red + 24 && p.Green > p.Blue + 18 && p.Green > 70) count++;
            }
        }
        return count;
    }

    internal static bool IsLightningAvailable(Face face, IReadOnlyList<Face> faces, PixelImage? image = null)
    {
        bool covered = faces.Any(other => !ReferenceEquals(other, face) && IsCoveredBy(image, face, other));
        if (covered) return false;
        // "Show available tiles" brightens a free tile and dims a blocked one. That split
        // outranks side geometry: a bright lightning tile can be taken, a dim one cannot.
        if (image is not null && HighlightAvailability(face, faces, image) is bool highlighted)
            return highlighted;
        bool left = faces.Any(other => !ReferenceEquals(other, face) && BlocksSide(image, other, face, faces));
        bool right = faces.Any(other => !ReferenceEquals(other, face) && BlocksSide(image, face, other, faces));
        return !(left && right);
    }

    private static bool? HighlightAvailability(Face face, IReadOnlyList<Face> faces, PixelImage image)
    {
        if (face.Lightning is null) return null;
        bool seenFree = false, seenBlocked = false;
        foreach (Face other in faces)
        {
            if (other.Kind != FaceKind.Regular) continue;
            if (other.Available) seenFree = true;
            else seenBlocked = true;
        }
        if (!seenFree || !seenBlocked) return null;

        var levels = new List<(Face Face, int Level)>();
        foreach (Face other in faces)
        {
            if (other.Lightning is null) continue;
            int level = LightningGlow(image, other.Bounds);
            if (level >= 0) levels.Add((other, level));
        }
        int mine = LightningGlow(image, face.Bounds);
        if (mine < 0) return null;
        if (levels.Count >= 2)
        {
            levels.Sort((a, b) => a.Level.CompareTo(b.Level));
            int split = 1, gap = levels[1].Level - levels[0].Level;
            for (int i = 2; i < levels.Count; i++)
            {
                int next = levels[i].Level - levels[i - 1].Level;
                if (next > gap) { gap = next; split = i; }
            }
            int dark = levels[split - 1].Level, bright = levels[split].Level;
            if (gap >= 40 && dark <= 115 && bright >= 130)
                return mine >= bright;
        }

        // Every lightning tile can be bright. Compare with the regular tiles, which the
        // highlight already splits into a bright playable band and a dim blocked band.
        int[] freeGlow = GlowBand(faces, image, available: true);
        int[] blockedGlow = GlowBand(faces, image, available: false);
        if (freeGlow.Length == 0 || blockedGlow.Length == 0) return null;
        int freeRef = freeGlow[freeGlow.Length / 2];
        int blockedRef = blockedGlow[blockedGlow.Length / 2];
        int span = freeRef - blockedRef;
        if (span < 28) return null;
        if (mine >= blockedRef + span / 2) return true;
        if (mine <= blockedRef + span / 5) return false;
        return null;
    }

    private static int[] GlowBand(IReadOnlyList<Face> faces, PixelImage image, bool available)
    {
        var levels = new List<int>();
        foreach (Face face in faces)
        {
            if (face.Kind != FaceKind.Regular || face.Available != available) continue;
            int level = LightningGlow(image, face.Bounds);
            if (level >= 0) levels.Add(level);
        }
        levels.Sort();
        return levels.ToArray();
    }

    internal static int LightningGlow(PixelImage image, Rectangle bounds)
    {
        if (bounds.Width < 8 || bounds.Height < 8) return -1;
        int x0 = bounds.Left + bounds.Width / 4;
        int x1 = bounds.Right - bounds.Width / 4;
        int y0 = bounds.Top + bounds.Height * 62 / 100;
        int y1 = bounds.Top + bounds.Height * 90 / 100;
        if (x1 <= x0 || y1 <= y0) return -1;
        int sum = 0, count = 0;
        int stepX = Math.Max(1, (x1 - x0) / 6);
        int stepY = Math.Max(1, (y1 - y0) / 4);
        for (int y = y0; y <= y1; y += stepY)
        for (int x = x0; x <= x1; x += stepX)
        {
            sum += image[x, y].Lightness;
            count++;
        }
        return count == 0 ? -1 : sum / count;
    }

    private static bool BlocksSide(PixelImage? image, Face left, Face right, IReadOnlyList<Face> faces)
        => Touches(left, right) && !IsLowerLayer(image, right, left, faces);

    // A raised tile shows its top face above the row. Neighbors whose tops sit a layer
    // lower are underneath it, so they do not clamp its sides. With "show available tiles"
    // on, that raised tile is also the brighter one.
    private static bool IsLowerLayer(PixelImage? image, Face tile, Face neighbor, IReadOnlyList<Face> faces)
    {
        int height = Math.Max(tile.Bounds.Height, 1);
        return LayerTop(image, neighbor, faces) - LayerTop(image, tile, faces) >= height * .15;
    }

    private static int LayerTop(PixelImage? image, Face face, IReadOnlyList<Face> faces)
    {
        if (image is null || face.Bounds.Width < 8 || face.Bounds.Height < 8) return face.Bounds.Top;
        int x0 = face.Bounds.Left + face.Bounds.Width / 5;
        int x1 = face.Bounds.Right - face.Bounds.Width / 5;
        if (x1 <= x0) return face.Bounds.Top;
        int limit = Math.Max(0, face.Bounds.Top - Math.Max(8, face.Bounds.Height / 3));
        int y = face.Bounds.Top;
        int probe = face.Bounds.Top - 1;
        int groove = Math.Max(4, face.Bounds.Height / 14);
        while (probe >= limit)
        {
            if (RowBelongsTo(image, probe, x0, x1, face, faces))
            {
                y = probe;
                probe--;
                continue;
            }
            int resumed = -1;
            for (int gap = 1; gap <= groove && probe - gap >= limit; gap++)
            {
                if (RowBelongsTo(image, probe - gap, x0, x1, face, faces))
                {
                    resumed = probe - gap;
                    break;
                }
            }
            if (resumed < 0) break;
            y = resumed;
            probe = y - 1;
        }
        return y;
    }

    private static bool RowBelongsTo(PixelImage image, int y, int x0, int x1, Face self, IReadOnlyList<Face> faces)
    {
        int step = Math.Max(1, (x1 - x0) / 8);
        int own = 0, total = 0;
        for (int x = x0; x <= x1; x += step)
        {
            total++;
            if (y < 0 || y >= image.Height || image[x, y].Lightness < 62) continue;
            bool other = false;
            foreach (Face face in faces)
            {
                if (ReferenceEquals(face, self)) continue;
                if (face.Bounds.Contains(x, y)) { other = true; break; }
            }
            if (!other) own++;
        }
        return total > 0 && own * 2 >= total;
    }

    internal static FaceKind? ResolveCandidateKind(Candidate candidate, LightningCounter? counter, Theme theme)
    {
        if (candidate.Kind != FaceKind.Lightning || counter is not null)
            return candidate.Kind;
        if (candidate.FallbackKind == FaceKind.Dark
            || candidate.Shape < MinimumShape(candidate.FallbackKind, theme))
            return null;
        return candidate.FallbackKind;
    }

    internal static bool IsCoveredBy(PixelImage? image, Face face, Face other)
    {
        Rectangle hit = Rectangle.Intersect(other.Bounds, face.Bounds);
        if (hit.Width <= face.Bounds.Width * .15 || hit.Height <= face.Bounds.Height * .15)
            return false;
        // A bright playable non-lightning tile cannot sit underneath another tile.
        if (other.Available && other.Kind != FaceKind.Lightning)
            return true;
        if (image is not null)
        {
            double faceEdge = InteriorEdge(image, face.Bounds, other.Bounds);
            double otherEdge = InteriorEdge(image, other.Bounds, face.Bounds);
            if (faceEdge >= 0 && otherEdge >= 0 && Math.Abs(otherEdge - faceEdge) >= 8)
                return otherEdge > faceEdge;

            if (face.Lightning is { } counter)
            {
                int insetX = hit.Width > 6 ? 2 : 0;
                int insetY = hit.Height > 6 ? 2 : 0;
                int lightningPx = 0, total = 0;
                for (int y = hit.Top + insetY; y < hit.Bottom - insetY; y += 2)
                for (int x = hit.Left + insetX; x < hit.Right - insetX; x += 2)
                {
                    Rgb p = image[x, y];
                    int spread = Math.Max(p.Red, Math.Max(p.Green, p.Blue)) - Math.Min(p.Red, Math.Min(p.Green, p.Blue));
                    int hue = spread >= 14 ? (int)Color.FromArgb(p.Red, p.Green, p.Blue).GetHue() : -1;
                    total++;
                    if (hue >= 0 && LightningReader.HueDistance(hue, counter.Hue) <= 42)
                        lightningPx++;
                }
                if (total > 0)
                    return lightningPx <= total * .50;
            }
        }
        return other.Shape > face.Shape;
    }

    internal static double InteriorEdge(PixelImage image, Rectangle box, Rectangle peer)
    {
        Rectangle hit = Rectangle.Intersect(box, peer);
        const int cross = 2;
        double best = -1;
        if (hit.Width >= 8)
        {
            foreach (int edgeY in new[] { box.Top, box.Bottom })
            {
                if (edgeY <= peer.Top + 6 || edgeY >= peer.Bottom - 6) continue;
                double sideBest = 0;
                for (int delta = -1; delta <= 1; delta++)
                {
                    int ey = edgeY + delta;
                    int sum = 0, count = 0;
                    for (int x = hit.Left + 3; x <= hit.Right - 3; x += 3)
                    {
                        sum += image[x, ey - cross].Difference(image[x, ey + cross]);
                        count++;
                    }
                    if (count > 0) sideBest = Math.Max(sideBest, sum / (double)count);
                }
                best = Math.Max(best, sideBest);
            }
        }
        if (hit.Height >= 8)
        {
            foreach (int edgeX in new[] { box.Left, box.Right })
            {
                if (edgeX <= peer.Left + 6 || edgeX >= peer.Right - 6) continue;
                double sideBest = 0;
                for (int delta = -1; delta <= 1; delta++)
                {
                    int ex = edgeX + delta;
                    int sum = 0, count = 0;
                    for (int y = hit.Top + 3; y <= hit.Bottom - 3; y += 3)
                    {
                        sum += image[ex - cross, y].Difference(image[ex + cross, y]);
                        count++;
                    }
                    if (count > 0) sideBest = Math.Max(sideBest, sum / (double)count);
                }
                best = Math.Max(best, sideBest);
            }
        }
        return best;
    }

    internal static double MinimumShape(FaceKind kind, Theme theme)
        => kind == FaceKind.Regular ? theme switch
        {
            Theme.Underwater => 78, Theme.Tranquility => 105, Theme.Cosmos => 109, _ => 101
        } : 81;

    private static bool Touches(Face left, Face right)
    {
        int gap = right.Bounds.Left - left.Bounds.Right;
        return gap >= -right.Bounds.Width * .12 && gap <= right.Bounds.Width * .28
            && Math.Abs(left.Center.Y - right.Center.Y) <= right.Bounds.Height * .65;
    }

    private static void Fit(PixelImage image, Rectangle area, int start, int end, int y, int min, int max,
        Theme theme, List<Candidate> candidates, LightningCounter[]? lightning, bool allowGold)
    {
        int length = end - start + 1;
        int step = Math.Max(1, length / 26);
        Candidate? best = null;
        for (int width = Math.Max(min, (int)(length * 1.02)); width <= Math.Min(max, length * 1.53); width += step)
        {
            int height = (int)Math.Round(width * 1.35);
            if (y + height + step >= area.Bottom) continue;
            int middle = (start + end) / 2;
            for (int x = middle - width / 2 - width / 9; x <= middle - width / 2 + width / 9; x += step)
            {
                if (x < area.Left + step || x + width + step >= area.Right) continue;
                var bounds = new Rectangle(x, y, width, height);
                var fit = Measure(image, bounds, theme, lightning, allowGold);
                if (fit is { } measured && (best is null || measured.Shape > best.Value.Shape))
                    best = measured;
            }
        }
        if (best is { } found) candidates.Add(found);
    }

    private static void RecoverJoinedEdges(PixelImage image, Rectangle area, int width, Theme theme,
        List<Candidate> candidates, CancellationToken token, LightningCounter[]? lightning, bool allowGold, byte[]? solidMask)
    {
        int step = Math.Max(2, width / 24);
        int border = Math.Max(1, width / 26);
        int deltaW = Math.Max(2, width / 18);
        int yEnd = (int)Math.Ceiling(area.Bottom - width * 1.52);
        int xEnd = (int)Math.Ceiling(area.Right - width * 1.12);
        if (yEnd <= area.Top || xEnd <= area.Left) return;

        int yCount = (yEnd - area.Top + step - 1) / step;
        int areaW = area.Width, areaH = area.Height;
        int wStep = Math.Max(1, width / 30);
        int halfW = width / 2, quarterW = width / 4, threeQuarterW = width * 3 / 4, thirdW = width / 3;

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
                    ScanJoinedRow(area.Top + yi * step, local);
                }
                localLists[chunk] = local;
            });
            for (int c = 0; c < chunks; c++)
                if (localLists[c].Count > 0) candidates.AddRange(localLists[c]);
        }
        else
        {
            for (int y = area.Top; y < yEnd; y += step)
            {
                token.ThrowIfCancellationRequested();
                ScanJoinedRow(y, candidates);
            }
        }

        void ScanJoinedRow(int y, List<Candidate> target)
        {
            int yBelow = y + border, yAbove = y - border, checkY = y + thirdW;
            bool rowInBounds = yAbove >= 0 && checkY < image.Height;
            for (int x = area.Left; x < xEnd; x += step)
            {
                if (InsideSolid(solidMask, area, areaW, areaH, x + halfW, y + halfW)) continue;
                int middle = x + halfW;
                int leftTop = x + quarterW, rightTop = x + threeQuarterW;
                bool leftEdge, centerEdge, rightEdge, sideEdge;
                if (rowInBounds && x - border >= 0 && rightTop < image.Width)
                {
                    leftEdge = image.GetUnchecked(leftTop, yBelow).Difference(image.GetUnchecked(leftTop, yAbove)) >= 24;
                    centerEdge = image.GetUnchecked(middle, yBelow).Difference(image.GetUnchecked(middle, yAbove)) >= 24;
                    rightEdge = image.GetUnchecked(rightTop, yBelow).Difference(image.GetUnchecked(rightTop, yAbove)) >= 24;
                    if (!(leftEdge && centerEdge || leftEdge && rightEdge || centerEdge && rightEdge)) continue;
                    sideEdge = image.GetUnchecked(x - border, checkY).Difference(image.GetUnchecked(x + border, checkY)) >= 19;
                }
                else
                {
                    leftEdge = image[leftTop, yBelow].Difference(image[leftTop, yAbove]) >= 24;
                    centerEdge = image[middle, yBelow].Difference(image[middle, yAbove]) >= 24;
                    rightEdge = image[rightTop, yBelow].Difference(image[rightTop, yAbove]) >= 24;
                    if (!(leftEdge && centerEdge || leftEdge && rightEdge || centerEdge && rightEdge)) continue;
                    sideEdge = image[x - border, checkY].Difference(image[x + border, checkY]) >= 19;
                }
                if (!sideEdge) continue;
                Candidate? best = null;
                for (int w = width - deltaW; w <= width + deltaW; w += wStep)
                {
                    var measure = Measure(image, new Rectangle(x, y, w, (int)Math.Round(w * 1.35)), theme, lightning, allowGold);
                    if (measure is { } result && (best is null || result.Shape > best.Value.Shape))
                        best = result;
                }
                if (best is { Shape: >= 61 } found) target.Add(found);
            }
        }
    }

    private static Candidate? Measure(PixelImage image, Rectangle bounds, Theme theme, LightningCounter[]? lightning, bool allowGold = true)
    {
        double top = Edge(image, bounds, Side.Top);
        if (top < 22) return null;
        double left = Edge(image, bounds, Side.Left);
        double right = Edge(image, bounds, Side.Right);
        double bottom = Edge(image, bounds, Side.Bottom);
        if (Math.Min(left, right) < 9 || Math.Max(left, right) < 26 || bottom < 14) return null;

        Rgb c0 = At(image, bounds, .18, .12);
        Rgb c1 = At(image, bounds, .84, .12);
        Rgb c2 = At(image, bounds, .15, .85);
        Rgb c3 = At(image, bounds, .84, .85);
        Rgb c4 = At(image, bounds, .56, .09);
        var color = new Rgb(
            Median5(c0.Red, c1.Red, c2.Red, c3.Red, c4.Red),
            Median5(c0.Green, c1.Green, c2.Green, c3.Green, c4.Green),
            Median5(c0.Blue, c1.Blue, c2.Blue, c3.Blue, c4.Blue));
        var (kind, available) = Classify(color, theme);
        if (allowGold)
        {
            static bool IsGoldRim(Rgb c) => c.Red >= c.Green && c.Red - c.Green <= 55 && c.Green - c.Blue >= 58;
            int upperGoldCount = (IsGoldRim(c0) ? 1 : 0) + (IsGoldRim(c1) ? 1 : 0) + (IsGoldRim(c4) ? 1 : 0);
            if (upperGoldCount >= 2
                && c0.Red - c0.Green <= 55 && c1.Red - c1.Green <= 55 && c2.Red - c2.Green <= 55
                && c3.Red - c3.Green <= 55 && c4.Red - c4.Green <= 55)
            {
                int brightGold = (IsGoldRim(c0) && c0.Red >= 220 && c0.Green >= 178 ? 1 : 0)
                    + (IsGoldRim(c1) && c1.Red >= 220 && c1.Green >= 178 ? 1 : 0)
                    + (IsGoldRim(c2) && c2.Red >= 220 && c2.Green >= 178 ? 1 : 0)
                    + (IsGoldRim(c3) && c3.Red >= 220 && c3.Green >= 178 ? 1 : 0)
                    + (IsGoldRim(c4) && c4.Red >= 220 && c4.Green >= 178 ? 1 : 0);
                (kind, available) = (FaceKind.Gold, brightGold >= 2);
            }
        }
        var k0 = Classify(c0, theme);
        var k1 = Classify(c1, theme);
        var k2 = Classify(c2, theme);
        var k3 = Classify(c3, theme);
        var k4 = Classify(c4, theme);
        var regularFree = (FaceKind.Regular, true);
        if (kind != FaceKind.Gold)
        {
            int regFreeCount = (k0 == regularFree ? 1 : 0) + (k1 == regularFree ? 1 : 0)
                + (k2 == regularFree ? 1 : 0) + (k3 == regularFree ? 1 : 0) + (k4 == regularFree ? 1 : 0);
            if (regFreeCount >= 2
                && (Classify(At(image, bounds, .81, .13), theme) == regularFree
                    || Classify(At(image, bounds, .50, .08), theme) == regularFree
                    || Classify(At(image, bounds, .50, .92), theme) == regularFree))
                (kind, available) = regularFree;
        }
        if (theme == Theme.Tranquility && kind == FaceKind.Regular && !available
            && At(image, bounds, .36, .22).Lightness >= 201 && At(image, bounds, .73, .22).Lightness >= 201
            && At(image, bounds, .36, .88).Lightness >= 201 && At(image, bounds, .73, .88).Lightness >= 201)
            (kind, available) = regularFree;
        if (kind == FaceKind.Regular && !available && CountRegularFreeInterior(image, bounds, theme) >= 5)
            available = true;
        if (theme == Theme.AutumnGlade && kind == FaceKind.Gold && color.Green > color.Red)
            kind = FaceKind.Amber;

        int closeToMedian = (c0.Difference(color) < 52 ? 1 : 0) + (c1.Difference(color) < 52 ? 1 : 0)
            + (c2.Difference(color) < 52 ? 1 : 0) + (c3.Difference(color) < 52 ? 1 : 0) + (c4.Difference(color) < 52 ? 1 : 0);
        int sameKindCount = (k0.Kind == kind ? 1 : 0) + (k1.Kind == kind ? 1 : 0)
            + (k2.Kind == kind ? 1 : 0) + (k3.Kind == kind ? 1 : 0) + (k4.Kind == kind ? 1 : 0);
        int wildCornerCount = (k0.Kind is FaceKind.Amber or FaceKind.Green ? 1 : 0)
            + (k1.Kind is FaceKind.Amber or FaceKind.Green ? 1 : 0)
            + (k2.Kind is FaceKind.Amber or FaceKind.Green ? 1 : 0)
            + (k3.Kind is FaceKind.Amber or FaceKind.Green ? 1 : 0)
            + (k4.Kind is FaceKind.Amber or FaceKind.Green ? 1 : 0);

        bool fallbackValid = kind != FaceKind.Dark
            && !(kind is FaceKind.Amber or FaceKind.Green && sameKindCount < 3)
            && !(kind == FaceKind.Regular && sameKindCount < 3 && wildCornerCount >= 2)
            && !(kind != FaceKind.Gold && closeToMedian < 3);
        FaceKind fallback = fallbackValid ? kind : FaceKind.Dark;
        if (lightning is { Length: > 0 })
        {
            bool allowWarm = false;
            for (int li = 0; li < lightning.Length && !allowWarm; li++)
                allowWarm = lightning[li].Hue is > 33 and < 78;
            int hue = LightningReader.FaceHue(image, bounds, allowWarm);
            if (hue >= 0)
            {
                for (int li = 0; li < lightning.Length; li++)
                {
                    if (LightningReader.HueDistance(lightning[li].Hue, hue) <= 38)
                    {
                        kind = FaceKind.Lightning;
                        break;
                    }
                }
            }
        }

        if (kind is FaceKind.Amber or FaceKind.Green && sameKindCount < 3)
            return null;
        if (kind == FaceKind.Regular && sameKindCount < 3 && wildCornerCount >= 2)
            return null;
        if (kind == FaceKind.Dark || (kind is not (FaceKind.Gold or FaceKind.Lightning) && closeToMedian < 3))
            return null;
        double shape = top * .30 + Math.Min(left, right) * .25 + Math.Max(left, right) * .20 + bottom * .25;
        double minimum = MinimumShape(kind, theme);
        return shape >= minimum ? new Candidate(bounds, kind, available, shape, fallback) : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Median5(byte a, byte b, byte c, byte d, byte e)
    {
        if (a > b) (a, b) = (b, a);
        if (c > d) (c, d) = (d, c);
        if (a > c) { (a, c) = (c, a); (b, d) = (d, b); }
        if (b > e) (b, e) = (e, b);
        if (b > c) { (b, c) = (c, b); (e, d) = (d, e); }
        return c < e ? c : e;
    }

    private static int CountRegularFreeInterior(PixelImage image, Rectangle bounds, Theme theme)
    {
        ReadOnlySpan<double> us = [.12, .30, .50, .70, .88];
        ReadOnlySpan<double> vs = [.20, .38, .56, .74, .90];
        var regularFree = (FaceKind.Regular, true);
        int bright = 0;
        for (int yi = 0; yi < vs.Length; yi++)
        for (int xi = 0; xi < us.Length; xi++)
            if (Classify(At(image, bounds, us[xi], vs[yi]), theme) == regularFree) bright++;
        return bright;
    }

    private enum Side { Top, Left, Right, Bottom }

    private static double Edge(PixelImage image, Rectangle box, Side side)
    {
        int cross = Math.Max(1, box.Width / 32);
        bool horizontal = side is Side.Top or Side.Bottom;
        int span = horizontal ? box.Width : box.Height;
        int coordinate = side switch { Side.Top => box.Top, Side.Bottom => box.Bottom, Side.Left => box.Left, _ => box.Right };
        int pad = 2 * cross;
        bool inBounds = box.Left - pad >= 0 && box.Top - pad >= 0
            && box.Right + pad < image.Width && box.Bottom + pad < image.Height;
        double best = 0;
        // The rasterized bevel may put the edge just inside the nominal bounds.
        if (inBounds)
        {
            for (int delta = -cross; delta <= cross; delta += cross)
            {
                int edge = coordinate + delta;
                int sum = 0;
                if (horizontal)
                {
                    int y0 = edge - cross, y1 = edge + cross;
                    for (int sample = 2; sample <= 8; sample++)
                    {
                        int along = box.Left + span * sample / 10;
                        int difference = image.GetUnchecked(along, y0).Difference(image.GetUnchecked(along, y1));
                        sum += difference < 175 ? difference : 175;
                    }
                }
                else
                {
                    int x0 = edge - cross, x1 = edge + cross;
                    for (int sample = 2; sample <= 8; sample++)
                    {
                        int along = box.Top + span * sample / 10;
                        int difference = image.GetUnchecked(x0, along).Difference(image.GetUnchecked(x1, along));
                        sum += difference < 175 ? difference : 175;
                    }
                }
                double avg = sum / 7d;
                if (avg > best) best = avg;
            }
        }
        else
        {
            for (int delta = -cross; delta <= cross; delta += cross)
            {
                int edge = coordinate + delta;
                int sum = 0;
                for (int sample = 2; sample <= 8; sample++)
                {
                    int along = (horizontal ? box.Left : box.Top) + span * sample / 10;
                    int difference = horizontal
                        ? image[along, edge - cross].Difference(image[along, edge + cross])
                        : image[edge - cross, along].Difference(image[edge + cross, along]);
                    sum += Math.Min(175, difference);
                }
                best = Math.Max(best, sum / 7d);
            }
        }
        return best;
    }

    internal static bool LooksLikeGoldFace(PixelImage image, Rectangle bounds)
    {
        static bool IsGoldRim(Rgb c) => c.Red >= c.Green && c.Red - c.Green <= 55 && c.Green - c.Blue >= 58;
        Rgb c0 = At(image, bounds, .18, .12);
        Rgb c1 = At(image, bounds, .84, .12);
        Rgb c2 = At(image, bounds, .15, .85);
        Rgb c3 = At(image, bounds, .84, .85);
        Rgb c4 = At(image, bounds, .56, .09);
        int upperGoldCount = (IsGoldRim(c0) ? 1 : 0) + (IsGoldRim(c1) ? 1 : 0) + (IsGoldRim(c4) ? 1 : 0);
        int goldRimCount = upperGoldCount + (IsGoldRim(c2) ? 1 : 0) + (IsGoldRim(c3) ? 1 : 0);
        int brightGold = (IsGoldRim(c0) && c0.Red >= 220 && c0.Green >= 178 ? 1 : 0)
            + (IsGoldRim(c1) && c1.Red >= 220 && c1.Green >= 178 ? 1 : 0)
            + (IsGoldRim(c2) && c2.Red >= 220 && c2.Green >= 178 ? 1 : 0)
            + (IsGoldRim(c3) && c3.Red >= 220 && c3.Green >= 178 ? 1 : 0)
            + (IsGoldRim(c4) && c4.Red >= 220 && c4.Green >= 178 ? 1 : 0);
        if (goldRimCount >= 4 && brightGold >= 3)
            return true;
        if (upperGoldCount < 2
            || c0.Red - c0.Green > 55 || c1.Red - c1.Green > 55 || c2.Red - c2.Green > 55
            || c3.Red - c3.Green > 55 || c4.Red - c4.Green > 55)
            return false;
        return brightGold >= 2;
    }

    internal static bool HasWildTileEdges(PixelImage image, Rectangle bounds)
        => Math.Max(Edge(image, bounds, Side.Top), Edge(image, bounds, Side.Bottom)) >= 24
            && Math.Max(Edge(image, bounds, Side.Left), Edge(image, bounds, Side.Right)) >= 24;

    internal static (FaceKind Kind, bool Available) Classify(Rgb rgb, Theme theme)
    {
        int r = rgb.Red, g = rgb.Green, b = rgb.Blue, light = rgb.Lightness;
        var (wild, free) = theme switch
        {
            Theme.Underwater when g - r > 26 && Math.Abs(g - b) < 10 => (FaceKind.Amber, light >= 116),
            Theme.Underwater when g - b > 41 && r - b > 38 => (FaceKind.Green, light >= 105),
            Theme.Tranquility when r - g > 35 && g - b > 35 => (FaceKind.Amber, light >= 143),
            Theme.Tranquility when g - r > 19 && r - b > 30 => (FaceKind.Green, light >= 135),
            Theme.Cosmos when b - r > 13 && r - g > 23 => (FaceKind.Amber, light >= 99),
            Theme.Cosmos when b - r > 52 && g - r > 40 => (FaceKind.Green, light >= 128),
            Theme.AutumnGlade when g - r > 14 && g - b > 38 => (FaceKind.Amber, light >= 110),
            Theme.AutumnGlade when r - g > 27 && g - b > 22 => (FaceKind.Green, light >= 137),
            _ => (FaceKind.Dark, false)
        };
        if (wild != FaceKind.Dark) return (wild, free);

        bool regular = theme switch
        {
            Theme.Underwater => g >= r - 5 && b >= g - 8 && b - r <= 62,
            Theme.Cosmos => g >= r && b >= g - 5 && b - r <= 67,
            Theme.AutumnGlade => r >= g - 5 && g > b + 14 && r - b < 94,
            _ => Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 27
        };
        if (regular && light >= 114)
            return (FaceKind.Regular, light >= (theme == Theme.AutumnGlade ? 174 : 181));
        return (FaceKind.Dark, false);
    }

    private static int? ReadRankHue(PixelImage image, Rectangle face)
    {
        int red = 0, green = 0, blue = 0, count = 0;
        for (int y = face.Top + face.Height / 11; y < face.Top + face.Height * .41; y++)
        for (int x = face.Left + face.Width / 11; x < face.Left + face.Width * .42; x++)
        {
            var p = image[x, y];
            int spread = Math.Max(p.Red, Math.Max(p.Green, p.Blue)) - Math.Min(p.Red, Math.Min(p.Green, p.Blue));
            if (p.Lightness >= 167 || spread < 42) continue;
            red += p.Red;
            green += p.Green;
            blue += p.Blue;
            count++;
        }
        return count >= face.Width * face.Height * .019
            ? (int)Color.FromArgb(red / count, green / count, blue / count).GetHue() : null;
    }

    internal static float[] ReadPattern(PixelImage image, Rectangle bounds, TileStyle style)
    {
        const int columns = 22, rows = 28;
        double radius = bounds.Width / 55d;
        int pad = (int)Math.Ceiling(radius) + 1;
        bool inBounds = bounds.Left - pad >= 0 && bounds.Top - pad >= 0
            && bounds.Right + pad < image.Width && bounds.Bottom + pad < image.Height;

        var data = new float[columns * rows * 3];
        for (int y = 0; y < rows; y++)
        {
            double v = .04 + .92 * (y + .5) / rows;
            var background = Sample(.86, v);
            var left = Sample(.13, v);
            if (left.Lightness > background.Lightness + 9) background = left;
            if (style != TileStyle.Large)
            {
                // Dense suits can cover both inner samples on the same row.
                // The outside rim still carries the face color in that case.
                Rgb leftRim = Sample(.05, v), rightRim = Sample(.95, v);
                if (leftRim.Lightness > background.Lightness) background = leftRim;
                if (rightRim.Lightness > background.Lightness) background = rightRim;
            }
            for (int x = 0; x < columns; x++)
            {
                var color = Sample(.065 + .865 * (x + .5) / columns, v);
                int i = (y * columns + x) * 3;
                float weight = style == TileStyle.Large && x < columns / 2 && y < rows * .42 ? 1.35f : 1;
                data[i] = (color.Red - background.Red) * weight;
                data[i + 1] = (color.Green - background.Green) * weight;
                data[i + 2] = (color.Blue - background.Blue) * weight;
            }
        }
        return data;

        Rgb Sample(double u, double v)
        {
            if (style == TileStyle.Large)
            {
                int px = bounds.X + (int)(bounds.Width * u), py = bounds.Y + (int)(bounds.Height * v);
                return inBounds ? image.GetUnchecked(px, py) : image[px, py];
            }
            // Small artwork can fall between grid samples at different tile positions.
            // Average neighboring pixels before comparing the normalized faces.
            double x = bounds.X + bounds.Width * u, y = bounds.Y + bounds.Height * v;
            int red = 0, green = 0, blue = 0;
            if (inBounds)
            {
                for (int dy = -1; dy <= 1; dy++)
                {
                    int py = (int)(y + dy * radius);
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        Rgb pixel = image.GetUnchecked((int)(x + dx * radius), py);
                        red += pixel.Red;
                        green += pixel.Green;
                        blue += pixel.Blue;
                    }
                }
            }
            else
            {
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    Rgb pixel = image[(int)(x + dx * radius), (int)(y + dy * radius)];
                    red += pixel.Red;
                    green += pixel.Green;
                    blue += pixel.Blue;
                }
            }
            return new Rgb((byte)(red / 9), (byte)(green / 9), (byte)(blue / 9));
        }
    }

    internal readonly struct PatternStats(bool valid, double innerEnergy, double fullEnergy, double[] norms, int redInk, int greenInk, int topRedInk, int botRedInk)
    {
        public readonly bool Valid = valid;
        public readonly double InnerEnergy = innerEnergy;
        public readonly double FullEnergy = fullEnergy;
        // 0..11: InnerNorm, 12..23: CoreNorm, 24..35: FullNorm (4 quadrants x 3 RGB channels)
        public readonly double[] Norms = norms;
        public readonly int RedInk = redInk;
        public readonly int GreenInk = greenInk;
        public readonly int TopRedInk = topRedInk;
        public readonly int BotRedInk = botRedInk;
    }

    private static readonly (int Dy, int Dx)[] SpiralShifts =
    [
        (0, 0),
        (0, -1), (0, 1), (-1, 0), (1, 0),
        (-1, -1), (-1, 1), (1, -1), (1, 1),
        (0, -2), (0, 2), (-2, 0), (2, 0),
        (-1, -2), (-1, 2), (1, -2), (1, 2),
        (-2, -1), (-2, 1), (2, -1), (2, 1),
        (-2, -2), (-2, 2), (2, -2), (2, 2)
    ];

    internal static PatternStats BuildPatternStats(float[] pattern)
    {
        const int columns = 22, rows = 28, expected = columns * rows * 3;
        if (pattern.Length < expected) return default;

        var norms = new double[36];
        double innerEnergy = 0, fullEnergy = 0;
        int redInk = 0, greenInk = 0, topRedInk = 0, botRedInk = 0;

        for (int y = 0; y < rows; y++)
        {
            int rowBase = y * columns;
            bool inInnerY = y is >= 2 and <= 25;
            bool inTopInner = y is >= 2 and <= 13;
            bool inTopCore = y is >= 4 and <= 11;
            bool inTopFull = y <= 15;
            bool inBotCore = y is >= 16 and <= 23;
            bool inBotFull = y >= 12;

            for (int x = 0; x < columns; x++)
            {
                int idx = (rowBase + x) * 3;
                double r = pattern[idx], g = pattern[idx + 1], b = pattern[idx + 2];
                double r2 = r * r, g2 = g * g, b2 = b * b;
                double e = r2 + g2 + b2;
                fullEnergy += e;
                bool inInnerX = x is >= 2 and <= 19;
                if (inInnerY && inInnerX)
                {
                    innerEnergy += e;
                    int q = (inTopInner ? 0 : 2) + (x <= 10 ? 0 : 1);
                    int qOff = q * 3;
                    norms[qOff] += r2;
                    norms[qOff + 1] += g2;
                    norms[qOff + 2] += b2;

                    if (-(r + g + b) > 75)
                    {
                        if (r - g > 42 && r - b > 42 && b < -70)
                        {
                            redInk++;
                            if (inTopInner) topRedInk++; else botRedInk++;
                        }
                        else if (g - r > 18 && g - b > 18) greenInk++;
                    }
                }

                // Core quadrants (always inside shifted window for dx, dy in [-2..2]):
                // Q0: y 4..11, x 4..8; Q1: y 4..11, x 13..17; Q2: y 16..23, x 4..8; Q3: y 16..23, x 13..17
                if (inTopCore)
                {
                    if (x is >= 4 and <= 8) { norms[12] += r2; norms[13] += g2; norms[14] += b2; }
                    else if (x is >= 13 and <= 17) { norms[15] += r2; norms[16] += g2; norms[17] += b2; }
                }
                else if (inBotCore)
                {
                    if (x is >= 4 and <= 8) { norms[18] += r2; norms[19] += g2; norms[20] += b2; }
                    else if (x is >= 13 and <= 17) { norms[21] += r2; norms[22] += g2; norms[23] += b2; }
                }

                // Full quadrants (always contain shifted window for dx, dy in [-2..2]):
                // Q0: y 0..15, x 0..12; Q1: y 0..15, x 9..21; Q2: y 12..27, x 0..12; Q3: y 12..27, x 9..21
                if (inTopFull)
                {
                    if (x <= 12) { norms[24] += r2; norms[25] += g2; norms[26] += b2; }
                    if (x >= 9) { norms[27] += r2; norms[28] += g2; norms[29] += b2; }
                }
                if (inBotFull)
                {
                    if (x <= 12) { norms[30] += r2; norms[31] += g2; norms[32] += b2; }
                    if (x >= 9) { norms[33] += r2; norms[34] += g2; norms[35] += b2; }
                }
            }
        }

        for (int i = 0; i < 36; i++)
            norms[i] = Math.Sqrt(norms[i]);

        return new PatternStats(true, innerEnergy, fullEnergy, norms, redInk, greenInk, topRedInk, botRedInk);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasConsistentChroma(in PatternStats a, in PatternStats b)
    {
        if (!a.Valid || !b.Valid) return true;
        if ((a.RedInk >= 18 && b.RedInk <= 3) || (b.RedInk >= 18 && a.RedInk <= 3)) return false;
        if ((a.GreenInk >= 20 && b.GreenInk <= 3) || (b.GreenInk >= 20 && a.GreenInk <= 3)) return false;
        return true;
    }

    internal static double CompareTopHalf(float[] first, float[] second)
    {
        const int columns = 22, rows = 28, expected = columns * rows * 3;
        if (first.Length < expected || second.Length < expected) return double.PositiveInfinity;
        double best = double.PositiveInfinity;
        const int rowFloats = (columns - 4) * 3;
        int vecCount = Vector<float>.Count;
        int vecEnd = Vector.IsHardwareAccelerated ? rowFloats - vecCount : -1;
        ref float baseA = ref MemoryMarshal.GetArrayDataReference(first);
        ref float baseB = ref MemoryMarshal.GetArrayDataReference(second);
        var shifts = SpiralShifts;
        for (int s = 0; s < shifts.Length; s++)
        {
            int dy = shifts[s].Dy, dx = shifts[s].Dx;
            double topError = 0, topEnergy = 0;
            for (int y = 2; y < 14; y++)
            {
                int offA = (y * columns + 2) * 3;
                int offB = ((y + dy) * columns + 2 + dx) * 3;
                AccumulateRow(ref Unsafe.Add(ref baseA, offA), ref Unsafe.Add(ref baseB, offB),
                    rowFloats, vecCount, vecEnd, out double rErr, out double rEn);
                topError += rErr;
                topEnergy += rEn;
            }
            if (topEnergy > 18_000)
            {
                double score = topError / topEnergy;
                if (score < best) best = score;
            }
        }
        if (best > .185)
        {
            // Half-cell vertical interpolation removes +/-0.5-cell phase aliasing on thin horizontal strokes (e.g. 二萬).
            for (int dy = -2; dy <= 1; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                double topError = 0, topEnergy = 0;
                for (int y = 2; y < 14; y++)
                {
                    int offA = (y * columns + 2) * 3;
                    int offB0 = ((y + dy) * columns + 2 + dx) * 3;
                    int offB1 = ((y + dy + 1) * columns + 2 + dx) * 3;
                    for (int k = 0; k < rowFloats; k++)
                    {
                        float a = Unsafe.Add(ref baseA, offA + k);
                        float b = (Unsafe.Add(ref baseB, offB0 + k) + Unsafe.Add(ref baseB, offB1 + k)) * .5f;
                        float d = a - b;
                        topError += d * d;
                        topEnergy += a * a + b * b;
                    }
                }
                if (topEnergy > 18_000)
                {
                    double score = topError / topEnergy;
                    if (score < best) best = score;
                }
            }
        }
        return best;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CanBeWithin(in PatternStats a, in PatternStats b, double maxLimit)
    {
        if (!a.Valid || !b.Valid) return false;
        double maxEn = a.InnerEnergy + b.FullEnergy;
        if (maxEn <= 135_000) return false;
        double[] na = a.Norms, nb = b.Norms;
        double minErr = 0;
        for (int k = 0; k < 12; k++)
        {
            double v = na[k];
            double maxB = nb[24 + k];
            if (v > maxB)
            {
                double d = v - maxB;
                minErr += d * d;
            }
            else
            {
                double minB = nb[12 + k];
                if (v < minB)
                {
                    double d = minB - v;
                    minErr += d * d;
                }
            }
        }
        return minErr <= maxLimit * maxEn * 1.0001;
    }

    internal static double Compare(float[] first, float[] second, bool suitOnly = false)
        => CompareCore(first, second, suitOnly, stopAtOrBelow: double.NegativeInfinity);

    internal static double CompareWithin(float[] first, float[] second, double maxLimit)
        => CompareCore(first, second, suitOnly: false, stopAtOrBelow: maxLimit);

    private static double CompareCore(float[] first, float[] second, bool suitOnly, double stopAtOrBelow)
    {
        const int columns = 22, rows = 28, expected = columns * rows * 3;
        if (first.Length < expected || second.Length < expected) return double.PositiveInfinity;

        bool earlyStop = stopAtOrBelow >= 0;
        double best = earlyStop ? stopAtOrBelow : double.PositiveInfinity;
        bool foundWithin = false;
        int startY = suitOnly ? 13 : 2, startX = suitOnly ? 7 : 2;
        int rowFloats = (columns - 2 - startX) * 3;
        int vecCount = Vector<float>.Count;
        int vecEnd = Vector.IsHardwareAccelerated ? rowFloats - vecCount : -1;

        ref float baseA = ref MemoryMarshal.GetArrayDataReference(first);
        ref float baseB = ref MemoryMarshal.GetArrayDataReference(second);

        var shifts = SpiralShifts;
        for (int s = 0; s < shifts.Length; s++)
        {
            int dy = shifts[s].Dy, dx = shifts[s].Dx;
            double topError = 0, topEnergy = 0, botError = 0, botEnergy = 0;

            if (!suitOnly)
            {
                for (int y = 2; y < 14; y++)
                {
                    int offA = (y * columns + 2) * 3;
                    int offB = ((y + dy) * columns + 2 + dx) * 3;
                    AccumulateRow(ref Unsafe.Add(ref baseA, offA), ref Unsafe.Add(ref baseB, offB),
                        rowFloats, vecCount, vecEnd, out double rErr, out double rEn);
                    topError += rErr;
                    topEnergy += rEn;
                }
                if (topEnergy > 28_000 && (topError / topEnergy) * .72 > best)
                    continue;

                for (int y = 14; y < rows - 2; y++)
                {
                    int offA = (y * columns + 2) * 3;
                    int offB = ((y + dy) * columns + 2 + dx) * 3;
                    AccumulateRow(ref Unsafe.Add(ref baseA, offA), ref Unsafe.Add(ref baseB, offB),
                        rowFloats, vecCount, vecEnd, out double rErr, out double rEn);
                    botError += rErr;
                    botEnergy += rEn;
                }

                double energy = topEnergy + botEnergy;
                if (energy > 135_000)
                {
                    double score = (topError + botError) / energy;
                    if (topEnergy > 28_000) score = Math.Max(score, (topError / topEnergy) * .72);
                    if (botEnergy > 28_000) score = Math.Max(score, (botError / botEnergy) * .72);
                    if (earlyStop)
                    {
                        if (score <= stopAtOrBelow) return score;
                    }
                    else if (score < best)
                    {
                        best = score;
                    }
                }
            }
            else
            {
                double error = 0, energy = 0;
                for (int y = startY; y < rows - 2; y++)
                {
                    int offA = (y * columns + startX) * 3;
                    int offB = ((y + dy) * columns + startX + dx) * 3;
                    AccumulateRow(ref Unsafe.Add(ref baseA, offA), ref Unsafe.Add(ref baseB, offB),
                        rowFloats, vecCount, vecEnd, out double rErr, out double rEn);
                    error += rErr;
                    energy += rEn;
                }
                if (energy > 135_000)
                {
                    double score = error / energy;
                    if (score < best) best = score;
                }
            }
        }
        return earlyStop && !foundWithin ? double.PositiveInfinity : best;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateRow(ref float refA, ref float refB, int len, int vecCount, int vecEnd,
        out double rowErr, out double rowEn)
    {
        int k = 0;
        double err = 0, en = 0;
        if (vecEnd >= 0)
        {
            var vErr = Vector<float>.Zero;
            var vEn = Vector<float>.Zero;
            for (; k <= vecEnd; k += vecCount)
            {
                var va = Vector.LoadUnsafe(ref refA, (nuint)k);
                var vb = Vector.LoadUnsafe(ref refB, (nuint)k);
                var vd = va - vb;
                vErr += vd * vd;
                vEn += va * va + vb * vb;
            }
            err = Vector.Sum(vErr);
            en = Vector.Sum(vEn);
        }
        for (; k < len; k++)
        {
            float a = Unsafe.Add(ref refA, k), b = Unsafe.Add(ref refB, k);
            float d = a - b;
            err += d * d;
            en += a * a + b * b;
        }
        rowErr = err;
        rowEn = en;
    }

    private static Theme GuessTheme(PixelImage image, int hudCenter)
    {
        // Sample the themed toolbar between its labels, away from the animated board.
        int underwater = 0, autumn = 0, cosmos = 0, tranquility = 0;
        for (int i = 0; i < 30; i++)
        foreach (int y in new[] { hudCenter - image.Width / 100, hudCenter, hudCenter + image.Width / 100 })
        {
            var p = image[image.Width * (80 + i) / 125, Math.Clamp(y, 0, image.Height - 1)];
            if (p.Green > p.Red + 20 && p.Blue > p.Red + 20) underwater++;
            else if (p.Red > p.Green + 21 && p.Green > p.Blue + 12) autumn++;
            else if (p.Green > p.Red + 15 && p.Green > p.Blue + 25) tranquility++;
            else if (p.Lightness is > 65 and < 232 && p.Difference(new Rgb(p.Green, p.Green, p.Green)) < 9) cosmos++;
        }
        return new[] { (Theme.Tranquility, tranquility), (Theme.Underwater, underwater),
            (Theme.AutumnGlade, autumn), (Theme.Cosmos, cosmos) }.MaxBy(p => p.Item2).Item1;
    }

    private static Rgb At(PixelImage image, Rectangle rect, double x, double y)
        => image[rect.X + (int)(rect.Width * x), rect.Y + (int)(rect.Height * y)];

    private static double Overlap(Rectangle a, Rectangle b)
    {
        Rectangle overlap = Rectangle.Intersect(a, b);
        return overlap.Width * overlap.Height / (double)(a.Width * a.Height);
    }
}

