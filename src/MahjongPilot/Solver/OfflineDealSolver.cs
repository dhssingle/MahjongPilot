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
        int maxMs = 600)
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
        Mask192 allMask = Mask192.Empty;

        for (int i = 0; i < n; i++)
        {
            allMask = allMask.With(i);
            zobrist[i] = GamePlayer.Mix64((ulong)(i + 1) * 0x9E3779B97F4A7C15UL);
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
            mustClearTargetCount = mustClearMask.PopCount();
            for (int g = 0; g < groupCount; g++) groupCanClearAllMustClear[g] = true;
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

        // Precompute transitive blockers of mustClearMask for move ordering.
        Mask192 mustClearBlockers = Mask192.Empty;
        if (!mustClearMask.IsEmpty)
        {
            Mask192 frontier = mustClearMask;
            for (int hop = 0; hop < 4 && !frontier.IsEmpty; hop++)
            {
                Mask192 next = Mask192.Empty;
                ForEachBit(frontier, t =>
                {
                    next = next.Or(coverMask[t]).Or(leftMask[t]).Or(rightMask[t]);
                });
                next = next.AndNot(mustClearBlockers).AndNot(mustClearMask);
                mustClearBlockers = mustClearBlockers.Or(next);
                frontier = next;
            }
        }

        var sw = Stopwatch.StartNew();
        var visited = new HashSet<ulong>();
        var currentPath = new List<(int FirstId, int SecondId)>(aliveTotal / 2 + 1);
        (int FirstId, int SecondId)[] bestSteps = [];
        bool bestFullClear = false;
        bool bestUnlockedAll = false;
        int bestClearedMustClear = -1;
        int bestClearedTotal = -1;
        int statesExplored = 0;
        bool stopSearch = false;

        int maxDepth = Math.Min(96, aliveTotal / 2);
        int maxClearableTotal = aliveTotal - oddGroups;

        ulong startHash = 0;
        ForEachBit(initialRemoved, i => startHash ^= zobrist[i]);

        void Dfs(Mask192 removed, ulong hash, int depth)
        {
            if (stopSearch || statesExplored >= maxStates || sw.ElapsedMilliseconds >= maxMs) return;
            if ((statesExplored & 255) == 0 && token.IsCancellationRequested) { stopSearch = true; return; }
            if (!visited.Add(hash)) return;
            statesExplored++;

            int clearedTotal = depth * 2;
            int clearedMustClear = mustClearMask.IsEmpty ? 0 : mustClearMask.And(removed).PopCount();
            bool fullClear = mode switch
            {
                GameMode.MatchAttack when matchAttackRemainingPairs is > 0 => depth >= matchAttackRemainingPairs.Value,
                _ => clearedTotal >= aliveTotal
            };
            bool unlockedAll = mustClearTargetCount > 0 && clearedMustClear >= mustClearTargetCount;

            if (depth > 0 && IsBetter(fullClear, unlockedAll, clearedMustClear, clearedTotal,
                bestFullClear, bestUnlockedAll, bestClearedMustClear, bestClearedTotal))
            {
                bestFullClear = fullClear;
                bestUnlockedAll = unlockedAll;
                bestClearedMustClear = clearedMustClear;
                bestClearedTotal = clearedTotal;
                bestSteps = currentPath.ToArray();
            }

            if (fullClear)
            {
                stopSearch = true;
                return;
            }
            if (mode is GameMode.GoldenTiles or GameMode.LightningTiles && unlockedAll)
            {
                stopSearch = true;
                return;
            }
            if (!canFullClear && unlockedAll && clearedTotal >= maxClearableTotal)
            {
                stopSearch = true;
                return;
            }
            if (depth >= maxDepth) return;

            // Exact unsolvability pruning.
            if (HasFatalDeadlock(removed)) return;

            // Generate all legal free moves at this state.
            var moves = GenerateAllLegalMoves(removed, depth);
            if (moves.Count == 0) return;

            for (int mi = 0; mi < moves.Count; mi++)
            {
                var (a, b, _) = moves[mi];
                currentPath.Add((a, b));
                Dfs(removed.With(a).With(b), hash ^ zobrist[a] ^ zobrist[b], depth + 1);
                currentPath.RemoveAt(currentPath.Count - 1);
                if (stopSearch || statesExplored >= maxStates || sw.ElapsedMilliseconds >= maxMs) return;
            }
        }

        Dfs(initialRemoved, startHash, 0);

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

        bool HasFatalDeadlock(Mask192 removed)
        {
            Mask192 alive = allMask.AndNot(removed);
            if (canFullClear && mode is GameMode.DailyClassic or GameMode.Classic)
            {
                bool dead = false;
                ForEachBitBreakable(alive, i =>
                {
                    Mask192 mates = matchMask[i].And(alive);
                    int mateCount = mates.PopCount();
                    if (mateCount == 0) { dead = true; return false; }
                    if (mateCount == 1)
                    {
                        int partner = mates.FirstSetBit();
                        if (coverMask[i].IsSet(partner) || coverMask[partner].IsSet(i))
                        {
                            dead = true;
                            return false;
                        }
                    }
                    return true;
                });
                if (dead) return true;
            }

            if (!mustClearMask.IsEmpty)
            {
                Mask192 aliveMust = mustClearMask.And(alive);
                bool dead = false;
                ForEachBitBreakable(aliveMust, t =>
                {
                    if (!groupCanClearAllMustClear[groupId[t]]) return true;
                    Mask192 mates = matchMask[t].And(alive);
                    int mateCount = mates.PopCount();
                    if (mateCount == 0) { dead = true; return false; }
                    if (mateCount == 1)
                    {
                        int partner = mates.FirstSetBit();
                        if (coverMask[t].IsSet(partner) || coverMask[partner].IsSet(t))
                        {
                            dead = true;
                            return false;
                        }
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

        List<(int A, int B, int Score)> GenerateAllLegalMoves(Mask192 removed, int depth)
        {
            var moves = new List<(int A, int B, int Score)>();
            Mask192 alive = allMask.AndNot(removed);
            Mask192 free = ComputeFreeMask(removed);
            Mask192 aliveMust = mustClearMask.And(alive);

            if (depth == 0 && allowedRootPairs is not null)
            {
                foreach (var (a, b) in allowedRootPairs)
                {
                    if ((uint)a >= (uint)n || (uint)b >= (uint)n || a == b) continue;
                    if (removed.IsSet(a) || removed.IsSet(b)) continue;
                    if (blockedRootPairs is not null && blockedRootPairs.Contains((a, b))) continue;
                    int score = ScoreMove(a, b, removed, alive, aliveMust);
                    moves.Add((a, b, score));
                }
                moves.Sort(static (x, y) => y.Score.CompareTo(x.Score));
                return moves;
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
                    int score = ScoreMove(i, j, removed, alive, aliveMust);
                    moves.Add((i, j, score));
                });
            });

            moves.Sort(static (x, y) => y.Score.CompareTo(x.Score));
            return moves;
        }

        int ScoreMove(int a, int b, Mask192 removed, Mask192 alive, Mask192 aliveMust)
        {
            int score = 0;
            bool aMust = mustClearMask.IsSet(a), bMust = mustClearMask.IsSet(b);
            if (aMust || bMust) score += 2000;
            if (mustClearBlockers.IsSet(a)) score += 800;
            if (mustClearBlockers.IsSet(b)) score += 800;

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
                if (nowFree) score += mustClearMask.IsSet(t) ? 500 : 120;
            });

            return score;
        }
    }

    private static bool TilesCompatible(KnownTile a, KnownTile b, GameMode mode)
    {
        if (a.Kind != b.Kind) return false;
        if (a.Kind == FaceKind.Gold) return mode == GameMode.GoldenTiles;
        if (a.Kind is FaceKind.Amber or FaceKind.Green) return true;
        if (a.Kind == FaceKind.Lightning)
            return a.LightningHue.HasValue && b.LightningHue.HasValue
                && LightningReader.HueDistance(a.LightningHue.Value, b.LightningHue.Value) <= 20;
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
