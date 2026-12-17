using System.Diagnostics;
using System.Drawing;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed class GameNavigator(
    WindowsDesktop desktop, nint handle, GameTextReader text, TimeSpan navigation, CancellationToken token, RunControl? control = null,
    bool activate = false)
{
    private readonly HudReader hud = new();
    private readonly BoardReader board = new();
    private nint activeHandle = handle;

    public GameScreen Read() => Observe().Screen;

    public bool ShowsBoard(GameScreen screen, GameMode mode)
        => screen.StartChallenge() is null && !screen.HasLeavePrompt() && hud.Read(screen.Image, mode, token) is not null;

    public (int ExitCode, int Moves, string? Reason) Play(GameMode mode, Settings settings)
    {
        ThrowIfStopped();
        WaitForDealtTiles(mode, settings);
        WaitForBoardSettled(mode, settings);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromMinutes(10));
        int moves = 0;
        GamePlayer? activePlayer = null;
        try
        {
            while (moves < settings.MaxMoves)
            {
                budget.Token.ThrowIfCancellationRequested();
                var (position, screen) = Observe();
                if (hud.IsWin(screen.Image, mode, budget.Token)) return (0, moves, null);
                activePlayer = new GamePlayer(desktop, position, settings with
                {
                    Mode = mode,
                    DryRun = false,
                    MaxMoves = settings.MaxMoves - moves
                }, budget.Token, control);
                try
                {
                    int exitCode = activePlayer.Run();
                    return (exitCode, moves + activePlayer.AppliedMoves, exitCode == 0 ? null : activePlayer.StopReason);
                }
                catch (GameWindowFocusException) when (activate)
                {
                    moves += activePlayer.AppliedMoves;
                    activePlayer = null;
                    RestoreForeground(budget.Token);
                    // Input may have ended between the two clicks. Read the current
                    // board again, and let the player clear any lingering selection.
                    WaitMs(350);
                }
            }
            return (2, moves, "Reached maximum move limit.");
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested)
        {
            control?.Check();
            return (2, moves + (activePlayer?.AppliedMoves ?? 0), "Timed out after 10 minutes.");
        }
    }

    private void WaitForDealtTiles(GameMode mode, Settings settings)
    {
        var waiting = Stopwatch.StartNew();
        while (waiting.Elapsed < navigation)
        {
            var (position, screen) = Observe();
            if (screen.BlockingPrompt is { } prompt) throw new InvalidOperationException($"The game displayed {prompt}.");
            if (screen.StartChallenge() is { } startBtn)
            {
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
            if (HasDealtTiles(screen, mode, settings)) return;
            WaitMs(120);
        }
        throw new InvalidOperationException($"Could not confirm the game screen within {navigation.TotalSeconds:0}s after waiting for the tiles to finish dealing.");
    }

    private bool HasDealtTiles(GameScreen screen, GameMode mode, Settings settings)
    {
        if (screen.StartChallenge() is not null || screen.HasLeavePrompt()
            || hud.Read(screen.Image, mode, token) is not { } state) return false;
        if (HasWhiteBanner(screen.Image, state.Board)) return false;
        bool allowGold = mode is GameMode.GoldenTiles or GameMode.Auto;
        BoardView visible = board.Read(screen.Image, state.Board, settings.Theme, settings.Style, token,
            state.ThemeSampleY, state.Counters, allowGold: allowGold);
        if (mode == GameMode.LightningTiles && visible.Faces.Count(face => face.Lightning is not null) >= 2)
            return true;
        return visible.Faces.Length >= 8
            && visible.Faces.Count(face => face.Available
                && face.Pattern.Sum(value => value * value) > 135_000) >= 4;
    }

    private void WaitForBoardSettled(GameMode mode, Settings settings)
    {
        var sw = Stopwatch.StartNew();
        PixelImage? previous = null;
        while (sw.Elapsed.TotalSeconds < 6)
        {
            var (_, screen) = Observe();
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
                    if (changed <= 6 && HasDealtTiles(screen, mode, settings)) return;
                }
                previous = screen.Image;
            }
            else
            {
                previous = null;
            }
            WaitMs(120);
        }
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

    public GameScreen DismissUntil(Func<GameScreen, bool> expected, string description, bool allowLeave = true)
    {
        var waiting = Stopwatch.StartNew();
        int clicks = 0;
        while (waiting.Elapsed < navigation)
        {
            var (position, screen) = Observe();
            if (expected(screen)) return screen;
            Rectangle? backButton = allowLeave ? screen.Back() : null;
            Rectangle? button = !allowLeave
                ? screen.ResultDismiss() ?? screen.ContinueGame()
                : screen.HasLeavePrompt() ? screen.ConfirmLeave()
                : screen.ResultDismiss() ?? screen.ContinueGame() ?? screen.ConfirmLeave() ?? backButton;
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
            WaitMs(clickedBack ? 700 : 400);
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

    private (WindowPosition Position, GameScreen Screen) Observe()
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

    private void WaitMs(int ms)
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
