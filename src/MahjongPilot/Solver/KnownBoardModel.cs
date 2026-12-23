using System.Drawing;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed class KnownTile
{
    public int Id { get; set; }
    public double NormX { get; set; }
    public double NormY { get; set; }
    public FaceKind Kind { get; set; }
    public string? Name { get; set; }
    public float NameScore { get; set; }
    public int? Rank { get; set; }
    public int? RankHue { get; set; }
    public int? LightningHue { get; set; }
    public int? LightningGroup { get; set; }
    public int? LightningMovesLeft { get; set; }
    public int? GridX { get; set; }
    public int? GridY { get; set; }
    public int? GridZ { get; set; }
    public int? LayoutSlotId { get; set; }
    public List<int> CoveredBy { get; set; } = [];
    public List<int> LeftNeighbors { get; set; } = [];
    public List<int> RightNeighbors { get; set; } = [];
    public bool SeenInitially { get; set; }
    public bool WasDeadEndTile { get; set; }
    public bool ConfirmedPlayable { get; set; }
    public float[] Pattern { get; set; } = [];
}

internal sealed class KnownBoardModel
{
    internal sealed record Snapshot(KnownTile[] Tiles, int[][] ConfirmedPairs, int DeadEndCount,
        double ReferenceTileWidthRatio = 0, bool HasExactTopology = false,
        bool IsFullDealSeeded = false, string? LayoutKey = null);

    public List<KnownTile> Tiles { get; } = [];
    public List<int[]> ConfirmedPairs { get; } = [];
    public int DeadEndCount { get; set; }
    public double ReferenceTileWidthRatio { get; set; }
    public bool HasExactTopology { get; set; }
    public bool IsFullDealSeeded { get; set; }
    public string? LayoutKey { get; set; }
    public bool HasTiles => Tiles.Count > 0;

    public void Reset()
    {
        Tiles.Clear();
        ConfirmedPairs.Clear();
        DeadEndCount = 0;
        ReferenceTileWidthRatio = 0;
        HasExactTopology = false;
        IsFullDealSeeded = false;
        LayoutKey = null;
    }

    public void SeedFromLayout(PuzzleLayout layout, BoardProjection projection, Rectangle boardArea)
    {
        Reset();
        HasExactTopology = true;
        IsFullDealSeeded = false;
        LayoutKey = layout.Key;
        if (boardArea.Width > 0 && projection.TileWidth > 0)
            ReferenceTileWidthRatio = projection.TileWidth / (double)boardArea.Width;
        for (int i = 0; i < layout.Slots.Length; i++)
        {
            TileSlot s = layout.Slots[i];
            Point center = projection.ProjectCenter(s.X, s.Y, s.Z);
            var (nx, ny) = projection.TileWidth > 0
                ? DeadEndMemory.Normalize(center, boardArea, projection.TileWidth)
                : (s.X * 0.5, s.Y * 0.5);
            Tiles.Add(new KnownTile
            {
                Id = i,
                NormX = nx,
                NormY = ny,
                Kind = FaceKind.Dark,
                GridX = s.X,
                GridY = s.Y,
                GridZ = s.Z,
                LayoutSlotId = i,
                CoveredBy = [.. layout.CoveredBy[i]],
                LeftNeighbors = [.. layout.LeftNeighbors[i]],
                RightNeighbors = [.. layout.RightNeighbors[i]],
                SeenInitially = layout.InitiallyExposed[i],
                ConfirmedPlayable = layout.InitiallyFree[i]
            });
        }
    }

    public void SeedFromDailyDeal(DailyChallengeDeal deal, BoardProjection? projection, Rectangle boardArea)
    {
        Reset();
        PuzzleLayout layout = deal.ToPuzzleLayout();
        HasExactTopology = true;
        IsFullDealSeeded = true;
        LayoutKey = layout.Key;
        if (projection is { TileWidth: > 0 } p && boardArea.Width > 0)
            ReferenceTileWidthRatio = p.TileWidth / (double)boardArea.Width;
        for (int i = 0; i < deal.Tiles.Length; i++)
        {
            DealTile dt = deal.Tiles[i];
            double nx, ny;
            if (projection is { TileWidth: > 0 } proj)
            {
                Point center = proj.ProjectCenter(dt.X, dt.Y, dt.Z);
                (nx, ny) = DeadEndMemory.Normalize(center, boardArea, proj.TileWidth);
            }
            else
            {
                nx = dt.X * 0.5;
                ny = dt.Y * 0.5;
            }
            Tiles.Add(new KnownTile
            {
                Id = i,
                NormX = nx,
                NormY = ny,
                Kind = dt.Kind,
                Name = dt.Name,
                NameScore = dt.Name is not null ? 1.0f : 0f,
                LightningGroup = dt.LightningGroup,
                LightningMovesLeft = dt.LightningMovesLeft,
                GridX = dt.X,
                GridY = dt.Y,
                GridZ = dt.Z,
                LayoutSlotId = i,
                CoveredBy = [.. layout.CoveredBy[i]],
                LeftNeighbors = [.. layout.LeftNeighbors[i]],
                RightNeighbors = [.. layout.RightNeighbors[i]],
                SeenInitially = layout.InitiallyExposed[i],
                ConfirmedPlayable = layout.InitiallyFree[i]
            });
        }
    }

    public Snapshot ToSnapshot()
    {
        var tileCopies = Tiles.Select(t => new KnownTile
        {
            Id = t.Id,
            NormX = t.NormX,
            NormY = t.NormY,
            Kind = t.Kind,
            Name = t.Name,
            NameScore = t.NameScore,
            Rank = t.Rank,
            RankHue = t.RankHue,
            LightningHue = t.LightningHue,
            LightningGroup = t.LightningGroup,
            LightningMovesLeft = t.LightningMovesLeft,
            GridX = t.GridX,
            GridY = t.GridY,
            GridZ = t.GridZ,
            LayoutSlotId = t.LayoutSlotId,
            CoveredBy = [.. t.CoveredBy],
            LeftNeighbors = [.. t.LeftNeighbors],
            RightNeighbors = [.. t.RightNeighbors],
            SeenInitially = t.SeenInitially,
            WasDeadEndTile = t.WasDeadEndTile,
            ConfirmedPlayable = t.ConfirmedPlayable,
            Pattern = t.Pattern.Length > 0 ? [.. t.Pattern] : []
        }).ToArray();

        var pairCopies = ConfirmedPairs.Select(p => (int[])[p[0], p[1]]).ToArray();
        return new Snapshot(tileCopies, pairCopies, DeadEndCount, ReferenceTileWidthRatio,
            HasExactTopology, IsFullDealSeeded, LayoutKey);
    }

    public void MergeSnapshot(Snapshot? snapshot)
    {
        if (snapshot is null) return;
        DeadEndCount = Math.Max(DeadEndCount, snapshot.DeadEndCount);
        if (snapshot.ReferenceTileWidthRatio > 0 && ReferenceTileWidthRatio <= 0)
            ReferenceTileWidthRatio = snapshot.ReferenceTileWidthRatio;

        if (snapshot.Tiles is null || snapshot.Tiles.Length == 0) return;

        if (Tiles.Count == 0)
        {
            HasExactTopology = snapshot.HasExactTopology;
            IsFullDealSeeded = snapshot.IsFullDealSeeded;
            LayoutKey = snapshot.LayoutKey;
            foreach (KnownTile t in snapshot.Tiles)
            {
                Tiles.Add(new KnownTile
                {
                    Id = Tiles.Count,
                    NormX = t.NormX,
                    NormY = t.NormY,
                    Kind = t.Kind,
                    Name = t.Name,
                    NameScore = t.NameScore,
                    Rank = t.Rank,
                    RankHue = t.RankHue,
                    LightningHue = t.LightningHue,
                    LightningGroup = t.LightningGroup,
                    LightningMovesLeft = t.LightningMovesLeft,
                    GridX = t.GridX,
                    GridY = t.GridY,
                    GridZ = t.GridZ,
                    LayoutSlotId = t.LayoutSlotId,
                    CoveredBy = t.CoveredBy is not null ? [.. t.CoveredBy] : [],
                    LeftNeighbors = t.LeftNeighbors is not null ? [.. t.LeftNeighbors] : [],
                    RightNeighbors = t.RightNeighbors is not null ? [.. t.RightNeighbors] : [],
                    SeenInitially = t.SeenInitially,
                    WasDeadEndTile = t.WasDeadEndTile,
                    ConfirmedPlayable = t.ConfirmedPlayable,
                    Pattern = t.Pattern is { Length: > 0 } ? [.. t.Pattern] : []
                });
            }
            if (snapshot.ConfirmedPairs is not null)
            {
                foreach (int[] pair in snapshot.ConfirmedPairs)
                {
                    if (pair is { Length: 2 })
                        AddConfirmedPair(pair[0], pair[1]);
                }
            }
            return;
        }

        // If the disk snapshot has strictly more tiles for the same deal, adopt its richer tile graph
        // while preserving any WasDeadEndTile or confirmed pairs learned in memory.
        if (snapshot.Tiles.Length > Tiles.Count)
        {
            var oldDeadEnd = Tiles.Where(t => t.WasDeadEndTile).Select(t => (t.NormX, t.NormY, t.Kind, t.Name)).ToList();
            Tiles.Clear();
            ConfirmedPairs.Clear();
            if (snapshot.ReferenceTileWidthRatio > 0)
                ReferenceTileWidthRatio = snapshot.ReferenceTileWidthRatio;
            foreach (KnownTile t in snapshot.Tiles)
            {
                Tiles.Add(new KnownTile
                {
                    Id = Tiles.Count,
                    NormX = t.NormX,
                    NormY = t.NormY,
                    Kind = t.Kind,
                    Name = t.Name,
                    NameScore = t.NameScore,
                    Rank = t.Rank,
                    RankHue = t.RankHue,
                    LightningHue = t.LightningHue,
                    CoveredBy = t.CoveredBy is not null ? [.. t.CoveredBy] : [],
                    LeftNeighbors = t.LeftNeighbors is not null ? [.. t.LeftNeighbors] : [],
                    RightNeighbors = t.RightNeighbors is not null ? [.. t.RightNeighbors] : [],
                    SeenInitially = t.SeenInitially,
                    WasDeadEndTile = t.WasDeadEndTile,
                    ConfirmedPlayable = t.ConfirmedPlayable,
                    Pattern = t.Pattern is { Length: > 0 } ? [.. t.Pattern] : []
                });
            }
            if (snapshot.ConfirmedPairs is not null)
            {
                foreach (int[] pair in snapshot.ConfirmedPairs)
                {
                    if (pair is { Length: 2 })
                        AddConfirmedPair(pair[0], pair[1]);
                }
            }
            foreach (var (nx, ny, kind, name) in oldDeadEnd)
            {
                var match = Tiles.FirstOrDefault(t => t.Kind == kind
                    && Math.Abs(t.NormX - nx) <= 0.45 && Math.Abs(t.NormY - ny) <= 0.45
                    && (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(t.Name) || t.Name == name));
                if (match is not null) match.WasDeadEndTile = true;
            }
            return;
        }

        // Otherwise merge dead-end flags and stronger names from snapshot into our existing tiles.
        foreach (KnownTile incoming in snapshot.Tiles)
        {
            KnownTile? existing = incoming.Id >= 0 && incoming.Id < Tiles.Count
                && Math.Abs(Tiles[incoming.Id].NormX - incoming.NormX) <= 0.45
                && Math.Abs(Tiles[incoming.Id].NormY - incoming.NormY) <= 0.45
                ? Tiles[incoming.Id]
                : Tiles.FirstOrDefault(t => t.Kind == incoming.Kind
                    && Math.Abs(t.NormX - incoming.NormX) <= 0.45
                    && Math.Abs(t.NormY - incoming.NormY) <= 0.45);
            if (existing is null) continue;
            if (incoming.WasDeadEndTile) existing.WasDeadEndTile = true;
            if (incoming.ConfirmedPlayable) existing.ConfirmedPlayable = true;
            if (!string.IsNullOrEmpty(incoming.Name) && incoming.NameScore > existing.NameScore)
            {
                existing.Name = incoming.Name;
                existing.NameScore = incoming.NameScore;
                if (existing.NameScore >= .60f) existing.Pattern = [];
            }
        }
        if (snapshot.ConfirmedPairs is not null)
        {
            foreach (int[] pair in snapshot.ConfirmedPairs)
            {
                if (pair is { Length: 2 } && pair[0] >= 0 && pair[0] < Tiles.Count && pair[1] >= 0 && pair[1] < Tiles.Count)
                    AddConfirmedPair(pair[0], pair[1]);
            }
        }
    }

    internal void AddConfirmedPair(int a, int b)
    {
        if (a == b || a < 0 || b < 0) return;
        int lo = Math.Min(a, b), hi = Math.Max(a, b);
        for (int i = 0; i < ConfirmedPairs.Count; i++)
            if (ConfirmedPairs[i][0] == lo && ConfirmedPairs[i][1] == hi) return;
        ConfirmedPairs.Add([lo, hi]);
    }

    public RunTracker StartRun() => new(this);

    internal sealed class RunTracker(KnownBoardModel model)
    {
        public KnownBoardModel Model { get; } = model;
        public HashSet<int> RemovedIds { get; } = [];
        public HashSet<int> SeenIds { get; } = [];
        public Dictionary<int, Face> LastMatchedFaces { get; } = [];
        public int[]? LastRemovedPair { get; private set; }
        public bool Initialized { get; private set; }
        private int baselineTileWidth;
        private readonly List<(double Nx, double Ny, FaceKind Kind, string? Name)> pendingNewTiles = [];

        private int EffectiveTileWidth(int liveTileWidth, Rectangle boardArea)
        {
            if (liveTileWidth <= 0) return liveTileWidth;
            if (baselineTileWidth > 0)
                return Math.Abs(liveTileWidth - baselineTileWidth) <= baselineTileWidth * 0.14
                    ? baselineTileWidth : liveTileWidth;
            if (Model.ReferenceTileWidthRatio > 0 && boardArea.Width > 0)
            {
                int expected = (int)Math.Round(boardArea.Width * Model.ReferenceTileWidthRatio);
                if (expected > 0 && Math.Abs(liveTileWidth - expected) <= expected * 0.14)
                    return expected;
            }
            return liveTileWidth;
        }

        public bool ObserveBoard(BoardView board, Rectangle boardArea, GameMode mode)
        {
            _ = mode;
            if (board.TileWidth <= 0 || board.Faces.Length == 0) return false;
            bool modelChanged = false;

            // Deal-change guard: if the initial board of a fresh run does not match the stored
            // SeenInitially tiles, reset the model so stale topology never pollutes a different deal.
            if (!Initialized)
            {
                Initialized = true;
                int checkWidth = EffectiveTileWidth(board.TileWidth, boardArea);
                if (!Model.HasExactTopology && Model.Tiles.Count > 0 && board.Faces.Length >= 8)
                {
                    var initialTiles = Model.Tiles.Where(t => t.SeenInitially).ToList();
                    if (initialTiles.Count > 0)
                    {
                        int matched = 0;
                        foreach (Face face in board.Faces)
                        {
                            var (nx, ny) = DeadEndMemory.Normalize(face.Center, boardArea, checkWidth);
                            bool hit = initialTiles.Any(t =>
                                t.Kind == face.Kind
                                && Math.Abs(t.NormX - nx) <= 0.55
                                && Math.Abs(t.NormY - ny) <= 0.55
                                && !(t.NameScore >= .65f && face.NameScore >= .65f
                                    && !string.IsNullOrEmpty(t.Name) && !string.IsNullOrEmpty(face.Name)
                                    && !t.Name.Equals(face.Name, StringComparison.Ordinal)));
                            if (hit) matched++;
                        }
                        if (matched < board.Faces.Length * 0.45)
                        {
                            Model.Reset();
                            modelChanged = true;
                        }
                    }
                }
            }

            if (baselineTileWidth == 0)
            {
                if (Model.ReferenceTileWidthRatio > 0 && boardArea.Width > 0)
                {
                    baselineTileWidth = EffectiveTileWidth(board.TileWidth, boardArea);
                }
                else
                {
                    baselineTileWidth = board.TileWidth;
                    if (boardArea.Width > 0)
                        Model.ReferenceTileWidthRatio = board.TileWidth / (double)boardArea.Width;
                }
            }

            int effectiveWidth = EffectiveTileWidth(board.TileWidth, boardArea);
            LastMatchedFaces.Clear();
            var claimedOnFrame = new HashSet<int>();
            var orderedFaces = board.Faces
                .OrderByDescending(f => f.Available)
                .ThenByDescending(f => f.Shape)
                .ToArray();

            var frameMatches = new List<(int Id, Face Face, double Nx, double Ny)>(orderedFaces.Length);
            var nextPendingNewTiles = new List<(double Nx, double Ny, FaceKind Kind, string? Name)>();

            foreach (Face face in orderedFaces)
            {
                var (nx, ny) = DeadEndMemory.Normalize(face.Center, boardArea, effectiveWidth);
                KnownTile? matched = null;
                if (Model.HasExactTopology && face.SlotId is { } slotId
                    && slotId >= 0 && slotId < Model.Tiles.Count
                    && !RemovedIds.Contains(slotId) && !claimedOnFrame.Contains(slotId))
                {
                    matched = Model.Tiles[slotId];
                }
                matched ??= FindBestActiveTile(nx, ny, face, claimedOnFrame);

                if (matched is not null)
                {
                    claimedOnFrame.Add(matched.Id);
                    if (Model.IsFullDealSeeded)
                    {
                        matched.NormX = nx;
                        matched.NormY = ny;
                        if (face.Lightning is { } lt && !matched.LightningHue.HasValue)
                            matched.LightningHue = lt.Hue;
                    }
                    else if (RefineTile(matched, face, nx, ny))
                    {
                        modelChanged = true;
                    }
                    frameMatches.Add((matched.Id, face, nx, ny));
                }
                else if (!Model.HasExactTopology)
                {
                    if (Model.Tiles.Count >= 192) continue;
                    bool immediate = RemovedIds.Count == 0 || HasCausalCover(nx, ny, face, frameMatches);
                    if (!immediate)
                    {
                        bool confirmedStationary = pendingNewTiles.Any(p =>
                            p.Kind == face.Kind
                            && Math.Abs(p.Nx - nx) <= 0.30
                            && Math.Abs(p.Ny - ny) <= 0.30);
                        if (!confirmedStationary)
                        {
                            nextPendingNewTiles.Add((nx, ny, face.Kind, face.Name));
                            continue;
                        }
                    }
                    var created = CreateTile(face, nx, ny, frameMatches);
                    Model.Tiles.Add(created);
                    claimedOnFrame.Add(created.Id);
                    frameMatches.Add((created.Id, face, nx, ny));
                    modelChanged = true;
                }
            }

            pendingNewTiles.Clear();
            pendingNewTiles.AddRange(nextPendingNewTiles);

            foreach (var (id, face, _, _) in frameMatches)
            {
                SeenIds.Add(id);
                LastMatchedFaces[id] = face;
            }

            // Empirical blocker pruning applies only when topology was inferred from 2D pixels.
            if (!Model.HasExactTopology)
            {
                foreach (var (id, face, _, _) in frameMatches)
                {
                    if (!face.Available) continue;
                    KnownTile tile = Model.Tiles[id];

                    for (int ci = tile.CoveredBy.Count - 1; ci >= 0; ci--)
                    {
                        int coverId = tile.CoveredBy[ci];
                        if (!RemovedIds.Contains(coverId))
                        {
                            tile.CoveredBy.RemoveAt(ci);
                            modelChanged = true;
                        }
                    }

                    var aliveLeft = tile.LeftNeighbors.Where(n => !RemovedIds.Contains(n)).ToList();
                    var aliveRight = tile.RightNeighbors.Where(n => !RemovedIds.Contains(n)).ToList();
                    if (aliveLeft.Count > 0 && aliveRight.Count > 0)
                    {
                        if (PruneImpossibleSideBlockers(tile, face, aliveLeft, aliveRight))
                            modelChanged = true;
                    }
                }
            }

            return modelChanged;
        }

        private KnownTile? FindBestActiveTile(double nx, double ny, Face face, HashSet<int> claimedOnFrame)
        {
            KnownTile? best = null;
            int bestRank = -1;
            double bestDistSq = double.PositiveInfinity;

            for (int i = 0; i < Model.Tiles.Count; i++)
            {
                KnownTile t = Model.Tiles[i];
                if (RemovedIds.Contains(t.Id) || claimedOnFrame.Contains(t.Id)) continue;
                double dx = Math.Abs(t.NormX - nx);
                double dy = Math.Abs(t.NormY - ny);
                if (dx > 0.45 || dy > 0.45) continue;
                if (t.Kind != face.Kind && t.ConfirmedPlayable) continue;
                if (t.NameScore >= .65f && face.NameScore >= .65f
                    && !string.IsNullOrEmpty(t.Name) && !string.IsNullOrEmpty(face.Name)
                    && !t.Name.Equals(face.Name, StringComparison.Ordinal))
                    continue;

                bool uncovered = t.CoveredBy.All(RemovedIds.Contains);
                bool exactName = !string.IsNullOrEmpty(t.Name) && !string.IsNullOrEmpty(face.Name)
                    && t.Name.Equals(face.Name, StringComparison.Ordinal);
                int rank = (uncovered ? 4 : 0) + (t.Kind == face.Kind ? 2 : 0) + (exactName ? 1 : 0);
                double distSq = dx * dx + dy * dy;

                if (rank > bestRank || (rank == bestRank && distSq < bestDistSq))
                {
                    best = t;
                    bestRank = rank;
                    bestDistSq = distSq;
                }
            }
            return best;
        }

        private bool RefineTile(KnownTile tile, Face face, double nx, double ny)
        {
            bool changed = false;
            bool wasPlayable = tile.ConfirmedPlayable;
            if (tile.Kind == FaceKind.Dark && face.Kind != FaceKind.Dark)
            {
                tile.Kind = face.Kind;
                changed = true;
            }
            if (face.Available)
            {
                if (!tile.ConfirmedPlayable)
                {
                    tile.ConfirmedPlayable = true;
                    tile.NormX = nx;
                    tile.NormY = ny;
                    tile.Kind = face.Kind;
                    changed = true;
                }
            }

            if (!string.IsNullOrEmpty(face.Name))
            {
                bool shouldUpdateName = string.IsNullOrEmpty(tile.Name)
                    || face.NameScore > tile.NameScore + 0.02f
                    || (face.Available && !wasPlayable && face.NameScore >= 0.55f);
                if (shouldUpdateName)
                {
                    if (!string.Equals(tile.Name, face.Name, StringComparison.Ordinal)) changed = true;
                    tile.Name = face.Name;
                    tile.NameScore = Math.Max(tile.NameScore, face.NameScore);
                    if (tile.NameScore >= .60f && tile.Pattern.Length > 0)
                        tile.Pattern = [];
                }
            }

            if (face.Rank.HasValue && !tile.Rank.HasValue)
            {
                tile.Rank = face.Rank;
                tile.RankHue = face.RankHue;
                changed = true;
            }
            if (face.Lightning is { } lt && !tile.LightningHue.HasValue)
            {
                tile.LightningHue = lt.Hue;
                changed = true;
            }
            if (tile.Kind == FaceKind.Regular && (string.IsNullOrEmpty(tile.Name) || tile.NameScore < .60f)
                && tile.Pattern.Length == 0 && face.Pattern.Length >= 22 * 28 * 3)
            {
                tile.Pattern = [.. face.Pattern];
            }
            return changed;
        }

        private bool HasCausalCover(double nx, double ny, Face face,
            List<(int Id, Face Face, double Nx, double Ny)> frameMatches)
        {
            foreach (int removedId in RemovedIds)
            {
                if (removedId < 0 || removedId >= Model.Tiles.Count) continue;
                KnownTile upper = Model.Tiles[removedId];
                if (Math.Abs(upper.NormX - nx) < 0.78 && Math.Abs(upper.NormY - ny) < 0.78)
                    return true;
            }
            foreach (var (_, uFace, uNx, uNy) in frameMatches)
            {
                if (Math.Abs(uNx - nx) < 0.78 && Math.Abs(uNy - ny) < 0.78
                    && ((uFace.Available && !face.Available) || uFace.Shape > face.Shape + 8))
                    return true;
            }
            return false;
        }

        private KnownTile CreateTile(Face face, double nx, double ny,
            List<(int Id, Face Face, double Nx, double Ny)> frameMatches)
        {
            int id = Model.Tiles.Count;
            bool storePattern = face.Kind == FaceKind.Regular
                && (string.IsNullOrEmpty(face.Name) || face.NameScore < .60f)
                && face.Pattern.Length >= 22 * 28 * 3;
            var tile = new KnownTile
            {
                Id = id,
                NormX = nx,
                NormY = ny,
                Kind = face.Kind,
                Name = face.Name,
                NameScore = face.NameScore,
                Rank = face.Rank,
                RankHue = face.RankHue,
                LightningHue = face.Lightning?.Hue,
                SeenInitially = RemovedIds.Count == 0,
                ConfirmedPlayable = face.Available,
                Pattern = storePattern ? [.. face.Pattern] : []
            };

            // Causal cover edges from tiles already removed earlier in this run that overlap this slot.
            foreach (int removedId in RemovedIds)
            {
                if (removedId < 0 || removedId >= Model.Tiles.Count) continue;
                KnownTile upper = Model.Tiles[removedId];
                if (Math.Abs(upper.NormX - nx) < 0.78 && Math.Abs(upper.NormY - ny) < 0.78)
                    AddUnique(tile.CoveredBy, removedId);
            }

            // Cover edges from higher active tiles already matched on the current frame.
            foreach (var (uId, uFace, uNx, uNy) in frameMatches)
            {
                if (Math.Abs(uNx - nx) < 0.78 && Math.Abs(uNy - ny) < 0.78
                    && ((uFace.Available && !face.Available) || uFace.Shape > face.Shape + 8))
                {
                    AddUnique(tile.CoveredBy, uId);
                }
            }

            // Horizontal side-neighbor edges against existing tiles (excluding covering relations).
            for (int i = 0; i < Model.Tiles.Count; i++)
            {
                KnownTile other = Model.Tiles[i];
                if (tile.CoveredBy.Contains(other.Id) || other.CoveredBy.Contains(id)) continue;
                if (Math.Abs(other.NormY - ny) > 0.62) continue;
                double dx = other.NormX - nx;
                if (dx >= 0.78 && dx <= 1.28)
                {
                    AddUnique(tile.RightNeighbors, other.Id);
                    AddUnique(other.LeftNeighbors, id);
                }
                else if (dx <= -0.78 && dx >= -1.28)
                {
                    AddUnique(tile.LeftNeighbors, other.Id);
                    AddUnique(other.RightNeighbors, id);
                }
            }

            return tile;
        }

        private bool PruneImpossibleSideBlockers(KnownTile tile, Face face, List<int> aliveLeft, List<int> aliveRight)
        {
            bool pruned = false;

            // First remove neighbors not currently visible on screen (buried on a lower layer).
            foreach (int nb in aliveLeft.Where(id => !LastMatchedFaces.ContainsKey(id)).ToArray())
            {
                RemoveSideLink(tile, Model.Tiles[nb], isRight: false);
                aliveLeft.Remove(nb);
                pruned = true;
            }
            foreach (int nb in aliveRight.Where(id => !LastMatchedFaces.ContainsKey(id)).ToArray())
            {
                RemoveSideLink(tile, Model.Tiles[nb], isRight: true);
                aliveRight.Remove(nb);
                pruned = true;
            }
            if (aliveLeft.Count == 0 || aliveRight.Count == 0) return pruned;

            // Next, if one side has lower Shape (sits a layer below this raised tile), prune that side.
            bool leftLower = aliveLeft.All(id => LastMatchedFaces.TryGetValue(id, out Face? f) && f.Shape < face.Shape - 10);
            bool rightLower = aliveRight.All(id => LastMatchedFaces.TryGetValue(id, out Face? f) && f.Shape < face.Shape - 10);
            if (leftLower && !rightLower)
            {
                foreach (int nb in aliveLeft) RemoveSideLink(tile, Model.Tiles[nb], isRight: false);
                return true;
            }
            if (rightLower && !leftLower)
            {
                foreach (int nb in aliveRight) RemoveSideLink(tile, Model.Tiles[nb], isRight: true);
                return true;
            }

            // Finally, prune the side whose minimum vertical offset from this tile is larger.
            double leftDy = aliveLeft.Min(id => Math.Abs(Model.Tiles[id].NormY - tile.NormY));
            double rightDy = aliveRight.Min(id => Math.Abs(Model.Tiles[id].NormY - tile.NormY));
            if (leftDy > rightDy + 0.08)
            {
                foreach (int nb in aliveLeft) RemoveSideLink(tile, Model.Tiles[nb], isRight: false);
                return true;
            }
            if (rightDy > leftDy + 0.08)
            {
                foreach (int nb in aliveRight) RemoveSideLink(tile, Model.Tiles[nb], isRight: true);
                return true;
            }

            return pruned;
        }

        private static void RemoveSideLink(KnownTile tile, KnownTile neighbor, bool isRight)
        {
            if (isRight)
            {
                tile.RightNeighbors.Remove(neighbor.Id);
                neighbor.LeftNeighbors.Remove(tile.Id);
            }
            else
            {
                tile.LeftNeighbors.Remove(neighbor.Id);
                neighbor.RightNeighbors.Remove(tile.Id);
            }
        }

        public bool TryResolveMoveIds(Move move, BoardView board, Rectangle boardArea, out int idA, out int idB)
        {
            idA = ResolveFaceId(move.First, board.TileWidth, boardArea, excluded: -1);
            idB = ResolveFaceId(move.Second, board.TileWidth, boardArea, excluded: idA);
            return idA >= 0 && idB >= 0 && idA != idB;
        }

        private int ResolveFaceId(Face face, int tileWidth, Rectangle boardArea, int excluded)
        {
            if (Model.HasExactTopology && face.SlotId is { } sid
                && sid >= 0 && sid < Model.Tiles.Count && sid != excluded && !RemovedIds.Contains(sid))
            {
                return sid;
            }
            foreach (var (id, matched) in LastMatchedFaces)
            {
                if (id != excluded && ReferenceEquals(matched, face))
                    return id;
            }
            if (tileWidth <= 0) return -1;
            int effectiveWidth = EffectiveTileWidth(tileWidth, boardArea);
            var (nx, ny) = DeadEndMemory.Normalize(face.Center, boardArea, effectiveWidth);
            int bestId = -1;
            double bestDistSq = double.PositiveInfinity;
            for (int i = 0; i < Model.Tiles.Count; i++)
            {
                KnownTile t = Model.Tiles[i];
                if (t.Id == excluded || RemovedIds.Contains(t.Id)) continue;
                if (t.Kind != face.Kind && t.ConfirmedPlayable) continue;
                double dx = Math.Abs(t.NormX - nx), dy = Math.Abs(t.NormY - ny);
                if (dx > 0.48 || dy > 0.48) continue;
                double d = dx * dx + dy * dy;
                if (d < bestDistSq)
                {
                    bestDistSq = d;
                    bestId = t.Id;
                }
            }
            return bestId;
        }

        public void RecordConfirmedMove(Move move, BoardView board, Rectangle boardArea)
        {
            if (!TryResolveMoveIds(move, board, boardArea, out int idA, out int idB)) return;
            RemovedIds.Add(idA);
            RemovedIds.Add(idB);
            LastRemovedPair = [idA, idB];
            Model.AddConfirmedPair(idA, idB);

            KnownTile a = Model.Tiles[idA], b = Model.Tiles[idB];
            a.ConfirmedPlayable = true;
            b.ConfirmedPlayable = true;
            if (a.Kind == FaceKind.Regular && b.Kind == FaceKind.Regular)
            {
                if (!string.IsNullOrEmpty(a.Name) && a.NameScore >= .60f
                    && (string.IsNullOrEmpty(b.Name) || b.NameScore < .60f))
                {
                    b.Name = a.Name;
                    b.NameScore = a.NameScore;
                    b.Pattern = [];
                }
                else if (!string.IsNullOrEmpty(b.Name) && b.NameScore >= .60f
                    && (string.IsNullOrEmpty(a.Name) || a.NameScore < .60f))
                {
                    a.Name = b.Name;
                    a.NameScore = b.NameScore;
                    a.Pattern = [];
                }
            }
        }

        public void MarkDeadEnd(BoardView? deadBoard, Rectangle boardArea)
        {
            Model.DeadEndCount++;
            if (deadBoard is { TileWidth: > 0, Faces.Length: > 0 })
            {
                ObserveBoard(deadBoard, boardArea, GameMode.DailyClassic);
                foreach (int id in LastMatchedFaces.Keys)
                {
                    if (!RemovedIds.Contains(id) && id >= 0 && id < Model.Tiles.Count)
                        Model.Tiles[id].WasDeadEndTile = true;
                }
            }
            foreach (int id in SeenIds)
            {
                if (!RemovedIds.Contains(id) && id >= 0 && id < Model.Tiles.Count)
                    Model.Tiles[id].WasDeadEndTile = true;
            }
        }

        public Mask192 BuildRemovedMask()
        {
            Mask192 mask = Mask192.Empty;
            foreach (int id in RemovedIds)
                if ((uint)id < 192u) mask = mask.With(id);
            return mask;
        }

        public bool[] BuildRemovedArray(int length)
        {
            var removed = new bool[length];
            foreach (int id in RemovedIds)
                if ((uint)id < (uint)length) removed[id] = true;
            return removed;
        }

        public Dictionary<(int MinId, int MaxId), Move> MapLiveLegalPairs(Move[] moves, BoardView board, Rectangle boardArea)
        {
            var map = new Dictionary<(int MinId, int MaxId), Move>();
            foreach (Move move in moves)
            {
                if (move.Uncertain) continue;
                if (!TryResolveMoveIds(move, board, boardArea, out int a, out int b)) continue;
                var key = a < b ? (a, b) : (b, a);
                map.TryAdd(key, move);
            }
            return map;
        }

        private static void AddUnique(List<int> list, int value)
        {
            if (!list.Contains(value)) list.Add(value);
        }
    }
}
