using System.Drawing;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed record Move(Face First, Face Second, double Distance, bool Special, int Opens, bool Uncertain = false)
{
    public Point A => First.Center;
    public Point B => Second.Center;

    public bool SameSlots(Move other) => Near(First, other.First) && Near(Second, other.Second)
        || Near(First, other.Second) && Near(Second, other.First);

    public bool SharesSlot(Move other) => Near(First, other.First) || Near(First, other.Second)
        || Near(Second, other.First) || Near(Second, other.Second);

    public bool SameTilesAtSlots(Move other) => SameTile(First, other.First) && SameTile(Second, other.Second)
        || SameTile(First, other.Second) && SameTile(Second, other.First);

    private static bool SameTile(Face a, Face b) => a.Kind == b.Kind && !MovePlanner.NamesDisagree(a, b) && Near(a, b);

    private static bool Near(Face a, Face b)
    {
        int tolerance = Math.Max(10, Math.Min(a.Bounds.Width, b.Bounds.Width) / 3);
        return Math.Abs(a.Center.X - b.Center.X) <= tolerance && Math.Abs(a.Center.Y - b.Center.Y) <= tolerance;
    }
}

internal static class MovePlanner
{
    internal enum SuitGroup { Unknown, Character, Dot, Bamboo, Wind, Dragon, Flower, Season }

    internal sealed class PairSimilarityCache
    {
        private readonly Face[] faces;
        private readonly BoardReader.PatternStats[] stats;
        private readonly Dictionary<Face, int> indexByFace;
        private readonly int count;
        private readonly float[]? exactMatrix;
        private readonly Dictionary<(int, int), float>? exactDict;

        public PairSimilarityCache(Face[] faces)
        {
            this.faces = faces;
            count = faces.Length;
            stats = new BoardReader.PatternStats[count];
            indexByFace = new Dictionary<Face, int>(count, ReferenceEqualityComparer.Instance);
            for (int i = 0; i < count; i++)
            {
                indexByFace[faces[i]] = i;
                if (faces[i].Pattern.Length >= 22 * 28 * 3)
                    stats[i] = BoardReader.BuildPatternStats(faces[i].Pattern);
            }

            if (count <= 256)
            {
                exactMatrix = new float[count * count];
                Array.Fill(exactMatrix, -1f);
            }
            else
            {
                exactDict = [];
            }
        }

        public bool IsBottomRedCharacter(int i)
            => stats[i].Valid && stats[i].BotRedInk >= 45 && stats[i].TopRedInk <= 15
                && stats[i].BotRedInk >= stats[i].TopRedInk * 3;

        public int IndexOf(Face face) => indexByFace.TryGetValue(face, out int idx) ? idx : -1;

        public double GetDistance(int i, int j, double maxHint)
        {
            if (i == j) return 0;
            if (i > j) (i, j) = (j, i);
            if (!BoardReader.HasConsistentChroma(in stats[i], in stats[j]))
                return double.PositiveInfinity;
            if (TryGetCached(i, j, out float cached)) return cached;
            if (!BoardReader.CanBeWithin(in stats[i], in stats[j], maxHint))
                return double.PositiveInfinity;
            double dist = BoardReader.Compare(faces[i].Pattern, faces[j].Pattern);
            StoreCached(i, j, (float)dist);
            return dist;
        }

        public bool IsWithin(int i, int j, double limit)
        {
            if (i == j) return true;
            if (i > j) (i, j) = (j, i);
            if (!BoardReader.HasConsistentChroma(in stats[i], in stats[j])) return false;
            if (TryGetCached(i, j, out float cached)) return cached <= limit;
            if (!BoardReader.CanBeWithin(in stats[i], in stats[j], limit)) return false;
            return BoardReader.CompareWithin(faces[i].Pattern, faces[j].Pattern, limit) <= limit;
        }

        public bool IsWithin(Face a, Face b, double limit)
        {
            if (indexByFace.TryGetValue(a, out int i) && indexByFace.TryGetValue(b, out int j))
                return IsWithin(i, j, limit);
            return BoardReader.CompareWithin(a.Pattern, b.Pattern, limit) <= limit;
        }

        private bool TryGetCached(int i, int j, out float value)
        {
            if (exactMatrix is not null)
            {
                value = exactMatrix[i * count + j];
                return value >= 0f;
            }
            return exactDict!.TryGetValue((i, j), out value);
        }

        private void StoreCached(int i, int j, float value)
        {
            if (exactMatrix is not null)
                exactMatrix[i * count + j] = value;
            else
                exactDict![(i, j)] = value;
        }
    }

    internal static SuitGroup ClassifySuitByName(string? name, FaceKind kind)
    {
        if (kind == FaceKind.Amber) return SuitGroup.Season;
        if (kind == FaceKind.Green) return SuitGroup.Flower;
        if (kind != FaceKind.Regular || string.IsNullOrEmpty(name)) return SuitGroup.Unknown;
        if (name.EndsWith('萬')) return SuitGroup.Character;
        if (name.EndsWith('筒')) return SuitGroup.Dot;
        if (name.EndsWith('条')) return SuitGroup.Bamboo;
        if (name is "東" or "南" or "西" or "北") return SuitGroup.Wind;
        if (name is "中" or "發" or "白") return SuitGroup.Dragon;
        return SuitGroup.Unknown;
    }

    internal static SuitGroup ClassifySuit(Face face)
    {
        if (face.Kind is FaceKind.Amber or FaceKind.Green)
            return ClassifySuitByName(face.Name, face.Kind);
        if (face.Kind != FaceKind.Regular) return SuitGroup.Unknown;
        if (face.NameScore >= .55f && !string.IsNullOrEmpty(face.Name))
        {
            SuitGroup byName = ClassifySuitByName(face.Name, face.Kind);
            if (byName != SuitGroup.Unknown) return byName;
        }
        return ClassifySuitFromPattern(face.Pattern);
    }

    internal static SuitGroup ClassifySuitFromPattern(float[] p)
    {
        if (p.Length < 22 * 28 * 3) return SuitGroup.Unknown;

        int ink = 0, inkTop = 0, centerInk = 0, midColInk = 0, outerColInk = 0;
        int red = 0, redTop = 0, redBot = 0, green = 0, brown = 0, blue = 0, blueTop = 0;
        for (int y = 2; y <= 25; y++)
        for (int x = 2; x <= 19; x++)
        {
            int idx = (y * 22 + x) * 3;
            float dR = p[idx], dG = p[idx + 1], dB = p[idx + 2];
            float dark = -(dR + dG + dB);
            if (dark <= 75) continue;
            ink++;
            if (y < 13) inkTop++;
            if (x is >= 7 and <= 14 && y is >= 8 and <= 19) centerInk++;
            if (x is >= 9 and <= 12) midColInk++;
            if (x <= 6 || x >= 15) outerColInk++;

            if (dR - dG > 42 && dR - dB > 42)
            {
                red++;
                if (y < 13) redTop++; else redBot++;
            }
            else if (dG - dR > 20 && dG - dB > 22)
            {
                green++;
            }
            else if (dR - dB > 42 && dG - dB > 24 && Math.Abs(dR - dG) <= 50)
            {
                brown++;
            }
            else if (dB - dR > 22 && dB - dG > 12 || (dark > 260 && Math.Abs(dB - dR) <= 35))
            {
                blue++;
                if (y < 13) blueTop++;
            }
        }

        if (green >= 5 || brown >= 6)
            return red == 0 && brown <= 3 && blue <= 2 && midColInk >= 8 && outerColInk >= 10
                ? SuitGroup.Dragon : SuitGroup.Bamboo;
        if (redTop <= 2 && redBot >= 8 && (blueTop >= 2 || inkTop >= 3)) return SuitGroup.Character;
        if (red >= 4 && (blue >= 3 || ink - red >= 8)) return SuitGroup.Dot;
        if (red >= 8 && blue <= 2 && green <= 2) return SuitGroup.Dragon;
        if (ink >= 6) return centerInk <= 3 ? SuitGroup.Dragon : SuitGroup.Wind;
        return SuitGroup.Unknown;
    }

    internal static bool NamesDisagree(Face a, Face b)
        => a.Kind == FaceKind.Regular && b.Kind == FaceKind.Regular
            && a.Name is { Length: > 0 } left && b.Name is { Length: > 0 } right
            && !left.Equals(right, StringComparison.Ordinal);

    internal static bool NamesAgree(Face a, Face b)
        => a.Kind == FaceKind.Regular && b.Kind == FaceKind.Regular
            && a.Name is { Length: > 0 } left && b.Name is { Length: > 0 } right
            && left.Equals(right, StringComparison.Ordinal);

    internal static string DescribeFace(Face face)
    {
        if (face.Name is { Length: > 0 } name) return name;
        if (face.Kind == FaceKind.Green) return "花";
        if (face.Kind == FaceKind.Amber) return "季";
        if (face.Kind == FaceKind.Gold) return "金";
        if (face.Kind == FaceKind.Lightning) return "闪电";
        string suit = ClassifySuit(face) switch
        {
            SuitGroup.Dot => "筒",
            SuitGroup.Bamboo => "条",
            SuitGroup.Character => "万",
            SuitGroup.Wind => "风",
            SuitGroup.Dragon => "箭",
            SuitGroup.Flower => "花",
            SuitGroup.Season => "季",
            _ => "未知"
        };
        return face.Rank is { } rank ? $"{rank}{suit}" : suit;
    }

    public static Move[] Find(BoardView board, GameMode mode, CancellationToken token, LightningCounter[]? countdowns = null, Face[]? preview = null, bool recovery = false, SuitGroup activeSuit = SuitGroup.Unknown, DeadEndMemory? deadEnds = null, Rectangle boardArea = default)
    {
        var pairs = new List<Move>();
        Face[] allFaces = board.Faces;
        var similarity = new PairSimilarityCache(allFaces);
        var freeIndices = new List<int>(allFaces.Length);
        for (int i = 0; i < allFaces.Length; i++)
            if (allFaces[i].Available) freeIndices.Add(i);

        var free = new Face[freeIndices.Count];
        var rawBenefits = new Dictionary<Face, int>(freeIndices.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < freeIndices.Count; i++)
        {
            Face f = allFaces[freeIndices[i]];
            free[i] = f;
            rawBenefits[f] = Benefit(f, board, mode);
        }

        for (int i = 0; i < free.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Face a = free[i];
            int idxA = freeIndices[i];
            int benA = rawBenefits[a];
            for (int j = i + 1; j < free.Length; j++)
            {
                Face b = free[j];
                if (Overlaps(a.Bounds, b.Bounds) && !CanPairAcrossStaggeredOverlap(a, b, board.TileWidth)) continue;
                bool special = mode == GameMode.GoldenTiles
                    && a.Kind == FaceKind.Gold && b.Kind == FaceKind.Gold;
                if (a.Kind == FaceKind.Lightning || b.Kind == FaceKind.Lightning)
                {
                    if (a.Lightning is null || a.Lightning != b.Lightning) continue;
                    special = true;
                }
                bool wildcard = a.Kind == b.Kind && a.Kind is FaceKind.Amber or FaceKind.Green;
                if (a.Kind != b.Kind) continue;
                bool namesDisagree = NamesDisagree(a, b);
                // Different marine icons often share a very similar pale frame and silhouette.
                if (board.Theme == Theme.Underwater && namesDisagree)
                    continue;
                bool namedPair = NamesAgree(a, b);
                if (a.Rank.HasValue && b.Rank.HasValue && a.Rank != b.Rank) continue;
                if ((a.Rank.HasValue || b.Rank.HasValue) && a.RankHue is { } hueA && b.RankHue is { } hueB
                    && LightningReader.HueDistance(hueA, hueB) > 38) continue;
                if (a.Kind == FaceKind.Gold && mode != GameMode.GoldenTiles) continue;

                double limit = (a.Rank.HasValue && b.Rank.HasValue) || recovery ? .255 : .195;
                double maxPossibleLimit = limit;
                if (a.Rank.HasValue && b.Rank.HasValue)
                {
                    double suit = BoardReader.Compare(a.Pattern, b.Pattern, suitOnly: true);
                    if (suit > .29) continue;
                    // A bright digit can dominate the whole crop after a small alignment
                    // error. Accept a wider distance only with independent suit evidence.
                    if (suit < .17 && a.RankHue is { } firstHue && b.RankHue is { } secondHue
                        && LightningReader.HueDistance(firstHue, secondHue) <= 22)
                        maxPossibleLimit = limit = .31;
                }

                double distance = special ? .035 : wildcard ? .09
                    : namedPair ? .04
                    : similarity.GetDistance(idxA, freeIndices[j], maxPossibleLimit);
                if (namesDisagree && distance < .08) continue;
                if (namesDisagree
                    && ((a.NameScore >= .70f && b.NameScore >= .70f)
                        || (a.Name is "一萬" or "二萬" or "三萬" && b.Name is "一萬" or "二萬" or "三萬"
                            && a.NameScore >= .65f && b.NameScore >= .65f)))
                    continue;
                bool uncertain = namesDisagree;
                if (!namedPair && distance > limit)
                {
                    // Keep a narrow visual-neighbor tier for the end of the queue. The
                    // player will click it only after reliable pairs are exhausted and
                    // will remove it permanently if the board does not change.
                    bool wideRetry = recovery || deadEnds is { HasRecords: true };
                    double uncertainLimit = namesDisagree
                        ? .45
                        : wideRetry && (a.Name is null || b.Name is null) ? .70 : Math.Min(.30, limit + .08);
                    if (distance > uncertainLimit) continue;
                    uncertain = true;
                }
                // Character tiles share an identical red '萬' bottom half; verify the top rank glyph directly
                // so neighboring ranks like 二萬 and 三萬 are never falsely paired.
                if (!namedPair && !special && !wildcard && a.Kind == FaceKind.Regular && !a.Rank.HasValue && !b.Rank.HasValue
                    && distance >= .08
                    && ((ClassifySuit(a) == SuitGroup.Character && ClassifySuit(b) == SuitGroup.Character)
                        || (similarity.IsBottomRedCharacter(idxA) && similarity.IsBottomRedCharacter(freeIndices[j])))
                    && !uncertain
                    && BoardReader.CompareTopHalf(a.Pattern, b.Pattern) > (recovery ? .205 : .185))
                    continue;
                pairs.Add(new Move(a, b, distance, special, benA + rawBenefits[b], uncertain));
            }
        }

        SuitGroup[]? faceSuits = null;
        if (mode == GameMode.ScoreAttack)
        {
            faceSuits = new SuitGroup[allFaces.Length];
            for (int i = 0; i < allFaces.Length; i++)
                faceSuits[i] = ClassifySuit(allFaces[i]);
        }

        EnhancePairs(pairs, free, board, mode, activeSuit, rawBenefits, similarity, faceSuits);

        var targets = BuildTargets(board, mode, preview, countdowns, pairs, similarity);
        if (targets.Count > 0)
        {
            for (int i = 0; i < pairs.Count; i++)
            {
                Move m = pairs[i];
                int bonus = 0;
                foreach (var (target, urgency) in targets)
                    bonus += SingleTargetHelp(m.First, target, board, urgency) + SingleTargetHelp(m.Second, target, board, urgency);
                if (bonus > 0) pairs[i] = m with { Opens = m.Opens + bonus };
            }
        }

        if (deadEnds is { HasRecords: true })
        {
            for (int i = 0; i < pairs.Count; i++)
            {
                Move m = pairs[i];
                if (m.Special) continue;
                int replanDelta = deadEnds.ScoreMove(m, board, boardArea);
                if (replanDelta != 0) pairs[i] = m with { Opens = m.Opens + replanDelta };
            }
        }

        PrioritizeIsolatedPairs(pairs, free, mode,
            recovery || deadEnds is { HasRecords: true });
        PenalizeStrandedPartners(pairs, free, recovery || deadEnds is { HasRecords: true });

        if (allFaces.Length >= 4 && pairs.Count > 1)
        {
            var lookahead = BoardSolver.Evaluate(board, mode, pairs, countdowns, preview, token,
                activeSuit, deadEnds, boardArea, similarity, faceSuits, recovery);
            if (lookahead.Count > 0)
            {
                for (int i = 0; i < pairs.Count; i++)
                {
                    Move m = pairs[i];
                    if (lookahead.TryGetValue((m.A, m.B), out int bonus) && bonus != 0)
                        pairs[i] = m with { Opens = m.Opens + bonus };
                }
            }
        }

        // Keep a final tier for a face that may have been marked blocked by the
        // visibility classifier. It is tried only after every normal pair and is
        // removed by GamePlayer when the click leaves the board unchanged.
        if (recovery || deadEnds is { HasRecords: true })
            AddSuspectBlockedPairs(pairs, allFaces, freeIndices, similarity, mode, board.TileWidth);

        var urgent = countdowns?.Where(c => c.MovesLeft <= 1).ToArray();
        if (urgent is { Length: > 0 } && pairs.Any(move => move.First.Lightning is { } lt
            && urgent.Any(u => u == lt || LightningReader.HueDistance(u.Hue, lt.Hue) <= 20)))
        {
            pairs.RemoveAll(move => move.First.Lightning is not { } lt
                || !urgent.Any(u => u == lt || LightningReader.HueDistance(u.Hue, lt.Hue) <= 20));
        }

        // Precompute best and second-best move distance per tile center in O(P) for sorting.
        var bestByPoint = new Dictionary<Point, (double Best, double Second, Move? BestMove)>(pairs.Count * 2);
        for (int i = 0; i < pairs.Count; i++)
        {
            Move m = pairs[i];
            RecordPointMin(bestByPoint, m.A, m);
            RecordPointMin(bestByPoint, m.B, m);
        }

        // A tile can have several matching copies. Try the closest visual match
        // first, but keep the remaining legal candidates for backtracking.
        double reliableTier = mode is GameMode.LightningTiles or GameMode.GoldenTiles ? .17 : .13;
        return pairs.OrderByDescending(move => move.Special)
            .ThenBy(move => move.First.Lightning?.MovesLeft ?? int.MaxValue)
            .ThenBy(move => move.Uncertain)
            .ThenBy(move => move.Distance >= .13 && HasMuchBetterSharedMove(bestByPoint, move))
            .ThenBy(move => move.Distance >= .20 ? 2 : move.Distance >= reliableTier ? 1 : 0)
            .ThenByDescending(move => move.Opens)
            .ThenBy(move => move.Distance)
            .ToArray();
    }

    private static void AddSuspectBlockedPairs(List<Move> pairs, Face[] faces, List<int> freeIndices,
        PairSimilarityCache similarity, GameMode mode, int tileWidth)
    {
        if (tileWidth <= 0) return;
        var free = freeIndices.ToHashSet();
        for (int i = 0; i < faces.Length; i++)
        {
            Face first = faces[i];
            if (first.Available || free.Contains(i)) continue;
            if (HasBothSideNeighbors(first, faces, tileWidth)) continue;
            for (int j = 0; j < faces.Length; j++)
            {
                if (i == j || !faces[j].Available || pairs.Any(move => move.SameSlots(new Move(first, faces[j], 0, false, 0)))) continue;
                Face second = faces[j];
                if (first.Kind != second.Kind) continue;
                if (NamesDisagree(first, second)) continue;
                if (Overlaps(first.Bounds, second.Bounds)
                    && !CanPairAcrossStaggeredOverlap(first, second, tileWidth)) continue;
                if (first.Kind == FaceKind.Gold && mode != GameMode.GoldenTiles) continue;
                if (first.Kind == FaceKind.Lightning)
                {
                    if (first.Lightning is null || second.Lightning is null
                        || first.Lightning != second.Lightning) continue;
                }
                else if (first.Kind is not (FaceKind.Amber or FaceKind.Green))
                {
                    double distance = NamesAgree(first, second)
                        ? .04
                        : similarity.GetDistance(i, j, .28);
                    if (double.IsPositiveInfinity(distance) || distance > .28) continue;
                }
                pairs.Add(new Move(first, second, .30, first.Kind is FaceKind.Gold or FaceKind.Lightning, -1000, true));
            }
        }
    }

    private static bool HasBothSideNeighbors(Face target, Face[] faces, int tileWidth)
    {
        int h = target.Bounds.Height > 0 ? target.Bounds.Height : (int)Math.Round(tileWidth * 1.35);
        bool hasLeft = false, hasRight = false;
        for (int k = 0; k < faces.Length; k++)
        {
            Face other = faces[k];
            if (ReferenceEquals(other, target)) continue;
            if (Math.Abs(other.Center.Y - target.Center.Y) >= h * .72) continue;
            int dx = other.Center.X - target.Center.X;
            if (dx <= -tileWidth * .45 && dx >= -tileWidth * 1.35) hasLeft = true;
            else if (dx >= tileWidth * .45 && dx <= tileWidth * 1.35) hasRight = true;
            if (hasLeft && hasRight) return true;
        }
        return false;
    }

    private static void RecordPointMin(Dictionary<Point, (double Best, double Second, Move? BestMove)> map, Point pt, Move move)
    {
        if (!map.TryGetValue(pt, out var entry))
        {
            map[pt] = (move.Distance, double.PositiveInfinity, move);
        }
        else if (move.Distance < entry.Best)
        {
            map[pt] = (move.Distance, entry.Best, move);
        }
        else if (move.Distance < entry.Second)
        {
            map[pt] = (entry.Best, move.Distance, entry.BestMove);
        }
    }

    private static bool HasMuchBetterSharedMove(Dictionary<Point, (double Best, double Second, Move? BestMove)> map, Move move)
    {
        double threshold = move.Distance * .76;
        if (map.TryGetValue(move.A, out var a))
        {
            double otherA = ReferenceEquals(a.BestMove, move) ? a.Second : a.Best;
            if (otherA < threshold) return true;
        }
        if (map.TryGetValue(move.B, out var b))
        {
            double otherB = ReferenceEquals(b.BestMove, move) ? b.Second : b.Best;
            if (otherB < threshold) return true;
        }
        return false;
    }

    private static List<(Face Tile, int Urgency)> BuildTargets(BoardView board, GameMode mode,
        Face[]? preview, LightningCounter[]? countdowns, List<Move> pairs, PairSimilarityCache similarity)
    {
        var targets = new List<(Face Tile, int Urgency)>();
        if (board.TileWidth == 0) return targets;
        if (mode == GameMode.LightningTiles && countdowns is { Length: > 0 })
        {
            var candidates = new List<Face>();
            if (preview is not null) candidates.AddRange(preview);
            candidates.AddRange(board.Faces.Where(f => f.Lightning is not null));
            foreach (Face target in candidates)
            {
                if (target.Lightning is null) continue;
                var counter = countdowns.FirstOrDefault(c =>
                    LightningReader.HueDistance(c.Hue, target.Lightning.Hue) <= 20);
                if (counter is null) continue;
                // Skip lightning tiles that are already free and clickable.
                if (board.Faces.Any(f => f.Available && f.Lightning is not null
                    && Math.Abs(f.Center.X - target.Center.X) < board.TileWidth * .65
                    && Math.Abs(f.Center.Y - target.Center.Y) < board.TileWidth * .85))
                    continue;
                if (targets.Any(existing =>
                    Math.Abs(existing.Tile.Center.X - target.Center.X) < board.TileWidth * .65
                    && Math.Abs(existing.Tile.Center.Y - target.Center.Y) < board.TileWidth * .85))
                    continue;
                int urgency = Math.Clamp(120 / Math.Max(2, counter.MovesLeft), 4, 40);
                targets.Add((target, urgency));
            }
        }
        else if (mode == GameMode.GoldenTiles)
        {
            foreach (Face target in board.Faces.Where(f => f.Kind == FaceKind.Gold && !f.Available))
                targets.Add((target, 12));
        }

        if (targets.Count == 0) return targets;
        // Propagate urgency to blocked tiles sitting directly on top of a primary target.
        int directCount = targets.Count;
        for (int i = 0; i < directCount; i++)
        {
            var (primary, urgency) = targets[i];
            int coverUrgency = Math.Max(4, urgency * 3 / 4);
            foreach (Face cover in board.Faces)
            {
                if (cover.Available || ReferenceEquals(cover, primary)) continue;
                if (!Overlaps(cover.Bounds, primary.Bounds)) continue;
                if (targets.Any(t => t.Tile == cover)) continue;
                targets.Add((cover, coverUrgency));
            }
        }

        // 2-hop lookahead: if an available tile directly blocks a target but currently has no
        // available match, treat any visible blocked copy of that tile as a secondary target.
        var matchedFaces = new HashSet<Face>(ReferenceEqualityComparer.Instance);
        foreach (Move m in pairs)
        {
            if (m.Distance <= .16) { matchedFaces.Add(m.First); matchedFaces.Add(m.Second); }
        }
        int primaryCount = targets.Count;
        Face[] blocked = board.Faces.Where(f => !f.Available && f.Kind == FaceKind.Regular && f.Pattern.Length > 0).ToArray();
        foreach (Face blocker in board.Faces.Where(f => f.Available && f.Kind == FaceKind.Regular && f.Pattern.Length > 0))
        {
            if (matchedFaces.Contains(blocker)) continue;
            int maxUrgency = 0;
            for (int i = 0; i < primaryCount; i++)
            {
                if (SingleTargetHelp(blocker, targets[i].Tile, board, 1) >= 24)
                    maxUrgency = Math.Max(maxUrgency, targets[i].Urgency);
            }
            if (maxUrgency == 0) continue;
            int secondaryUrgency = Math.Max(2, maxUrgency / 2);
            foreach (Face partner in blocked)
            {
                if (!similarity.IsWithin(blocker, partner, .18)) continue;
                if (targets.Any(t => t.Tile == partner)) continue;
                targets.Add((partner, secondaryUrgency));
            }
        }
        return targets;
    }

    private static int SingleTargetHelp(Face tile, Face target, BoardView board, int urgency)
    {
        int w = board.TileWidth;
        int h = target.Bounds.Height > 0 ? target.Bounds.Height : (int)Math.Round(w * 1.35);
        int dx = tile.Center.X - target.Center.X;
        int dy = Math.Abs(tile.Center.Y - target.Center.Y);
        int absDx = Math.Abs(dx);

        // Directly covering the target tile from a higher layer.
        if (absDx < w * 1.15 && dy < h * 1.12)
            return 40 * urgency;

        // In the same horizontal row, blocking left or right release.
        if (dy < h * .88 && absDx < w * 5.2)
        {
            int leftCount = 0, rightCount = 0;
            foreach (Face other in board.Faces)
            {
                if (Math.Abs(other.Center.Y - target.Center.Y) >= h * .88) continue;
                int odx = other.Center.X - target.Center.X;
                if (Math.Abs(odx) < w * .45 || Math.Abs(odx) > w * 5.2) continue;
                if (odx < 0) leftCount++; else rightCount++;
            }
            bool shorterSide = (dx < 0 && leftCount <= rightCount) || (dx > 0 && rightCount <= leftCount);
            int baseScore = absDx < w * 1.35 ? 28
                : absDx < w * 2.45 ? 16
                : absDx < w * 3.55 ? 9
                : 4;
            return (shorterSide ? baseScore * 3 / 2 : baseScore) * urgency;
        }

        // Adjacent to a tile that covers the target.
        if (absDx < w * 2.15 && dy < h * 1.35)
            return 8 * urgency;

        return 0;
    }

    private static bool Overlaps(Rectangle a, Rectangle b)
    {
        Rectangle hit = Rectangle.Intersect(a, b);
        return hit.Width > Math.Min(a.Width, b.Width) * .15 && hit.Height > Math.Min(a.Height, b.Height) * .15;
    }

    // A perspective step can make two free faces overlap at their rims even though
    // the game treats them as separate tiles. A true vertical stack keeps the same
    // column, so only a visibly staggered pair may bypass the overlap guard.
    internal static bool CanPairAcrossStaggeredOverlap(Face a, Face b, int tileWidth)
    {
        if (!a.Available || !b.Available || tileWidth <= 0) return false;
        if (a.Kind != b.Kind) return false;
        Rectangle hit = Rectangle.Intersect(a.Bounds, b.Bounds);
        if (hit.Width <= 0 || hit.Height <= 0) return false;
        int dx = Math.Abs(a.Center.X - b.Center.X);
        int minWidth = Math.Min(a.Bounds.Width, b.Bounds.Width);
        int minHeight = Math.Min(a.Bounds.Height, b.Bounds.Height);
        return (dx >= Math.Max(4, tileWidth * .16)
            && hit.Width <= minWidth * .86
            && hit.Height <= minHeight * .48)
            || (dx >= Math.Max(8, tileWidth * .55)
            && hit.Width <= minWidth * .38);
    }

    private static void EnhancePairs(List<Move> pairs, Face[] free, BoardView board, GameMode mode, SuitGroup activeSuit,
        Dictionary<Face, int> rawBenefits, PairSimilarityCache similarity, SuitGroup[]? faceSuits)
    {
        if (pairs.Count == 0 || board.TileWidth == 0) return;
        Face[] blocked = board.Faces.Where(f => !f.Available).ToArray();
        Face[] blockedRegular = blocked.Where(f => f.Kind == FaceKind.Regular && f.Pattern.Length > 0).ToArray();

        SuitGroup GetSuit(Face f)
        {
            if (faceSuits is null) return SuitGroup.Unknown;
            int idx = similarity.IndexOf(f);
            return idx >= 0 ? faceSuits[idx] : ClassifySuit(f);
        }

        var suitPairCounts = new Dictionary<SuitGroup, int>();
        if (mode == GameMode.ScoreAttack)
        {
            foreach (Move m in pairs)
            {
                if (m.Distance > .18) continue;
                SuitGroup s = GetSuit(m.First);
                if (s == SuitGroup.Unknown) s = GetSuit(m.Second);
                if (s != SuitGroup.Unknown) suitPairCounts[s] = suitPairCounts.GetValueOrDefault(s) + 1;
            }
        }

        var freeGroup = new List<Face>(4);
        for (int i = 0; i < pairs.Count; i++)
        {
            Move m = pairs[i];
            if (m.Special) continue;
            int bonus = 0;
            int freeCopiesCount = 0;

            // 4-of-a-kind dominance & 3-of-a-kind trap resolution.
            if (m.First.Kind == FaceKind.Regular && m.Distance <= .15 && m.First.Pattern.Length > 0)
            {
                freeGroup.Clear();
                foreach (Face f in free)
                {
                    if (ReferenceEquals(f, m.First) || ReferenceEquals(f, m.Second)
                        || (f.Kind == FaceKind.Regular && f.Pattern.Length > 0
                            && similarity.IsWithin(m.First, f, .15)))
                        freeGroup.Add(f);
                }
                freeCopiesCount = freeGroup.Count;
                if (freeCopiesCount >= 4)
                {
                    bonus += 28;
                }
                else if (freeCopiesCount == 3)
                {
                    Face? third = freeGroup.FirstOrDefault(f => !ReferenceEquals(f, m.First) && !ReferenceEquals(f, m.Second));
                    if (third is not null)
                    {
                        int b1 = rawBenefits.GetValueOrDefault(m.First);
                        int b2 = rawBenefits.GetValueOrDefault(m.Second);
                        int b3 = rawBenefits.GetValueOrDefault(third);
                        if (b3 > Math.Min(b1, b2) + 2) bonus -= 18;
                    }
                    foreach (Face fourth in blockedRegular)
                    {
                        if (!similarity.IsWithin(m.First, fourth, .16)) continue;
                        if (SingleTargetHelp(m.First, fourth, board, 1) + SingleTargetHelp(m.Second, fourth, board, 1) > 0)
                        {
                            bonus += 16;
                            break;
                        }
                    }
                }
            }

            // Conserve zero-unlock holding pairs for later flexibility unless 4-of-a-kind dominant.
            if (mode is GameMode.DailyClassic or GameMode.Classic or GameMode.MatchAttack or GameMode.GoldenTiles
                && m.Opens == 0 && freeCopiesCount < 4)
                bonus -= 8;

            SuitGroup pairSuit = mode == GameMode.ScoreAttack ? GetSuit(m.First) : SuitGroup.Unknown;
            if (mode == GameMode.ScoreAttack && pairSuit == SuitGroup.Unknown) pairSuit = GetSuit(m.Second);

            // Exact immediate unlock & combo detection.
            int freedBonus = 0, comboBonus = 0;
            bool freedSameSuit = false;
            if (blocked.Length > 0)
            {
                foreach (Face u in blocked)
                {
                    if (!WillImmediatelyFree(m.First, m.Second, u, board)) continue;
                    freedBonus = Math.Min(18, freedBonus + 6);
                    if (mode == GameMode.ScoreAttack && pairSuit != SuitGroup.Unknown && GetSuit(u) == pairSuit)
                        freedSameSuit = true;
                    if (comboBonus < 20 && (u.Kind is FaceKind.Amber or FaceKind.Green || u.Pattern.Length > 0))
                    {
                        bool hasFreePartner = false;
                        for (int fi = 0; fi < free.Length; fi++)
                        {
                            Face f = free[fi];
                            if (ReferenceEquals(f, m.First) || ReferenceEquals(f, m.Second) || f.Kind != u.Kind) continue;
                            if (f.Kind is FaceKind.Amber or FaceKind.Green
                                || (f.Pattern.Length > 0 && similarity.IsWithin(u, f, .16)))
                            {
                                hasFreePartner = true;
                                break;
                            }
                        }
                        if (hasFreePartner) comboBonus = Math.Min(20, comboBonus + 10);
                    }
                }
                bonus += freedBonus + comboBonus;
            }

            // ScoreAttack: maintain active same-suit multiplier chain or start the richest available suit.
            if (mode == GameMode.ScoreAttack && pairSuit != SuitGroup.Unknown)
            {
                if (pairSuit == activeSuit) bonus += 110;
                else bonus += 16 * Math.Min(4, suitPairCounts.GetValueOrDefault(pairSuit)) + (freedSameSuit ? 10 : 0);
            }

            if (bonus != 0) pairs[i] = m with { Opens = m.Opens + bonus };
        }
    }

    private static void PrioritizeIsolatedPairs(List<Move> pairs, Face[] free, GameMode mode, bool recovery)
    {
        if (!recovery || mode is not (GameMode.Classic or GameMode.DailyClassic) || pairs.Count < 2) return;
        var counts = new Dictionary<Face, int>(free.Length, ReferenceEqualityComparer.Instance);
        foreach (Face face in free) counts[face] = 0;
        foreach (Move move in pairs)
        {
            if (counts.ContainsKey(move.First)) counts[move.First]++;
            if (counts.ContainsKey(move.Second)) counts[move.Second]++;
        }

        for (int i = 0; i < pairs.Count; i++)
        {
            Move move = pairs[i];
            if (move.Uncertain || move.Special) continue;
            int first = counts.GetValueOrDefault(move.First);
            int second = counts.GetValueOrDefault(move.Second);
            int bonus = Math.Max(IsolationBonus(first), IsolationBonus(second));
            if (bonus > 0) pairs[i] = move with { Opens = move.Opens + bonus };
        }

        static int IsolationBonus(int count) => count switch
        {
            1 => 90,
            2 => 28,
            _ => 0
        };
    }

    internal static void PenalizeStrandedPartners(List<Move> pairs, Face[] free, bool recovery)
    {
        if (!recovery || pairs.Count < 3) return;
        for (int i = 0; i < pairs.Count; i++)
        {
            Move move = pairs[i];
            if (move.Special) continue;
            int stranded = 0;
            foreach (Face face in free)
            {
                if (ReferenceEquals(face, move.First) || ReferenceEquals(face, move.Second)) continue;
                Move[] options = pairs.Where(candidate => Touches(candidate, face)).ToArray();
                if (options.Length > 0 && options.All(candidate => candidate.SharesSlot(move)))
                    stranded++;
            }
            if (stranded > 0)
                pairs[i] = move with { Opens = move.Opens - stranded * 160 };
        }

        static bool Touches(Move move, Face face)
            => ReferenceEquals(move.First, face) || ReferenceEquals(move.Second, face);
    }

    private static bool WillImmediatelyFree(Face removedA, Face removedB, Face blocked, BoardView board)
    {
        int w = board.TileWidth;
        int h = blocked.Bounds.Height > 0 ? blocked.Bounds.Height : (int)Math.Round(w * 1.35);
        bool touched = Overlaps(removedA.Bounds, blocked.Bounds) || Overlaps(removedB.Bounds, blocked.Bounds)
            || TouchesHoriz(removedA, blocked, w, h) || TouchesHoriz(blocked, removedA, w, h)
            || TouchesHoriz(removedB, blocked, w, h) || TouchesHoriz(blocked, removedB, w, h);
        if (!touched) return false;

        bool hasLeft = false, hasRight = false;
        foreach (Face other in board.Faces)
        {
            if (ReferenceEquals(other, blocked) || ReferenceEquals(other, removedA) || ReferenceEquals(other, removedB))
                continue;
            if (Overlaps(other.Bounds, blocked.Bounds))
            {
                if (other.Available || other.Shape > blocked.Shape) return false;
                continue;
            }
            if (TouchesHoriz(other, blocked, w, h)) hasLeft = true;
            else if (TouchesHoriz(blocked, other, w, h)) hasRight = true;
        }
        return !(hasLeft && hasRight);

        static bool TouchesHoriz(Face left, Face right, int tileW, int tileH)
        {
            int gap = right.Bounds.Left - left.Bounds.Right;
            return gap >= -tileW * .12 && gap <= tileW * .28
                && Math.Abs(left.Center.Y - right.Center.Y) <= tileH * .65;
        }
    }

    private static int Benefit(Face face, BoardView board, GameMode mode)
    {
        int w = board.TileWidth;
        int h = face.Bounds.Height > 0 ? face.Bounds.Height : (int)Math.Round(w * 1.35);
        int score = 0;
        int coverCount = 0;
        bool hasLeftAdj = false, hasRightAdj = false;
        int leftChain = 0, rightChain = 0;

        foreach (Face other in board.Faces)
        {
            if (other.Available) continue;
            bool priority = mode == GameMode.GoldenTiles && other.Kind == FaceKind.Gold || other.Lightning is not null;
            if (Overlaps(face.Bounds, other.Bounds))
            {
                coverCount++;
                score += coverCount == 1 ? (priority ? 12 : 7) : (priority ? 8 : 5);
                continue;
            }
            if (Math.Abs(other.Center.Y - face.Center.Y) >= h * .86) continue;
            int dx = other.Center.X - face.Center.X;
            int absDx = Math.Abs(dx);
            if (absDx < w * 1.16)
            {
                score += priority ? 6 : 2;
                if (dx < 0) hasLeftAdj = true; else hasRightAdj = true;
            }
            if (absDx >= w * .45 && absDx <= w * 5.5)
            {
                if (dx < 0) leftChain++; else rightChain++;
            }
        }

        int chainCount = (hasLeftAdj ? leftChain : 0) + (hasRightAdj ? rightChain : 0);
        int exact3DBonus = 0;
        if (board.Alignment is { Layout: { } layout } && face.SlotId is { } sid && (uint)sid < (uint)layout.Slots.Length)
        {
            exact3DBonus = layout.Slots[sid].Z * 3 + Math.Min(layout.TransitiveBuriedCount[sid] * 2, 16);
        }
        return score + Math.Min(chainCount * 2, 12) + exact3DBonus;
    }
}
