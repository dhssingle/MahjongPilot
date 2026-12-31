using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed class ClassicCommand(WindowsDesktop desktop, GameNavigator navigator, RunControl control,
    Settings settings, string directory, CancellationToken token)
{
    private const string Usage = """
        Usage: MahjongPilot classic --layout NAME|KEY [...] [--repeat N] [options]
               MahjongPilot classic (--difficulty easy|medium|hard|expert | --expert) [--layout NAME|KEY|NUMBER ...]
               [--repeat N] [--strict-order] [--output DIR] [--resume] [--second-chance]
               [--activate | --no-activate] [--timeout-seconds N] [--theme THEME] [--style STYLE]
               [--max-moves N] [--backtracks N] [--restarts N]
        MahjongPilot classic --list [--difficulty easy|medium|hard|expert] [--layout ...] [--repeat N]
        A unique name or key selects the difficulty automatically. Numbers are local to each difficulty.
        Separate layouts with spaces or commas, or repeat --layout. Order and duplicates are preserved.
        --repeat N plays the entire sequence N times in total (default 1). Append :N to repeat one entry.
        Example: classic --layout butterfly:2 turtle --repeat 3 plays Butterfly, Butterfly, Turtle for 3 rounds.
        Up to 10000 games per run. --restarts controls retries within each game.
        Use --list to preview the order. Without --layout, plays the entire selected difficulty.
        --strict-order stops after saving the first unfinished game when retries run out.
        Example: classic --difficulty hard --strict-order --output hard-run (add --resume to continue).
        Each entry starts a fresh deal. F8 pauses or resumes, Esc stops.
        """;

    internal static List<Result> ReadReport(string report)
        => JsonSerializer.Deserialize(File.ReadAllText(report), ReportJson.Default.ClassicResults) ?? [];
    private readonly HudReader hud = new();
    private readonly TimeSpan timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);

    internal sealed record Result(int Number, string Layout, bool Won, int Deals, int Moves, int UndonePairs,
        int Shuffles, string? Screenshot, string? Reason, string Difficulty = "expert", int Occurrence = 1);

    internal sealed record Options(ClassicLayout[] Layouts, bool List, bool Resume, string? Output, Settings Settings,
        bool StrictOrder);

    internal static Options Parse(string[] args)
    {
        ClassicDifficulty? difficulty = null;
        int? repeat = null;
        bool resume = false, list = false, strictOrder = false;
        string? output = null;
        var selectors = new List<string>();
        var options = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => i + 1 < args.Length && !args[i + 1].StartsWith("--") && !string.IsNullOrWhiteSpace(args[i + 1])
                ? args[++i] : throw new ArgumentException($"Missing value for {args[i]}.");
            switch (args[i].ToLowerInvariant())
            {
                case "--expert" when difficulty is null: difficulty = ClassicDifficulty.Expert; break;
                case "--difficulty" when difficulty is null: difficulty = ClassicLayout.ParseDifficulty(Value()); break;
                case "--repeat" when repeat is null: repeat = ReadCount(Value(), "--repeat"); break;
                case "--layout":
                    do
                    {
                        foreach (string part in Value().Split([',', '，'], StringSplitOptions.TrimEntries))
                        {
                            if (part.Length == 0) throw new ArgumentException("Empty layout in --layout.");
                            selectors.Add(part);
                        }
                    } while (i + 1 < args.Length && !args[i + 1].StartsWith("--"));
                    break;
                case "--list" when !list: list = true; break;
                case "--strict-order" when !strictOrder: strictOrder = true; break;
                case "--resume" when !resume: resume = true; break;
                case "--output" when output is null: output = Value(); break;
                case "--difficulty" or "--expert" or "--repeat" or "--list" or "--strict-order" or "--resume" or "--output":
                    throw new ArgumentException($"Repeated or conflicting option {args[i]}.");
                default: options.Add(args[i]); break;
            }
        }
        if (list && (resume || output is not null || options.Count > 0)) throw new ArgumentException(Usage);
        if (!list && difficulty is null && selectors.Count == 0) throw new ArgumentException(Usage);
        if (resume && output is null) throw new ArgumentException("--resume requires --output DIR.");
        var settings = Settings.Parse(options.ToArray(), defaultActivate: true, defaultBacktracks: 4, defaultRestarts: 3);
        if (settings.DryRun || settings.Mode is not (GameMode.Auto or GameMode.Classic)) throw new ArgumentException(Usage);
        settings = settings with { Mode = GameMode.Classic, Hints = true, Shuffle = true };
        var layouts = ExpandLayouts(difficulty, selectors, repeat ?? 1);
        return new(layouts, list, resume, output, settings, strictOrder);
    }

    private static int ReadCount(string value, string option)
        => int.TryParse(value, out int count) && count > 0 ? count
            : throw new ArgumentException($"{option} requires a positive integer.");

    private static ClassicLayout[] ExpandLayouts(ClassicDifficulty? difficulty, IReadOnlyList<string> selectors, int repeat)
    {
        const int maxGames = 10_000;
        int roundLimit = maxGames / repeat;
        var round = new List<ClassicLayout>();
        if (selectors.Count == 0)
            foreach (var layout in ClassicLayout.For(difficulty)) Add(layout, 1);

        foreach (string selector in selectors)
        {
            string[] parts = selector.Split([':', '：'], 2, StringSplitOptions.TrimEntries);
            var layout = ClassicLayout.Resolve(difficulty, parts[0]);
            int count = parts.Length == 1 ? 1 : ReadCount(parts[1], $"Repeat count for '{parts[0]}'");
            Add(layout, count);
        }
        return Enumerable.Repeat(round, repeat).SelectMany(items => items).ToArray();

        void Add(ClassicLayout layout, int count)
        {
            if (count > roundLimit - round.Count)
                throw new ArgumentException($"A classic run can contain at most {maxGames} games.");
            round.AddRange(Enumerable.Repeat(layout, count));
        }
    }

    internal sealed record RunItem(ClassicLayout Layout, int Occurrence)
    {
        public string Difficulty => Layout.Difficulty.ToString().ToLowerInvariant();
        public string FileStem => $"{Layout.Number:00}-{Layout.Name}" + (Occurrence == 1 ? "" : $"-repeat-{Occurrence}");

        private bool Matches(Result result) => result.Number == Layout.Number && result.Occurrence == Occurrence
            && Difficulty.Equals(result.Difficulty, StringComparison.OrdinalIgnoreCase) && Layout.MatchesName(result.Layout);

        public bool HasWon(IEnumerable<Result> results) => results.Any(result => result.Won && Matches(result));

        public void Record(List<Result> results, bool won, int deals, int moves, int undos, int shuffles,
            string? screenshot, string? reason)
        {
            var result = new Result(Layout.Number, Layout.Name, won, deals, moves, undos, shuffles, screenshot,
                won ? null : reason, Difficulty, Occurrence);
            int index = results.FindIndex(Matches);
            if (index < 0) results.Add(result);
            else results[index] = result;
        }
    }

    internal static RunItem[] BuildQueue(IEnumerable<ClassicLayout> layouts)
    {
        var counts = new Dictionary<ClassicLayout, int>();
        var queue = new List<RunItem>();
        foreach (var layout in layouts)
        {
            int occurrence = counts.GetValueOrDefault(layout) + 1;
            counts[layout] = occurrence;
            queue.Add(new(layout, occurrence));
        }
        return queue.ToArray();
    }

    public static int Run(string[] args, CancellationToken token)
    {
        if (args is ["--help" or "-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }
        var (layouts, list, resume, output, settings, strictOrder) = Parse(args);
        if (list)
        {
            foreach (var item in layouts)
                Console.WriteLine($"{item.Difficulty.ToString().ToLowerInvariant(),-7} {item.Number:00}  {item.Key,-20} {item.Name}");
            return 0;
        }
        var queue = BuildQueue(layouts);
        var difficulties = queue.Select(item => item.Difficulty).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string label = difficulties.Count == 1 ? queue[0].Difficulty : "mixed";
        string directory = Path.GetFullPath(output ?? Path.Combine(Path.GetTempPath(), "mahjong-sweep", $"classic-{DateTime.Now:yyyyMMdd-HHmmss}"));
        string report = Path.Combine(directory, "classic-report.json");
        if (!resume && File.Exists(report)) throw new ArgumentException("A classic run already exists in that output directory. Use a new directory or --resume.");
        List<Result> results = resume ? ReadReport(report) : [];
        if (results.Count > 0 && !results.Any(entry => difficulties.Contains(entry.Difficulty)))
            throw new ArgumentException("The classic report is for another difficulty. Use a separate output directory.");
        if (queue.All(item => item.HasWon(results)))
        {
            Console.WriteLine($"Classic {label}: {queue.Length}/{queue.Length} already won. Report: {report}");
            return 0;
        }
        Directory.CreateDirectory(directory);
        string routeDirectory = Path.Combine(directory, "route-memory");
        DeadEndMemory.CleanupRouteMemory(routeDirectory, TimeSpan.FromDays(30),
            maxFiles: 256, logger: Console.Error.WriteLine);
        var desktop = new WindowsDesktop();
        using var control = new RunControl(Console.Error, token);
        TimeSpan timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
        var window = desktop.WaitForGame(timeout, token, activate: settings.Activate);
        var navigator = new GameNavigator(desktop, window.Handle, new GameTextReader(), timeout, token, control, settings.Activate);
        Console.Error.WriteLine($"Classic {label} run. F8 pauses or resumes, Esc stops. Report: {report}");
        var command = new ClassicCommand(desktop, navigator, control, settings, directory, token);
        return RunLayouts(queue, label, results, report, strictOrder, command.PlayLayout);
    }

    internal static int RunLayouts(RunItem[] queue, string label, List<Result> results, string report,
        bool strictOrder, Action<RunItem, string, List<Result>> playLayout)
    {
        for (int i = 0; i < queue.Length; i++)
        {
            RunItem item = queue[i];
            if (item.HasWon(results)) continue;
            var layout = item.Layout;
            string progress = $"[{i + 1}/{queue.Length}] {item.Difficulty} {layout.Number:00} {layout.Name}";
            playLayout(item, progress, results);
            string temporary = report + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(results, ReportJson.Default.ClassicResults));
            File.Move(temporary, report, overwrite: true);
            bool won = item.HasWon(results);
            Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {(won ? "WON" : "UNFINISHED")} {progress}.");
            if (!won && strictOrder)
            {
                Console.Error.WriteLine("Strict order stopped here. Resume with the same selection, --strict-order, --output and --resume.");
                break;
            }
        }
        int wins = queue.Count(item => item.HasWon(results));
        Console.WriteLine($"Classic {label}: {wins}/{queue.Length} won. Report: {report}");
        return wins == queue.Length ? 0 : 2;
    }

    private void PlayLayout(RunItem item, string progress, List<Result> results)
    {
        var layout = item.Layout;
        int moves = 0, undos = 0, shuffles = 0, deals = 0;
        string? reason = null, screenshot = null;
        bool won = false;
        string routeFile = Path.Combine(directory, "route-memory", $"{item.FileStem}.json");
        var memory = DeadEndMemory.Load(routeFile, Console.Error.WriteLine);
        while (!won && deals <= settings.Restarts)
        {
            deals++;
            Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {progress}, deal {deals}.");
            try
            {
                OpenFreshDeal(layout);
            }
            catch (InvalidOperationException error)
            {
                reason = error.Message;
                Console.Error.WriteLine(reason);
                Save(item, $"navigation-{deals}");
                continue;
            }
            Save(item, $"deal-{deals}");

            int misses = 0, dealMoves = 0;
            var budget = new GamePlayer.ClassicBudget(settings.Backtracks);
            PuzzleCatalog.TryGetByKey(layout.Key, out PuzzleLayout? layout3D);
            for (int pass = 0; pass < 8 && misses < 2; pass++)
            {
                var (position, _) = navigator.Observe();
                var player = new GamePlayer(desktop, position, settings with { MaxMoves = settings.MaxMoves - dealMoves },
                    token, control, memory, carriedClassicBudget: budget, knownLayout: layout3D);
                int exitCode;
                try { exitCode = player.Run(); }
                catch (Exception error) when (error is GameWindowFocusException or GameInputBusyException or HudNotFoundException)
                {
                    Console.Error.WriteLine(error.Message);
                    exitCode = 2;
                }
                moves += player.AppliedMoves;
                dealMoves += player.AppliedMoves;
                undos += player.UndonePairs;
                shuffles += player.Shuffles;
                if (exitCode == 0 || IsWin(navigator.Read()))
                {
                    var result = Drive(IsWin, ClassicScreen.LevelUp, "recognize the victory result", optional: true);
                    if (result is not null)
                    {
                        screenshot = Save(item, "win");
                        DeadEndMemory.DeleteRouteMemoryFile(routeFile, Console.Error.WriteLine);
                        won = true;
                        break;
                    }
                }
                reason = player.StopReason ?? "The game did not confirm a win.";
                if (player.RestartRequested || dealMoves >= settings.MaxMoves) break;
                misses = player.AppliedMoves == 0 ? misses + 1 : 0;
                navigator.WaitMs(400);
            }
        }
        if (!won) screenshot = Save(item, "stop");
        item.Record(results, won, deals, moves, undos, shuffles, screenshot, reason);
    }

    private void OpenFreshDeal(ClassicLayout layout)
    {
        Drive(ClassicScreen.IsSelection, SelectionAction, "return to the classic layout selection");
        Drive(screen => ClassicScreen.Selected(screen, layout.Difficulty),
            screen => ClassicScreen.DifficultyTab(screen, layout.Difficulty), $"select {layout.Difficulty} difficulty");
        Navigate(screen => !ClassicScreen.IsSelection(screen) && (ReadHud(screen) is { Remaining: > 0 }
                || ClassicScreen.IsSecondChance(screen) || screen.LeaveDeadEnd() is not null),
            screen => ClassicScreen.LocateLayout(screen, layout), $"open {layout.Difficulty} layout {layout.Number} ({layout.Name})");
        Drive(screen => ClassicScreen.Restart(screen) is not null, RestartMenuAction, "open the classic restart menu");
        Drive(screen => ClassicScreen.Restart(screen) is null && ClassicScreen.HasFreshClock(screen)
            && ReadHud(screen) is { Remaining: > 0 },
            screen => ClassicScreen.Restart(screen) ?? (screen.HasLeavePrompt() ? screen.ConfirmLeave() : null), "restart with a fresh deal");
        navigator.WaitMs(1200);
        navigator.WaitForBoardSettled(GameMode.Classic, settings);
    }

    private Rectangle? RestartMenuAction(GameScreen screen)
    {
        if (ClassicScreen.IsSecondChance(screen)) return ClassicScreen.DialogButton(screen, accept: false);
        if (screen.LeaveDeadEnd() is not null) return screen.ContinueGame() ?? screen.Area(.27, .585, .53, .665);
        return ClassicScreen.Menu(screen) ?? (ReadHud(screen) is not null ? screen.Area(.012, .04, .047, .095) : null);
    }

    private Rectangle? SelectionAction(GameScreen screen)
    {
        if (ClassicScreen.LevelUp(screen) is { } level) return level;
        if (ClassicScreen.IsSecondChance(screen)) return ClassicScreen.DialogButton(screen, accept: false);
        if (screen.LeaveDeadEnd() is { } end) return end;
        if (screen.HasLeavePrompt()) return screen.ConfirmLeave();
        return ClassicScreen.ResultExit(screen) ?? (IsWin(screen) ? screen.Area(.33, .72, .42, .78) : (Rectangle?)null)
            ?? ClassicScreen.ClassicEntry(screen) ?? screen.Back()
            ?? (ReadHud(screen) is not null ? screen.Area(.065, .04, .11, .095) : null);
    }

    private GameScreen? Drive(Func<GameScreen, bool> reached, Func<GameScreen, Rectangle?> target, string description, bool optional = false)
        => Navigate(reached, screen => (target(screen), 0), description, optional);

    private GameScreen? Navigate(Func<GameScreen, bool> reached, Func<GameScreen, (Rectangle? Button, int Scroll)> target,
        string description, bool optional = false)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            var (position, screen) = navigator.Observe();
            if (reached(screen)) return screen;
            var (button, scroll) = target(screen);
            if (button is not null || scroll != 0)
            {
                try
                {
                    if (button is { } box)
                    {
                        Point point = GameScreen.Center(box);
                        desktop.MovePointer(position, point);
                        navigator.WaitMs(70);
                        desktop.Click(position, point);
                    }
                    else desktop.ScrollWheel(position, new Point(screen.Image.Width / 2, screen.Image.Height / 2), scroll);
                    navigator.WaitMs(750);
                }
                catch (GameWindowFocusException) when (settings.Activate) { }
                catch (GameInputBusyException) { navigator.WaitMs(400); }
            }
            else navigator.WaitMs(250);
        } while (timer.Elapsed < timeout);
        if (optional) return null;
        throw new InvalidOperationException($"Could not {description} within {timeout.TotalSeconds:0}s.");
    }

    private Hud? ReadHud(GameScreen screen) => hud.Read(screen.Image, GameMode.Classic, token);

    private bool IsWin(GameScreen screen) => ClassicScreen.LevelUp(screen) is null
        && hud.IsWin(screen.Image, GameMode.Classic, token);

    private string? Save(RunItem item, string kind)
    {
        string filename = $"{item.FileStem}-{kind}.png";
        try
        {
            using var bitmap = desktop.Capture(navigator.Observe().Position);
            bitmap.Save(Path.Combine(directory, filename), ImageFormat.Png);
            return filename;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            Console.Error.WriteLine($"Could not save {filename}. {error.Message}");
            return null;
        }
    }
}
