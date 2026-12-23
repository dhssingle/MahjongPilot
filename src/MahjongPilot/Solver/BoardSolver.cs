using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.CompilerServices;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal static class BoardSolver
{
    private const int MaxFaces = 128;
    private const int MaxBudgetStates = 3200;
    private const int MaxBudgetMs = 32;
    private const int MaxDepthCap = 64;
    private const int MaxBranchLimit = 6;

    private readonly record struct Mask128(ulong Lo, ulong Hi)
    {
        public static readonly Mask128 Empty = new(0, 0);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsSet(int index) => index < 64 ? (Lo & (1UL << index)) != 0 : (Hi & (1UL << (index - 64))) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Mask128 With(int index) => index < 64
            ? new(Lo | (1UL << index), Hi)
            : new(Lo, Hi | (1UL << (index - 64)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Mask128 And(Mask128 other) => new(Lo & other.Lo, Hi & other.Hi);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Mask128 Or(Mask128 other) => new(Lo | other.Lo, Hi | other.Hi);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Mask128 AndNot(Mask128 other) => new(Lo & ~other.Lo, Hi & ~other.Hi);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsSubsetOf(Mask128 other) => ((Lo & ~other.Lo) | (Hi & ~other.Hi)) == 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int PopCount() => BitOperations.PopCount(Lo) + BitOperations.PopCount(Hi);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Mask128 Bit(int index) => index < 64
            ? new(1UL << index, 0)
            : new(0, 1UL << (index - 64));
    }

    public static Dictionary<(Point, Point), int> Evaluate(
        BoardView board, GameMode mode, List<Move> candidates,
        LightningCounter[]? countdowns, Face[]? preview, CancellationToken token,
        MovePlanner.SuitGroup activeSuit = MovePlanner.SuitGroup.Unknown,
        DeadEndMemory? deadEnds = null, Rectangle boardArea = default,
        MovePlanner.PairSimilarityCache? similarityCache = null,
        MovePlanner.SuitGroup[]? precomputedSuits = null,
        bool recovery = false)
    {
        var bonuses = new Dictionary<(Point, Point), int>();
        if (board.TileWidth == 0 || board.Faces.Length < 4 || candidates.Count <= 1) return bonuses;

        Face[] faces = board.Faces.Length <= MaxFaces
            ? board.Faces
            : board.Faces.OrderByDescending(f => f.Available).ThenByDescending(f => f.Kind is FaceKind.Lightning or FaceKind.Gold).Take(MaxFaces).ToArray();
        int n = faces.Length;
        int w = board.TileWidth;
        var indexByFace = new Dictionary<Face, int>(n, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < n; i++) indexByFace[faces[i]] = i;

        var coverMask = new Mask128[n];
        var leftMask = new Mask128[n];
        var rightMask = new Mask128[n];
        var coversWhom = new Mask128[n];
        var sideWhom = new Mask128[n];
        var zobrist = new ulong[n];
        Mask128 playableMask = Mask128.Empty;
        int playableTotal = 0;

        for (int i = 0; i < n; i++) zobrist[i] = GamePlayer.Mix64((ulong)(i + 1) * 0x9E3779B97F4A7C15UL);

        PuzzleLayout? alignedLayout = board.Alignment?.Layout;
        for (int i = 0; i < n; i++)
        {
            Face fi = faces[i];
            int h = fi.Bounds.Height > 0 ? fi.Bounds.Height : (int)Math.Round(w * 1.35);
            Mask128 cov = Mask128.Empty, lft = Mask128.Empty, rgt = Mask128.Empty;
            int sidI = alignedLayout is not null && fi.SlotId is { } si && (uint)si < (uint)alignedLayout.Slots.Length ? si : -1;
            for (int j = 0; j < n; j++)
            {
                if (i == j) continue;
                Face fj = faces[j];
                if (sidI >= 0 && fj.SlotId is { } sj && (uint)sj < (uint)alignedLayout!.Slots.Length)
                {
                    TileSlot a = alignedLayout.Slots[sidI];
                    TileSlot b = alignedLayout.Slots[sj];
                    int dx = b.X - a.X;
                    int dy = Math.Abs(b.Y - a.Y);
                    if (b.Z > a.Z && Math.Abs(dx) <= 1 && dy <= 1)
                    {
                        cov = cov.With(j);
                        coversWhom[j] = coversWhom[j].With(i);
                    }
                    else if (b.Z == a.Z && dy <= 1)
                    {
                        if (dx == -2)
                        {
                            lft = lft.With(j);
                            sideWhom[j] = sideWhom[j].With(i);
                        }
                        else if (dx == 2)
                        {
                            rgt = rgt.With(j);
                            sideWhom[j] = sideWhom[j].With(i);
                        }
                    }
                    continue;
                }
                if (Overlaps(fi.Bounds, fj.Bounds))
                {
                    if ((fj.Available && !fi.Available) || (fj.Available == fi.Available && fj.Shape > fi.Shape))
                    {
                        cov = cov.With(j);
                        coversWhom[j] = coversWhom[j].With(i);
                    }
                    continue;
                }
                if (Math.Abs(fj.Center.Y - fi.Center.Y) > h * .65) continue;
                int leftGap = fi.Bounds.Left - fj.Bounds.Right;
                int rightGap = fj.Bounds.Left - fi.Bounds.Right;
                if (leftGap >= -w * .12 && leftGap <= w * .28)
                {
                    lft = lft.With(j);
                    sideWhom[j] = sideWhom[j].With(i);
                }
                else if (rightGap >= -w * .12 && rightGap <= w * .28)
                {
                    rgt = rgt.With(j);
                    sideWhom[j] = sideWhom[j].With(i);
                }
            }
            coverMask[i] = cov;
            leftMask[i] = lft;
            rightMask[i] = rgt;
            bool unknownBlocked = !fi.Available && cov == Mask128.Empty && (lft == Mask128.Empty || rgt == Mask128.Empty);
            if (!unknownBlocked)
            {
                playableMask = playableMask.With(i);
                playableTotal++;
            }
        }
        // Ensure sideWhom excludes tiles already in coversWhom (matches original else-if).
        for (int i = 0; i < n; i++)
            sideWhom[i] = sideWhom[i].AndNot(coversWhom[i]);

        // Map faces to similarity cache or build local PatternStats if cache wasn't supplied.
        int[]? cacheIndices = null;
        BoardReader.PatternStats[]? localStats = null;
        if (similarityCache is not null)
        {
            cacheIndices = new int[n];
            for (int i = 0; i < n; i++) cacheIndices[i] = similarityCache.IndexOf(faces[i]);
        }
        else
        {
            localStats = new BoardReader.PatternStats[n];
            for (int i = 0; i < n; i++)
                if (faces[i].Pattern.Length >= 22 * 28 * 3)
                    localStats[i] = BoardReader.BuildPatternStats(faces[i].Pattern);
        }

        var matchMask = new Mask128[n];
        for (int i = 0; i < n; i++)
        {
            token.ThrowIfCancellationRequested();
            Face a = faces[i];
            int ci = cacheIndices is not null ? cacheIndices[i] : -1;
            for (int j = i + 1; j < n; j++)
            {
                Face b = faces[j];
                if (Overlaps(a.Bounds, b.Bounds)) continue;
                if (!Compatible(a, b, mode, similarityCache, ci, cacheIndices is not null ? cacheIndices[j] : -1,
                    localStats, i, j))
                    continue;
                matchMask[i] = matchMask[i].With(j);
                matchMask[j] = matchMask[j].With(i);
            }
        }

        MovePlanner.SuitGroup[] suits;
        if (mode == GameMode.ScoreAttack)
        {
            if (precomputedSuits is not null && ReferenceEquals(faces, board.Faces))
            {
                suits = precomputedSuits;
            }
            else if (precomputedSuits is not null && cacheIndices is not null)
            {
                suits = new MovePlanner.SuitGroup[n];
                for (int i = 0; i < n; i++)
                    suits[i] = cacheIndices[i] >= 0 ? precomputedSuits[cacheIndices[i]] : MovePlanner.ClassifySuit(faces[i]);
            }
            else
            {
                suits = new MovePlanner.SuitGroup[n];
                for (int i = 0; i < n; i++) suits[i] = MovePlanner.ClassifySuit(faces[i]);
            }
        }
        else
        {
            suits = [];
        }

        int[] hotspotWeights = deadEnds is { HasRecords: true }
            ? faces.Select(f => deadEnds.ScoreTile(f, board, boardArea)).ToArray()
            : [];

        // Identify candidate moves that have high visual confidence to simulate.
        var evalMoves = new List<(Move Move, int A, int B)>();
        int evalLimit = mode == GameMode.LightningTiles ? 48 : 32;
        foreach (Move m in candidates)
        {
            if (m.Distance > .45 && !m.Special) continue;
            if (!indexByFace.TryGetValue(m.First, out int a) || !indexByFace.TryGetValue(m.Second, out int b)) continue;
            evalMoves.Add((m, a, b));
            if (evalMoves.Count >= evalLimit) break;
        }
        if (evalMoves.Count <= 1) return bonuses;

        var sw = Stopwatch.StartNew();
        bool timedMode = mode is GameMode.MatchAttack or GameMode.ScoreAttack;
        int maxStates = recovery && mode is (GameMode.Classic or GameMode.DailyClassic)
            ? (n <= 60 ? 24_000 : 12_000)
            : mode == GameMode.LightningTiles
            ? (n <= 60 ? 12_000 : 5_000)
            : timedMode ? (n <= 60 ? 5000 : 2500) : (n <= 60 ? 8000 : MaxBudgetStates);
        int maxMs = recovery && mode is (GameMode.Classic or GameMode.DailyClassic)
            ? (n <= 60 ? 140 : 80)
            : mode == GameMode.LightningTiles
            ? (n <= 60 ? 90 : 45)
            : timedMode ? (n <= 60 ? 24 : 16) : (n <= 60 ? 60 : MaxBudgetMs);
        int statesPerCandidate = Math.Max(60, maxStates / evalMoves.Count);

        // Single preallocated per-depth scratch buffer for top-K moves (zero per-node heap allocations).
        var moveScratch = new (int A, int B, int Score)[(MaxDepthCap + 2) * MaxBranchLimit];

        if (mode == GameMode.LightningTiles && countdowns is { Length: > 0 })
        {
            LightningCounter urgent = countdowns[0];
            Mask128 urgentMask = Mask128.Empty;
            int urgentCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (faces[i].Lightning is { } lt && LightningReader.HueDistance(lt.Hue, urgent.Hue) <= 20)
                {
                    urgentMask = urgentMask.With(i);
                    urgentCount++;
                }
            }
            if (urgentCount >= 2)
            {
                Mask128 blockers = Mask128.Empty;
                for (int i = 0; i < n; i++)
                    if (urgentMask.IsSet(i))
                        blockers = blockers.Or(coverMask[i]).Or(leftMask[i]).Or(rightMask[i]);
                // The pair that frees the lightning can sit low on the board and fall outside the
                // first 16 pairs in scan order. Search every move that touches it before the rest.
                var touching = new List<(Move Move, int A, int B)>();
                var otherMoves = new List<(Move Move, int A, int B)>();
                foreach (Move m in candidates)
                {
                    if (m.Distance > .45 && !m.Special) continue;
                    if (!indexByFace.TryGetValue(m.First, out int ia) || !indexByFace.TryGetValue(m.Second, out int ib)) continue;
                    bool hits = urgentMask.IsSet(ia) || urgentMask.IsSet(ib) || blockers.IsSet(ia) || blockers.IsSet(ib);
                    (hits ? touching : otherMoves).Add((m, ia, ib));
                }
                int limit = Math.Max(16, Math.Min(touching.Count, 24));
                for (int i = 0; i < otherMoves.Count && touching.Count < limit; i++)
                    touching.Add(otherMoves[i]);

                BuildTargetProximityMasks(urgentMask, out var tCov, out var tSide, out var tNear);
                int maxDepth = Math.Min(8, Math.Max(2, urgent.MovesLeft));
                foreach (var (move, a, b) in touching)
                {
                    if (sw.ElapsedMilliseconds >= maxMs) break;
                    if (urgentMask.IsSet(a) && urgentMask.IsSet(b))
                    {
                        bonuses[(move.A, move.B)] = 40_000;
                        continue;
                    }
                    Mask128 start = Mask128.Empty.With(a).With(b);
                    ulong hash = zobrist[a] ^ zobrist[b];
                    int minMoves = ShortestTargetClear(start, hash, 1, maxDepth, urgentMask, tCov, tSide, tNear, statesPerCandidate, sw, token);
                    if (minMoves > 0)
                        bonuses[(move.A, move.B)] = 40_000 - minMoves * 3_000;
                }
                return bonuses;
            }
        }
        else if (mode == GameMode.GoldenTiles)
        {
            Mask128 goldMask = Mask128.Empty;
            int goldCount = 0;
            for (int i = 0; i < n; i++)
            {
                if (faces[i].Kind == FaceKind.Gold)
                {
                    goldMask = goldMask.With(i);
                    goldCount++;
                }
            }
            if (goldCount >= 2)
            {
                Mask128 goldBlockers = Mask128.Empty;
                for (int i = 0; i < n; i++)
                {
                    if (goldMask.IsSet(i))
                        goldBlockers = goldBlockers.Or(coverMask[i]).Or(leftMask[i]).Or(rightMask[i]);
                }
                BuildTargetProximityMasks(goldMask, out var tCov, out var tSide, out var tNear);

                foreach (var (move, a, b) in evalMoves)
                {
                    if (sw.ElapsedMilliseconds >= maxMs) break;
                    if (goldMask.IsSet(a) && goldMask.IsSet(b))
                    {
                        bonuses[(move.A, move.B)] = 25_000;
                        continue;
                    }
                    Mask128 start = Mask128.Empty.With(a).With(b);
                    ulong hash = zobrist[a] ^ zobrist[b];
                    int minMoves = ShortestTargetClear(start, hash, 1, 8, goldMask, tCov, tSide, tNear, statesPerCandidate, sw, token);
                    if (minMoves > 0)
                    {
                        bonuses[(move.A, move.B)] = 25_000 - minMoves * 2_000;
                        continue;
                    }

                    // Fallback when golden tiles are buried >8 moves deep: peel golden blockers while keeping board alive.
                    int visitedCount = 0;
                    var visited = new HashSet<ulong>();
                    int maxMoves = 0, bestMobility = 0, bestGoldUnblocked = 0, bestHotspot = 0;
                    int initialGoldCleared = (goldBlockers.IsSet(a) ? 1 : 0) + (goldBlockers.IsSet(b) ? 1 : 0);
                    int initialHotspot = hotspotWeights.Length == n ? hotspotWeights[a] + hotspotWeights[b] : 0;
                    int fallbackBudget = Math.Max(40, statesPerCandidate / 2);

                    void DfsGoldFallback(Mask128 mask, ulong h, int depth, int clearedBlockers, int clearedHotspot)
                    {
                        if (visitedCount >= fallbackBudget || sw.ElapsedMilliseconds >= maxMs) return;
                        if (!visited.Add(h)) return;
                        visitedCount++;
                        if (depth > maxMoves) maxMoves = depth;
                        if (clearedBlockers > bestGoldUnblocked) bestGoldUnblocked = clearedBlockers;
                        if (clearedHotspot > bestHotspot) bestHotspot = clearedHotspot;
                        if (depth >= 12) return;
                        int sliceStart = depth * MaxBranchLimit;
                        int count = GenerateMoves(mask, depth <= 2 ? 5 : 4, MovePlanner.SuitGroup.Unknown, sliceStart);
                        if (depth == 1 && count > bestMobility) bestMobility = count;
                        for (int mi = 0; mi < count; mi++)
                        {
                            var (x, y, _) = moveScratch[sliceStart + mi];
                            int add = (goldBlockers.IsSet(x) ? 1 : 0) + (goldBlockers.IsSet(y) ? 1 : 0);
                            int addHs = hotspotWeights.Length == n ? hotspotWeights[x] + hotspotWeights[y] : 0;
                            DfsGoldFallback(mask.With(x).With(y), h ^ zobrist[x] ^ zobrist[y], depth + 1,
                                clearedBlockers + add, clearedHotspot + addHs);
                            if (visitedCount >= fallbackBudget || sw.ElapsedMilliseconds >= maxMs) return;
                        }
                    }

                    DfsGoldFallback(start, hash, 1, initialGoldCleared, initialHotspot);
                    bonuses[(move.A, move.B)] = Math.Min(8_500,
                        bestGoldUnblocked * 350 + Math.Min(2_000, bestHotspot * 6) + maxMoves * 70 + bestMobility * 10);
                }
                return bonuses;
            }
        }

        bool fullClearMode = mode is GameMode.DailyClassic or GameMode.Classic;
        bool scoreAttackMode = mode == GameMode.ScoreAttack;
        int depthCap = fullClearMode ? MaxDepthCap : mode == GameMode.MatchAttack ? 24 : 14;
        foreach (var (move, a, b) in evalMoves)
        {
            if (sw.ElapsedMilliseconds >= maxMs) break;
            Mask128 start = Mask128.Empty.With(a).With(b);
            ulong hash = zobrist[a] ^ zobrist[b];
            int visitedCount = 0;
            var visited = new HashSet<ulong>();
            int maxMoves = 0;
            int bestMobility = 0;
            int bestChainPoints = 0;
            int bestHotspotCleared = 0;
            bool solvedAll = false;

            var suit0 = scoreAttackMode
                ? (suits[a] != MovePlanner.SuitGroup.Unknown ? suits[a] : suits[b])
                : MovePlanner.SuitGroup.Unknown;
            int streak0 = scoreAttackMode && suit0 != MovePlanner.SuitGroup.Unknown
                ? (suit0 == activeSuit ? 2 : 1) : 0;
            int pts0 = streak0 * 100;
            int hs0 = hotspotWeights.Length == n ? hotspotWeights[a] + hotspotWeights[b] : 0;

            DfsClear(start, hash, 1, 2, suit0, streak0, pts0, hs0);

            int hotspotBonus = Math.Min(1_200, bestHotspotCleared * 4);
            int score = solvedAll ? 50_000
                : scoreAttackMode ? bestChainPoints / 6 + maxMoves * 60 + bestMobility * 10 + hotspotBonus / 2
                : maxMoves * 120 + bestMobility * 12 + hotspotBonus;
            // Small penalty if removing this pair strands an odd visible count of this face (3 free -> 1 left).
            if (fullClearMode && !solvedAll && faces[a].Kind == FaceKind.Regular)
            {
                int remainingCopies = matchMask[a].AndNot(start).PopCount();
                if (remainingCopies == 1) score -= 25;
            }
            bonuses[(move.A, move.B)] = score;

            void DfsClear(Mask128 mask, ulong h, int depth, int removedCount,
                MovePlanner.SuitGroup curSuit, int streak, int chainPoints, int hotspotCleared)
            {
                if (solvedAll || visitedCount >= statesPerCandidate || sw.ElapsedMilliseconds >= maxMs) return;
                if (!visited.Add(h)) return;
                visitedCount++;

                if (depth > maxMoves) maxMoves = depth;
                if (chainPoints > bestChainPoints) bestChainPoints = chainPoints;
                if (hotspotCleared > bestHotspotCleared) bestHotspotCleared = hotspotCleared;
                if (removedCount >= playableTotal && playableTotal >= 4)
                {
                    solvedAll = true;
                    return;
                }
                if (depth >= depthCap) return;

                int sliceStart = depth * MaxBranchLimit;
                int count = GenerateMoves(mask, depth <= 2 ? 6 : 5, curSuit, sliceStart);
                if (depth == 1 && count > bestMobility) bestMobility = count;
                for (int mi = 0; mi < count; mi++)
                {
                    var (x, y, _) = moveScratch[sliceStart + mi];
                    MovePlanner.SuitGroup nextSuit = MovePlanner.SuitGroup.Unknown;
                    int nextStreak = 0, nextPts = chainPoints;
                    if (scoreAttackMode)
                    {
                        nextSuit = suits[x] != MovePlanner.SuitGroup.Unknown ? suits[x] : suits[y];
                        nextStreak = nextSuit == MovePlanner.SuitGroup.Unknown ? 0 : (nextSuit == curSuit ? streak + 1 : 1);
                        nextPts = chainPoints + nextStreak * 100;
                    }
                    int nextHs = hotspotCleared + (hotspotWeights.Length == n ? hotspotWeights[x] + hotspotWeights[y] : 0);
                    DfsClear(mask.With(x).With(y), h ^ zobrist[x] ^ zobrist[y], depth + 1, removedCount + 2,
                        nextSuit, nextStreak, nextPts, nextHs);
                    if (solvedAll || visitedCount >= statesPerCandidate) return;
                }
            }
        }

        return bonuses;

        void BuildTargetProximityMasks(Mask128 targetMask,
            out Mask128[] tCov, out Mask128[] tSide, out Mask128[] tNear)
        {
            tCov = new Mask128[n];
            tSide = new Mask128[n];
            tNear = new Mask128[n];
            for (int tile = 0; tile < n; tile++)
            {
                tCov[tile] = coversWhom[tile].And(targetMask);
                tSide[tile] = sideWhom[tile].And(targetMask);
                Mask128 remainingTargets = targetMask.AndNot(tCov[tile]).AndNot(tSide[tile]);
                Face ft = faces[tile];
                Mask128 near = Mask128.Empty;
                ulong lo = remainingTargets.Lo;
                while (lo != 0)
                {
                    int t = BitOperations.TrailingZeroCount(lo);
                    lo &= lo - 1;
                    Face tf = faces[t];
                    int h = tf.Bounds.Height > 0 ? tf.Bounds.Height : (int)Math.Round(w * 1.35);
                    if (Math.Abs(ft.Center.Y - tf.Center.Y) < h * .9 && Math.Abs(ft.Center.X - tf.Center.X) < w * 3.5)
                        near = near.With(t);
                }
                ulong hi = remainingTargets.Hi;
                while (hi != 0)
                {
                    int t = 64 + BitOperations.TrailingZeroCount(hi);
                    hi &= hi - 1;
                    Face tf = faces[t];
                    int h = tf.Bounds.Height > 0 ? tf.Bounds.Height : (int)Math.Round(w * 1.35);
                    if (Math.Abs(ft.Center.Y - tf.Center.Y) < h * .9 && Math.Abs(ft.Center.X - tf.Center.X) < w * 3.5)
                        near = near.With(t);
                }
                tNear[tile] = near;
            }
        }

        int ShortestTargetClear(Mask128 startMask, ulong startHash, int startDepth, int maxDepth,
            Mask128 targets, Mask128[] tCov, Mask128[] tSide, Mask128[] tNear,
            int budget, Stopwatch clock, CancellationToken ct)
        {
            int best = -1;
            int states = 0;
            var bestDepthByHash = new Dictionary<ulong, int>();

            void Search(Mask128 mask, ulong h, int depth)
            {
                if (states >= budget || clock.ElapsedMilliseconds >= maxMs) return;
                if (best > 0 && depth >= best) return;
                if (bestDepthByHash.TryGetValue(h, out int prev) && prev <= depth) return;
                bestDepthByHash[h] = depth;
                states++;
                ct.ThrowIfCancellationRequested();

                // Check if any target pair is now free!
                int freeTargets = 0;
                Mask128 aliveTargets = targets.AndNot(mask);
                ulong lo = aliveTargets.Lo;
                while (lo != 0)
                {
                    int t = BitOperations.TrailingZeroCount(lo);
                    lo &= lo - 1;
                    if (IsFree(mask, t)) freeTargets++;
                }
                ulong hi = aliveTargets.Hi;
                while (hi != 0)
                {
                    int t = 64 + BitOperations.TrailingZeroCount(hi);
                    hi &= hi - 1;
                    if (IsFree(mask, t)) freeTargets++;
                }
                if (freeTargets >= 2)
                {
                    best = depth + 1;
                    return;
                }
                if (depth + 1 >= maxDepth) return;

                int sliceStart = depth * MaxBranchLimit;
                int count = GenerateTargetMoves(mask, tCov, tSide, tNear, 5, sliceStart);
                for (int mi = 0; mi < count; mi++)
                {
                    var (x, y, _) = moveScratch[sliceStart + mi];
                    Search(mask.With(x).With(y), h ^ zobrist[x] ^ zobrist[y], depth + 1);
                    if (states >= budget || clock.ElapsedMilliseconds >= maxMs) return;
                }
            }

            Search(startMask, startHash, startDepth);
            return best;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool IsFree(Mask128 removed, int i)
        {
            if (removed.IsSet(i) || !playableMask.IsSet(i)) return false;
            return coverMask[i].IsSubsetOf(removed)
                && (leftMask[i].IsSubsetOf(removed) || rightMask[i].IsSubsetOf(removed));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        Mask128 ComputeFreeMask(Mask128 removed)
        {
            Mask128 alive = playableMask.AndNot(removed);
            ulong freeLo = 0, freeHi = 0;
            ulong lo = alive.Lo;
            while (lo != 0)
            {
                int i = BitOperations.TrailingZeroCount(lo);
                lo &= lo - 1;
                if (coverMask[i].IsSubsetOf(removed) && (leftMask[i].IsSubsetOf(removed) || rightMask[i].IsSubsetOf(removed)))
                    freeLo |= 1UL << i;
            }
            ulong hi = alive.Hi;
            while (hi != 0)
            {
                int bit = BitOperations.TrailingZeroCount(hi);
                hi &= hi - 1;
                int i = 64 + bit;
                if (coverMask[i].IsSubsetOf(removed) && (leftMask[i].IsSubsetOf(removed) || rightMask[i].IsSubsetOf(removed)))
                    freeHi |= 1UL << bit;
            }
            return new Mask128(freeLo, freeHi);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int UnblockScore(Mask128 removed, int tile)
        {
            ulong aliveLo = ~removed.Lo, aliveHi = ~removed.Hi;
            int cov = BitOperations.PopCount(coversWhom[tile].Lo & aliveLo)
                    + BitOperations.PopCount(coversWhom[tile].Hi & aliveHi);
            int side = BitOperations.PopCount(sideWhom[tile].Lo & aliveLo)
                     + BitOperations.PopCount(sideWhom[tile].Hi & aliveHi);
            return cov * 5 + side * 2;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        int TargetProximityScore(Mask128 removed, int tile, Mask128[] tCov, Mask128[] tSide, Mask128[] tNear)
        {
            ulong aliveLo = ~removed.Lo, aliveHi = ~removed.Hi;
            int c = BitOperations.PopCount(tCov[tile].Lo & aliveLo) + BitOperations.PopCount(tCov[tile].Hi & aliveHi);
            int s = BitOperations.PopCount(tSide[tile].Lo & aliveLo) + BitOperations.PopCount(tSide[tile].Hi & aliveHi);
            int nr = BitOperations.PopCount(tNear[tile].Lo & aliveLo) + BitOperations.PopCount(tNear[tile].Hi & aliveHi);
            return c * 40 + s * 24 + nr * 8;
        }

        int GenerateMoves(Mask128 mask, int limit, MovePlanner.SuitGroup preferredSuit, int sliceStart)
        {
            Mask128 freeMask = ComputeFreeMask(mask);
            int count = 0;

            void ProcessFreeTile(int i)
            {
                Mask128 freeMates = freeMask.And(matchMask[i]);
                if (freeMates == Mask128.Empty) return;
                int freeMatesCount = freeMates.PopCount();
                int unblockI = UnblockScore(mask, i);
                bool quadBonus = freeMatesCount >= 3 && faces[i].Kind == FaceKind.Regular;
                bool wildBonus = faces[i].Kind is FaceKind.Amber or FaceKind.Green;
                int hsI = hotspotWeights.Length == n ? hotspotWeights[i] : 0;
                bool suitCheck = mode == GameMode.ScoreAttack && preferredSuit != MovePlanner.SuitGroup.Unknown;
                bool suitIMatches = suitCheck && suits[i] == preferredSuit;

                // Only consider j > i
                ulong jLo = i < 63 ? freeMates.Lo & (~0UL << (i + 1)) : 0UL;
                ulong jHi = i < 64 ? freeMates.Hi : (i < 127 ? freeMates.Hi & (~0UL << (i - 63)) : 0UL);
                while (jLo != 0)
                {
                    int j = BitOperations.TrailingZeroCount(jLo);
                    jLo &= jLo - 1;
                    int s = unblockI + UnblockScore(mask, j);
                    if (quadBonus) s += 20;
                    if (wildBonus) s += 4;
                    if (hotspotWeights.Length == n) s += (hsI + hotspotWeights[j]) / 3;
                    if (suitCheck && (suitIMatches || suits[j] == preferredSuit)) s += 35;
                    InsertTopK(sliceStart, limit, ref count, i, j, s);
                }
                while (jHi != 0)
                {
                    int j = 64 + BitOperations.TrailingZeroCount(jHi);
                    jHi &= jHi - 1;
                    int s = unblockI + UnblockScore(mask, j);
                    if (quadBonus) s += 20;
                    if (wildBonus) s += 4;
                    if (hotspotWeights.Length == n) s += (hsI + hotspotWeights[j]) / 3;
                    if (suitCheck && (suitIMatches || suits[j] == preferredSuit)) s += 35;
                    InsertTopK(sliceStart, limit, ref count, i, j, s);
                }
            }

            ulong lo = freeMask.Lo;
            while (lo != 0)
            {
                int i = BitOperations.TrailingZeroCount(lo);
                lo &= lo - 1;
                ProcessFreeTile(i);
            }
            ulong hi = freeMask.Hi;
            while (hi != 0)
            {
                int i = 64 + BitOperations.TrailingZeroCount(hi);
                hi &= hi - 1;
                ProcessFreeTile(i);
            }
            return count;
        }

        int GenerateTargetMoves(Mask128 mask, Mask128[] tCov, Mask128[] tSide, Mask128[] tNear, int limit, int sliceStart)
        {
            Mask128 freeMask = ComputeFreeMask(mask);
            int count = 0;

            void ProcessFreeTile(int i)
            {
                Mask128 freeMates = freeMask.And(matchMask[i]);
                if (freeMates == Mask128.Empty) return;
                int proxI = TargetProximityScore(mask, i, tCov, tSide, tNear);

                ulong jLo = i < 63 ? freeMates.Lo & (~0UL << (i + 1)) : 0UL;
                ulong jHi = i < 64 ? freeMates.Hi : (i < 127 ? freeMates.Hi & (~0UL << (i - 63)) : 0UL);
                while (jLo != 0)
                {
                    int j = BitOperations.TrailingZeroCount(jLo);
                    jLo &= jLo - 1;
                    int s = proxI + TargetProximityScore(mask, j, tCov, tSide, tNear);
                    if (s > 0) InsertTopK(sliceStart, limit, ref count, i, j, s);
                }
                while (jHi != 0)
                {
                    int j = 64 + BitOperations.TrailingZeroCount(jHi);
                    jHi &= jHi - 1;
                    int s = proxI + TargetProximityScore(mask, j, tCov, tSide, tNear);
                    if (s > 0) InsertTopK(sliceStart, limit, ref count, i, j, s);
                }
            }

            ulong lo = freeMask.Lo;
            while (lo != 0)
            {
                int i = BitOperations.TrailingZeroCount(lo);
                lo &= lo - 1;
                ProcessFreeTile(i);
            }
            ulong hi = freeMask.Hi;
            while (hi != 0)
            {
                int i = 64 + BitOperations.TrailingZeroCount(hi);
                hi &= hi - 1;
                ProcessFreeTile(i);
            }
            return count;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void InsertTopK(int sliceStart, int limit, ref int count, int a, int b, int score)
        {
            if (count == limit && score <= moveScratch[sliceStart + limit - 1].Score) return;
            int pos = count < limit ? count++ : limit - 1;
            while (pos > 0 && score > moveScratch[sliceStart + pos - 1].Score)
            {
                moveScratch[sliceStart + pos] = moveScratch[sliceStart + pos - 1];
                pos--;
            }
            moveScratch[sliceStart + pos] = (a, b, score);
        }
    }

    private static bool Compatible(Face a, Face b, GameMode mode,
        MovePlanner.PairSimilarityCache? cache, int ci, int cj,
        BoardReader.PatternStats[]? localStats, int i, int j)
    {
        if (a.Kind != b.Kind) return false;
        if (a.Kind == FaceKind.Gold) return mode == GameMode.GoldenTiles;
        if (a.Kind == FaceKind.Lightning) return a.Lightning is not null && a.Lightning == b.Lightning;
        if (a.Kind is FaceKind.Amber or FaceKind.Green) return true;
        if (MovePlanner.NamesDisagree(a, b)) return false;
        if (MovePlanner.NamesAgree(a, b)) return true;
        if (a.Rank.HasValue && b.Rank.HasValue && a.Rank != b.Rank) return false;
        if ((a.Rank.HasValue || b.Rank.HasValue) && a.RankHue is { } hueA && b.RankHue is { } hueB
            && LightningReader.HueDistance(hueA, hueB) > 38) return false;
        if (a.Pattern.Length == 0 || b.Pattern.Length == 0) return false;
        if (cache is not null && ci >= 0 && cj >= 0)
            return cache.IsWithin(ci, cj, .175);
        if (localStats is not null
            && (!BoardReader.HasConsistentChroma(in localStats[i], in localStats[j])
                || !BoardReader.CanBeWithin(in localStats[i], in localStats[j], .175)))
            return false;
        return BoardReader.CompareWithin(a.Pattern, b.Pattern, .175) <= .175;
    }

    private static bool Overlaps(Rectangle a, Rectangle b)
    {
        Rectangle hit = Rectangle.Intersect(a, b);
        return hit.Width > Math.Min(a.Width, b.Width) * .15 && hit.Height > Math.Min(a.Height, b.Height) * .15;
    }
}
