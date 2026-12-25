using System.Diagnostics;
using System.Drawing;
using System.Text;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed class GameNavigator(
    WindowsDesktop desktop, nint handle, GameTextReader text, TimeSpan navigation, CancellationToken token, RunControl? control = null,
    bool activate = false, string? unresolvedDirectory = null, string? routeMemoryPath = null)
{
    private enum ReopenOutcome { Reopened, AlreadyCompleted }

    private readonly HudReader hud = new();
    private readonly BoardReader board = new();
    private nint activeHandle = handle;
    private readonly string? routeMemoryDirectory = routeMemoryPath;
    private readonly Dictionary<string, DeadEndMemory> recordedByChallenge = [];

    public GameScreen Read() => Observe().Screen;

    public bool ShowsBoard(GameScreen screen, GameMode mode)
        => screen.StartChallenge() is null && !screen.HasLeavePrompt() && hud.Read(screen.Image, mode, token) is not null;

    public (int ExitCode, int Moves, string? Reason) Play(GameMode mode, Settings settings,
        string? challengeKey = null, DailyChallengeDeal? mcDeal = null)
    {
        ThrowIfStopped();
        DeadEndMemory recorded = MemoryFor(mode, challengeKey);
        WaitForDealtTiles(mode, settings);
        WaitForBoardSettled(mode, settings);
        int moves = 0;
        int passMoves = 0;
        int restarts = 0;
        int focusRecoveries = 0;
        int introRetries = 0;
        int rescans = 0;
        bool unverifiedRetryPending = false;
        int unverifiedMoves = 0;
        GamePlayer? activePlayer = null;
        try
        {
            while (true)
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
                budget.CancelAfter(TimeSpan.FromMinutes(10));
                int exitCode;
                try
                {
                    budget.Token.ThrowIfCancellationRequested();
                    var (position, screen) = Observe();
                    if ((moves > 0 || restarts > 0)
                        && (screen.HasEarnedChallengeReward() || screen.IsWinResult()
                            || ChallengeCalendar.FindModeCardStatus(screen, mode) is { Availability: ChallengeAvailability.Completed }))
                    {
                        if (screen.HasEarnedChallengeReward() && screen.CancelStartChallenge() is { } earnedCancel)
                        {
                            desktop.Click(position, GameScreen.Center(earnedCancel));
                            WaitMs(400);
                        }
                        Console.Error.WriteLine("The challenge is already completed. Stopping retries.");
                        return (0, moves, null);
                    }
                    if (screen.StartChallenge() is { } intro)
                    {
                        GameMode modalMode = screen.StartChallengeMode();
                        if (modalMode != GameMode.Auto && modalMode != mode)
                        {
                            Console.Error.WriteLine($"Canceling unexpected {modalMode} start dialog while playing {mode}.");
                            Rectangle cancelBtn = screen.CancelStartChallenge() ?? screen.Area(0.52, 0.56, 0.74, 0.70);
                            desktop.Click(position, GameScreen.Center(cancelBtn));
                            WaitMs(700);
                            return (2, moves, $"Unexpected {modalMode} start dialog appeared while playing {mode}.");
                        }
                        Console.Error.WriteLine("Starting the challenge.");
                        desktop.Click(position, GameScreen.Center(intro));
                        WaitMs(700);
                        continue;
                    }
                    if (hud.Read(screen.Image, mode, budget.Token) is null
                        && !screen.HasLeavePrompt()
                        && GameScreen.StartButton(screen.Image) is { } introButton)
                    {
                        GameMode modalMode = screen.StartChallengeMode();
                        if (modalMode != GameMode.Auto && modalMode != mode)
                        {
                            Console.Error.WriteLine($"Canceling unexpected {modalMode} start dialog while playing {mode}.");
                            Rectangle cancelBtn = screen.CancelStartChallenge() ?? screen.Area(0.52, 0.56, 0.74, 0.70);
                            desktop.Click(position, GameScreen.Center(cancelBtn));
                            WaitMs(700);
                            return (2, moves, $"Unexpected {modalMode} start dialog appeared while playing {mode}.");
                        }
                        Console.Error.WriteLine("Starting the challenge.");
                        desktop.Click(position, GameScreen.Center(introButton));
                        WaitMs(700);
                        continue;
                    }
                    if (hud.IsWin(screen.Image, mode, budget.Token)) return (0, moves, null);
                    // Each deal gets a full move budget. Earlier attempts are a different shuffle of the same layout.
                    activePlayer = new GamePlayer(desktop, position, settings with
                    {
                        Mode = mode,
                        DryRun = false,
                        MaxMoves = settings.MaxMoves
                    }, budget.Token, control, recorded, unresolvedDirectory: unresolvedDirectory,
                        mcDeal: passMoves == 0 ? mcDeal : null);
                    exitCode = activePlayer.Run();
                    moves += activePlayer.AppliedMoves;
                    passMoves += activePlayer.AppliedMoves;
                    if (activePlayer.NeedsRetry)
                    {
                        unverifiedRetryPending = true;
                        unverifiedMoves = Math.Max(unverifiedMoves, activePlayer.AppliedMoves);
                    }
                    Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] [solver] scope={challengeKey ?? "unknown"} mode={mode} "
                        + $"pass={restarts + 1} exit={exitCode} moves={activePlayer.AppliedMoves} "
                        + $"states={recorded.ObservedStateCount} failedEdges={recorded.FailedEdgeCount} "
                        + $"checkpoints={recorded.RecordedSearchCheckpointCount} "
                        + $"reason={activePlayer.StopReason ?? "none"}");
                    if (exitCode == 0) return (0, moves, null);
                }
                catch (HudNotFoundException ex)
                {
                    activePlayer = null;
                    if (++introRetries >= 3)
                        return (2, moves, ex.Message);
                    Console.Error.WriteLine("The challenge intro is still open. Starting the game.");
                    WaitForDealtTiles(mode, settings);
                    WaitForBoardSettled(mode, settings);
                    continue;
                }
                catch (GameWindowFocusException) when (activate)
                {
                    int appliedBeforeFocusLoss = activePlayer?.AppliedMoves ?? 0;
                    moves += appliedBeforeFocusLoss;
                    passMoves += appliedBeforeFocusLoss;
                    activePlayer = null;
                    if (++focusRecoveries >= 8)
                        return (2, moves, "The game window could not keep focus.");
                    RestoreForeground(budget.Token);
                    WaitMs(350);
                    continue;
                }
                catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    control?.Check();
                    if (activePlayer is not null)
                    {
                        activePlayer.RecordTimeoutDeadEnd();
                        moves += activePlayer.AppliedMoves;
                        if (GamePlayer.ShouldRestartAfterUndos(restarts, settings.Restarts))
                        {
                            restarts++;
                            Console.Error.WriteLine($"The timed-out board is stuck. Restarting attempt {restarts} of {settings.Restarts} from the recorded frontier.");
                            if (RestartSameChallenge(mode, settings) == ReopenOutcome.AlreadyCompleted)
                            {
                                Console.Error.WriteLine("The challenge is already completed. Stopping retries.");
                                return (0, moves, null);
                            }
                            activePlayer = null;
                            passMoves = 0;
                            continue;
                        }
                    }
                    return (2, moves, "Timed out after 10 minutes.");
                }

                GameScreen? stoppedScreen = activePlayer.RestartRequested ? null : Read();
                if (stoppedScreen is not null
                    && (stoppedScreen.IsWinResult() || stoppedScreen.HasEarnedChallengeReward()
                        || ChallengeCalendar.FindModeCardStatus(stoppedScreen, mode) is { Availability: ChallengeAvailability.Completed }))
                {
                    Console.Error.WriteLine("The challenge is already completed. Stopping retries.");
                    return (0, moves, null);
                }
                bool failed = stoppedScreen is not null && ShowsFailedChallenge(stoppedScreen);
                if (GamePlayer.ShouldRestartAfterUndos(restarts, settings.Restarts)
                    && (activePlayer.RestartRequested || failed))
                {
                    restarts++;
                    rescans = 0;
                    unverifiedRetryPending = false;
                    unverifiedMoves = 0;
                    Console.Error.WriteLine($"The board is stuck. Restarting attempt {restarts} of {settings.Restarts} from the recorded tile patterns.");
                    try
                    {
                        if (RestartSameChallenge(mode, settings) == ReopenOutcome.AlreadyCompleted)
                        {
                            Console.Error.WriteLine("The challenge is already completed. Stopping retries.");
                            return (0, moves, null);
                        }
                    }
                    catch (GameWindowFocusException) when (activate)
                    {
                        RestoreForeground(token);
                        try
                        {
                            if (RestartSameChallenge(mode, settings) == ReopenOutcome.AlreadyCompleted)
                            {
                                Console.Error.WriteLine("The challenge is already completed. Stopping retries.");
                                return (0, moves, null);
                            }
                        }
                        catch (InvalidOperationException ex)
                        {
                            return (exitCode, moves, DescribeRestartFailure(activePlayer.StopReason, ex.Message));
                        }
                    }
                    catch (InvalidOperationException ex)
                    {
                        return (exitCode, moves, DescribeRestartFailure(activePlayer.StopReason, ex.Message));
                    }
                    passMoves = 0;
                    continue;
                }
                if (stoppedScreen is not null && !failed)
                {
                    if (hud.IsWin(stoppedScreen.Image, mode, token)) return (0, moves, null);
                    if (rescans < 2 && HasPlayablePair(stoppedScreen, mode, settings))
                    {
                        rescans++;
                        Console.Error.WriteLine("The active board still has a recognizable pair. Reading it again.");
                        WaitMs(300);
                        continue;
                    }
                }
                if (GamePlayer.ShouldRestartAfterUnverified(unverifiedRetryPending,
                    unverifiedMoves, restarts, settings.Restarts))
                {
                    restarts++;
                    rescans = 0;
                    unverifiedRetryPending = false;
                    unverifiedMoves = 0;
                    Console.Error.WriteLine($"The board could not be verified. Restarting attempt {restarts} of {settings.Restarts} from the recorded search frontier.");
                    try
                    {
                        if (RestartSameChallenge(mode, settings) == ReopenOutcome.AlreadyCompleted)
                        {
                            Console.Error.WriteLine("The challenge is already completed. Stopping retries.");
                            return (0, moves, null);
                        }
                    }
                    catch (GameWindowFocusException) when (activate)
                    {
                        RestoreForeground(budget.Token);
                        try
                        {
                            if (RestartSameChallenge(mode, settings) == ReopenOutcome.AlreadyCompleted)
                            {
                                Console.Error.WriteLine("The challenge is already completed. Stopping retries.");
                                return (0, moves, null);
                            }
                        }
                        catch (InvalidOperationException ex)
                        {
                            return (exitCode, moves, DescribeRestartFailure(activePlayer.StopReason, ex.Message));
                        }
                    }
                    catch (InvalidOperationException ex)
                    {
                        return (exitCode, moves, DescribeRestartFailure(activePlayer.StopReason, ex.Message));
                    }
                    passMoves = 0;
                    continue;
                }
                return (exitCode, moves, activePlayer.StopReason);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            control?.Check();
            activePlayer?.RecordTimeoutDeadEnd();
            return (2, moves + (activePlayer?.AppliedMoves ?? 0), "Timed out after 10 minutes.");
        }
    }

    private static bool ShowsFailedChallenge(GameScreen screen)
        => screen.LeaveDeadEnd() is not null || screen.RetryChallenge() is not null;

    private bool HasPlayablePair(GameScreen screen, GameMode mode, Settings settings)
    {
        if (screen.StartChallenge() is not null || screen.HasLeavePrompt()
            || hud.Read(screen.Image, mode, token) is not { } state) return false;
        BoardView visible = board.Read(screen.Image, state.Board, settings.Theme, settings.Style, token,
            state.ThemeSampleY, state.Counters, recovery: true, allowGold: ChallengeModePolicy.For(mode).AllowGoldFaces);
        return MovePlanner.Find(visible, mode, token, state.Counters, recovery: true).Length > 0;
    }

    private static string DescribeRestartFailure(string? stop, string restart)
        => stop is null ? restart : $"{stop} {restart}";

    internal static string RouteMemoryFile(string directory, string? challengeKey, GameMode mode)
    {
        string scope = string.IsNullOrWhiteSpace(challengeKey) ? "unknown" : challengeKey.Trim();
        var safe = new StringBuilder(scope.Length);
        foreach (char c in scope)
            safe.Append(Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
        return Path.Combine(directory, $"{safe}-{mode}.json");
    }

    private DeadEndMemory MemoryFor(GameMode mode, string? challengeKey)
    {
        if (routeMemoryDirectory is null) return new DeadEndMemory(logger: Console.Error.WriteLine);
        string file = RouteMemoryFile(routeMemoryDirectory, challengeKey, mode);
        Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] [route-memory] scope={challengeKey ?? "unknown"} mode={mode} file={file}");
        return recordedByChallenge.TryGetValue(file, out DeadEndMemory? memory)
            ? memory
            : recordedByChallenge[file] = DeadEndMemory.Load(file, Console.Error.WriteLine);
    }

    internal void ForgetRouteMemory(GameMode mode, string? challengeKey)
    {
        if (routeMemoryDirectory is null) return;
        string file = RouteMemoryFile(routeMemoryDirectory, challengeKey, mode);
        recordedByChallenge.Remove(file);
        if (DeadEndMemory.DeleteRouteMemoryFile(file, Console.Error.WriteLine))
            Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss}] [route-memory] removed completed scope {challengeKey ?? "unknown"}.");
    }

    private ReopenOutcome RestartSameChallenge(GameMode mode, Settings settings)
    {
        InvalidOperationException? last = null;
        for (int pass = 0; pass < 2; pass++)
        {
            try
            {
                return ReopenChallenge(mode, settings);
            }
            catch (InvalidOperationException ex)
            {
                last = ex;
                Console.Error.WriteLine(ex.Message);
                DismissNoMovesDialog(mode);
            }
        }
        throw last!;
    }

    private ReopenOutcome ReopenChallenge(GameMode mode, Settings settings)
    {
        bool reopened = false;
        int backs = 0;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            var (position, screen) = Observe();
            ScreenModal modal = ScreenModalClassifier.Classify(screen, hud, mode, token);
            switch (modal.Kind)
            {
                case ScreenModalKind.WinResult:
                    return ReopenOutcome.AlreadyCompleted;
                case ScreenModalKind.EarnedReward:
                    if (modal.SecondaryAction is { } cancelEarned)
                    {
                        desktop.Click(position, GameScreen.Center(cancelEarned));
                        WaitMs(400);
                    }
                    return ReopenOutcome.AlreadyCompleted;
                case ScreenModalKind.FailRetry when modal.PrimaryAction is { } retry:
                    Console.Error.WriteLine("Retrying the same challenge from its result screen.");
                    desktop.Click(position, GameScreen.Center(retry));
                    reopened = true;
                    WaitMs(700);
                    break;
                case ScreenModalKind.LeavePrompt when modal.PrimaryAction is { } confirm:
                    Console.Error.WriteLine("Confirming the leave, then opening the same challenge again.");
                    desktop.Click(position, GameScreen.Center(confirm));
                    WaitMs(900);
                    continue;
                case ScreenModalKind.DeadEnd when modal.SecondaryAction is { } end:
                    desktop.Click(position, GameScreen.Center(end));
                    WaitMs(550);
                    continue;
                case ScreenModalKind.LightningWarning when modal.PrimaryAction is { } resume:
                    desktop.Click(position, GameScreen.Center(resume));
                    WaitMs(550);
                    continue;
                case ScreenModalKind.StartChallenge when modal.PrimaryAction is { } start:
                    if (modal.StartMode != GameMode.Auto && modal.StartMode != mode)
                    {
                        Console.Error.WriteLine($"Canceling unexpected {modal.StartMode} dialog while reopening {mode}.");
                        Rectangle cancelBtn = modal.SecondaryAction ?? screen.Area(0.52, 0.56, 0.74, 0.70);
                        desktop.Click(position, GameScreen.Center(cancelBtn));
                        WaitMs(700);
                        continue;
                    }
                    desktop.Click(position, GameScreen.Center(start));
                    reopened = true;
                    WaitMs(700);
                    break;
            }
            if (reopened && modal.Kind is ScreenModalKind.FailRetry or ScreenModalKind.StartChallenge)
                break;
            if (ChallengeCalendar.FindModeCardStatus(screen, mode) is { } cardStatus)
            {
                if (cardStatus.Availability == ChallengeAvailability.Completed)
                    return ReopenOutcome.AlreadyCompleted;
                Console.Error.WriteLine("Reopening the same challenge card.");
                desktop.Click(position, GameScreen.Center(cardStatus.Target));
                reopened = true;
                WaitMs(700);
                continue;
            }
            if (reopened && ShowsBoard(screen, mode)) break;
            // One or two backs leave the board for the day's cards. Further backs exit Daily Challenges.
            if (backs < 2 && ShowsBoard(screen, mode) && screen.Back() is { } back)
            {
                backs++;
                Console.Error.WriteLine("Leaving the unfinished board to replay the same challenge.");
                desktop.Click(position, GameScreen.Center(back));
                WaitMs(900);
                continue;
            }
            WaitMs(400);
        }
        if (!reopened)
            throw new InvalidOperationException("Could not reopen the same daily challenge.");
        if (!WaitForDealtTiles(mode, settings, checkAlreadyEarned: true))
            return ReopenOutcome.AlreadyCompleted;
        if (!WaitForBoardSettled(mode, settings, checkAlreadyEarned: true))
            return ReopenOutcome.AlreadyCompleted;
        return ReopenOutcome.Reopened;
    }

    private void DismissNoMovesDialog(GameMode mode)
    {
        var (position, screen) = Observe();
        TryDismissNoMovesDialog(position, screen, mode);
    }

    private bool TryDismissNoMovesDialog(WindowPosition position, GameScreen screen, GameMode mode)
    {
        ScreenModal modal = ScreenModalClassifier.Classify(screen, hud, mode, token);
        Rectangle? action = modal.Kind switch
        {
            ScreenModalKind.DeadEnd => modal.SecondaryAction,
            ScreenModalKind.LightningWarning => modal.PrimaryAction,
            _ => null
        };
        if (action is not { } target) return false;
        desktop.Click(position, GameScreen.Center(target));
        WaitMs(550);
        return true;
    }

    private bool WaitForDealtTiles(GameMode mode, Settings settings, bool checkAlreadyEarned = false)
    {
        var waiting = Stopwatch.StartNew();
        while (waiting.Elapsed < navigation)
        {
            var (position, screen) = Observe();
            if (screen.BlockingPrompt is { } prompt) throw new InvalidOperationException($"The game displayed {prompt}.");
            if (checkAlreadyEarned && (screen.HasEarnedChallengeReward() || screen.IsWinResult()
                || hud.IsWin(screen.Image, mode, token)))
            {
                if (screen.HasEarnedChallengeReward() && screen.CancelStartChallenge() is { } cancelBtn)
                {
                    desktop.Click(position, GameScreen.Center(cancelBtn));
                    WaitMs(400);
                }
                return false;
            }
            if (screen.StartChallenge() is { } startBtn)
            {
                GameMode modalMode = screen.StartChallengeMode();
                if (modalMode != GameMode.Auto && modalMode != mode)
                {
                    Rectangle cancelBtn = screen.CancelStartChallenge() ?? screen.Area(0.52, 0.56, 0.74, 0.70);
                    desktop.Click(position, GameScreen.Center(cancelBtn));
                    WaitMs(650);
                    throw new InvalidOperationException($"Unexpected {modalMode} start dialog appeared instead of {mode}.");
                }
                try
                {
                    desktop.Click(position, GameScreen.Center(startBtn));
                }
                catch (GameWindowFocusException) when (activate)
                {
                    RestoreForeground(token);
                    continue;
                }
                WaitMs(55);
                Park(position, screen);
                WaitMs(650);
                continue;
            }
            if (HasDealtTiles(screen, mode, settings)) return true;
            WaitMs(80);
        }
        throw new InvalidOperationException($"Could not confirm the game screen within {navigation.TotalSeconds:0}s after waiting for the tiles to finish dealing.");
    }

    private bool HasDealtTiles(GameScreen screen, GameMode mode, Settings settings)
    {
        if (screen.StartChallenge() is not null || screen.HasLeavePrompt()
            || hud.Read(screen.Image, mode, token) is not { } state) return false;
        if (HasWhiteBanner(screen.Image, state.Board)) return false;
        bool allowGold = ChallengeModePolicy.For(mode).AllowGoldFaces;
        BoardView visible = board.Read(screen.Image, state.Board, settings.Theme, settings.Style, token,
            state.ThemeSampleY, state.Counters, allowGold: allowGold);
        if (mode == GameMode.LightningTiles && visible.Faces.Count(face => face.Lightning is not null) >= 2)
            return true;
        return visible.Faces.Length >= 8
            && visible.Faces.Count(face => face.Available
                && face.Pattern.Sum(value => value * value) > 135_000) >= 4;
    }

    internal bool WaitForBoardSettled(GameMode mode, Settings settings, bool checkAlreadyEarned = false)
    {
        var sw = Stopwatch.StartNew();
        PixelImage? previous = null;
        int starts = 0;
        while (sw.Elapsed.TotalSeconds < 6)
        {
            var (position, screen) = Observe();
            if (checkAlreadyEarned && (screen.HasEarnedChallengeReward() || screen.IsWinResult()
                || hud.IsWin(screen.Image, mode, token)))
            {
                if (screen.HasEarnedChallengeReward() && screen.CancelStartChallenge() is { } cancelBtn)
                {
                    desktop.Click(position, GameScreen.Center(cancelBtn));
                    WaitMs(400);
                }
                return false;
            }
            if (screen.StartChallenge() is { } intro && starts < 3)
            {
                GameMode modalMode = screen.StartChallengeMode();
                if (modalMode != GameMode.Auto && modalMode != mode)
                {
                    Rectangle cancelBtn = screen.CancelStartChallenge() ?? screen.Area(0.52, 0.56, 0.74, 0.70);
                    desktop.Click(position, GameScreen.Center(cancelBtn));
                    WaitMs(650);
                    throw new InvalidOperationException($"Unexpected {modalMode} start dialog appeared instead of {mode}.");
                }
                starts++;
                Console.Error.WriteLine("Starting the challenge.");
                desktop.Click(position, GameScreen.Center(intro));
                previous = null;
                sw.Restart();
                WaitMs(650);
                continue;
            }
            if (hud.Read(screen.Image, mode, token) is { } state && !HasWhiteBanner(screen.Image, state.Board))
            {
                if (previous is not null && previous.Width == screen.Image.Width && previous.Height == screen.Image.Height)
                {
                    int changed = 0;
                    Rectangle area = state.Board;
                    for (int y = 1; y < 21; y++)
                    for (int x = 1; x < 31; x++)
                    {
                        int px = area.X + area.Width * x / 31, py = area.Y + area.Height * y / 21;
                        if (previous[px, py].Difference(screen.Image[px, py]) > 27) changed++;
                    }
                    if (changed <= 6 && HasDealtTiles(screen, mode, settings)) return true;
                }
                previous = screen.Image;
            }
            else
            {
                previous = null;
            }
            WaitMs(80);
        }
        return true;
    }

    private static bool HasWhiteBanner(PixelImage image, Rectangle board)
    {
        int yStart = board.Top + board.Height * 8 / 100;
        int yEnd = board.Top + board.Height * 24 / 100;
        for (int y = yStart; y <= yEnd; y += 6)
        {
            int bright = 0;
            for (int i = 0; i < 20; i++)
            {
                int x = board.Left + board.Width * (20 + i * 3) / 100;
                if (image[x, y].Lightness >= 245) bright++;
            }
            if (bright >= 15) return true;
        }
        return false;
    }

    public GameScreen Click(Func<GameScreen, Rectangle?> target, Func<GameScreen, bool> expected, string description)
    {
        var waiting = Stopwatch.StartNew();
        TimeSpan controlRetry = navigation < TimeSpan.FromSeconds(8) ? navigation : TimeSpan.FromSeconds(8);
        int clicks = 0;
        do
        {
            var (position, screen) = Observe();
            if (screen.BlockingPrompt is { } prompt) throw new InvalidOperationException($"The game displayed {prompt}.");
            if (expected(screen)) return screen;
            Rectangle? found = target(screen);
            if (found is null)
            {
                if (waiting.Elapsed < controlRetry)
                {
                    WaitMs(250);
                    continue;
                }
                throw new InvalidOperationException($"Could not confirm the control for {description}.");
            }
            Rectangle button = found.Value;
            try
            {
                desktop.Click(position, GameScreen.Center(button));
            }
            catch (GameWindowFocusException) when (activate)
            {
                RestoreForeground(token);
                continue;
            }
            clicks++;
            WaitMs(55);
            Park(position, screen);
            TimeSpan remaining = navigation - waiting.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            TimeSpan slice = clicks < 4 && remaining > TimeSpan.FromSeconds(3) ? TimeSpan.FromSeconds(3) : remaining;
            if (WaitUntil(expected, slice) is { } reached) return reached;
        }
        while (waiting.Elapsed < navigation);
        throw new InvalidOperationException($"Could not confirm the game screen within {navigation.TotalSeconds:0}s after {description}.");
    }

    internal static Rectangle? SelectDismissButton(GameScreen screen, bool allowLeave, CancellationToken token)
    {
        Rectangle? backButton = allowLeave ? screen.Back() : null;
        Rectangle? fallback = screen.ResultDismiss() ?? screen.ContinueGame()
            ?? (allowLeave ? screen.ConfirmLeave() ?? backButton : null);
        ScreenModal modal = ScreenModalClassifier.Classify(screen, hud: null, GameMode.Auto, token);
        return modal.Kind switch
        {
            ScreenModalKind.LeavePrompt => allowLeave ? modal.PrimaryAction : null,
            ScreenModalKind.DeadEnd => modal.SecondaryAction ?? fallback,
            ScreenModalKind.WinResult => modal.PrimaryAction ?? fallback,
            ScreenModalKind.EarnedReward or ScreenModalKind.StartChallenge =>
                screen.ResultDismiss() ?? screen.ContinueGame() ?? modal.SecondaryAction
                    ?? (allowLeave ? screen.ConfirmLeave() ?? backButton : null),
            ScreenModalKind.FailRetry => modal.SecondaryAction ?? (allowLeave ? backButton : null),
            _ => fallback
        };
    }

    public GameScreen DismissUntil(Func<GameScreen, bool> expected, string description, bool allowLeave = true)
    {
        var waiting = Stopwatch.StartNew();
        int clicks = 0;
        while (waiting.Elapsed < navigation)
        {
            var (position, screen) = Observe();
            if (expected(screen)) return screen;
            Rectangle? backButton = allowLeave ? screen.Back() : null;
            Rectangle? button = SelectDismissButton(screen, allowLeave, token);
            bool clickedBack = backButton.HasValue && button == backButton;
            if (button is null)
            {
                if (screen.BlockingPrompt is { } prompt) throw new InvalidOperationException($"The game displayed {prompt}.");
                WaitMs(300);
                continue;
            }
            if (clicks >= 10)
                throw new InvalidOperationException($"Could not return to Daily Challenges after {description}.");
            try
            {
                desktop.Click(position, GameScreen.Center(button.Value));
            }
            catch (GameWindowFocusException) when (activate)
            {
                RestoreForeground(token);
                continue;
            }
            clicks++;
            WaitMs(55);
            Park(position, screen);
            WaitMs(clickedBack ? 400 : 220);
        }
        throw new InvalidOperationException($"Could not return to Daily Challenges within {navigation.TotalSeconds:0}s after {description}.");
    }

    public GameScreen WaitFor(Func<GameScreen, bool> expected, string description)
        => WaitUntil(expected, navigation)
            ?? throw new InvalidOperationException($"Could not confirm the game screen within {navigation.TotalSeconds:0}s after {description}.");

    private GameScreen? WaitUntil(Func<GameScreen, bool> expected, TimeSpan limit)
    {
        var waiting = Stopwatch.StartNew();
        do
        {
            GameScreen screen = Read();
            if (screen.BlockingPrompt is { } prompt) throw new InvalidOperationException($"The game displayed {prompt}.");
            if (expected(screen)) return screen;
            WaitMs(200);
        }
        while (waiting.Elapsed < limit);
        return null;
    }

    internal (WindowPosition Position, GameScreen Screen) Observe()
    {
        ThrowIfStopped();
        var waiting = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                WindowPosition position = desktop.ReadPosition(activeHandle);
                using Bitmap image = desktop.Capture(position);
                return (position, GameScreen.Read(text, new PixelImage(image), token));
            }
            catch (GameWindowFocusException) when (activate && waiting.Elapsed < navigation)
            {
                RestoreForeground(token);
            }
        }
    }

    private void RestoreForeground(CancellationToken cancellationToken)
    {
        control?.Check();
        activeHandle = desktop.WaitForGame(navigation, cancellationToken, activate: true).Handle;
        Console.Error.WriteLine("Restored the Mahjong window to the foreground.");
    }

    private void Park(WindowPosition position, GameScreen screen)
    {
        var point = new Point(screen.Image.Width * 78 / 100, screen.Image.Height * 42 / 100);
        try
        {
            desktop.MovePointer(position, point);
        }
        catch (InvalidOperationException)
        {
            // The side panel can be covered by a result dialog. The click already landed.
        }
    }

    internal void WaitMs(int ms)
    {
        if (control is not null)
        {
            if (control.Wait(ms))
                activeHandle = desktop.WaitForGame(navigation, token).Handle;
            return;
        }
        token.WaitHandle.WaitOne(ms);
        token.ThrowIfCancellationRequested();
    }

    private void ThrowIfStopped()
    {
        if (control is not null)
        {
            if (control.Check())
                activeHandle = desktop.WaitForGame(navigation, token).Handle;
            return;
        }
        token.ThrowIfCancellationRequested();
        if (WindowsDesktop.KeyIsDown(0x1B)) throw new OperationCanceledException();
    }
}
