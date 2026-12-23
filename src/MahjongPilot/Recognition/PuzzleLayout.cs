using System.Text;

namespace MahjongPilot.Recognition;

internal readonly record struct TileSlot(int Id, int X, int Y, int Z, byte Flag = 0);

internal sealed class PuzzleLayout
{
    public string Key { get; }
    public string Title { get; }
    public string Difficulty { get; }
    public int OrderId { get; }
    public int Width { get; }
    public int Height { get; }
    public int Layers { get; }
    public TileSlot[] Slots { get; }

    public int[][] CoveredBy { get; }
    public int[][] CoversWhom { get; }
    public int[][] LeftNeighbors { get; }
    public int[][] RightNeighbors { get; }
    public int[] TransitiveBuriedCount { get; }
    public bool[] InitiallyFree { get; }
    public bool[] InitiallyExposed { get; }
    public int MinX { get; }
    public int MaxX { get; }
    public int MinY { get; }
    public int MaxY { get; }

    private PuzzleLayout(
        string key, string title, string difficulty, int orderId,
        int width, int height, int layers, TileSlot[] slots)
    {
        Key = key;
        Title = title;
        Difficulty = difficulty;
        OrderId = orderId;
        Width = width;
        Height = height;
        Layers = layers;
        Slots = slots;

        int n = slots.Length;
        var coveredBy = new List<int>[n];
        var coversWhom = new List<int>[n];
        var leftNeighbors = new List<int>[n];
        var rightNeighbors = new List<int>[n];
        for (int i = 0; i < n; i++)
        {
            coveredBy[i] = [];
            coversWhom[i] = [];
            leftNeighbors[i] = [];
            rightNeighbors[i] = [];
        }

        int minX = int.MaxValue, maxX = int.MinValue;
        int minY = int.MaxValue, maxY = int.MinValue;
        for (int i = 0; i < n; i++)
        {
            TileSlot a = slots[i];
            if (a.X < minX) minX = a.X;
            if (a.X > maxX) maxX = a.X;
            if (a.Y < minY) minY = a.Y;
            if (a.Y > maxY) maxY = a.Y;

            for (int j = 0; j < n; j++)
            {
                if (i == j) continue;
                TileSlot b = slots[j];
                int dx = b.X - a.X;
                int dy = Math.Abs(b.Y - a.Y);
                if (b.Z > a.Z && Math.Abs(dx) <= 1 && dy <= 1)
                {
                    coveredBy[i].Add(j);
                    coversWhom[j].Add(i);
                }
                else if (b.Z == a.Z && dy <= 1)
                {
                    if (dx == -2) leftNeighbors[i].Add(j);
                    else if (dx == 2) rightNeighbors[i].Add(j);
                }
            }
        }

        MinX = n > 0 ? minX : 0;
        MaxX = n > 0 ? maxX : 0;
        MinY = n > 0 ? minY : 0;
        MaxY = n > 0 ? maxY : 0;

        CoveredBy = new int[n][];
        CoversWhom = new int[n][];
        LeftNeighbors = new int[n][];
        RightNeighbors = new int[n][];
        InitiallyFree = new bool[n];
        InitiallyExposed = new bool[n];

        for (int i = 0; i < n; i++)
        {
            CoveredBy[i] = coveredBy[i].ToArray();
            CoversWhom[i] = coversWhom[i].ToArray();
            LeftNeighbors[i] = leftNeighbors[i].ToArray();
            RightNeighbors[i] = rightNeighbors[i].ToArray();
            InitiallyFree[i] = CoveredBy[i].Length == 0
                && (LeftNeighbors[i].Length == 0 || RightNeighbors[i].Length == 0);
            bool exactCoverAbove = false;
            TileSlot s = slots[i];
            foreach (int c in CoveredBy[i])
            {
                if (slots[c].X == s.X && slots[c].Y == s.Y)
                {
                    exactCoverAbove = true;
                    break;
                }
            }
            InitiallyExposed[i] = !exactCoverAbove;
        }

        TransitiveBuriedCount = ComputeTransitiveBuried(n, CoversWhom);
    }

    public static PuzzleLayout FromSlots(
        string key, string title, string difficulty,
        int width, int height, int layers, TileSlot[] slots, int orderId = 0)
        => new(key, title, difficulty, orderId, width, height, layers, slots);

    public static PuzzleLayout? Parse(string key, byte[] data)
    {
        if (data is null || data.Length < 0x38) return null;
        if (data[0] != (byte)'Y' || data[1] != (byte)'F' || data[2] != (byte)'F' || data[3] != (byte)'I')
            return null;

        int atad = FindTag(data, "ATAD", 24, Math.Min(96, data.Length - 12));
        if (atad < 0) return null;
        int pos = atad + 12;

        if (!TryReadString(data, ref pos, out string difficulty)) return null;
        if (pos + 4 > data.Length) return null;
        int orderId = BitConverter.ToInt32(data, pos);
        pos += 4;
        if (!TryReadString(data, ref pos, out _)) return null; // preview path
        if (!TryReadString(data, ref pos, out string title)) return null;

        if (pos + 7 > data.Length) return null;
        int width = data[pos];
        int height = data[pos + 1];
        int layers = data[pos + 2];
        int tileCount = BitConverter.ToInt32(data, pos + 3);
        pos += 7;

        if (tileCount <= 0 || tileCount > 512 || pos + tileCount * 4 > data.Length) return null;

        var slots = new TileSlot[tileCount];
        for (int i = 0; i < tileCount; i++)
        {
            byte x = data[pos];
            byte y = data[pos + 1];
            byte z = data[pos + 2];
            byte flag = data[pos + 3];
            pos += 4;
            slots[i] = new TileSlot(i, x, y, z, flag);
        }

        string cleanKey = NormalizeKey(key);
        return new PuzzleLayout(cleanKey, string.IsNullOrWhiteSpace(title) ? cleanKey : title,
            difficulty, orderId, width, height, layers, slots);
    }

    public bool IsFree(int slotId, ReadOnlySpan<bool> removed)
    {
        if ((uint)slotId >= (uint)Slots.Length || removed[slotId]) return false;
        foreach (int c in CoveredBy[slotId])
            if (!removed[c]) return false;
        bool leftBlocked = false;
        foreach (int l in LeftNeighbors[slotId])
            if (!removed[l]) { leftBlocked = true; break; }
        if (!leftBlocked) return true;
        foreach (int r in RightNeighbors[slotId])
            if (!removed[r]) return false;
        return true;
    }

    internal static string NormalizeKey(string raw)
    {
        string name = raw.Replace('\\', '/');
        int slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        if (name.EndsWith(".puzzle", StringComparison.OrdinalIgnoreCase))
            name = name[..^7];
        return name.Trim().ToLowerInvariant();
    }

    private static int[] ComputeTransitiveBuried(int n, int[][] coversWhom)
    {
        var counts = new int[n];
        var visited = new bool[n];
        var stack = new Stack<int>(32);
        for (int i = 0; i < n; i++)
        {
            if (coversWhom[i].Length == 0) continue;
            Array.Clear(visited);
            int total = 0;
            stack.Clear();
            foreach (int child in coversWhom[i])
            {
                if (!visited[child])
                {
                    visited[child] = true;
                    stack.Push(child);
                }
            }
            while (stack.Count > 0)
            {
                int cur = stack.Pop();
                total++;
                foreach (int next in coversWhom[cur])
                {
                    if (!visited[next])
                    {
                        visited[next] = true;
                        stack.Push(next);
                    }
                }
            }
            counts[i] = total;
        }
        return counts;
    }

    private static int FindTag(byte[] data, string tag, int start, int end)
    {
        for (int i = start; i <= end; i++)
        {
            if (data[i] == (byte)tag[0] && data[i + 1] == (byte)tag[1]
                && data[i + 2] == (byte)tag[2] && data[i + 3] == (byte)tag[3])
                return i;
        }
        return -1;
    }

    private static bool TryReadString(byte[] data, ref int pos, out string value)
    {
        value = string.Empty;
        if (pos + 2 > data.Length) return false;
        int len = BitConverter.ToUInt16(data, pos);
        pos += 2;
        if (pos + len > data.Length) return false;
        value = Encoding.UTF8.GetString(data, pos, len);
        pos += len;
        return true;
    }
}

internal static class PuzzleCatalog
{
    private static readonly object Gate = new();
    private static Dictionary<string, PuzzleLayout>? byKey;
    private static Dictionary<string, PuzzleLayout>? byTitle;
    private static PuzzleLayout[]? all;

    public static PuzzleLayout[] GetAll()
    {
        EnsureLoaded();
        return all!;
    }

    public static bool TryGetByKey(string key, out PuzzleLayout? layout)
    {
        EnsureLoaded();
        return byKey!.TryGetValue(PuzzleLayout.NormalizeKey(key), out layout);
    }

    public static bool TryGetByTitle(string title, out PuzzleLayout? layout)
    {
        EnsureLoaded();
        string trimmed = title.Trim();
        if (byTitle!.TryGetValue(trimmed, out layout)) return true;
        return byKey!.TryGetValue(PuzzleLayout.NormalizeKey(trimmed), out layout);
    }

    private static void EnsureLoaded()
    {
        if (all is not null) return;
        lock (Gate)
        {
            if (all is not null) return;
            var keyMap = new Dictionary<string, PuzzleLayout>(StringComparer.OrdinalIgnoreCase);
            var titleMap = new Dictionary<string, PuzzleLayout>(StringComparer.OrdinalIgnoreCase);

            // 1. Built-in puzzles from data-*.archive
            foreach (var (name, data) in GameArchive.ReadAllMatching(
                n => n.StartsWith("puzzles/", StringComparison.OrdinalIgnoreCase)
                    && n.EndsWith(".puzzle", StringComparison.OrdinalIgnoreCase)))
            {
                if (PuzzleLayout.Parse(name, data) is { } layout)
                    Register(keyMap, titleMap, layout);
            }

            // 2. Downloaded puzzle archives from LocalState\Cache\dlfiles\puzzles\
            string? dlCache = GameArchive.FindDownloadCache();
            if (dlCache is not null)
            {
                string puzzlesDir = Path.Combine(dlCache, "puzzles");
                if (Directory.Exists(puzzlesDir))
                {
                    IEnumerable<string> files;
                    try { files = Directory.EnumerateFiles(puzzlesDir, "*.archive"); }
                    catch (IOException) { files = []; }
                    catch (UnauthorizedAccessException) { files = []; }

                    foreach (string file in files)
                    {
                        var hit = GameArchive.ReadFirstFromArchiveFile(
                            file, n => n.EndsWith(".puzzle", StringComparison.OrdinalIgnoreCase));
                        if (hit is { } entry && PuzzleLayout.Parse(entry.Name, entry.Data) is { } layout)
                            Register(keyMap, titleMap, layout);
                    }
                }
            }

            byKey = keyMap;
            byTitle = titleMap;
            all = keyMap.Values.OrderBy(l => l.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    private static void Register(
        Dictionary<string, PuzzleLayout> keyMap,
        Dictionary<string, PuzzleLayout> titleMap,
        PuzzleLayout layout)
    {
        keyMap[layout.Key] = layout;
        if (!string.IsNullOrWhiteSpace(layout.Title))
            titleMap[layout.Title] = layout;
    }
}
