namespace MahjongPilot.Recognition;

internal enum ClassicDifficulty { Easy, Medium, Hard, Expert }

// The six-column selection page uses localized names. The .puzzle titles are
// English, and neither their alphabetical order nor OrderId alone matches the UI.
internal sealed record ClassicLayout(ClassicDifficulty Difficulty, int Number, string Name, string Key)
{
    public const int Columns = 6;
    public int Row => (Number - 1) / Columns;
    public int Column => (Number - 1) % Columns;

    private static readonly ClassicLayout[][] Pages =
    [
        Page(ClassicDifficulty.Easy,
            ("领结", "bowtie"), ("环形", "circular"), ("队形", "formation"), ("连接", "linked"), ("纸娃娃", "paperdoll"), ("筏", "rafts"),
            ("信号", "signals"), ("超新星", "supernova"), ("海龟", "turtle"), ("扑克接龙", "tri_peak"), ("竞技场", "colliseum"), ("经典堡垒", "classic_fortress"),
            ("障碍物", "bumps"), ("王冠", "crown"), ("拇指朝上和拇指朝下", "thumbup_thumbdown"), ("101", "101"), ("版权", "copyright"), ("八字胡", "moustache"),
            ("水果软糖", "starburst"), ("对称", "symmetry"), ("叶子", "leaf"), ("猫", "cat"), ("同心圆", "concentric"), ("规划", "planning"),
            ("级", "tiers"), ("墙", "walls"), ("资本 X", "capitalx"), ("蚯蚓", "earthworms"), ("反转", "inverse"), ("淹没", "submerged"),
            ("螺旋", "helix"), ("打结", "knotted"), ("干扰", "interference"), ("象限", "quadrants"), ("卷发", "curls"), ("排行榜", "ladders"),
            ("错位", "misaligned"), ("螺旋", "spirals"), ("弹弓", "slingshot")),
        Page(ClassicDifficulty.Medium,
            ("扣", "buckles"), ("挂绳", "lanyards"), ("循环", "loop"), ("鲨鱼", "shark"), ("十字线", "crosshair"), ("盾牌", "shield"),
            ("大都市", "metropolis"), ("蝴蝶", "butterfly"), ("咖啡杯", "coffee_cups"), ("耳朵", "ears"), ("耳机", "headphones"), ("狼面具", "wolf_mask"),
            ("领结", "bow"), ("无限", "infinite"), ("威猛", "mighty"), ("山", "mountain"), ("天际线", "skyline"), ("困", "sleepy"),
            ("塔", "tower"), ("阴阳", "yinyang"), ("南瓜灯", "jackolantern"), ("太妃糖", "taffy"), ("花格", "lattice"), ("环", "rings"),
            ("山洞", "cavern"), ("杯", "mug"), ("电路", "circuitry"), ("下巴", "jaws"), ("直", "straightened")),
        Page(ClassicDifficulty.Hard,
            ("帧", "frame"), ("小丑", "jester"), ("重叠", "overlaps"), ("奖杯", "trophy"), ("鹦鹉螺", "nautilus"), ("高级堡垒", "advanced_fortress"),
            ("交叉", "crossing"), ("火车", "train"), ("按键", "keys"), ("标出点", "marks_the_spot"), ("角度", "angles"), ("狗", "dog"),
            ("哑铃", "dumbell"), ("潜望镜", "periscope"), ("解锁", "unlock"), ("波浪", "waves"), ("狼蛛", "tarantula"), ("塔架", "gantry"),
            ("海盗船", "pirateship"), ("山脊", "ridges"), ("刺钉", "spikes"), ("三角形", "triangles"), ("压花", "embossed"), ("云朵", "clouds"),
            ("三明治", "sandwich")),
        Page(ClassicDifficulty.Expert,
            ("战士", "fighter"), ("流动", "flowing"), ("半球", "hemispheres"), ("楔子", "wedge"), ("龙", "classic_dragon"), ("复杂", "complex"),
            ("鳐鱼", "ray"), ("荆棘", "bramble"), ("小孔", "holes"), ("金字塔", "ziggurat"), ("幻觉", "illusion"), ("波浪", "wave"),
            ("痛苦", "painful"), ("球体", "sphere"), ("旗帜", "flag"), ("飘浮", "levitation"), ("连接", "connections"), ("浅碟", "saucer"))
    ];

    private static ClassicLayout[] Page(ClassicDifficulty difficulty, params (string Name, string Key)[] entries)
        => entries.Select((entry, i) => new ClassicLayout(difficulty, i + 1, entry.Name, entry.Key)).ToArray();

    private static readonly ClassicLayout[] All = Pages.SelectMany(page => page).ToArray();

    public static IReadOnlyList<ClassicLayout> For(ClassicDifficulty? difficulty)
        => difficulty is { } level ? Pages[(int)level] : All;

    public static ClassicDifficulty ParseDifficulty(string value) => value.Trim().ToLowerInvariant() switch
    {
        "easy" or "简单" => ClassicDifficulty.Easy,
        "medium" or "中等" => ClassicDifficulty.Medium,
        "hard" or "困难" => ClassicDifficulty.Hard,
        "expert" or "专家" => ClassicDifficulty.Expert,
        _ => throw new ArgumentException("Use --difficulty easy, medium, hard or expert.")
    };

    public bool MatchesName(string name) => Name.Replace(" ", "").Equals(name.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)
        || (Key == "ray" && name == "鳄鱼"); // Legacy expert reports.

    public static ClassicLayout Resolve(ClassicDifficulty? difficulty, string value)
    {
        var page = For(difficulty);
        string query = value.Trim();
        // "101" is the name of easy layout 16.
        var matches = page.Where(l => l.MatchesName(query) || l.Key.Equals(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 1) return matches[0];
        if (matches.Length > 1)
            throw new ArgumentException($"Ambiguous layout '{value}'. Use "
                + string.Join(" or ", matches.Select(l => $"--layout {l.Key} ({l.Difficulty} #{l.Number})")) + ".");
        if (int.TryParse(query, out int number))
        {
            if (difficulty is null) throw new ArgumentException("Layout numbers require --difficulty. Use classic --list to find a name or key.");
            if (number >= 1 && number <= page.Count) return page[number - 1];
        }
        string filter = difficulty is { } level ? $" --difficulty {level.ToString().ToLowerInvariant()}" : "";
        throw new ArgumentException($"Unknown layout '{value}'. Run classic{filter} --list.");
    }
}
