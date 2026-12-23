using MahjongPilot.Recognition;

namespace MahjongPilot;

internal sealed record Settings(Theme Theme, TileStyle Style, GameMode Mode, bool DryRun, bool Hints,
    int MaxMoves, int Backtracks, bool Activate = false, int TimeoutSeconds = 20, int Restarts = 10,
    bool Shuffle = false, bool SecondChance = false, bool McAssist = false)
{
    public static Settings Parse(string[] args, bool defaultActivate = false, int defaultBacktracks = 48, int defaultRestarts = 10)
    {
        Theme theme = Theme.Auto;
        // Keep the published/default runner on the fixed standard tile layout.
        // Auto style can infer a different scale after a board animation and is
        // unsuitable when the game window must never be zoomed by the solver.
        TileStyle style = TileStyle.Standard;
        GameMode mode = GameMode.Auto;
        bool dryRun = false, hints = false, shuffle = false, secondChance = false, mcAssist = false;
        bool? activate = null;
        int maxMoves = 450, backtracks = defaultBacktracks, timeoutSeconds = 20, restarts = defaultRestarts;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < args.Length; i++)
        {
            string option = args[i].ToLowerInvariant();
            if (!seen.Add(option)) throw new ArgumentException($"Repeated option {option}.");
            if (option == "--dry-run")
            {
                dryRun = true;
                continue;
            }

            if (option == "--hints")
            {
                hints = true;
                continue;
            }
            if (option == "--shuffle")
            {
                shuffle = true;
                continue;
            }
            if (option == "--second-chance")
            {
                secondChance = true;
                continue;
            }
            if (option == "--mc-assist")
            {
                mcAssist = true;
                continue;
            }

            if (option == "--activate")
            {
                if (activate == false) throw new ArgumentException("--activate and --no-activate cannot be used together.");
                activate = true;
                continue;
            }

            if (option == "--no-activate")
            {
                if (activate == true) throw new ArgumentException("--activate and --no-activate cannot be used together.");
                activate = false;
                continue;
            }

            string value = ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {option}.");
            switch (option)
            {
                case "--theme": theme = ReadEnum<Theme>(value); break;
                case "--style": style = ReadEnum<TileStyle>(value); break;
                case "--mode": mode = ReadEnum<GameMode>(value); break;
                case "--max-moves": maxMoves = ReadInteger(value, 1, 1000, option); break;
                case "--backtracks": backtracks = ReadInteger(value, 0, 100, option); break;
                case "--restarts": restarts = ReadInteger(value, 0, 100, option); break;
                case "--timeout-seconds": timeoutSeconds = ReadInteger(value, 1, 300, option); break;
                default: throw new ArgumentException($"Unknown option {option}.");
            }
        }

        return new Settings(theme, style, mode, dryRun, hints, maxMoves, backtracks,
            activate ?? (defaultActivate && !dryRun), timeoutSeconds, restarts, shuffle || secondChance, secondChance, mcAssist);
    }

    private static T ReadEnum<T>(string value) where T : struct, Enum
    {
        foreach (T choice in Enum.GetValues<T>())
            if (choice.ToString().Equals(value.Replace("-", ""), StringComparison.OrdinalIgnoreCase)) return choice;
        throw new ArgumentException($"Unknown {typeof(T).Name} value {value}.");
    }

    private static int ReadInteger(string value, int min, int max, string option)
        => int.TryParse(value, out int result) && result >= min && result <= max ? result
            : throw new ArgumentException($"{option} must be between {min} and {max}.");
}
