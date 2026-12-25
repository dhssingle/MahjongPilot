using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal readonly record struct Mask192(ulong W0, ulong W1, ulong W2)
{
    public static readonly Mask192 Empty = new(0, 0, 0);

    public bool IsEmpty => (W0 | W1 | W2) == 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsSet(int index) => index < 64
        ? (W0 & (1UL << index)) != 0
        : index < 128
            ? (W1 & (1UL << (index - 64))) != 0
            : (W2 & (1UL << (index - 128))) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Mask192 With(int index) => index < 64
        ? new(W0 | (1UL << index), W1, W2)
        : index < 128
            ? new(W0, W1 | (1UL << (index - 64)), W2)
            : new(W0, W1, W2 | (1UL << (index - 128)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Mask192 Without(int index) => index < 64
        ? new(W0 & ~(1UL << index), W1, W2)
        : index < 128
            ? new(W0, W1 & ~(1UL << (index - 64)), W2)
            : new(W0, W1, W2 & ~(1UL << (index - 128)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Mask192 And(Mask192 other) => new(W0 & other.W0, W1 & other.W1, W2 & other.W2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Mask192 Or(Mask192 other) => new(W0 | other.W0, W1 | other.W1, W2 | other.W2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Mask192 AndNot(Mask192 other) => new(W0 & ~other.W0, W1 & ~other.W1, W2 & ~other.W2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsSubsetOf(Mask192 other)
        => ((W0 & ~other.W0) | (W1 & ~other.W1) | (W2 & ~other.W2)) == 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PopCount()
        => BitOperations.PopCount(W0) + BitOperations.PopCount(W1) + BitOperations.PopCount(W2);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int FirstSetBit()
    {
        if (W0 != 0) return BitOperations.TrailingZeroCount(W0);
        if (W1 != 0) return 64 + BitOperations.TrailingZeroCount(W1);
        if (W2 != 0) return 128 + BitOperations.TrailingZeroCount(W2);
        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Mask192 Bit(int index) => index < 64
        ? new(1UL << index, 0, 0)
        : index < 128
            ? new(0, 1UL << (index - 64), 0)
            : new(0, 0, 1UL << (index - 128));
}

internal sealed record OfflinePlan(
    (int FirstId, int SecondId)[] Steps,
    bool FullClear,
    bool UnlockedAllDeadEnds,
    int ClearedMustClearCount,
    int TotalMustClearCount,
    int StatesExplored,
    long ElapsedMs);

internal static class OfflineDealSolver
{
    public static OfflinePlan? Solve(
        KnownBoardModel model,
        Mask192 initialRemoved,
        GameMode mode,
        IReadOnlySet<(int MinId, int MaxId)>? allowedRootPairs = null,
        IReadOnlySet<(int MinId, int MaxId)>? blockedRootPairs = null,
        int? matchAttackRemainingPairs = null,
        CancellationToken token = default,
        int maxStates = 150_000,
        int maxMs = 600,
        int? goldenRemainingPairs = null,
        MovePlanner.SuitGroup initialScoreSuit = MovePlanner.SuitGroup.Unknown,
        int initialScoreStreak = 0,
        int? scoreAttackTargetScore = null)
    {
        int n = Math.Min(192, model.Tiles.Count);
        if (n < 2) return null;

        var coverMask = new Mask192[n];
        var leftMask = new Mask192[n];
        var rightMask = new Mask192[n];
        var coversWhom = new Mask192[n];
        var sideWhom = new Mask192[n];
        var matchMask = new Mask192[n];
        var zobrist = new ulong[n];
        var lightningDeadline = new int[n];
        Mask192 allMask = Mask192.Empty;

        for (int i = 0; i < n; i++)
        {
            allMask = allMask.With(i);
            zobrist[i] = GamePlayer.Mix64((ulong)(i + 1) * 0x9E3779B97F4A7C15UL);
            if (mode == GameMode.LightningTiles && model.Tiles[i].LightningMovesLeft is { } dl && dl > 0)
                lightningDeadline[i] = dl;
        }

        // Build cover, left, right bitmasks and break any accidental cover cycle.
        for (int i = 0; i < n; i++)
        {
            KnownTile tile = model.Tiles[i];
            Mask192 cov = Mask192.Empty;
            foreach (int c in tile.CoveredBy)
            {
                if ((uint)c < (uint)n && c != i)
                    cov = cov.With(c);
            }
            coverMask[i] = cov;

            Mask192 lft = Mask192.Empty;
            foreach (int l in tile.LeftNeighbors)
            {
                if ((uint)l < (uint)n && l != i && !cov.IsSet(l))
                    lft = lft.With(l);
            }
            leftMask[i] = lft;

            Mask192 rgt = Mask192.Empty;
            foreach (int r in tile.RightNeighbors)
            {
                if ((uint)r < (uint)n && r != i && !cov.IsSet(r) && !lft.IsSet(r))
                    rgt = rgt.With(r);
            }
            rightMask[i] = rgt;
        }

        // Break direct or transitive cover cycles so DFS never sees an artificial self-lock.
        BreakCoverCycles(coverMask, n);

        for (int i = 0; i < n; i++)
        {
            ForEachBit(coverMask[i], c => coversWhom[c] = coversWhom[c].With(i));
            ForEachBit(leftMask[i], l => sideWhom[l] = sideWhom[l].With(i));
            ForEachBit(rightMask[i], r => sideWhom[r] = sideWhom[r].With(i));
        }
        for (int i = 0; i < n; i++)
            sideWhom[i] = sideWhom[i].AndNot(coversWhom[i]);

        // Precompute transitive cover masks (direct + indirect tiles above / below each tile).
        var transCover = new Mask192[n];
        var transCoversWhom = new Mask192[n];
        for (int i = 0; i < n; i++)
        {
            transCover[i] = coverMask[i];
            transCoversWhom[i] = coversWhom[i];
        }
        bool transChanged = true;
        while (transChanged)
        {
            transChanged = false;
            for (int i = 0; i < n; i++)
            {
                Mask192 tc = transCover[i];
                Mask192 nextTc = tc;
                ForEachBit(tc, c => nextTc = nextTc.Or(transCover[c]));
                if (nextTc != tc)
                {
                    transCover[i] = nextTc;
                    transChanged = true;
                }

                Mask192 tcw = transCoversWhom[i];
                Mask192 nextTcw = tcw;
                ForEachBit(tcw, b => nextTcw = nextTcw.Or(transCoversWhom[b]));
                if (nextTcw != tcw)
                {
                    transCoversWhom[i] = nextTcw;
                    transChanged = true;
                }
            }
        }

        // Build compatibility graph.
        var confirmedSet = new HashSet<(int, int)>();
        foreach (int[] pair in model.ConfirmedPairs)
        {
            if (pair is { Length: 2 } && (uint)pair[0] < (uint)n && (uint)pair[1] < (uint)n && pair[0] != pair[1])
                confirmedSet.Add(pair[0] < pair[1] ? (pair[0], pair[1]) : (pair[1], pair[0]));
        }

        for (int i = 0; i < n; i++)
        {
            KnownTile a = model.Tiles[i];
            for (int j = i + 1; j < n; j++)
            {
                KnownTile b = model.Tiles[j];
                if (!confirmedSet.Contains((i, j)) && !TilesCompatible(a, b, mode))
                    continue;
                matchMask[i] = matchMask[i].With(j);
                matchMask[j] = matchMask[j].With(i);
            }
        }

        // Connected components of matchMask -> equivalence groups for parity & dead-end feasibility.
        var groupId = new int[n];
        Array.Fill(groupId, -1);
        int groupCount = 0;
        var queue = new Queue<int>();
        for (int i = 0; i < n; i++)
        {
            if (groupId[i] >= 0) continue;
            int g = groupCount++;
            groupId[i] = g;
            queue.Enqueue(i);
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                ForEachBit(matchMask[cur], nb =>
                {
                    if (groupId[nb] < 0)
                    {
                        groupId[nb] = g;
                        queue.Enqueue(nb);
                    }
                });
            }
        }

        Mask192 aliveInit = allMask.AndNot(initialRemoved);
        int aliveTotal = aliveInit.PopCount();
        if (aliveTotal < 2) return null;

        var groupAliveCount = new int[groupCount];
        var groupDeadEndCount = new int[groupCount];
        ForEachBit(aliveInit, i =>
        {
            int g = groupId[i];
            groupAliveCount[g]++;
            if (model.Tiles[i].WasDeadEndTile) groupDeadEndCount[g]++;
        });

        int oddGroups = 0;
        for (int g = 0; g < groupCount; g++)
            if ((groupAliveCount[g] & 1) != 0) oddGroups++;

        bool canFullClear = mode is GameMode.DailyClassic or GameMode.Classic && oddGroups == 0;

        // Determine mustClearMask and per-group exact clearability.
        Mask192 mustClearMask = Mask192.Empty;
        var groupCanClearAllMustClear = new bool[groupCount];
        int mustClearTargetCount = 0;

        if (mode == GameMode.GoldenTiles)
        {
            ForEachBit(aliveInit, i =>
            {
                if (model.Tiles[i].Kind == FaceKind.Gold) mustClearMask = mustClearMask.With(i);
            });
            int goldAlive = mustClearMask.PopCount();
            int evenGoldAlive = goldAlive & ~1;
            mustClearTargetCount = goldenRemainingPairs is > 0
                ? Math.Min(evenGoldAlive, goldenRemainingPairs.Value * 2)
                : evenGoldAlive;
            bool exactGoldTarget = goldAlive <= mustClearTargetCount;
            for (int g = 0; g < groupCount; g++) groupCanClearAllMustClear[g] = exactGoldTarget;
        }
        else if (mode == GameMode.LightningTiles)
        {
            ForEachBit(aliveInit, i =>
            {
                if (model.Tiles[i].Kind == FaceKind.Lightning) mustClearMask = mustClearMask.With(i);
            });
            mustClearTargetCount = mustClearMask.PopCount();
            for (int g = 0; g < groupCount; g++) groupCanClearAllMustClear[g] = true;
        }
        else
        {
            for (int g = 0; g < groupCount; g++)
            {
                int aliveInG = groupAliveCount[g];
                int deadInG = groupDeadEndCount[g];
                if (deadInG == 0 || aliveInG < 2) continue;
                int maxClearableInG = (aliveInG & 1) == 0 ? deadInG : Math.Min(deadInG, aliveInG - 1);
                mustClearTargetCount += maxClearableInG;
                groupCanClearAllMustClear[g] = maxClearableInG == deadInG;
            }
            ForEachBit(aliveInit, i =>
            {
                int g = groupId[i];
                if (model.Tiles[i].WasDeadEndTile && groupAliveCount[g] >= 2)
                    mustClearMask = mustClearMask.With(i);
            });
        }

        // Precompute transitive blockers of mustClearMask up to 6 hops with distance tiers for move ordering.
        var blockerHop = new byte[n];
        if (!mustClearMask.IsEmpty)
        {
            Mask192 seenBlockers = mustClearMask;
            Mask192 frontier = mustClearMask;
            for (byte hop = 1; hop <= 6 && !frontier.IsEmpty; hop++)
            {
                Mask192 next = Mask192.Empty;
                ForEachBit(frontier, t =>
                {
                    next = next.Or(coverMask[t]).Or(leftMask[t]).Or(rightMask[t]);
                });
                next = next.AndNot(seenBlockers);
                ForEachBit(next, b => blockerHop[b] = hop);
                seenBlockers = seenBlockers.Or(next);
                frontier = next;
            }
        }

        // Precompute suit groups for ScoreAttack combo-streak optimization.
        bool isScoreAttack = mode == GameMode.ScoreAttack;
        var tileSuit = isScoreAttack ? new MovePlanner.SuitGroup[n] : [];
        var suitZobrist = isScoreAttack ? new ulong[8] : [];
        var freeSuitPairs = isScoreAttack ? new int[8] : [];
        if (isScoreAttack)
        {
            for (int i = 0; i < n; i++)
            {
                KnownTile t = model.Tiles[i];
                MovePlanner.SuitGroup s = t.Kind is FaceKind.Amber or FaceKind.Green
                    || (t.Kind == FaceKind.Regular && t.NameScore >= .55f && !string.IsNullOrEmpty(t.Name))
                    ? MovePlanner.ClassifySuitByName(t.Name, t.Kind)
                    : MovePlanner.SuitGroup.Unknown;
                if (s == MovePlanner.SuitGroup.Unknown && t.Kind == FaceKind.Regular && t.Pattern.Length >= 22 * 28 * 3)
                    s = MovePlanner.ClassifySuitFromPattern(t.Pattern);
                tileSuit[i] = s;
            }
            for (int s = 0; s < 8; s++)
                suitZobrist[s] = GamePlayer.Mix64((ulong)(s + 1) * 0xBF58476D1CE4E5B9UL);
        }

        var sw = Stopwatch.StartNew();
        var visited = isScoreAttack ? null : new HashSet<ulong>();
        var deadStates = isScoreAttack ? null : new HashSet<ulong>();
        var bestScoreAtState = isScoreAttack ? new Dictionary<ulong, int>() : null;
        var currentPath = new List<(int FirstId, int SecondId)>(aliveTotal / 2 + 1);
        (int FirstId, int SecondId)[] bestSteps = [];
        bool bestFullClear = false;
        bool bestUnlockedAll = false;
        int bestClearedMustClear = -1;
        int bestClearedTotal = -1;
        int bestScoreEval = int.MinValue;
        int bestChainScore = -1;
        int statesExplored = 0;
        bool stopSearch = false;

        int phaseLimit = maxStates;
        bool focusRelevant = false;
        Random? restartRng = null;
        int jitterSpan = 0;

        int maxDepth = Math.Min(96, aliveTotal / 2);
        int maxClearableTotal = aliveTotal - oddGroups;
        var movePool = new List<(int A, int B, int Score)>[maxDepth + 1];
        int scoreExitThreshold = isScoreAttack && scoreAttackTargetScore is > 0
            ? scoreAttackTargetScore.Value + 400
            : int.MaxValue;
        int bestWinDepth = int.MaxValue;
        int winSearchStateCap = maxStates;
        long winSearchMsCap = maxMs;

        ulong startHash = 0;
        ForEachBit(initialRemoved, i => startHash ^= zobrist[i]);

        bool Dfs(Mask192 removed, ulong hash, int depth, MovePlanner.SuitGroup curSuit, int curStreak, int chainScore, int conservativeScore)
        {
            if (stopSearch || statesExplored >= phaseLimit || statesExplored >= maxStates
                || statesExplored >= winSearchStateCap || sw.ElapsedMilliseconds >= maxMs
                || sw.ElapsedMilliseconds >= winSearchMsCap)
                return false;
            if (isScoreAttack && bestWinDepth < int.MaxValue && depth >= bestWinDepth)
                return true;
            if ((statesExplored & 255) == 0 && token.IsCancellationRequested) { stopSearch = true; return false; }
            if (isScoreAttack)
            {
                ulong stateKey = hash ^ suitZobrist[(int)curSuit];
                if (bestScoreAtState!.TryGetValue(stateKey, out int prevScore) && prevScore >= chainScore) return true;
                bestScoreAtState[stateKey] = chainScore;
            }
            else
            {
                if (deadStates!.Contains(hash)) return true;
                if (!visited!.Add(hash)) return false;
            }
            statesExplored++;

            int clearedTotal = depth * 2;
            int clearedMustClear = mustClearMask.IsEmpty ? 0 : mustClearMask.And(removed).PopCount();
            bool fullClear = mode switch
            {
                GameMode.MatchAttack when matchAttackRemainingPairs is > 0 => depth >= matchAttackRemainingPairs.Value,
                _ => clearedTotal >= aliveTotal
            };
            bool unlockedAll = mustClearTargetCount > 0 && clearedMustClear >= mustClearTargetCount;

            bool reachedScoreTarget = isScoreAttack && chainScore >= scoreExitThreshold
                && (!scoreAttackTargetScore.HasValue || conservativeScore >= scoreAttackTargetScore.Value);

            if (depth > 0)
            {
                bool better;
                int scoreEval = 0;
                if (isScoreAttack)
                {
                    scoreEval = chainScore + clearedTotal * 40 + (unlockedAll ? 1200 : clearedMustClear * 120);
                    if (reachedScoreTarget)
                    {
                        bool betterWin = !bestUnlockedAll || depth < bestWinDepth
                            || (depth == bestWinDepth && chainScore > bestChainScore);
                        if (betterWin)
                        {
                            bestUnlockedAll = true;
                            bestWinDepth = depth;
                            bestClearedTotal = clearedTotal;
                            bestScoreEval = scoreEval;
                            bestChainScore = chainScore;
                            bestSteps = currentPath.ToArray();
                        }
                        if (winSearchStateCap == maxStates)
                        {
                            winSearchStateCap = Math.Min(maxStates, statesExplored + 2_500);
                            winSearchMsCap = Math.Min(maxMs, sw.ElapsedMilliseconds + 25);
                        }
                        return true;
                    }
                    better = !bestUnlockedAll && (scoreEval > bestScoreEval
                        || (scoreEval == bestScoreEval && chainScore > bestChainScore)
                        || (scoreEval == bestScoreEval && chainScore == bestChainScore && clearedTotal > bestClearedTotal));
                }
                else
                {
                    better = IsBetter(fullClear, unlockedAll, clearedMustClear, clearedTotal,
                        bestFullClear, bestUnlockedAll, bestClearedMustClear, bestClearedTotal);
                }
                if (better)
                {
                    bestFullClear = fullClear;
                    bestUnlockedAll = unlockedAll;
                    bestClearedMustClear = clearedMustClear;
                    bestClearedTotal = clearedTotal;
                    bestScoreEval = scoreEval;
                    bestChainScore = chainScore;
                    bestSteps = currentPath.ToArray();
                }
            }

            if (fullClear)
            {
                if (!isScoreAttack)
                    stopSearch = true;
                return true;
            }
            if (mode is GameMode.GoldenTiles or GameMode.LightningTiles && unlockedAll)
            {
                stopSearch = true;
                return true;
            }
            if (!isScoreAttack && !canFullClear && unlockedAll && clearedTotal >= maxClearableTotal)
            {
                stopSearch = true;
                return true;
            }
            if (depth >= maxDepth) return true;

            // Exact unsolvability pruning.
            if (HasFatalDeadlock(removed, depth))
            {
                deadStates?.Add(hash);
                return true;
            }

            // Generate all legal free moves at this state (with forced-move reduction when non-ScoreAttack).
            var moves = movePool[depth] ??= new List<(int A, int B, int Score)>(32);
            GenerateAllLegalMoves(removed, depth, curSuit, moves);
            if (moves.Count == 0)
            {
                deadStates?.Add(hash);
                return true;
            }

            bool allSubtreesExhausted = true;
            for (int mi = 0; mi < moves.Count; mi++)
            {
                var (a, b, _) = moves[mi];
                currentPath.Add((a, b));
                bool childExhausted;
                if (isScoreAttack)
                {
                    MovePlanner.SuitGroup moveSuit = tileSuit[a] != MovePlanner.SuitGroup.Unknown ? tileSuit[a] : tileSuit[b];
                    int nextStreak = moveSuit != MovePlanner.SuitGroup.Unknown
                        ? (moveSuit == curSuit ? curStreak + 1 : 1)
                        : 0;
                    int stepPts = moveSuit == MovePlanner.SuitGroup.Unknown
                        ? 80
                        : 100 + Math.Min(nextStreak - 1, 7) * 150;
                    int conservativePts = moveSuit == MovePlanner.SuitGroup.Unknown
                        ? 80
                        : 100 + Math.Min(nextStreak - 1, 4) * 50;
                    MovePlanner.SuitGroup nextSuit = moveSuit != MovePlanner.SuitGroup.Unknown ? moveSuit : curSuit;
                    childExhausted = Dfs(removed.With(a).With(b), hash ^ zobrist[a] ^ zobrist[b], depth + 1, nextSuit, nextStreak, chainScore + stepPts, conservativeScore + conservativePts);
                }
                else
                {
                    childExhausted = Dfs(removed.With(a).With(b), hash ^ zobrist[a] ^ zobrist[b], depth + 1, curSuit, curStreak, chainScore, conservativeScore);
                }
                currentPath.RemoveAt(currentPath.Count - 1);
                if (!childExhausted) allSubtreesExhausted = false;
                if (stopSearch || statesExplored >= phaseLimit || statesExplored >= maxStates
                    || statesExplored >= winSearchStateCap || sw.ElapsedMilliseconds >= maxMs
                    || sw.ElapsedMilliseconds >= winSearchMsCap)
                    return false;
            }

            if (!isScoreAttack && allSubtreesExhausted)
                deadStates!.Add(hash);
            return allSubtreesExhausted;
        }

        if (isScoreAttack)
        {
            Dfs(initialRemoved, startHash, 0, initialScoreSuit, initialScoreStreak, 0, 0);
        }
        else
        {
            // Phase 1: fast deterministic DFS with a small budget so easy boards solve in <1ms.
            phaseLimit = Math.Min(maxStates, 4_000);
            bool phase1Done = Dfs(initialRemoved, startHash, 0, initialScoreSuit, initialScoreStreak, 0, 0);

            // Phase 2: restarted randomized DFS to escape early bad subtrees.
            if (!stopSearch && !phase1Done && !deadStates!.Contains(startHash))
            {
                double budget = 3_000;
                int restartIndex = 0;
                while (!stopSearch && statesExplored < maxStates && sw.ElapsedMilliseconds < maxMs && !deadStates.Contains(startHash))
                {
                    visited!.Clear();
                    currentPath.Clear();
                    int slice = (int)Math.Min(20_000, Math.Ceiling(budget));
                    phaseLimit = Math.Min(maxStates, statesExplored + slice);
                    restartRng = new Random(unchecked(0x5A17 + restartIndex * 7919));
                    focusRelevant = mode is GameMode.GoldenTiles or GameMode.LightningTiles && (restartIndex & 1) == 0;
                    jitterSpan = restartIndex < 4 ? 350 : 900 + (restartIndex % 4) * 400;
                    Dfs(initialRemoved, startHash, 0, initialScoreSuit, initialScoreStreak, 0, 0);
                    budget = Math.Min(20_000, budget * 1.35);
                    restartIndex++;
                }
            }
        }

        if (bestSteps.Length == 0) return null;
        return new OfflinePlan(bestSteps, bestFullClear, bestUnlockedAll,
            Math.Max(0, bestClearedMustClear), mustClearTargetCount, statesExplored, sw.ElapsedMilliseconds);

        static bool IsBetter(bool full, bool unlocked, int mustCleared, int totalCleared,
            bool bestFull, bool bestUnlocked, int bestMust, int bestTotal)
        {
            if (full != bestFull) return full;
            if (unlocked != bestUnlocked) return unlocked;
            if (mustCleared != bestMust) return mustCleared > bestMust;
            return totalCleared > bestTotal;
        }

        bool IsTrappedByCover(int i, Mask192 alive)
        {
            Mask192 mates = matchMask[i].And(alive);
            if (mates.IsEmpty) return true;
            if (mates.AndNot(transCover[i]).AndNot(transCoversWhom[i]).IsEmpty)
                return true;
            if (mates.PopCount() == 1)
            {
                int partner = mates.FirstSetBit();
                Mask192 pAndBelow = Mask192.Bit(partner).Or(transCoversWhom[partner]);
                Mask192 leftAlive = leftMask[i].And(alive);
                Mask192 rightAlive = rightMask[i].And(alive);
                if (!leftAlive.IsEmpty && !rightAlive.IsEmpty
                    && leftAlive.IsSubsetOf(pAndBelow) && rightAlive.IsSubsetOf(pAndBelow))
                    return true;
            }
            return false;
        }

        bool HasFatalDeadlock(Mask192 removed, int depth)
        {
            Mask192 alive = allMask.AndNot(removed);
            if (mode == GameMode.LightningTiles && !mustClearMask.IsEmpty)
            {
                bool deadLt = false;
                Mask192 aliveLt = mustClearMask.And(alive);
                ForEachBitBreakable(aliveLt, t =>
                {
                    Mask192 aliveCov = transCover[t].And(alive);
                    int minCoverMoves = (aliveCov.PopCount() + 1) / 2;
                    if (lightningDeadline[t] > 0 && depth + minCoverMoves >= lightningDeadline[t])
                    {
                        deadLt = true;
                        return false;
                    }
                    if (IsTrappedByCover(t, alive))
                    {
                        deadLt = true;
                        return false;
                    }
                    bool blockerDead = false;
                    ForEachBitBreakable(aliveCov, b =>
                    {
                        if (IsTrappedByCover(b, alive))
                        {
                            blockerDead = true;
                            return false;
                        }
                        return true;
                    });
                    if (blockerDead)
                    {
                        deadLt = true;
                        return false;
                    }
                    return true;
                });
                if (deadLt) return true;
            }
            if (canFullClear && mode is GameMode.DailyClassic or GameMode.Classic)
            {
                bool dead = false;
                ForEachBitBreakable(alive, i =>
                {
                    if (IsTrappedByCover(i, alive))
                    {
                        dead = true;
                        return false;
                    }
                    return true;
                });
                if (dead) return true;
            }

            if (mode == GameMode.GoldenTiles && !mustClearMask.IsEmpty)
            {
                int alreadyClearedGold = mustClearMask.And(removed).PopCount();
                int neededGold = mustClearTargetCount - alreadyClearedGold;
                if (neededGold > 0)
                {
                    Mask192 aliveGold = mustClearMask.And(alive);
                    int pairableGold = 0;
                    ForEachBit(aliveGold, g =>
                    {
                        if (IsTrappedByCover(g, alive)) return;
                        Mask192 aliveCov = transCover[g].And(alive);
                        bool blockerDead = false;
                        ForEachBitBreakable(aliveCov, b =>
                        {
                            if (IsTrappedByCover(b, alive))
                            {
                                blockerDead = true;
                                return false;
                            }
                            return true;
                        });
                        if (!blockerDead) pairableGold++;
                    });
                    if (pairableGold < neededGold) return true;
                }
            }
            else if (mode != GameMode.LightningTiles && !mustClearMask.IsEmpty)
            {
                Mask192 aliveMust = mustClearMask.And(alive);
                bool dead = false;
                ForEachBitBreakable(aliveMust, t =>
                {
                    if (!groupCanClearAllMustClear[groupId[t]]) return true;
                    if (IsTrappedByCover(t, alive))
                    {
                        dead = true;
                        return false;
                    }
                    return true;
                });
                if (dead) return true;
            }

            return false;
        }

        Mask192 ComputeFreeMask(Mask192 removed)
        {
            Mask192 alive = allMask.AndNot(removed);
            ulong f0 = 0, f1 = 0, f2 = 0;

            ulong w0 = alive.W0;
            while (w0 != 0)
            {
                int i = BitOperations.TrailingZeroCount(w0);
                w0 &= w0 - 1;
                if (coverMask[i].IsSubsetOf(removed) && (leftMask[i].IsSubsetOf(removed) || rightMask[i].IsSubsetOf(removed)))
                    f0 |= 1UL << i;
            }
            ulong w1 = alive.W1;
            while (w1 != 0)
            {
                int bit = BitOperations.TrailingZeroCount(w1);
                w1 &= w1 - 1;
                int i = 64 + bit;
                if (coverMask[i].IsSubsetOf(removed) && (leftMask[i].IsSubsetOf(removed) || rightMask[i].IsSubsetOf(removed)))
                    f1 |= 1UL << bit;
            }
            ulong w2 = alive.W2;
            while (w2 != 0)
            {
                int bit = BitOperations.TrailingZeroCount(w2);
                w2 &= w2 - 1;
                int i = 128 + bit;
                if (coverMask[i].IsSubsetOf(removed) && (leftMask[i].IsSubsetOf(removed) || rightMask[i].IsSubsetOf(removed)))
                    f2 |= 1UL << bit;
            }
            return new Mask192(f0, f1, f2);
        }

        List<(int A, int B, int Score)> GenerateAllLegalMoves(Mask192 removed, int depth, MovePlanner.SuitGroup curSuit, List<(int A, int B, int Score)> moves)
        {
            moves.Clear();
            Mask192 alive = allMask.AndNot(removed);
            Mask192 free = ComputeFreeMask(removed);
            Mask192 aliveMust = mustClearMask.And(alive);
            if (isScoreAttack) Array.Clear(freeSuitPairs);

            if (depth == 0 && allowedRootPairs is not null)
            {
                if (isScoreAttack)
                {
                    foreach (var (a, b) in allowedRootPairs)
                    {
                        if ((uint)a >= (uint)n || (uint)b >= (uint)n || a == b) continue;
                        if (removed.IsSet(a) || removed.IsSet(b)) continue;
                        if (blockedRootPairs is not null && blockedRootPairs.Contains((a, b))) continue;
                        MovePlanner.SuitGroup s = tileSuit[a] != MovePlanner.SuitGroup.Unknown ? tileSuit[a] : tileSuit[b];
                        if (s != MovePlanner.SuitGroup.Unknown) freeSuitPairs[(int)s]++;
                    }
                }
                foreach (var (a, b) in allowedRootPairs)
                {
                    if ((uint)a >= (uint)n || (uint)b >= (uint)n || a == b) continue;
                    if (removed.IsSet(a) || removed.IsSet(b)) continue;
                    if (blockedRootPairs is not null && blockedRootPairs.Contains((a, b))) continue;
                    int score = ScoreMove(a, b, removed, alive, aliveMust, curSuit, freeSuitPairs, depth);
                    moves.Add((a, b, score));
                }
                moves.Sort(static (x, y) => y.Score.CompareTo(x.Score));
                return moves;
            }

            if (isScoreAttack)
            {
                ForEachBit(free, i =>
                {
                    Mask192 freeMates = free.And(matchMask[i]);
                    if (freeMates.IsEmpty) return;
                    ForEachBit(freeMates, j =>
                    {
                        if (j <= i) return;
                        if (depth == 0 && blockedRootPairs is not null && blockedRootPairs.Contains((i, j)))
                            return;
                        MovePlanner.SuitGroup s = tileSuit[i] != MovePlanner.SuitGroup.Unknown ? tileSuit[i] : tileSuit[j];
                        if (s != MovePlanner.SuitGroup.Unknown) freeSuitPairs[(int)s]++;
                    });
                });
            }

            // Dominant forced-move reduction (non-ScoreAttack, depth > 0 so root constraints hold).
            if (depth > 0 && !isScoreAttack && TryFindForcedMove(free, alive, aliveMust) is { } forced)
            {
                moves.Add((forced.A, forced.B, 100_000));
                return moves;
            }

            Mask192 relevantMask = Mask192.Empty;
            if (focusRelevant && !aliveMust.IsEmpty)
            {
                Mask192 core = aliveMust;
                ForEachBit(aliveMust, t =>
                {
                    core = core.Or(transCover[t]).Or(leftMask[t]).Or(rightMask[t]);
                });
                Mask192 twoHop = core;
                ForEachBit(core.And(alive), t =>
                {
                    if (leftMask[t].And(alive).PopCount() > 0 && rightMask[t].And(alive).PopCount() > 0)
                    {
                        twoHop = twoHop.Or(leftMask[t]).Or(rightMask[t]);
                    }
                });
                twoHop = twoHop.And(alive);
                relevantMask = twoHop;
                ForEachBit(twoHop, t => relevantMask = relevantMask.Or(matchMask[t].And(alive)));
            }

            ForEachBit(free, i =>
            {
                Mask192 freeMates = free.And(matchMask[i]);
                if (freeMates.IsEmpty) return;
                ForEachBit(freeMates, j =>
                {
                    if (j <= i) return;
                    if (depth == 0 && blockedRootPairs is not null && blockedRootPairs.Contains((i, j)))
                        return;
                    int score = ScoreMove(i, j, removed, alive, aliveMust, curSuit, freeSuitPairs, depth);
                    if (focusRelevant && !relevantMask.IsEmpty && (relevantMask.IsSet(i) || relevantMask.IsSet(j)))
                        score += 3000;
                    if (restartRng is not null && jitterSpan > 0)
                        score += restartRng.Next(0, jitterSpan);
                    moves.Add((i, j, score));
                });
            });

            moves.Sort(static (x, y) => y.Score.CompareTo(x.Score));
            return moves;
        }

        (int A, int B)? TryFindForcedMove(Mask192 free, Mask192 alive, Mask192 aliveMust)
        {
            // 1. Immediately pair any free Gold pair in GoldenTiles.
            if (mode == GameMode.GoldenTiles && !aliveMust.IsEmpty)
            {
                Mask192 freeGold = free.And(aliveMust);
                if (freeGold.PopCount() >= 2)
                {
                    int first = freeGold.FirstSetBit();
                    Mask192 rest = freeGold.Without(first).And(matchMask[first]);
                    if (!rest.IsEmpty) return (first, rest.FirstSetBit());
                }
            }

            // 2. Immediately pair any free matching Lightning pair (most urgent deadline first).
            if (mode == GameMode.LightningTiles && !aliveMust.IsEmpty)
            {
                Mask192 freeLt = free.And(aliveMust);
                int bestA = -1, bestB = -1, bestDl = int.MaxValue;
                ForEachBit(freeLt, i =>
                {
                    Mask192 mates = freeLt.And(matchMask[i]);
                    ForEachBit(mates, j =>
                    {
                        if (j <= i) return;
                        int dl = lightningDeadline[i] > 0 ? lightningDeadline[i] : (lightningDeadline[j] > 0 ? lightningDeadline[j] : int.MaxValue - 1);
                        if (dl < bestDl) { bestDl = dl; bestA = i; bestB = j; }
                    });
                });
                if (bestA >= 0) return (bestA, bestB);
            }

            // 3. Free last-2-of-2 pair or free all-4-of-4 quad (safe dominant reduction).
            if (mode is GameMode.DailyClassic or GameMode.Classic or GameMode.GoldenTiles or GameMode.MatchAttack)
            {
                (int A, int B)? forced = null;
                ForEachBitBreakable(free, i =>
                {
                    if (mode == GameMode.GoldenTiles && mustClearMask.IsSet(i)) return true;
                    Mask192 mates = matchMask[i].And(alive);
                    int mateCount = mates.PopCount();
                    if (mateCount == 1)
                    {
                        int partner = mates.FirstSetBit();
                        if (free.IsSet(partner))
                        {
                            forced = i < partner ? (i, partner) : (partner, i);
                            return false;
                        }
                    }
                    else if (mateCount == 3 && mates.IsSubsetOf(free))
                    {
                        // Avoid forcing non-gold tiles if all 4 are free unless it helps or doesn't hurt.
                        int partner = mates.FirstSetBit();
                        forced = i < partner ? (i, partner) : (partner, i);
                        return false;
                    }
                    return true;
                });
                return forced;
            }
            return null;
        }

        int ScoreMove(int a, int b, Mask192 removed, Mask192 alive, Mask192 aliveMust,
            MovePlanner.SuitGroup curSuit, int[] freeSuitPairs, int depth)
        {
            int score = 0;
            bool aMust = mustClearMask.IsSet(a), bMust = mustClearMask.IsSet(b);
            if (aMust || bMust)
            {
                score += 2000;
                if (mode == GameMode.LightningTiles)
                {
                    int dl = lightningDeadline[a] > 0 ? lightningDeadline[a] : lightningDeadline[b];
                    if (dl > 0)
                        score += Math.Clamp(4000 / Math.Max(1, dl - depth), 100, 4000);
                }
            }
            score += BlockerHopBonus(blockerHop[a]) + BlockerHopBonus(blockerHop[b]);

            MovePlanner.SuitGroup moveSuit = MovePlanner.SuitGroup.Unknown;
            if (isScoreAttack)
            {
                moveSuit = tileSuit[a] != MovePlanner.SuitGroup.Unknown ? tileSuit[a] : tileSuit[b];
                if (moveSuit != MovePlanner.SuitGroup.Unknown)
                {
                    if (moveSuit == curSuit) score += 1400;
                    else score += Math.Min(6, freeSuitPairs[(int)moveSuit]) * 200;
                }
            }

            Mask192 matesA = matchMask[a].And(alive);
            if (matesA.PopCount() == 1) score += 300;
            else if (!aMust && !bMust && !aliveMust.IsEmpty && !matesA.And(aliveMust).IsEmpty)
                score -= 600;

            int covCount = coversWhom[a].And(alive).PopCount() + coversWhom[b].And(alive).PopCount();
            int sideCount = sideWhom[a].And(alive).PopCount() + sideWhom[b].And(alive).PopCount();
            score += covCount * 40 + sideCount * 15;

            // Bonus if removing (a, b) immediately frees a previously blocked tile.
            Mask192 nextRemoved = removed.With(a).With(b);
            Mask192 touched = coversWhom[a].Or(coversWhom[b]).Or(sideWhom[a]).Or(sideWhom[b]).And(alive);
            ForEachBit(touched, t =>
            {
                if (t == a || t == b) return;
                bool wasFree = coverMask[t].IsSubsetOf(removed) && (leftMask[t].IsSubsetOf(removed) || rightMask[t].IsSubsetOf(removed));
                if (wasFree) return;
                bool nowFree = coverMask[t].IsSubsetOf(nextRemoved) && (leftMask[t].IsSubsetOf(nextRemoved) || rightMask[t].IsSubsetOf(nextRemoved));
                if (nowFree)
                {
                    score += mustClearMask.IsSet(t) ? 500 : 120;
                    if (isScoreAttack && moveSuit != MovePlanner.SuitGroup.Unknown && tileSuit[t] == moveSuit)
                        score += 140;
                }
            });

            return score;
        }

        static int BlockerHopBonus(byte hop) => hop switch
        {
            1 => 950,
            2 => 700,
            3 => 500,
            4 => 320,
            5 => 200,
            6 => 120,
            _ => 0
        };
    }

    private static bool TilesCompatible(KnownTile a, KnownTile b, GameMode mode)
    {
        if (a.Kind != b.Kind) return false;
        if (a.Kind == FaceKind.Gold) return mode == GameMode.GoldenTiles;
        if (a.Kind is FaceKind.Amber or FaceKind.Green) return true;
        if (a.Kind == FaceKind.Lightning)
        {
            if (a.LightningGroup.HasValue && b.LightningGroup.HasValue)
                return a.LightningGroup == b.LightningGroup;
            return a.LightningHue.HasValue && b.LightningHue.HasValue
                && LightningReader.HueDistance(a.LightningHue.Value, b.LightningHue.Value) <= 20;
        }
        if (!string.IsNullOrEmpty(a.Name) && !string.IsNullOrEmpty(b.Name)
            && a.NameScore >= .55f && b.NameScore >= .55f)
            return a.Name.Equals(b.Name, StringComparison.Ordinal);
        if (a.Rank.HasValue && b.Rank.HasValue && a.Rank != b.Rank) return false;
        if ((a.Rank.HasValue || b.Rank.HasValue) && a.RankHue is { } hueA && b.RankHue is { } hueB
            && LightningReader.HueDistance(hueA, hueB) > 38) return false;
        if (a.Pattern.Length >= 22 * 28 * 3 && b.Pattern.Length >= 22 * 28 * 3)
            return BoardReader.CompareWithin(a.Pattern, b.Pattern, .175) <= .175;
        return false;
    }

    private static void BreakCoverCycles(Mask192[] coverMask, int n)
    {
        var state = new byte[n]; // 0 = unvisited, 1 = visiting, 2 = done
        void Visit(int u)
        {
            state[u] = 1;
            Mask192 cov = coverMask[u];
            ForEachBit(cov, v =>
            {
                if (state[v] == 1)
                {
                    coverMask[u] = coverMask[u].Without(v);
                }
                else if (state[v] == 0)
                {
                    Visit(v);
                }
            });
            state[u] = 2;
        }
        for (int i = 0; i < n; i++)
            if (state[i] == 0) Visit(i);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ForEachBit(Mask192 mask, Action<int> action)
    {
        ulong w0 = mask.W0;
        while (w0 != 0)
        {
            int i = BitOperations.TrailingZeroCount(w0);
            w0 &= w0 - 1;
            action(i);
        }
        ulong w1 = mask.W1;
        while (w1 != 0)
        {
            int i = 64 + BitOperations.TrailingZeroCount(w1);
            w1 &= w1 - 1;
            action(i);
        }
        ulong w2 = mask.W2;
        while (w2 != 0)
        {
            int i = 128 + BitOperations.TrailingZeroCount(w2);
            w2 &= w2 - 1;
            action(i);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ForEachBitBreakable(Mask192 mask, Func<int, bool> action)
    {
        ulong w0 = mask.W0;
        while (w0 != 0)
        {
            int i = BitOperations.TrailingZeroCount(w0);
            w0 &= w0 - 1;
            if (!action(i)) return;
        }
        ulong w1 = mask.W1;
        while (w1 != 0)
        {
            int i = 64 + BitOperations.TrailingZeroCount(w1);
            w1 &= w1 - 1;
            if (!action(i)) return;
        }
        ulong w2 = mask.W2;
        while (w2 != 0)
        {
            int i = 128 + BitOperations.TrailingZeroCount(w2);
            w2 &= w2 - 1;
            if (!action(i)) return;
        }
    }
}
