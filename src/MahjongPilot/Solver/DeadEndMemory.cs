using System.Drawing;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed class DeadEndMemory
{
    private readonly string? persistencePath;
    private readonly Action<string>? logger;
    private readonly Func<int, Exception?>? persistenceFault;
    private const int PersistenceAttempts = 4;
    // Keep the original numeric values stable because persisted route memories
    // serialize this enum as integers. New roles must be appended.
    internal enum HotspotRole { TrappedPartner, StrandedFreePartner, CoverOrSideBlocker, RowChainBlocker, VerticalNeighbor, HeldSingleton }

    internal sealed record Hotspot(double NormX, double NormY, FaceKind Kind, float[] Pattern, int Weight, HotspotRole Role, int Hits, string? Name = null);

    internal sealed record FailedMove(double Ax, double Ay, double Bx, double By);

    private readonly List<Hotspot> hotspots = [];
    private readonly List<FailedMove> distractionMoves = [];
    private readonly HashSet<string> failedChoices = [];
    private readonly HashSet<string> searchFrontier = [];
    private string[] searchRoute = [];
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };
    private static readonly ConcurrentDictionary<string, object> PersistenceLocks = [];
    private static readonly ConcurrentDictionary<string, long> PersistenceVersions = [];
    private long lastSyncedVersion = -1;
    private DateTime lastSyncedWriteTimeUtc;
    private long lastSyncedLength = -1;
    private readonly HashSet<string> observedStates = [];
    private readonly HashSet<string> failedEdges = [];
    private readonly HashSet<string> confirmedEdges = [];
    private readonly HashSet<string> exhaustedStates = [];
    private readonly Dictionary<string, string[]> stateCandidates = [];
    private bool dirty;
    public bool DeferPersistence { get; set; }
    public KnownBoardModel BoardModel { get; } = new();

    internal DeadEndMemory(string? persistencePath = null, Action<string>? logger = null,
        Func<int, Exception?>? persistenceFault = null)
    {
        this.persistencePath = persistencePath;
        this.logger = logger;
        this.persistenceFault = persistenceFault;
        LoadPersisted();
    }

    internal static DeadEndMemory Load(string? path, Action<string>? logger = null)
        => new(path, logger);

    public int EpisodeCount { get; private set; }
    public int LastPairedTileCount { get; private set; }
    public int LastRelatedTileCount { get; private set; }
    public bool HasRecords => hotspots.Count > 0;
    public bool HasBoardModel => BoardModel.HasTiles;
    public int ObservedStateCount => observedStates.Count;
    public int RecordedCandidateStateCount => stateCandidates.Count;
    public int RecordedSearchCheckpointCount => searchFrontier.Count;
    public int FailedEdgeCount => failedEdges.Count;
    public int ConfirmedEdgeCount => confirmedEdges.Count;
    public int ExhaustedStateCount => exhaustedStates.Count;
    public int SearchRouteCount => searchRoute.Length;

    internal void Save() => Persist();

    internal void Flush()
    {
        if (!dirty) return;
        dirty = false;
        Persist();
    }

    private void MarkDirtyOrPersist()
    {
        if (DeferPersistence) dirty = true;
        else Persist();
    }

    internal void MarkStateExhausted(string? stateKey)
    {
        if (string.IsNullOrEmpty(stateKey)) return;
        if (exhaustedStates.Add(stateKey)) MarkDirtyOrPersist();
    }

    internal bool IsStateExhausted(string? stateKey)
        => !string.IsNullOrEmpty(stateKey) && exhaustedStates.Contains(stateKey);

    internal bool IsFailedChoice(string? stateKey, Move move, int tileWidth, Rectangle boardArea, GameMode mode)
    {
        if (!string.IsNullOrEmpty(stateKey) && tileWidth > 0
            && failedChoices.Contains(EdgeKey(stateKey, move, tileWidth, boardArea, mode)))
            return true;
        return failedChoices.Contains(LegacyChoiceKey(move));
    }

    internal string ObserveState(BoardView board, Rectangle boardArea, GameMode mode)
    {
        string key = StateKey(board, boardArea, mode);
        if (observedStates.Add(key)) MarkDirtyOrPersist();
        return key;
    }

    internal void RecordMoveOutcome(string? stateKey, Move move, BoardView board, Rectangle boardArea,
        bool confirmed, GameMode mode)
    {
        if (string.IsNullOrEmpty(stateKey)) return;
        string edge = EdgeKey(stateKey, move, board.TileWidth, boardArea, mode);
        bool changed;
        if (confirmed)
        {
            changed = confirmedEdges.Add(edge) | failedEdges.Remove(edge);
        }
        else
        {
            changed = failedEdges.Add(edge) | confirmedEdges.Remove(edge);
        }
        if (changed) MarkDirtyOrPersist();
    }

    internal Move[] OrderRecordedRoutes(string stateKey, Move[] moves, BoardView board,
        Rectangle boardArea, GameMode mode)
    {
        if (moves.Length == 0) return moves;
        Move[] fresh = moves
            .Where(move => !failedEdges.Contains(EdgeKey(stateKey, move, board.TileWidth, boardArea, mode)))
            .ToArray();
        if (fresh.Length == 0) return [];
        // Never boost old confirmedEdges ahead of untried moves: a move that merely
        // vanished on screen can still be part of a dead-end path. Instead, push
        // recorded failedChoices behind untried candidates while keeping planner order.
        return fresh.AsEnumerable()
            .OrderBy(move => failedChoices.Contains(EdgeKey(stateKey, move, board.TileWidth, boardArea, mode)))
            .ThenBy(move => move.Uncertain)
            .ToArray();
    }

    internal void RecordCandidates(string stateKey, Move[] moves, BoardView board,
        Rectangle boardArea, GameMode mode)
    {
        if (string.IsNullOrEmpty(stateKey)) return;
        string[] next = moves
            .Select(move => MoveKey(move, board.TileWidth, boardArea, mode))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (stateCandidates.TryGetValue(stateKey, out string[]? existing)
            && existing.SequenceEqual(next, StringComparer.Ordinal))
            return;
        stateCandidates[stateKey] = next;
        MarkDirtyOrPersist();
    }

    private sealed record Persisted(
        string[] ObservedStates,
        string[] FailedEdges,
        string[] ConfirmedEdges,
        Dictionary<string, string[]> StateCandidates,
        string[] FailedChoices,
        string[] SearchFrontier,
        string[] SearchRoute,
        Hotspot[]? Hotspots = null,
        KnownBoardModel.Snapshot? BoardModel = null,
        string[]? ExhaustedStates = null);

    private void LoadPersisted()
    {
        if (persistencePath is null || !File.Exists(persistencePath)) return;
        string fullPath = Path.GetFullPath(persistencePath);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Persisted? saved;
                using (FileStream stream = File.OpenRead(fullPath))
                    saved = JsonSerializer.Deserialize<Persisted>(stream, JsonOptions);
                if (saved is null) return;
                MergePersisted(saved);
                UpdateSyncMetadata(fullPath);
                return;
            }
            catch (IOException) when (attempt < 2) { LogRetry("read", attempt + 1, null); Thread.Sleep(40 * (attempt + 1)); }
            catch (UnauthorizedAccessException) when (attempt < 2) { LogRetry("read", attempt + 1, null); Thread.Sleep(40 * (attempt + 1)); }
            catch (JsonException) { return; }
            catch (IOException) { LogFailure("read", null); return; }
            catch (UnauthorizedAccessException) { LogFailure("read", null); return; }
        }
    }

    private void Persist()
    {
        dirty = false;
        if (persistencePath is null) return;
        string fullPath = Path.GetFullPath(persistencePath);
        object localLock = PersistenceLocks.GetOrAdd(fullPath, static _ => new object());
        lock (localLock)
        {
            PersistLocked(fullPath);
        }
    }

    private void PersistLocked(string fullPath)
    {
        using var mutex = new Mutex(false, PersistenceMutexName(fullPath));
        bool acquired = false;
        try
        {
            for (int lockAttempt = 0; lockAttempt < PersistenceAttempts && !acquired; lockAttempt++)
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
                if (!acquired)
                {
                    LogRetry("lock", lockAttempt + 1, null);
                    Thread.Sleep(50 * (1 << Math.Min(lockAttempt, 4)));
                }
            }
            if (!acquired)
            {
                LogFailure("lock", null);
                return;
            }

            for (int attempt = 0; attempt < PersistenceAttempts; attempt++)
            {
                string? temporary = null;
                try
                {
                    if (persistenceFault?.Invoke(attempt) is { } injected) throw injected;
                    if (NeedsDiskMerge(fullPath))
                        MergeFromDisk(fullPath);

                    string? directory = Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                    temporary = fullPath + "." + Environment.ProcessId + "."
                        + Guid.NewGuid().ToString("N") + ".tmp";
                    var saved = new Persisted(observedStates.ToArray(), failedEdges.ToArray(),
                        confirmedEdges.ToArray(), new Dictionary<string, string[]>(stateCandidates),
                        failedChoices.ToArray(), searchFrontier.ToArray(), searchRoute,
                        hotspots.ToArray(), BoardModel.HasTiles ? BoardModel.ToSnapshot() : null,
                        exhaustedStates.ToArray());
                    using (FileStream stream = File.Create(temporary))
                        JsonSerializer.Serialize(stream, saved, JsonOptions);
                    File.Move(temporary, fullPath, true);
                    long version = PersistenceVersions.AddOrUpdate(fullPath, 1, static (_, v) => v + 1);
                    UpdateSyncMetadata(fullPath, version);
                    if (attempt > 0) Log($"write recovered after {attempt} retry attempt(s)");
                    return;
                }
                catch (IOException) when (attempt + 1 < PersistenceAttempts)
                {
                    TryDeleteTemporary(temporary);
                    LogRetry("write", attempt + 1, null);
                    Thread.Sleep(50 * (1 << attempt));
                }
                catch (UnauthorizedAccessException) when (attempt + 1 < PersistenceAttempts)
                {
                    TryDeleteTemporary(temporary);
                    LogRetry("write", attempt + 1, null);
                    Thread.Sleep(50 * (1 << attempt));
                }
                catch (IOException)
                {
                    TryDeleteTemporary(temporary);
                    LogFailure("write", null);
                    return;
                }
                catch (UnauthorizedAccessException)
                {
                    TryDeleteTemporary(temporary);
                    LogFailure("write", null);
                    return;
                }
                catch (JsonException)
                {
                    TryDeleteTemporary(temporary);
                    LogFailure("serialize", null);
                    return;
                }
                catch (Exception error) when (persistenceFault is not null)
                {
                    TryDeleteTemporary(temporary);
                    if (attempt + 1 < PersistenceAttempts)
                    {
                        LogRetry("write", attempt + 1, error);
                        Thread.Sleep(50 * (1 << attempt));
                    }
                    else
                    {
                        LogFailure("write", error);
                        return;
                    }
                }
            }
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }
    }

    private bool NeedsDiskMerge(string fullPath)
    {
        if (!File.Exists(fullPath)) return false;
        if (lastSyncedLength < 0) return true;
        var info = new FileInfo(fullPath);
        long currentVersion = PersistenceVersions.GetOrAdd(fullPath, 0);
        return currentVersion != lastSyncedVersion
            || info.LastWriteTimeUtc != lastSyncedWriteTimeUtc
            || info.Length != lastSyncedLength;
    }

    private void UpdateSyncMetadata(string fullPath, long? knownVersion = null)
    {
        if (!File.Exists(fullPath)) return;
        var info = new FileInfo(fullPath);
        lastSyncedVersion = knownVersion ?? PersistenceVersions.GetOrAdd(fullPath, 0);
        lastSyncedWriteTimeUtc = info.LastWriteTimeUtc;
        lastSyncedLength = info.Length;
    }

    private void MergeFromDisk(string fullPath)
    {
        if (!File.Exists(fullPath)) return;
        try
        {
            Persisted? disk;
            using (FileStream stream = File.OpenRead(fullPath))
                disk = JsonSerializer.Deserialize<Persisted>(stream, JsonOptions);
            if (disk is not null) MergePersisted(disk);
        }
        catch (JsonException error)
        {
            LogFailure("read", error);
        }
    }

    private static void TryDeleteTemporary(string? path)
    {
        if (path is null) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void LogRetry(string operation, int retry, Exception? error)
        => Log($"{operation} retry {retry}/{PersistenceAttempts - 1}"
            + (error is null ? "" : $" after {error.GetType().Name}"));

    private void LogFailure(string operation, Exception? error)
        => Log($"{operation} failed after {PersistenceAttempts} attempts"
            + (error is null ? "" : $": {error.Message}"));

    private void Log(string message)
        => logger?.Invoke($"[{DateTime.Now:HH:mm:ss}] [route-memory] {message}"
            + (persistencePath is null ? "" : $" ({persistencePath})"));

    internal static int CleanupRouteMemory(string directory, TimeSpan staleAfter,
        int maxFiles = 256, Action<string>? logger = null)
    {
        if (!Directory.Exists(directory)) return 0;
        DateTime cutoff = DateTime.UtcNow - staleAfter;
        int removed = 0;
        var files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Where(path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .Select(path =>
            {
                try { return (Path: path, Time: File.GetLastWriteTimeUtc(path)); }
                catch (IOException) { return (Path: path, Time: DateTime.MinValue); }
                catch (UnauthorizedAccessException) { return (Path: path, Time: DateTime.MinValue); }
            })
            .ToList();

        foreach (var file in files.Where(item => item.Path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || item.Time < cutoff))
        {
            if (TryDeleteRouteFile(file.Path)) removed++;
        }

        var json = files.Where(item => item.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && File.Exists(item.Path) && item.Time >= cutoff)
            .OrderByDescending(item => item.Time).ToArray();
        foreach (var file in json.Skip(Math.Max(0, maxFiles)))
        {
            if (TryDeleteRouteFile(file.Path)) removed++;
        }
        if (removed > 0) logger?.Invoke($"[{DateTime.Now:HH:mm:ss}] [route-memory] removed {removed} stale file(s) from {directory}");
        return removed;
    }

    internal static bool DeleteRouteMemoryFile(string path, Action<string>? logger = null)
    {
        string fullPath = Path.GetFullPath(path);
        object localLock = PersistenceLocks.GetOrAdd(fullPath, static _ => new object());
        lock (localLock)
        {
            using var mutex = new Mutex(false, PersistenceMutexName(fullPath));
            for (int attempt = 0; attempt < 3; attempt++)
            {
                bool acquired = false;
                try
                {
                    try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired)
                    {
                        Thread.Sleep(50 * (attempt + 1));
                        continue;
                    }
                    if (!File.Exists(fullPath)) return true;
                    File.Delete(fullPath);
                    return true;
                }
                catch (IOException error) when (attempt < 2)
                {
                    logger?.Invoke($"[{DateTime.Now:HH:mm:ss}] [route-memory] delete retry {attempt + 1}: {error.Message}");
                    Thread.Sleep(50 * (attempt + 1));
                }
                catch (UnauthorizedAccessException error) when (attempt < 2)
                {
                    logger?.Invoke($"[{DateTime.Now:HH:mm:ss}] [route-memory] delete retry {attempt + 1}: {error.Message}");
                    Thread.Sleep(50 * (attempt + 1));
                }
                catch (IOException error)
                {
                    logger?.Invoke($"[{DateTime.Now:HH:mm:ss}] [route-memory] delete failed: {error.Message}");
                    return false;
                }
                catch (UnauthorizedAccessException error)
                {
                    logger?.Invoke($"[{DateTime.Now:HH:mm:ss}] [route-memory] delete failed: {error.Message}");
                    return false;
                }
                finally
                {
                    if (acquired) mutex.ReleaseMutex();
                }
            }
        }
        return false;
    }

    private static bool TryDeleteRouteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void MergePersisted(Persisted saved)
    {
        observedStates.UnionWith(saved.ObservedStates ?? []);
        failedEdges.UnionWith(saved.FailedEdges ?? []);
        confirmedEdges.UnionWith(saved.ConfirmedEdges ?? []);
        exhaustedStates.UnionWith(saved.ExhaustedStates ?? []);
        BoardModel.MergeSnapshot(saved.BoardModel);
        foreach (var pair in saved.StateCandidates ?? [])
        {
            string prefix = pair.Key + "|";
            string[] normalized = (pair.Value ?? [])
                .Select(v => v.StartsWith(prefix, StringComparison.Ordinal) ? v[prefix.Length..] : v)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (!stateCandidates.TryGetValue(pair.Key, out string[]? existing))
            {
                stateCandidates[pair.Key] = normalized;
                continue;
            }
            stateCandidates[pair.Key] = existing.Concat(normalized)
                .Distinct(StringComparer.Ordinal).ToArray();
        }
        failedChoices.UnionWith(saved.FailedChoices ?? []);
        searchFrontier.UnionWith(saved.SearchFrontier ?? []);
        failedChoices.UnionWith(searchFrontier);
        if ((saved.SearchRoute?.Length ?? 0) > searchRoute.Length)
            searchRoute = saved.SearchRoute!;
        foreach (Hotspot hotspot in saved.Hotspots ?? [])
        {
            int existing = hotspots.FindIndex(current => current.Role == hotspot.Role
                && Near(current.NormX, current.NormY, hotspot.NormX, hotspot.NormY, .45));
            if (existing >= 0)
            {
                Hotspot current = hotspots[existing];
                hotspots[existing] = current with
                {
                    Weight = Math.Max(current.Weight, hotspot.Weight),
                    Hits = Math.Max(current.Hits, hotspot.Hits),
                    Pattern = current.Pattern.Length > 0 ? current.Pattern : hotspot.Pattern,
                    Name = !string.IsNullOrEmpty(current.Name) ? current.Name : hotspot.Name
                };
            }
            else if (hotspots.Count < 96)
            {
                hotspots.Add(hotspot);
            }
        }
    }

    private static string PersistenceMutexName(string path)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(path));
        return "Local\\MahjongPilot.Route." + Convert.ToHexString(hash);
    }

    private static string StateKey(BoardView board, Rectangle boardArea, GameMode mode)
    {
        int tileWidth = Math.Max(16, board.TileWidth);
        int tileHeight = Math.Max(22, (int)Math.Round(tileWidth * 1.35));
        var faces = board.Faces
            .Select(face =>
            {
                int x = (int)Math.Round((face.Center.X - boardArea.Left) * 2d / tileWidth,
                    MidpointRounding.AwayFromZero);
                int y = (int)Math.Round((face.Center.Y - boardArea.Top) * 2d / tileHeight,
                    MidpointRounding.AwayFromZero);
                string special = face.Lightning is { } counter
                    ? counter.Hue.ToString(CultureInfo.InvariantCulture) + ":" + counter.MovesLeft.ToString(CultureInfo.InvariantCulture)
                    : "";
                string identity = FaceIdentity(face);
                return $"{x},{y},{face.Kind},{(face.Available ? 1 : 0)},{identity},{special}";
            })
            .OrderBy(value => value, StringComparer.Ordinal);
        return "v2|" + mode + "|" + string.Join(";", faces);
    }

    private static string FaceIdentity(Face face)
    {
        // Wildcard/special kinds (Green/Amber/Gold/Lightning) are already uniquely typed by
        // Kind + Lightning in StateKey; omitting pixel hashes prevents frame noise from
        // shattering identical board states into distinct StateKeys.
        if (face.Kind != FaceKind.Regular) return "";
        string name = face.NameScore >= .60f && face.Name is { Length: > 0 }
            ? face.Name : "";
        string rank = face.Rank?.ToString(CultureInfo.InvariantCulture) ?? "";
        if (name.Length > 0 || rank.Length > 0)
            return name + "," + rank + ",";
        return ",," + PatternFingerprint(face.Pattern);
    }

    private static string PatternFingerprint(float[] pattern)
    {
        if (pattern.Length < 3) return "";
        const int samples = 24;
        int pixels = pattern.Length / 3;
        ulong hash = 1469598103934665603UL;
        for (int sample = 0; sample < samples; sample++)
        {
            int pixel = Math.Min(pixels - 1, (int)((long)sample * pixels / samples));
            int offset = pixel * 3;
            for (int channel = 0; channel < 3; channel++)
            {
                float value = Math.Clamp(pattern[offset + channel], -255f, 255f);
                int bucket = (int)Math.Round(value / 48f, MidpointRounding.AwayFromZero);
                hash ^= unchecked((byte)(bucket + 8));
                hash *= 1099511628211UL;
            }
        }
        return hash.ToString("X16", CultureInfo.InvariantCulture);
    }

    private static string MoveKey(Move move, int tileWidth, Rectangle boardArea, GameMode mode)
    {
        int width = Math.Max(16, tileWidth);
        int height = Math.Max(22, (int)Math.Round(width * 1.35));
        string Slot(Face face)
        {
            int x = (int)Math.Round((face.Center.X - boardArea.Left) * 2d / width,
                MidpointRounding.AwayFromZero);
            int y = (int)Math.Round((face.Center.Y - boardArea.Top) * 2d / height,
                MidpointRounding.AwayFromZero);
            return $"{x},{y},{face.Kind}";
        }
        string first = Slot(move.First), second = Slot(move.Second);
        if (string.CompareOrdinal(first, second) > 0) (first, second) = (second, first);
        return mode + "|" + first + "|" + second;
    }

    private static string EdgeKey(string stateKey, Move move, int tileWidth, Rectangle boardArea, GameMode mode)
        => stateKey + "|" + MoveKey(move, tileWidth, boardArea, mode);

    internal bool RecordFailedChoice(Move move)
    {
        string key = LegacyChoiceKey(move);
        if (!failedChoices.Add(key)) return false;
        searchFrontier.Add("legacy|" + key);
        Persist();
        return true;
    }

    internal void SaveSearchRoute(IEnumerable<string> edges)
    {
        string[] route = edges.Where(edge => !string.IsNullOrWhiteSpace(edge)).ToArray();
        if (route.SequenceEqual(searchRoute, StringComparer.Ordinal)) return;
        searchRoute = route;
        MarkDirtyOrPersist();
    }

    internal string EdgeKeyFor(string stateKey, Move move, int tileWidth,
        Rectangle boardArea, GameMode mode)
        => EdgeKey(stateKey, move, tileWidth, boardArea, mode);

    internal Move? FindCheckpointMove(int index, string stateKey, Move[] moves,
        BoardView board, Rectangle boardArea, GameMode mode)
    {
        if ((uint)index >= (uint)searchRoute.Length) return null;
        string expected = searchRoute[index];
        if (failedChoices.Contains(expected)) return null;
        return moves.FirstOrDefault(move =>
            EdgeKey(stateKey, move, board.TileWidth, boardArea, mode) == expected);
    }

    internal bool IsCheckpointMove(int index, string stateKey, Move move,
        int tileWidth, Rectangle boardArea, GameMode mode)
        => (uint)index < (uint)searchRoute.Length
            && !failedChoices.Contains(searchRoute[index])
            && EdgeKey(stateKey, move, tileWidth, boardArea, mode) == searchRoute[index];

    internal Move[] OrderAfterReopening(Move[] moves)
    {
        if (failedChoices.Count == 0 || moves.Length < 2) return moves;
        var repeated = moves.Where(move => failedChoices.Contains(LegacyChoiceKey(move))).ToHashSet();
        if (repeated.Count == 0 || repeated.Count == moves.Length) return moves;
        // Prefer a shared-slot replacement when visible, and still demote repeated
        // dead-end choices behind other untried moves when no shared-slot twin exists.
        var alternatives = moves.Where(move => !move.Special && move.Distance <= .18 && !repeated.Contains(move)
            && repeated.Any(move.SharesSlot)).ToHashSet();
        if (alternatives.Count == 0)
            return moves.OrderByDescending(move => move.Special).ThenBy(repeated.Contains).ToArray();
        return moves.OrderByDescending(move => move.Special).ThenByDescending(alternatives.Contains)
            .ThenBy(repeated.Contains).ToArray();
    }

    internal bool RecordFailedChoice(string stateKey, Move move, BoardView board,
        Rectangle boardArea, GameMode mode)
    {
        string edge = EdgeKey(stateKey, move, board.TileWidth, boardArea, mode);
        if (!failedChoices.Add(edge)) return false;
        searchFrontier.Add(edge);
        Persist();
        return true;
    }

    internal Move[] OrderAfterReopening(string? stateKey, Move[] moves, BoardView board,
        Rectangle boardArea, GameMode mode)
    {
        if (string.IsNullOrEmpty(stateKey)) return OrderAfterReopening(moves);
        if (moves.Length < 2) return moves;
        var repeated = moves.Where(move => failedChoices.Contains(
            EdgeKey(stateKey, move, board.TileWidth, boardArea, mode))
            || failedChoices.Contains(LegacyChoiceKey(move))).ToHashSet();
        if (repeated.Count == 0 || repeated.Count == moves.Length) return moves;
        var alternatives = moves.Where(move => !move.Special
            && !repeated.Contains(move) && repeated.Any(move.SharesSlot)).ToHashSet();
        if (alternatives.Count == 0)
            return moves.OrderByDescending(move => move.Special).ThenBy(repeated.Contains).ToArray();
        return moves.OrderByDescending(move => move.Special).ThenByDescending(alternatives.Contains)
            .ThenBy(repeated.Contains).ToArray();
    }

    private static string LegacyChoiceKey(Move move)
    {
        string FaceKey(Face face)
        {
            int scaleX = Math.Max(12, face.Bounds.Width / 2);
            int scaleY = Math.Max(16, face.Bounds.Height / 2);
            int x = (int)Math.Round(face.Center.X / (double)scaleX, MidpointRounding.AwayFromZero);
            int y = (int)Math.Round(face.Center.Y / (double)scaleY, MidpointRounding.AwayFromZero);
            return $"{x},{y},{face.Kind}";
        }

        string first = FaceKey(move.First), second = FaceKey(move.Second);
        if (string.CompareOrdinal(first, second) > 0) (first, second) = (second, first);
        return first + "|" + second;
    }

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
            Persist();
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

        // A visible tile with no matching face on the dead-end board is a stranded
        // singleton. Preserve its slot as a strong retry target so an earlier
        // matching copy is not consumed before this tile can be unlocked.
        foreach (Face face in faces)
        {
            if (!face.Available || face.Kind != FaceKind.Regular) continue;
            bool hasAvailableMatch = faces.Any(other => !ReferenceEquals(other, face)
                && other.Available && PairsMatch(face, other, mode));
            if (!hasAvailableMatch)
            {
                // A regular singleton at a dead end is a semantic hold target.  The
                // matching pair seen earlier must stay available until this slot is
                // unlocked.  Recording only the coordinates loses that information
                // when the next retry starts from the original deal.
                UpsertHotspot(face, boardArea, w, 110, HotspotRole.HeldSingleton);
                UpsertHotspot(face, boardArea, w, 82, HotspotRole.StrandedFreePartner);
            }
        }

        if (hotspots.Count > 96)
        {
            hotspots.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            hotspots.RemoveRange(96, hotspots.Count - 96);
        }
        Persist();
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
            else if (hs.Role == HotspotRole.StrandedFreePartner)
            {
                if (absDx <= 0.55 && dy <= 0.55)
                    bestDirect = Math.Max(bestDirect, hs.Weight);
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

        // Do not consume a matching pair for a singleton that was left at the
        // dead end.  The pair is useful only after the singleton's slot has been
        // exposed.  The location exception allows that eventual unlock move.
        if (MatchesHeldSingleton(move.First) && MatchesHeldSingleton(move.Second)
            && !HasHotspotNear(ax, ay, HotspotRole.HeldSingleton, 0.55)
            && !HasHotspotNear(bx, by, HotspotRole.HeldSingleton, 0.55))
            total -= 520;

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
        string? name = face.NameScore >= .60f && face.Name is { Length: > 0 } ? face.Name : null;
        for (int i = 0; i < hotspots.Count; i++)
        {
            Hotspot existing = hotspots[i];
            if (existing.Role == role && Near(nx, ny, existing.NormX, existing.NormY, 0.45))
            {
                hotspots[i] = existing with
                {
                    Weight = Math.Min(85, Math.Max(existing.Weight, weight) + 8),
                    Hits = existing.Hits + 1,
                    Pattern = existing.Pattern.Length > 0 ? existing.Pattern : face.Pattern,
                    Name = !string.IsNullOrEmpty(existing.Name) ? existing.Name : name
                };
                return;
            }
        }
        hotspots.Add(new Hotspot(nx, ny, face.Kind, face.Pattern, weight, role, 1, name));
    }

    private bool HasHotspotNear(double nx, double ny, HotspotRole role, double tol)
        => hotspots.Any(hs => hs.Role == role && Near(nx, ny, hs.NormX, hs.NormY, tol));

    private bool MatchesHeldSingleton(Face tile)
    {
        if (tile.Kind != FaceKind.Regular) return false;
        return hotspots.Any(hs =>
        {
            if (hs.Role != HotspotRole.HeldSingleton || hs.Kind != tile.Kind) return false;
            if (!string.IsNullOrEmpty(tile.Name) && !string.IsNullOrEmpty(hs.Name))
                return tile.Name.Equals(hs.Name, StringComparison.Ordinal);
            return tile.Pattern.Length > 0 && hs.Pattern.Length > 0
                && BoardReader.Compare(tile.Pattern, hs.Pattern) <= .20;
        });
    }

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
