using System.Text;

namespace MahjongPilot.Recognition;

internal sealed record DealTile(
    int Id, int X, int Y, int Z,
    byte Suit, byte Rank,
    FaceKind Kind, string? Name,
    int? LightningGroup = null, int? LightningMovesLeft = null);

internal sealed record DailyChallengeDeal(
    DateOnly Date,
    int IndexInDay,
    string PuzzleKey,
    GameMode Mode,
    string Difficulty,
    int SpecialPairCount,
    int TimeLimitSeconds,
    int TargetScore,
    int TargetMatches,
    int Width,
    int Height,
    int Layers,
    DealTile[] Tiles)
{
    public PuzzleLayout ToPuzzleLayout()
    {
        var slots = new TileSlot[Tiles.Length];
        for (int i = 0; i < Tiles.Length; i++)
            slots[i] = new TileSlot(i, Tiles[i].X, Tiles[i].Y, Tiles[i].Z);
        return PuzzleLayout.FromSlots(PuzzleKey, PuzzleKey, Difficulty, Width, Height, Layers, slots);
    }
}

internal sealed record MonthlyChallengeMonth(int Year, int Month, DailyChallengeDeal[] Deals);

internal static class MonthlyChallengeArchive
{
    private static readonly string[] BambooNames = ["一条", "二条", "三条", "四条", "五条", "六条", "七条", "八条", "九条"];
    private static readonly string[] DotNames = ["一筒", "二筒", "三筒", "四筒", "五筒", "六筒", "七筒", "八筒", "九筒"];
    private static readonly string[] CharacterNames = ["一萬", "二萬", "三萬", "四萬", "五萬", "六萬", "七萬", "八萬", "九萬"];
    private static readonly string[] WindNames = ["北", "西", "南", "東"];
    private static readonly string[] FlowerNames = ["梅", "兰", "菊", "竹"];
    private static readonly string[] SeasonNames = ["夏", "冬", "秋", "春"];
    private static readonly string[] DragonNames = ["發", "中", "白"];

    private static readonly object Gate = new();
    private static readonly Dictionary<(int Year, int Month), MonthlyChallengeMonth?> Cache = [];

    public static bool TryGetMonth(int year, int month, out MonthlyChallengeMonth? data)
    {
        var key = (year, month);
        lock (Gate)
        {
            if (Cache.TryGetValue(key, out data))
                return data is not null;
        }

        MonthlyChallengeMonth? loaded = LoadMonth(year, month);
        lock (Gate)
        {
            Cache[key] = loaded;
        }
        data = loaded;
        return data is not null;
    }

    public static bool TryGetDeal(DateOnly date, GameMode mode, out DailyChallengeDeal? deal)
    {
        deal = null;
        if (!TryGetMonth(date.Year, date.Month, out MonthlyChallengeMonth? month) || month is null)
            return false;
        deal = month.Deals.FirstOrDefault(d => d.Date == date && d.Mode == mode);
        return deal is not null;
    }

    public static (FaceKind Kind, string? Name, int? LightningGroup) MapSuitRank(byte suit, byte rank)
    {
        return suit switch
        {
            0 when rank < BambooNames.Length => (FaceKind.Regular, BambooNames[rank], null),
            1 when rank < DotNames.Length => (FaceKind.Regular, DotNames[rank], null),
            2 when rank < CharacterNames.Length => (FaceKind.Regular, CharacterNames[rank], null),
            3 when rank < WindNames.Length => (FaceKind.Regular, WindNames[rank], null),
            4 when rank < FlowerNames.Length => (FaceKind.Green, FlowerNames[rank], null),
            5 when rank < SeasonNames.Length => (FaceKind.Amber, SeasonNames[rank], null),
            6 when rank < DragonNames.Length => (FaceKind.Regular, DragonNames[rank], null),
            7 => (FaceKind.Lightning, null, rank),
            8 => (FaceKind.Gold, null, null),
            _ => (FaceKind.Dark, null, null)
        };
    }

    public static MonthlyChallengeMonth? Parse(byte[] mc)
    {
        if (mc is null || mc.Length < 0x40) return null;
        if (mc[0] != (byte)'Y' || mc[1] != (byte)'F' || mc[2] != (byte)'F' || mc[3] != (byte)'I')
            return null;

        int atad = FindTag(mc, "ATAD", 24, Math.Min(96, mc.Length - 12));
        if (atad < 0) return null;
        int atadLen = BitConverter.ToInt32(mc, atad + 8);
        int atadPayload = atad + 12;
        int pos = atadPayload;
        if (atadLen <= 0 || atadPayload + atadLen > mc.Length) return null;

        if (pos + 8 > mc.Length) return null;
        int year = BitConverter.ToUInt16(mc, pos);
        int month = BitConverter.ToUInt16(mc, pos + 2);
        int dayCount = BitConverter.ToInt32(mc, pos + 4);
        pos += 8;

        if (year < 2000 || year > 2100 || month is < 1 or > 12 || dayCount is < 1 or > 31)
            return null;
        if (pos + dayCount * 4 + 4 > mc.Length) return null;

        var dayRanges = new (int Start, int Count)[dayCount];
        for (int d = 0; d < dayCount; d++)
        {
            int start = BitConverter.ToUInt16(mc, pos);
            int count = BitConverter.ToUInt16(mc, pos + 2);
            dayRanges[d] = (start, count);
            pos += 4;
        }

        int chalCount = BitConverter.ToInt32(mc, pos);
        pos += 4;
        if (chalCount <= 0 || chalCount > 512) return null;

        var puzzleKeys = new string[chalCount];
        for (int i = 0; i < chalCount; i++)
        {
            if (!TryReadString(mc, ref pos, out string key)) return null;
            puzzleKeys[i] = PuzzleLayout.NormalizeKey(key);
        }

        int fedg = atadPayload + atadLen;
        if (fedg + 12 > mc.Length || !HasTag(mc, fedg, "FEDG")) return null;
        int fedgLen = BitConverter.ToInt32(mc, fedg + 8);
        int fedgPayload = fedg + 12;
        if (fedgLen <= 0 || fedgPayload + fedgLen > mc.Length) return null;

        var modes = new GameMode[chalCount];
        var diffs = new string[chalCount];
        var v1s = new int[chalCount];
        var v2s = new int[chalCount];
        var v3s = new int[chalCount];
        var v4s = new int[chalCount];

        pos = fedgPayload;
        for (int i = 0; i < chalCount; i++)
        {
            if (!TryReadString(mc, ref pos, out string modeStr)) return null;
            if (!TryReadString(mc, ref pos, out string diffStr)) return null;
            if (pos + 16 > fedgPayload + fedgLen) return null;
            modes[i] = ParseMode(modeStr);
            diffs[i] = diffStr;
            v1s[i] = BitConverter.ToInt32(mc, pos);
            v2s[i] = BitConverter.ToInt32(mc, pos + 4);
            v3s[i] = BitConverter.ToInt32(mc, pos + 8);
            v4s[i] = BitConverter.ToInt32(mc, pos + 12);
            pos += 16;
        }

        int hcsb = fedgPayload + fedgLen;
        if (hcsb + 12 > mc.Length || !HasTag(mc, hcsb, "HCSB")) return null;
        int hcsbLen = BitConverter.ToInt32(mc, hcsb + 8);
        int hcsbEnd = hcsb + 12 + hcsbLen;
        if (hcsbLen <= 0 || hcsbEnd > mc.Length) return null;

        // Map challenge index -> (date, indexInDay)
        var dateByChal = new (DateOnly Date, int IndexInDay)[chalCount];
        for (int d = 0; d < dayCount; d++)
        {
            var date = new DateOnly(year, month, Math.Min(d + 1, DateTime.DaysInMonth(year, month)));
            var (start, count) = dayRanges[d];
            for (int k = 0; k < count && start + k < chalCount; k++)
                dateByChal[start + k] = (date, k);
        }

        var deals = new DailyChallengeDeal[chalCount];
        pos = hcsb + 12;
        for (int bi = 0; bi < chalCount; bi++)
        {
            if (pos + 7 > hcsbEnd) return null;
            int w = mc[pos];
            int h = mc[pos + 1];
            int z = mc[pos + 2];
            int tileCount = BitConverter.ToInt32(mc, pos + 3);
            pos += 7;
            if (tileCount < 0 || tileCount > 512 || pos + tileCount * 5 + 4 > hcsbEnd) return null;

            var tiles = new DealTile[tileCount];
            var indexByPos = new Dictionary<(int X, int Y, int Z), int>(tileCount);
            for (int t = 0; t < tileCount; t++)
            {
                byte tx = mc[pos];
                byte ty = mc[pos + 1];
                byte tz = mc[pos + 2];
                byte suit = mc[pos + 3];
                byte rank = mc[pos + 4];
                pos += 5;

                var (kind, name, ltGroup) = MapSuitRank(suit, rank);
                tiles[t] = new DealTile(t, tx, ty, tz, suit, rank, kind, name, ltGroup, null);
                indexByPos[(tx, ty, tz)] = t;
            }

            int spCount = BitConverter.ToInt32(mc, pos);
            pos += 4;
            if (spCount < 0 || spCount > 256 || pos + spCount * 7 > hcsbEnd) return null;

            for (int si = 0; si < spCount; si++)
            {
                byte sx = mc[pos];
                byte sy = mc[pos + 1];
                byte sz = mc[pos + 2];
                int spVal = BitConverter.ToInt32(mc, pos + 3);
                pos += 7;

                if (indexByPos.TryGetValue((sx, sy, sz), out int tileIdx)
                    && tiles[tileIdx].Kind == FaceKind.Lightning && spVal > 0)
                {
                    tiles[tileIdx] = tiles[tileIdx] with { LightningMovesLeft = spVal };
                }
            }

            var (dealDate, idxInDay) = dateByChal[bi];
            deals[bi] = new DailyChallengeDeal(
                dealDate, idxInDay, puzzleKeys[bi], modes[bi], diffs[bi],
                v1s[bi], v2s[bi], v3s[bi], v4s[bi], w, h, z, tiles);
        }

        return new MonthlyChallengeMonth(year, month, deals);
    }

    private static MonthlyChallengeMonth? LoadMonth(int year, int month)
    {
        // 1. Prefer LocalState\Cache\dlfiles\monthchallenges\ (includes 2026+ and latest updates)
        string? dlCache = GameArchive.FindDownloadCache();
        if (dlCache is not null)
        {
            string mcDir = Path.Combine(dlCache, "monthchallenges");
            if (Directory.Exists(mcDir))
            {
                string tag = $"{year:0000}-{month:00}";
                string? archiveFile = null;
                try
                {
                    archiveFile = Directory.EnumerateFiles(mcDir, $"monthchall*enges-{tag}-*.archive")
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }

                if (archiveFile is not null)
                {
                    var hit = GameArchive.ReadFirstFromArchiveFile(
                        archiveFile, n => n.EndsWith(".mc", StringComparison.OrdinalIgnoreCase));
                    if (hit is { } entry && Parse(entry.Data) is { } parsed)
                        return parsed;
                }
            }
        }

        // 2. Fallback to built-in data-*.archive (2016–2025)
        string builtInEntry = $"monthchallenges/monthchallenges-{year:0000}/monthchallenges-{year:0000}-{month:00}.mc";
        byte[]? builtIn = GameArchive.Read(builtInEntry);
        return builtIn is not null ? Parse(builtIn) : null;
    }

    private static GameMode ParseMode(string mode) => mode switch
    {
        "ClearBoard" => GameMode.DailyClassic,
        "GoldenTiles" => GameMode.GoldenTiles,
        "LightningTiles" => GameMode.LightningTiles,
        "Matches" => GameMode.MatchAttack,
        "Scoring" => GameMode.ScoreAttack,
        _ => GameMode.Auto
    };

    private static bool HasTag(byte[] data, int pos, string tag)
        => pos >= 0 && pos + 4 <= data.Length
            && data[pos] == (byte)tag[0] && data[pos + 1] == (byte)tag[1]
            && data[pos + 2] == (byte)tag[2] && data[pos + 3] == (byte)tag[3];

    private static int FindTag(byte[] data, string tag, int start, int end)
    {
        for (int i = start; i <= end; i++)
            if (HasTag(data, i, tag)) return i;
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
