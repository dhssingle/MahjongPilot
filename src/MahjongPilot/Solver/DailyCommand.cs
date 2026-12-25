using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal static class DailyCommand
{
    private const string Usage = """
        Usage: MahjongPilot daily (--all-unfinished | --date YYYY-MM-DD) [--dry-run]
               [--activate | --no-activate] [--timeout-seconds N] [--output DIR]
               [--theme THEME] [--style STYLE] [--max-moves N] [--backtracks N] [--restarts N] [--hints] [--mc-assist]
        """;

    internal sealed record Result(DateOnly Date, GameMode Mode, string? Difficulty, string Status,
        int Moves = 0, string? Reason = null);

    internal sealed record Options(Settings Settings, bool AllUnfinished, DateOnly? SingleDate,
        bool DryRun, TimeSpan Navigation, string OutputDirectory);

    public static int Run(string[] args, TextWriter output, TextWriter messages, CancellationToken token)
    {
        if (args is ["--help" or "-h"])
        {
            output.WriteLine(Usage);
            output.WriteLine("Start at the main menu, a daily-challenge list, or the calendar. F8 pauses or resumes, Esc stops.");
            return 0;
        }

        var timer = Stopwatch.StartNew();
        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        var first = new DateOnly(today.Year, today.Month, 1);
        DateOnly[] dates = Enumerable.Range(0, DateTime.DaysInMonth(today.Year, today.Month)).Select(first.AddDays).ToArray();
        HashSet<DateOnly> scanned = [];
        List<Result> results = [];
        CalendarDay[]? overview = null;
        WindowsDesktop? desktop = null;
        nint handle = 0;
        string outputDirectory = DefaultOutputDirectory();
        TextWriter originalMessages = messages;
        TextWriter originalError = Console.Error;
        bool replacedConsoleError = false;
        StreamWriter? logWriter = null;
        string? logPath = null;
        try
        {
            Options parsed = Parse(args, today);
            Settings settings = parsed.Settings;
            bool dryRun = parsed.DryRun;
            TimeSpan navigation = parsed.Navigation;
            outputDirectory = parsed.OutputDirectory;
            if (!dryRun)
            {
                Directory.CreateDirectory(outputDirectory);
                logPath = Path.Combine(outputDirectory, $"daily-{first:yyyy-MM}.log");
                logWriter = new StreamWriter(logPath, append: true, System.Text.Encoding.UTF8) { AutoFlush = true };
                var tee = new TeeTextWriter(originalMessages, logWriter);
                messages = tee;
                if (ReferenceEquals(originalMessages, originalError))
                {
                    Console.SetError(tee);
                    replacedConsoleError = true;
                }
                messages.WriteLine($"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} args: {string.Join(' ', args)} ===");
            }
            desktop = new WindowsDesktop();
            WindowPosition position = desktop.WaitForGame(TimeSpan.FromSeconds(settings.TimeoutSeconds), token, activate: settings.Activate);
            handle = position.Handle;
            var text = new GameTextReader();
            if (dryRun)
            {
                var reader = new GameNavigator(desktop, handle, text, navigation, token);
                GameScreen screen = reader.Read();
                overview = ChallengeCalendar.ReadDays(screen, today);
                bool entry = overview is not null || ChallengeCalendar.CalendarTab(screen) is not null
                    || screen.DailyEntry() is not null || screen.HasDailyHeader();
                var visible = dates.Take(today.Day).Select(date => (Date: date, Cards: ChallengeCalendar.ReadCards(screen, date, today)))
                    .FirstOrDefault(day => day.Cards is not null);
                if (visible.Cards is { } cards)
                {
                    foreach (ChallengeCard card in cards)
                        results.Add(new(visible.Date, card.Mode, card.Difficulty, card.Availability.ToString().ToLowerInvariant()));
                }
                if (!entry)
                    messages.WriteLine(string.Join(" | ", screen.TextLines.SelectMany(line => line).Take(40).Select(word => word.Text)));
                else if (overview is null && visible.Cards is null)
                    messages.WriteLine("The calendar grid was not confirmed.");
                return Finish("dryRun", entry ? null : "Open the main menu or the Daily Challenges calendar.", entry ? 0 : 2);
            }

            messages.WriteLine(parsed.SingleDate is { } targetDate
                ? $"Daily challenges for {targetDate:yyyy-MM-dd}. F8 pauses or resumes, Esc stops."
                : $"Daily challenges for {today:yyyy-MM}. F8 pauses or resumes, Esc stops.");
            messages.Flush();
            using var control = new RunControl(messages, token);
            string routeMemory = Path.Combine(
                Path.GetDirectoryName(outputDirectory) ?? outputDirectory,
                "daily-route-memory");
            DeadEndMemory.CleanupRouteMemory(routeMemory, TimeSpan.FromDays(30),
                maxFiles: 256, logger: messages.WriteLine);
            var navigationTool = new GameNavigator(desktop, handle, text, navigation, token, control, settings.Activate,
                Path.Combine(outputDirectory, "unresolved"), routeMemory);
            GameScreen screenAtStart = navigationTool.WaitFor(
                screen => screen.DailyEntry() is not null || HasDailyTabs(screen, today)
                    || screen.ResultDismiss() is not null || screen.StartChallenge() is not null
                    || screen.HasLeavePrompt() || screen.Back() is not null,
                "waiting for the main menu or the Daily Challenges calendar");
            if (screenAtStart.StartChallenge() is not null)
            {
                screenAtStart = navigationTool.Click(
                    screen => screen.Locate("取消", screen.Area(0.45, 0.45, 0.85, 0.78))
                        ?? (screen.StartChallenge() is not null ? screen.Area(0.52, 0.56, 0.74, 0.70) : null),
                    screen => screen.DailyEntry() is not null || HasDailyTabs(screen, today),
                    "closing the challenge start dialog");
            }
            if (screenAtStart.ResultDismiss() is not null)
            {
                screenAtStart = navigationTool.DismissUntil(
                    screen => screen.DailyEntry() is not null || HasDailyTabs(screen, today),
                    "dismissing result screen", allowLeave: false);
            }
            if (screenAtStart.DailyEntry() is null && !HasDailyTabs(screenAtStart, today))
            {
                screenAtStart = navigationTool.DismissUntil(
                    screen => screen.DailyEntry() is not null || HasDailyTabs(screen, today),
                    "leaving active game screen");
            }
            if (screenAtStart.DailyEntry() is not null)
            {
                GameScreen entered = navigationTool.Click(screen => screen.DailyEntry(),
                    screen => HasDailyTabs(screen, today) || screen.ResultDismiss() is not null, "opening Daily Challenges");
                if (!HasDailyTabs(entered, today))
                    navigationTool.DismissUntil(screen => HasDailyTabs(screen, today), "dismissing Daily Challenges notice");
            }
            overview = ShowCalendar(navigationTool, today);
            WriteReport("running", null);

            CalendarDay[] planned = parsed.SingleDate is { } onlyDate
                ? overview.Where(day => day.Date == onlyDate).ToArray()
                : overview;

            foreach (CalendarDay day in planned)
            {
                EnsureSameDate(today);
                switch (day.Availability)
                {
                    case ChallengeAvailability.Completed:
                        foreach (GameMode mode in ChallengeCalendar.Modes)
                            results.Add(new(day.Date, mode, null, "alreadyComplete"));
                        break;
                    case ChallengeAvailability.Unavailable:
                        foreach (GameMode mode in ChallengeCalendar.Modes)
                            results.Add(new(day.Date, mode, null, "unavailable"));
                        break;
                    case ChallengeAvailability.Pending:
                        PlayDate(day.Date, control, navigationTool, settings);
                        break;
                    default:
                        throw new InvalidOperationException($"The calendar state of {day.Date:yyyy-MM-dd} could not be confirmed.");
                }
                scanned.Add(day.Date);
                WriteReport("running", null);
            }

            CalendarDay[] final = ShowCalendar(navigationTool, today);
            CalendarDay[] checkedFinal = parsed.SingleDate is { } singleFinal
                ? final.Where(day => day.Date == singleFinal).ToArray()
                : final;
            int remaining = checkedFinal.Count(day => day.Availability is ChallengeAvailability.Pending or ChallengeAvailability.Unknown);
            int failedCount = results.Count(result => result.Status is "failed" or "unverified");
            if (remaining == 0 && failedCount == 0) return Finish("complete", null, 0);
            var reasons = new List<string>();
            if (remaining > 0) reasons.Add($"{remaining} date(s) still have unfinished or unverified challenges.");
            if (failedCount > 0) reasons.Add($"{failedCount} challenge(s) failed or were not confirmed.");
            return Finish("stopped", string.Join(" ", reasons), 1);

            void PlayDate(DateOnly date, RunControl runControl, GameNavigator nav, Settings playSettings)
            {
                ChallengeCard[] cards = OpenDate(nav, date);
                foreach (GameMode mode in ChallengeCalendar.Modes)
                {
                    EnsureSameDate(today);
                    ChallengeCard? card = null;
                    bool recorded = false;
                    try
                    {
                    card = cards.SingleOrDefault(item => item.Mode == mode);
                    for (int retry = 0; retry < 3 && (card is null || card.Availability == ChallengeAvailability.Unknown
                        || (card.Availability == ChallengeAvailability.Pending && card.Difficulty is null)); retry++)
                    {
                        runControl.Wait(650);
                        cards = Refresh(nav, date);
                        card = cards.SingleOrDefault(item => item.Mode == mode);
                    }
                    if (card is null)
                        throw new InvalidOperationException($"The {mode} card on {date:yyyy-MM-dd} was not recognized.");
                    if (card.Availability is ChallengeAvailability.Completed or ChallengeAvailability.Unavailable)
                    {
                        results.Add(new(date, mode, card.Difficulty,
                            card.Availability == ChallengeAvailability.Completed ? "alreadyComplete" : "unavailable"));
                        WriteReport("running", null);
                        continue;
                    }
                    if (card.Availability != ChallengeAvailability.Pending || card.Difficulty is null)
                        throw new InvalidOperationException($"Could not confirm the {mode} challenge on {date:yyyy-MM-dd}.");

                    string difficulty = card.Difficulty;
                    GameScreen afterCard = nav.Click(
                        screen => CardFor(screen, date, mode) is { Availability: ChallengeAvailability.Pending } current
                            && current.Difficulty == difficulty ? current.Target : null,
                        screen => nav.ShowsBoard(screen, mode) || screen.StartChallenge() is not null,
                        $"opening {date:yyyy-MM-dd} {mode}");
                    if (afterCard.StartChallenge() is not null)
                    {
                        GameMode modalMode = afterCard.StartChallengeMode();
                        if (modalMode != GameMode.Auto && modalMode != mode)
                        {
                            nav.Click(
                                screen => screen.CancelStartChallenge() ?? screen.Area(0.52, 0.56, 0.74, 0.70),
                                screen => ChallengeCalendar.ReadCards(screen, date, today) is not null || screen.StartChallenge() is null,
                                $"canceling wrong {modalMode} dialog before {mode}");
                            afterCard = nav.Click(
                                screen => CardFor(screen, date, mode) is { Availability: ChallengeAvailability.Pending } current
                                    && current.Difficulty == difficulty ? current.Target : null,
                                screen => nav.ShowsBoard(screen, mode) || screen.StartChallenge() is not null,
                                $"reopening {date:yyyy-MM-dd} {mode}");
                            if (afterCard.StartChallenge() is not null)
                            {
                                modalMode = afterCard.StartChallengeMode();
                                if (modalMode != GameMode.Auto && modalMode != mode)
                                {
                                    nav.Click(
                                        screen => screen.CancelStartChallenge() ?? screen.Area(0.52, 0.56, 0.74, 0.70),
                                        screen => screen.StartChallenge() is null,
                                        $"canceling repeated wrong {modalMode} dialog");
                                    throw new InvalidOperationException($"Opening {date:yyyy-MM-dd} {mode} opened {modalMode} instead.");
                                }
                            }
                        }
                    }
                    if (afterCard.StartChallenge() is not null)
                    {
                        nav.Click(screen => screen.StartChallenge(),
                            screen => nav.ShowsBoard(screen, mode),
                            $"starting {date:yyyy-MM-dd} {mode}");
                    }
                    messages.WriteLine($"Playing {date:yyyy-MM-dd} {mode} {difficulty}.");
                    DailyChallengeDeal? mcDeal = null;
                    if (playSettings.McAssist)
                    {
                        if (MonthlyChallengeArchive.TryGetDeal(date, mode, out mcDeal) && mcDeal is not null)
                            messages.WriteLine($"[mc-assist] Loaded .mc deal {date:yyyy-MM-dd} {mode} ({mcDeal.PuzzleKey}, {mcDeal.Tiles.Length} tiles).");
                        else
                            messages.WriteLine($"[mc-assist] No local .mc archive found for {date:yyyy-MM-dd} {mode}; falling back to pure vision.");
                    }
                    messages.Flush();
                    var (code, moves, reason) = nav.Play(mode, playSettings,
                        $"{date:yyyy-MM-dd}-{mode}-{difficulty}", mcDeal);
                    if (code == 0)
                    {
                        nav.DismissUntil(screen => HasDailyTabs(screen, today), "returning from the challenge", allowLeave: false);
                        bool confirmedComplete = false;
                        for (int attempt = 0; attempt < 8; attempt++)
                        {
                            runControl.Wait(200);
                            cards = Refresh(nav, date);
                            if (cards.SingleOrDefault(item => item.Mode == mode)?.Availability == ChallengeAvailability.Completed)
                            {
                                confirmedComplete = true;
                                break;
                            }
                        }
                        if (!confirmedComplete)
                        {
                            results.Add(new(date, mode, difficulty, "unverified", moves,
                                "The board was cleared but the calendar completion mark was not confirmed."));
                            recorded = true;
                            WriteReport("running", null);
                            messages.WriteLine($"Unverified {date:yyyy-MM-dd} {mode} ({moves} moves): completion mark not seen.");
                            messages.Flush();
                            continue;
                        }
                        nav.ForgetRouteMemory(mode,
                            $"{date:yyyy-MM-dd}-{mode}-{difficulty}");
                        results.Add(new(date, mode, difficulty, "completed", moves));
                        recorded = true;
                        WriteReport("running", null);
                        messages.WriteLine($"Completed {date:yyyy-MM-dd} {mode} ({moves} moves).");
                        messages.Flush();
                    }
                    else
                    {
                        results.Add(new(date, mode, difficulty, "failed", moves, reason));
                        recorded = true;
                        Directory.CreateDirectory(outputDirectory);
                        SaveFailure(desktop, handle, outputDirectory, $"{date:yyyy-MM-dd}-{mode}.png");
                        WriteReport("running", null);
                        messages.WriteLine($"Failed {date:yyyy-MM-dd} {mode} after {moves} moves{(reason is null ? "" : $": {reason}")}.");
                        messages.Flush();
                        nav.DismissUntil(screen => HasDailyTabs(screen, today), "leaving the unfinished challenge");
                        runControl.Wait(400);
                        cards = Refresh(nav, date);
                    }
                    }
                    catch (InvalidOperationException ex) when (ex is not GameWindowFocusException)
                    {
                        messages.WriteLine($"Skipped {date:yyyy-MM-dd} {mode}: {ex.Message}");
                        messages.Flush();
                        if (!recorded)
                        {
                            results.Add(new(date, mode, card?.Difficulty, "failed", 0, ex.Message));
                            SaveFailure(desktop, handle, outputDirectory, $"{date:yyyy-MM-dd}-{mode}.png");
                            WriteReport("running", null);
                        }
                        try
                        {
                            nav.DismissUntil(screen => HasDailyTabs(screen, today), "returning to the calendar after an interruption");
                            cards = Refresh(nav, date);
                        }
                        catch (InvalidOperationException recover) when (recover is not GameWindowFocusException)
                        {
                            messages.WriteLine(recover.Message);
                            messages.Flush();
                        }
                    }
                }
            }

            ChallengeCard? CardFor(GameScreen screen, DateOnly date, GameMode mode)
            {
                EnsureSameDate(today);
                return ChallengeCalendar.ReadCards(screen, date, today)?.Single(card => card.Mode == mode);
            }

            ChallengeCard[] OpenDate(GameNavigator nav, DateOnly date)
            {
                EnsureSameDate(today);
                GameScreen visible = nav.Read();
                if (ChallengeCalendar.ReadCards(visible, date, today) is { } open) return open;
                ShowCalendar(nav, today);
                GameScreen details = nav.Click(
                    screen => ReadDays(screen)?.Single(day => day.Date == date) is
                        { Availability: ChallengeAvailability.Pending or ChallengeAvailability.Completed } item ? item.Target : null,
                    screen => ChallengeCalendar.ReadCards(screen, date, today) is not null,
                    $"opening calendar date {date:yyyy-MM-dd}");
                return ChallengeCalendar.ReadCards(details, date, today)!;
            }

            ChallengeCard[] Refresh(GameNavigator nav, DateOnly date)
            {
                GameScreen screen = nav.Read();
                if (ChallengeCalendar.ReadCards(screen, date, today) is { } visible) return visible;
                return OpenDate(nav, date);
            }

            CalendarDay[]? ReadDays(GameScreen screen)
            {
                EnsureSameDate(today);
                return ChallengeCalendar.ReadDays(screen, today);
            }

            CalendarDay[] ShowCalendar(GameNavigator tool, DateOnly current)
            {
                EnsureSameDate(current);
                GameScreen screen = tool.Read();
                if (ReadDays(screen) is { } visibleDays) return visibleDays;
                screen = tool.Click(ChallengeCalendar.CalendarTab, next => ReadDays(next) is not null, "opening the calendar");
                return ReadDays(screen)!;
            }
        }
        catch (ArgumentException error)
        {
            messages.WriteLine(error.Message);
            messages.Flush();
            return 2;
        }
        catch (OperationCanceledException)
        {
            return Finish("stopped", "Canceled.", 130);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            SaveFailure(desktop, handle, outputDirectory);
            messages.WriteLine(exception.Message);
            messages.Flush();
            return Finish("stopped", exception.Message, results.Count == 0 ? 2 : 1);
        }
        finally
        {
            if (replacedConsoleError) Console.SetError(originalError);
            logWriter?.Dispose();
        }

        int Finish(string status, string? reason, int exitCode)
        {
            var (path, json) = WriteReport(status, reason);
            messages.WriteLine($"Report: {path}");
            if (logPath is not null) messages.WriteLine($"Log: {logPath}");
            messages.Flush();
            output.WriteLine(json);
            output.Flush();
            return exitCode;
        }

        (string Path, string Json) WriteReport(string status, string? reason)
        {
            var report = new
            {
                Status = status,
                Month = first.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                Completed = results.Count(result => result.Status == "completed"),
                AlreadyComplete = results.Count(result => result.Status == "alreadyComplete"),
                Failed = results.Count(result => result.Status == "failed"),
                Unverified = results.Count(result => result.Status == "unverified"),
                Unavailable = results.Count(result => result.Status == "unavailable"),
                Results = results,
                Calendar = status == "dryRun" ? overview?.Select(day => new { day.Date, day.Availability }).ToArray() : null,
                Unscanned = dates.Where(date => !scanned.Contains(date)).ToArray(),
                Reason = reason,
                ElapsedMilliseconds = timer.Elapsed.TotalMilliseconds
            };
            string json = JsonSerializer.Serialize(report, new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new JsonStringEnumConverter() }
            });
            Directory.CreateDirectory(outputDirectory);
            string path = Path.Combine(outputDirectory, "daily-report.json");
            string pending = Path.Combine(outputDirectory, "daily-report.tmp");
            File.WriteAllText(pending, json);
            File.Move(pending, path, overwrite: true);
            string monthPath = Path.Combine(outputDirectory, $"daily-report-{first:yyyy-MM}.json");
            string monthPending = Path.Combine(outputDirectory, $"daily-report-{first:yyyy-MM}.tmp");
            File.WriteAllText(monthPending, json);
            File.Move(monthPending, monthPath, overwrite: true);
            return (path, json);
        }
    }

    private static bool HasDailyTabs(GameScreen screen, DateOnly today)
        => screen.BlockingPrompt is null
            && (ChallengeCalendar.CalendarTab(screen) is not null || ChallengeCalendar.ReadDays(screen, today) is not null);

    private static void EnsureSameDate(DateOnly today)
    {
        if (DateOnly.FromDateTime(DateTime.Now) != today)
            throw new InvalidOperationException("The local date changed during the calendar batch. Start a new scan.");
    }

    internal static string DefaultOutputDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return !string.IsNullOrWhiteSpace(localAppData)
            ? Path.Combine(localAppData, "MahjongPilot", "daily")
            : Path.Combine(Path.GetTempPath(), "mahjong-sweep");
    }

    internal static Options Parse(string[] args, DateOnly today)
    {
        bool all = false, dryRun = false;
        DateOnly? singleDate = null;
        TimeSpan navigation = TimeSpan.FromSeconds(45);
        string outputDirectory = DefaultOutputDirectory();
        var play = new List<string>();
        for (int index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--all-unfinished": all = true; break;
                case "--date":
                    string dateValue = ++index < args.Length ? args[index]
                        : throw new ArgumentException("Missing value for --date.");
                    if (!DateOnly.TryParseExact(dateValue, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsedDate))
                        throw new ArgumentException("--date must be formatted as YYYY-MM-DD.");
                    if (parsedDate.Year != today.Year || parsedDate.Month != today.Month || parsedDate > today)
                        throw new ArgumentException($"--date must be an open date in {today:yyyy-MM} on or before {today:yyyy-MM-dd}.");
                    singleDate = parsedDate;
                    break;
                case "--dry-run":
                    dryRun = true;
                    play.Add(args[index]);
                    break;
                case "--output":
                    outputDirectory = ++index < args.Length ? args[index]
                        : throw new ArgumentException("Missing value for --output.");
                    if (string.IsNullOrWhiteSpace(outputDirectory))
                        throw new ArgumentException("--output directory cannot be empty.");
                    break;
                case "--timeout-seconds":
                    string value = ++index < args.Length ? args[index]
                        : throw new ArgumentException("Missing value for --timeout-seconds.");
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
                        || seconds is < 1 or > 300)
                        throw new ArgumentException("--timeout-seconds must be an integer between 1 and 300.");
                    navigation = TimeSpan.FromSeconds(seconds);
                    play.Add("--timeout-seconds");
                    play.Add(value);
                    break;
                default:
                    play.Add(args[index]);
                    break;
            }
        }
        if (all && singleDate.HasValue)
            throw new ArgumentException("--all-unfinished and --date cannot be used together.");
        if (!all && !singleDate.HasValue)
            throw new ArgumentException("Specify --all-unfinished or --date YYYY-MM-DD.");
        return new Options(Settings.Parse(play.ToArray(), defaultActivate: true), all, singleDate, dryRun, navigation, outputDirectory);
    }

    private static void SaveFailure(WindowsDesktop? desktop, nint handle, string outputDirectory, string filename = "stop.png")
    {
        if (desktop is null || handle == 0) return;
        try
        {
            WindowPosition position = desktop.ReadPosition(handle);
            using Bitmap image = desktop.Capture(position);
            string path = Path.Combine(outputDirectory, filename);
            Directory.CreateDirectory(outputDirectory);
            image.Save(path, ImageFormat.Png);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Best effort: the window may be gone, the desktop locked, or the disk unavailable.
            // The exception text in the report is the useful record.
        }
    }

    private sealed class TeeTextWriter(TextWriter primary, TextWriter secondary) : TextWriter
    {
        public override System.Text.Encoding Encoding => primary.Encoding;

        public override void Write(char value)
        {
            primary.Write(value);
            secondary.Write(value);
        }

        public override void Write(string? value)
        {
            primary.Write(value);
            secondary.Write(value);
        }

        public override void WriteLine(string? value)
        {
            primary.WriteLine(value);
            secondary.WriteLine(value);
        }

        public override void Flush()
        {
            primary.Flush();
            secondary.Flush();
        }
    }
}
