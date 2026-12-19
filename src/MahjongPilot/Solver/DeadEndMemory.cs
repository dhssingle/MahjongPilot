using System.Drawing;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed class DeadEndMemory
{
    internal enum HotspotRole { TrappedPartner, StrandedFreePartner, CoverOrSideBlocker, RowChainBlocker, VerticalNeighbor }

    internal sealed record Hotspot(double NormX, double NormY, FaceKind Kind, float[] Pattern, int Weight, HotspotRole Role, int Hits);

    internal sealed record FailedMove(double Ax, double Ay, double Bx, double By);

    private readonly List<Hotspot> hotspots = [];
    private readonly List<FailedMove> distractionMoves = [];

    public int EpisodeCount { get; private set; }
    public int LastPairedTileCount { get; private set; }
    public int LastRelatedTileCount { get; private set; }
    public bool HasRecords => hotspots.Count > 0;

    internal static (double X, double Y) Normalize(Point pt, Rectangle boardArea, int tileWidth)
    {
        double w = Math.Max(24, tileWidth);
        double h = w * 1.35;
        double cx = boardArea.Width > 0 ? boardArea.X + boardArea.Width * 0.5 : 750;
        double cy = boardArea.Height > 0 ? boardArea.Y + boardArea.Height * 0.5 : 550;
        return ((pt.X - cx) / w, (pt.Y - cy) / h);
    }

    internal static Point Denormalize(double nx, double ny, Rectangle boardArea, int tileWidth)
    {
        double w = Math.Max(24, tileWidth);
        double h = w * 1.35;
        double cx = boardArea.Width > 0 ? boardArea.X + boardArea.Width * 0.5 : 750;
        double cy = boardArea.Height > 0 ? boardArea.Y + boardArea.Height * 0.5 : 550;
        return new Point((int)Math.Round(cx + nx * w), (int)Math.Round(cy + ny * h));
    }

    internal static (int StepsToUndo, int NextTargetPairs) PlanRollbackSteps(int availableDepth, int previousTargetPairs, GameMode mode)
    {
        // One large jump is cheaper than opening the list for every pair, including on a clock.
        _ = mode;
        if (availableDepth <= 0) return (0, previousTargetPairs);
        if (previousTargetPairs <= 0)
        {
            int initial = Math.Min(availableDepth, Math.Max(UndoTray.VisiblePage, (availableDepth + 1) / 2));
            return (initial, initial);
        }

        int grown = Math.Max(previousTargetPairs + UndoTray.VisiblePage, (int)Math.Ceiling(previousTargetPairs * 1.5));
        return (Math.Min(availableDepth, grown), grown);
    }

    public void RecordDeadEnd(BoardView board, Rectangle boardArea, GameMode mode, IEnumerable<(Point A, Point B)>? recentUndoneMoves = null)
    {
        EpisodeCount++;
        for (int i = 0; i < hotspots.Count; i++)
            hotspots[i] = hotspots[i] with { Weight = Math.Max(6, hotspots[i].Weight * 4 / 5) };

        if (board.TileWidth <= 0 || board.Faces.Length == 0)
        {
            LastPairedTileCount = 0;
            LastRelatedTileCount = 0;
            RecordDistractions(recentUndoneMoves, boardArea, Math.Max(40, board.TileWidth));
            return;
        }

        int w = board.TileWidth;
        Face[] faces = board.Faces;
        var pairedFaces = new HashSet<Face>();

        // 1. Record all visible matching / paired tiles on the dead-end board (including blocked partners).
        for (int i = 0; i < faces.Length; i++)
        {
            Face a = faces[i];
            if ((mode == GameMode.GoldenTiles && a.Kind == FaceKind.Gold && !a.Available)
                || (mode == GameMode.LightningTiles && a.Kind == FaceKind.Lightning && !a.Available))
                pairedFaces.Add(a);

            for (int j = i + 1; j < faces.Length; j++)
            {
                Face b = faces[j];
                if (Overlaps(a.Bounds, b.Bounds)) continue;
                if (!PairsMatch(a, b, mode)) continue;
                pairedFaces.Add(a);
                pairedFaces.Add(b);
            }
        }

        LastPairedTileCount = pairedFaces.Count;
        foreach (Face pf in pairedFaces)
        {
            if (!pf.Available)
            {
                int weight = pf.Kind is FaceKind.Gold or FaceKind.Lightning ? 56 : 44;
                UpsertHotspot(pf, boardArea, w, weight, HotspotRole.TrappedPartner);
            }
            else
            {
                UpsertHotspot(pf, boardArea, w, 18, HotspotRole.StrandedFreePartner);
            }
        }

        // 2. Record all spatially related tiles around every paired tile: covering/under, left, right, up, down.
        var relatedFaces = new HashSet<Face>();
        foreach (Face pf in pairedFaces)
        {
            int h = pf.Bounds.Height > 0 ? pf.Bounds.Height : (int)Math.Round(w * 1.35);

            // Direct & 2-layer overlapping tiles (stacked above/below).
            foreach (Face other in faces)
            {
                if (ReferenceEquals(other, pf) || !Overlaps(other.Bounds, pf.Bounds)) continue;
                relatedFaces.Add(other);
                UpsertHotspot(other, boardArea, w, 40, HotspotRole.CoverOrSideBlocker);
                foreach (Face top2 in faces)
                {
                    if (ReferenceEquals(top2, pf) || ReferenceEquals(top2, other) || !Overlaps(top2.Bounds, other.Bounds)) continue;
                    relatedFaces.Add(top2);
                    UpsertHotspot(top2, boardArea, w, 30, HotspotRole.CoverOrSideBlocker);
                }
            }

            // Left & right horizontal row neighbors (walk up to 4 hops outward on both sides).
            foreach (int side in new[] { -1, 1 })
            {
                Face cursor = pf;
                for (int hop = 1; hop <= 4; hop++)
                {
                    Face? next = FindHorizontalNeighbor(faces, cursor, side, w, h);
                    if (next is null) break;
                    relatedFaces.Add(next);
                    if (hop == 1)
                    {
                        UpsertHotspot(next, boardArea, w, 34, HotspotRole.CoverOrSideBlocker);
                        foreach (Face cover in faces)
                        {
                            if (ReferenceEquals(cover, next) || ReferenceEquals(cover, pf) || !Overlaps(cover.Bounds, next.Bounds)) continue;
                            relatedFaces.Add(cover);
                            UpsertHotspot(cover, boardArea, w, 32, HotspotRole.CoverOrSideBlocker);
                        }
                    }
                    else
                    {
                        int chainWeight = hop == 2 ? 24 : hop == 3 ? 17 : 11;
                        UpsertHotspot(next, boardArea, w, chainWeight, HotspotRole.RowChainBlocker);
                    }
                    cursor = next;
                }
            }

            // Up & down vertical column neighbors.
            foreach (Face other in faces)
            {
                if (ReferenceEquals(other, pf) || Overlaps(other.Bounds, pf.Bounds)) continue;
                int absDx = Math.Abs(other.Center.X - pf.Center.X);
                int absDy = Math.Abs(other.Center.Y - pf.Center.Y);
                if (absDx <= w * 0.85 && absDy >= h * 0.18 && absDy <= h * 1.55)
                {
                    relatedFaces.Add(other);
                    UpsertHotspot(other, boardArea, w, 16, HotspotRole.VerticalNeighbor);
                }
            }
        }

        LastRelatedTileCount = relatedFaces.Count;
        RecordDistractions(recentUndoneMoves, boardArea, w);

        if (hotspots.Count > 96)
        {
            hotspots.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            hotspots.RemoveRange(96, hotspots.Count - 96);
        }
    }

    public int ScoreTile(Face tile, BoardView board, Rectangle boardArea)
    {
        if (!HasRecords || board.TileWidth <= 0) return 0;
        var (nx, ny) = Normalize(tile.Center, boardArea, board.TileWidth);
        int bestDirect = 0, bestTargetHelp = 0;

        foreach (Hotspot hs in hotspots)
        {
            double absDx = Math.Abs(nx - hs.NormX);
            double dy = Math.Abs(ny - hs.NormY);

            if (hs.Role is HotspotRole.CoverOrSideBlocker or HotspotRole.RowChainBlocker or HotspotRole.VerticalNeighbor)
            {
                if (absDx <= 0.95 && dy <= 0.95)
                {
                    int hitScore = hs.Weight + Math.Min(18, (hs.Hits - 1) * 6);
                    if (hs.Pattern.Length > 0 && tile.Pattern.Length > 0 && tile.Kind == hs.Kind
                        && BoardReader.Compare(tile.Pattern, hs.Pattern) <= .17)
                        hitScore += 8;
                    bestDirect = Math.Max(bestDirect, hitScore);
                }
            }
            else if (hs.Role == HotspotRole.TrappedPartner)
            {
                if (absDx <= 1.05 && dy <= 1.05)
                    bestTargetHelp = Math.Max(bestTargetHelp, hs.Weight);
                else if (dy <= 0.80 && absDx <= 4.5)
                {
                    int rowHelp = absDx <= 1.4 ? 26 : absDx <= 2.5 ? 18 : absDx <= 3.6 ? 11 : 6;
                    bestTargetHelp = Math.Max(bestTargetHelp, rowHelp);
                }
                else if (absDx <= 0.85 && dy <= 1.50)
                    bestTargetHelp = Math.Max(bestTargetHelp, 14);
            }
        }

        return Math.Min(95, bestDirect + bestTargetHelp);
    }

    public int ScoreMove(Move move, BoardView board, Rectangle boardArea)
    {
        if (!HasRecords || board.TileWidth <= 0) return 0;
        int s1 = ScoreTile(move.First, board, boardArea);
        int s2 = ScoreTile(move.Second, board, boardArea);
        int total = s1 + s2;

        var (ax, ay) = Normalize(move.A, boardArea, board.TileWidth);
        var (bx, by) = Normalize(move.B, boardArea, board.TileWidth);

        bool aIsStranded = HasHotspotNear(ax, ay, HotspotRole.StrandedFreePartner, 0.45);
        bool bIsStranded = HasHotspotNear(bx, by, HotspotRole.StrandedFreePartner, 0.45);
        bool aIsTrapped = HasHotspotNear(ax, ay, HotspotRole.TrappedPartner, 0.55);
        bool bIsTrapped = HasHotspotNear(bx, by, HotspotRole.TrappedPartner, 0.55);

        if ((aIsStranded && bIsTrapped) || (bIsStranded && aIsTrapped))
            total += 35;
        else if ((aIsStranded || bIsStranded) && total == 0)
            total -= 10;

        if (total == 0 && distractionMoves.Count > 0)
        {
            bool isDistraction = distractionMoves.Any(fm =>
                (Near(ax, ay, fm.Ax, fm.Ay, 0.55) && Near(bx, by, fm.Bx, fm.By, 0.55))
                || (Near(ax, ay, fm.Bx, fm.By, 0.55) && Near(bx, by, fm.Ax, fm.Ay, 0.55)));
            if (isDistraction) total -= 14;
        }

        return total;
    }

    private void RecordDistractions(IEnumerable<(Point A, Point B)>? recentUndoneMoves, Rectangle boardArea, int tileWidth)
    {
        if (recentUndoneMoves is null || tileWidth <= 0) return;
        foreach (var (a, b) in recentUndoneMoves)
        {
            var (ax, ay) = Normalize(a, boardArea, tileWidth);
            var (bx, by) = Normalize(b, boardArea, tileWidth);
            bool nearHotspot = hotspots.Any(hs =>
                hs.Role is HotspotRole.TrappedPartner or HotspotRole.CoverOrSideBlocker
                && (Near(ax, ay, hs.NormX, hs.NormY, 1.2) || Near(bx, by, hs.NormX, hs.NormY, 1.2)));
            if (nearHotspot) continue;
            if (!distractionMoves.Any(fm =>
                (Near(ax, ay, fm.Ax, fm.Ay, 0.45) && Near(bx, by, fm.Bx, fm.By, 0.45))
                || (Near(ax, ay, fm.Bx, fm.By, 0.45) && Near(bx, by, fm.Ax, fm.Ay, 0.45))))
            {
                distractionMoves.Add(new FailedMove(ax, ay, bx, by));
            }
        }
        if (distractionMoves.Count > 24)
            distractionMoves.RemoveRange(0, distractionMoves.Count - 24);
    }

    private void UpsertHotspot(Face face, Rectangle boardArea, int tileWidth, int weight, HotspotRole role)
    {
        var (nx, ny) = Normalize(face.Center, boardArea, tileWidth);
        for (int i = 0; i < hotspots.Count; i++)
        {
            Hotspot existing = hotspots[i];
            if (existing.Role == role && Near(nx, ny, existing.NormX, existing.NormY, 0.45))
            {
                hotspots[i] = existing with
                {
                    Weight = Math.Min(85, Math.Max(existing.Weight, weight) + 8),
                    Hits = existing.Hits + 1,
                    Pattern = existing.Pattern.Length > 0 ? existing.Pattern : face.Pattern
                };
                return;
            }
        }
        hotspots.Add(new Hotspot(nx, ny, face.Kind, face.Pattern, weight, role, 1));
    }

    private bool HasHotspotNear(double nx, double ny, HotspotRole role, double tol)
        => hotspots.Any(hs => hs.Role == role && Near(nx, ny, hs.NormX, hs.NormY, tol));

    private static bool Near(double ax, double ay, double bx, double by, double tol)
        => Math.Abs(ax - bx) <= tol && Math.Abs(ay - by) <= tol;

    private static Face? FindHorizontalNeighbor(Face[] faces, Face cursor, int side, int w, int h)
    {
        Face? best = null;
        int bestGap = int.MaxValue;
        foreach (Face other in faces)
        {
            if (ReferenceEquals(other, cursor) || Overlaps(other.Bounds, cursor.Bounds)) continue;
            if (Math.Abs(other.Center.Y - cursor.Center.Y) > h * 0.72) continue;
            int gap = side < 0 ? cursor.Bounds.Left - other.Bounds.Right : other.Bounds.Left - cursor.Bounds.Right;
            if (gap < -w * 0.15 || gap > w * 0.35) continue;
            if (Math.Abs(gap) < bestGap)
            {
                bestGap = Math.Abs(gap);
                best = other;
            }
        }
        return best;
    }

    private static bool PairsMatch(Face a, Face b, GameMode mode)
    {
        if (a.Kind != b.Kind) return false;
        if (a.Kind == FaceKind.Gold) return mode == GameMode.GoldenTiles;
        if (a.Kind == FaceKind.Lightning)
            return a.Lightning is not null && b.Lightning is not null
                && (a.Lightning == b.Lightning || LightningReader.HueDistance(a.Lightning.Hue, b.Lightning.Hue) <= 20);
        if (a.Kind is FaceKind.Amber or FaceKind.Green) return true;
        if (MovePlanner.NamesDisagree(a, b)) return false;
        if (MovePlanner.NamesAgree(a, b)) return true;
        if (a.Rank.HasValue && b.Rank.HasValue && a.Rank != b.Rank) return false;
        if ((a.Rank.HasValue || b.Rank.HasValue) && a.RankHue is { } hueA && b.RankHue is { } hueB
            && LightningReader.HueDistance(hueA, hueB) > 38) return false;
        if (a.Pattern.Length == 0 || b.Pattern.Length == 0) return false;
        return BoardReader.Compare(a.Pattern, b.Pattern) <= .185;
    }

    private static bool Overlaps(Rectangle a, Rectangle b)
    {
        Rectangle hit = Rectangle.Intersect(a, b);
        return hit.Width > Math.Min(a.Width, b.Width) * .15 && hit.Height > Math.Min(a.Height, b.Height) * .15;
    }
}
