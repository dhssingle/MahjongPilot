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
        Usage: MahjongPilot classic --expert [--output DIR] [--resume] [--second-chance]
               [--activate | --no-activate] [--timeout-seconds N] [--theme THEME] [--style STYLE]
               [--max-moves N] [--backtracks N] [--restarts N]
        Starts a fresh deal for each expert layout. F8 pauses or resumes, Esc stops.
        """;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly HudReader hud = new();
    private readonly TimeSpan timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);

    internal sealed record Result(int Number, string Layout, bool Won, int Deals, int Moves, int UndonePairs,
        int Shuffles, string? Screenshot, string? Reason);

    public static int Run(string[] args, CancellationToken token)
    {
        if (args is ["--help" or "-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }
        bool expert = false, resume = false;
        string? output = null;
        var options = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--expert" when !expert: expert = true; break;
                case "--resume" when !resume: resume = true; break;
                case "--output" when output is null && i + 1 < args.Length: output = args[++i]; break;
                default: options.Add(args[i]); break;
            }
        }
        if (!expert) throw new ArgumentException(Usage);
        if (resume && output is null) throw new ArgumentException("--resume requires --output DIR.");
        var settings = Settings.Parse(options.ToArray(), defaultActivate: true, defaultBacktracks: 4, defaultRestarts: 3);
        if (settings.DryRun || settings.Mode is not (GameMode.Auto or GameMode.Classic)) throw new ArgumentException(Usage);
        settings = settings with { Mode = GameMode.Classic, Hints = true, Shuffle = true };
        string directory = Path.GetFullPath(output ?? Path.Combine(Path.GetTempPath(), "mahjong-sweep", $"classic-{DateTime.Now:yyyyMMdd-HHmmss}"));
        string report = Path.Combine(directory, "classic-report.json");
        if (!resume && File.Exists(report)) throw new ArgumentException("An expert run already exists in that output directory. Use a new directory or --resume.");
        List<Result> results = resume
            ? JsonSerializer.Deserialize<List<Result>>(File.ReadAllText(report), JsonOptions) ?? []
            : [];
        Directory.CreateDirectory(directory);
        string routeDirectory = Path.Combine(directory, "route-memory");
        DeadEndMemory.CleanupRouteMemory(routeDirectory, TimeSpan.FromDays(30),
            maxFiles: 256, logger: Console.Error.WriteLine);
        var desktop = new WindowsDesktop();
        using var control = new RunControl(Console.Error, token);
        TimeSpan timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
        var window = desktop.WaitForGame(timeout, token, activate: settings.Activate);
        var navigator = new GameNavigator(desktop, window.Handle, new GameTextReader(), timeout, token, control, settings.Activate);
        Console.Error.WriteLine($"Classic expert run. F8 pauses or resumes, Esc stops. Report: {report}");
        return new ClassicCommand(desktop, navigator, control, settings, directory, token).RunLayouts(results, report);
    }

    private int RunLayouts(List<Result> results, string report)
    {
        for (int index = 0; index < ClassicScreen.ExpertLayouts.Length; index++)
        {
            string name = ClassicScreen.ExpertLayouts[index];
            if (results.Any(entry => entry.Number == index + 1 && entry.Layout == name && entry.Won)) continue;
            int moves = 0, undos = 0, shuffles = 0, deals = 0;
            string? reason = null, screenshot = null;
            bool won = false;
            string routeFile = Path.Combine(directory, "route-memory", $"{index + 1:00}-{name}.json");
            var memory = DeadEndMemory.Load(routeFile, Console.Error.WriteLine);
            while (!won && deals <= settings.Restarts)
            {
                deals++;
                Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {index + 1:00} {name}, deal {deals}.");
                try
                {
                    OpenFreshDeal(index);
                }
                catch (InvalidOperationException error)
                {
                    reason = error.Message;
                    Console.Error.WriteLine(reason);
                    Save(index, name, $"navigation-{deals}");
                    continue;
                }
                Save(index, name, $"deal-{deals}");

                int misses = 0, dealMoves = 0;
                var budget = new GamePlayer.ClassicBudget(settings.Backtracks);
                PuzzleCatalog.TryGetByTitle(name, out PuzzleLayout? layout3D);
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
                            screenshot = Save(index, name, "win");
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
            if (!won) screenshot = Save(index, name, "stop");
            results.RemoveAll(entry => entry.Number == index + 1);
            results.Add(new Result(index + 1, name, won, deals, moves, undos, shuffles, screenshot, won ? null : reason));
            string temporary = report + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(results.OrderBy(entry => entry.Number), JsonOptions));
            File.Move(temporary, report, overwrite: true);
            Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] {(won ? "WON" : "UNFINISHED")} {index + 1:00} {name}.");
        }
        int wins = results.Count(entry => entry.Won);
        Console.WriteLine($"Classic expert: {wins}/{ClassicScreen.ExpertLayouts.Length} won. Report: {report}");
        return wins == ClassicScreen.ExpertLayouts.Length ? 0 : 2;
    }

    private void OpenFreshDeal(int index)
    {
        Drive(ClassicScreen.IsSelection, SelectionAction, "return to the classic layout selection");
        Drive(ClassicScreen.ExpertSelected, ClassicScreen.ExpertTab, "select expert difficulty");
        Drive(screen => ReadHud(screen) is { Remaining: > 0 } || ClassicScreen.IsSecondChance(screen)
            || screen.LeaveDeadEnd() is not null, screen => ClassicScreen.ExpertLayout(screen, index), "open the expert layout");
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
    {
        var timer = Stopwatch.StartNew();
        do
        {
            var (position, screen) = navigator.Observe();
            if (reached(screen)) return screen;
            if (target(screen) is { } button)
            {
                try
                {
                    Point point = GameScreen.Center(button);
                    desktop.MovePointer(position, point);
                    navigator.WaitMs(70);
                    desktop.Click(position, point);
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

    private string? Save(int index, string name, string kind)
    {
        string filename = $"{index + 1:00}-{name}-{kind}.png";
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
