using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed class GamePlayer(WindowsDesktop desktop, WindowPosition window, Settings settings, CancellationToken token, RunControl? control = null, DeadEndMemory? carriedMemory = null, Dictionary<ulong, int>? carriedExhausted = null)
{
    private readonly HudReader hudReader = new();
    private readonly BoardReader boardReader = new();
    private int applied, rereads, consecutiveSkips, undoRescues;
    private Face[] lightningPreview = [];
    private MovePlanner.SuitGroup lastScoreSuit;
    private readonly DeadEndMemory deadEndMemory = carriedMemory ?? new();
    private readonly List<Point> knownSlots = [];
    private int slotScale;
    private readonly Dictionary<ulong, int> exhaustedBoards = carriedExhausted ?? [];
    private readonly Dictionary<(Point First, Point Second), (Rgb[] First, Rgb[] Second)> rejectedPairs = [];

    public int AppliedMoves => applied;
    public string? StopReason { get; private set; }
    public bool RestartRequested { get; private set; }
    public DeadEndMemory DeadEnds => deadEndMemory;
    public Dictionary<ulong, int> ExhaustedBoards => exhaustedBoards;

    internal static bool ShouldRestartAfterUndos(int restartsUsed, int restartLimit = 10)
        => restartsUsed < restartLimit;

    public int Run()
    {
        PixelImage image = null!;
        Hud? hud = null;
        for (int attempt = 0; hud is null && attempt < 4; attempt++)
        {
            using var screenshot = desktop.Capture(window);
            image = new PixelImage(screenshot);
            hud = hudReader.Read(image, settings.Mode, token);
            if (hud is null) WaitMs(180);
        }
        if (hud is null)
            throw new HudNotFoundException();
        var state = ReadBoard(image, hud);
        if (settings.DryRun)
        {
            Report.Print(state.Hud, state.Board, state.Moves);
            return state.Moves.Length > 0 ? 0 : 2;
        }

        if (hud.Mode == GameMode.LightningTiles)
        {
            if (hud.Counters.Length == 0) return Stop("Could not read any lightning countdown counters.");
            state = ReadLightningPreview(state);
        }
        if ((state.Moves.Length > 0 || hud.Mode == GameMode.LightningTiles) && ClearSelection(state))
        {
            using var deselected = desktop.Capture(window);
            state = ReadBoard(new PixelImage(deselected), hud);
        }

        var history = new Stack<Branch>();
        history.Push(new Branch(state.Hud, state.Moves, state.Board.TileWidth));
        while (history.TryPeek(out var branch))
        {
            try
            {
            if (CheckStop())
            {
                window = desktop.WaitForGame(TimeSpan.FromSeconds(settings.TimeoutSeconds), token);
                using var resumedFrame = desktop.Capture(window);
                var resumedImage = new PixelImage(resumedFrame);
                if (hudReader.Read(resumedImage, state.Hud.Mode, token, state.Hud) is { } resumedHud)
                {
                    state = ReadBoard(resumedImage, resumedHud);
                    branch.Refresh(state.Moves);
                }
            }
            if (applied >= settings.MaxMoves)
            {
                Console.Error.WriteLine($"Stopped after {applied} verified moves.");
                return 0;
            }

            Move? move = branch.Next();
            if (move is not null && branch.HasCanonicalHash)
            {
                int? expectedScore = state.Hud.Mode switch
                {
                    GameMode.DailyClassic or GameMode.Classic => 0,
                    GameMode.LightningTiles when !move.Special && state.Hud.Counters.Length > 0 =>
                        state.Hud.Counters.Sum(c => Math.Max(0, c.MovesLeft - 1)),
                    GameMode.GoldenTiles => state.Hud.Progress.GetValueOrDefault() + (move.Special ? 1 : 0),
                    GameMode.MatchAttack => state.Hud.Progress.GetValueOrDefault() + 1,
                    _ => null
                };
                if (expectedScore is { } scoreLimit)
                {
                    ulong nextHash = NextStateHash(branch, move, out bool hasCanonical);
                    if (hasCanonical && nextHash != 0
                        && exhaustedBoards.TryGetValue(nextHash, out int passedScore) && passedScore >= scoreLimit)
                    {
                        branch.RecordAttempt(move);
                        continue;
                    }
                }
            }
            if (move is null && !branch.Rescanned)
            {
                branch.Rescanned = true;
                using var latest = WaitForFrame();
                PixelImage imageAfterWait = new(latest);
                if (!hudReader.ReadNoMovesDialog(imageAfterWait, token).Present
                    && hudReader.Read(imageAfterWait, state.Hud.Mode, token, state.Hud) is { } rescanHud
                    && !UndoTray.Changed(state.Image, imageAfterWait, state.Hud.Board))
                {
                    state = ReadBoard(imageAfterWait, rescanHud, recovery: true);
                    branch.Refresh(state.Moves);
                    move = branch.Next();
                    if (move is not null)
                        Console.Error.WriteLine("Found another candidate after rescanning the board.");
                }
            }
            bool hinted = false;
            if (move is null && settings.Hints && state.Hud is { Mode: GameMode.Classic, Matches: > 0 }
                && !branch.HintUsed && state.Board.TileWidth > 0)
            {
                move = ReadHint(state, out bool clicked);
                if (clicked) branch.HintUsed = true;
                hinted = move is not null;
                if (hinted) branch.Last = move;
            }
            if (move is null)
            {
                if (applied > 0)
                {
                    if (IsCascadeOrWin(state.Image, state.Hud.Mode))
                    {
                        Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                        return 0;
                    }
                    using var liveCheck = desktop.Capture(window);
                    var liveCheckImage = new PixelImage(liveCheck);
                    if (IsCascadeOrWin(liveCheckImage, state.Hud.Mode))
                    {
                        Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                        return 0;
                    }
                    if (state.Hud.Mode is GameMode.DailyClassic or GameMode.Classic
                        && applied >= 15 && state.Board.Faces.Length <= 18)
                    {
                        WaitMs(180);
                        using var liveCheck2 = desktop.Capture(window);
                        var check2Image = new PixelImage(liveCheck2);
                        if (BoardGridDiff(liveCheckImage, check2Image, state.Hud.Board) >= 14
                            && WaitForWin(state.Hud.Mode, check2Image, 45))
                        {
                            Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                            return 0;
                        }
                    }
                }
                MarkBoardExhausted(branch, state);
                return HoldForReview(state, "No further reliable matching pair was found.");
            }

            using var current = desktop.Capture(window);
            var before = new PixelImage(current);
            bool unchanged = applied > 0 && !hinted
                && LooksLikeSameFace(state.Image, before, move.First)
                && LooksLikeSameFace(state.Image, before, move.Second)
                && !UndoTray.Changed(state.Image, before, state.Hud.Board);
            var live = unchanged ? state.Hud : hudReader.Read(before, state.Hud.Mode, token, state.Hud);
            if (live is null)
            {
                if (applied > 0 && hudReader.IsWin(before, state.Hud.Mode, token))
                {
                    Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                    return 0;
                }
                // The explosion card hides the countdown. A missing HUD used to abandon the
                // challenge while 继续游戏 was still on screen.
                if (ConfirmedDeadEnd(before))
                {
                    Console.Error.WriteLine("The game reported no more matches.");
                    return RestartInsteadOfUndo(state, "The game reported no more matches.");
                }
                return Stop("The HUD could not be verified before the planned move.");
            }
            if (ConfirmedDeadEnd(before))
            {
                Console.Error.WriteLine("The game reported no more matches.");
                return RestartInsteadOfUndo(state, "The game reported no more matches.");
            }
            if (!SameProgress(live, state.Hud)
                || !hinted && (!LooksLikeSameFace(state.Image, before, move.First) || !LooksLikeSameFace(state.Image, before, move.Second)))
            {
                if (applied > 10 && state.Hud.Mode is GameMode.DailyClassic or GameMode.Classic
                    && IsCascadeOrWin(before, state.Hud.Mode))
                {
                    Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                    return 0;
                }
                if (++rereads > 5 || applied == 0 && UndoTray.Changed(state.Image, before, live.Board))
                    return Stop(!SameProgress(live, state.Hud)
                        ? "The HUD progress changed before the planned move."
                        : "The visible tiles changed before the planned move.");
                WaitMs(120);
                using var refreshed = desktop.Capture(window);
                var refreshedImage = new PixelImage(refreshed);
                var refreshedHud = hudReader.Read(refreshedImage, state.Hud.Mode, token, live) ?? live;
                state = ReadBoard(refreshedImage, refreshedHud);
                branch.Refresh(state.Moves);
                continue;
            }

            branch.RecordAttempt(move);
            branch.Before = (Sample(before, move.First), Sample(before, move.Second));
            bool timed = Timed(live.Mode);
            desktop.Click(window, move.A);
            WaitMs(timed ? 16 : 38);
            CheckStop();
            desktop.Click(window, move.B);
            desktop.MovePointer(window, Gutter(state.Hud));

            bool confirmed = false;
            bool checkedLightningWin = false;
            bool pendingAnimation = false;
            for (int attempt = 0; attempt < (pendingAnimation ? 14 : timed ? 10 : 6); attempt++)
            {
                using var frame = WaitForFrame(timed);
                var after = new PixelImage(frame);
                bool changed = FaceChange(before, after, move.First) > 18 && FaceChange(before, after, move.Second) > 18;
                bool trayChanged = UndoTray.Changed(before, after, live.Board);
                if (!changed && !trayChanged)
                {
                    if (!pendingAnimation && !move.Special && attempt >= (timed ? 8 : 4)) break;
                    continue;
                }
                pendingAnimation = true;
                var next = hudReader.Read(after, live.Mode, token, live);
                if (changed && ((next?.ReachedGoal == true && ConfirmGoalWin(next, after))
                    || (next is null || live.Mode == GameMode.ScoreAttack && next.Progress >= next.Target)
                        && hudReader.IsWin(after, live.Mode, token)))
                {
                    Console.Error.WriteLine($"Game completed after {++applied} verified moves.");
                    return 0;
                }
                if (changed && !checkedLightningWin && live.Mode == GameMode.LightningTiles
                    && live.Counters.Length == 1 && move.Special && next is { Counters.Length: 0 })
                {
                    checkedLightningWin = true;
                    if (WaitForWin(live.Mode, after))
                    {
                        Console.Error.WriteLine($"Game completed after {++applied} verified moves.");
                        return 0;
                    }
                }
                bool? trayPairCache = null;
                bool HasTrayPair() => trayPairCache ??= trayChanged && UndoTray.ContainsPair(after, live.Board, move, settings.Style);
                if (next is null && changed && HasTrayPair() && hudReader.ReadNoMovesDialog(after, token).Present)
                    next = live;
                if (next is not null && (Accepted(live, next) && (live.Remaining.HasValue || trayChanged || changed)
                    || live.Remaining is null && trayChanged && (changed || HasTrayPair())))
                {
                    if (CommitConfirmedMove(move, live, next, after, branch, history, ref state, alreadySettled: false))
                        return 0;
                    confirmed = true;
                    break;
                }
            }
            if (!confirmed)
            {
                using var unsettled = desktop.Capture(window);
                var retryImage = WaitForSettledBoard(new PixelImage(unsettled), live.Board, timed);
                var currentHud = hudReader.Read(retryImage, live.Mode, token, live);
                bool bothVanished = FaceChange(before, retryImage, move.First) > 18 && FaceChange(before, retryImage, move.Second) > 18;
                if (currentHud is null && bothVanished && WaitForWin(live.Mode, retryImage))
                {
                    Console.Error.WriteLine($"Game completed after {++applied} verified moves.");
                    return 0;
                }
                bool retryTrayChanged = UndoTray.Changed(before, retryImage, live.Board);
                if (bothVanished && currentHud is not null
                    && ((Accepted(live, currentHud) && (live.Remaining.HasValue || retryTrayChanged))
                        || (live.Remaining is null && retryTrayChanged && UndoTray.ContainsPair(retryImage, live.Board, move, settings.Style))))
                {
                    if (CommitConfirmedMove(move, live, currentHud, retryImage, branch, history, ref state, alreadySettled: true))
                        return 0;
                    continue;
                }
                bool stillPresent = LooksLikeSameFace(before, retryImage, move.First)
                    || LooksLikeSameFace(before, retryImage, move.Second);
                bool progress = currentHud is not null && Accepted(live, currentHud);
                if (ConfirmedDeadEnd(retryImage))
                {
                    Console.Error.WriteLine("The game reported no more matches.");
                    return RestartInsteadOfUndo(state, "The game reported no more matches.");
                }
                // A selection highlight changes tile pixels without removing them. No tray change
                // and no HUD progress means the click did not match; skip it instead of stopping.
                if (!retryTrayChanged && !progress)
                {
                    if (currentHud is null) currentHud = live;
                }
                else
                {
                    bool trayAbort = retryTrayChanged && (!stillPresent || progress);
                    if (trayAbort || (currentHud is not null && live.Remaining.HasValue && live.Remaining != currentHud.Remaining))
                        return Stop($"The game did not confirm the pair ({move.A.X},{move.A.Y}) + ({move.B.X},{move.B.Y}).");
                    if (currentHud is null && !stillPresent)
                    {
                        if (ConfirmedDeadEnd(retryImage))
                        {
                            Console.Error.WriteLine("The game reported no more matches.");
                            return RestartInsteadOfUndo(state, "The game reported no more matches.");
                        }
                        return Stop($"The game did not confirm the pair ({move.A.X},{move.A.Y}) + ({move.B.X},{move.B.Y}).");
                    }
                    if (currentHud is null) currentHud = live;
                }
                // A blocked gutter used to end the challenge. The pair is still on the board;
                // drop the selection and let the planner try something else.
                if (!ClearSelection(state))
                {
                    desktop.Click(window, move.B);
                    WaitMs(80);
                }
                using var reset = WaitForFrame();
                var resetImage = WaitForSettledBoard(new PixelImage(reset), live.Board, timed);
                Hud? resetHud = hudReader.Read(resetImage, live.Mode, token, live);
                bool resetStillPresent = LooksLikeSameFace(before, resetImage, move.First)
                    || LooksLikeSameFace(before, resetImage, move.Second);
                bool resetTrayAbort = UndoTray.Changed(before, resetImage, live.Board)
                    && (!resetStillPresent || (resetHud is not null && Accepted(live, resetHud)));
                if (resetTrayAbort || (resetHud is null && !resetStillPresent))
                    return Stop("The board could not be verified after clearing the selection.");
                if (resetHud is null) resetHud = currentHud ?? live;
                bool trayQuiet = !UndoTray.Changed(before, resetImage, live.Board);
                if (!hinted && trayQuiet && (resetStillPresent
                    || (LooksLikeSameFace(before, resetImage, move.First) && LooksLikeSameFace(before, resetImage, move.Second))))
                    rejectedPairs[(move.A, move.B)] = branch.Before.Value;
                if (++consecutiveSkips >= 12)
                {
                    consecutiveSkips = 0;
                    branch.Rescanned = true;
                    branch.Refresh([]);
                    Console.Error.WriteLine("Exhausted branch after repeated unconfirmed pair attempts.");
                    continue;
                }
                state = ReadBoard(resetImage, resetHud);
                branch.Refresh(state.Moves);
                Console.Error.WriteLine($"Skipped unchanged pair {DescribeMove(move)}.");
            }
            }
            catch (GameWindowFocusException) when (settings.Activate)
            {
                window = desktop.WaitForGame(TimeSpan.FromSeconds(settings.TimeoutSeconds), token, activate: true);
                Console.Error.WriteLine("Restored the Mahjong window to the foreground.");
                WaitMs(300);
                using var recoveredFrame = desktop.Capture(window);
                var recoveredImage = new PixelImage(recoveredFrame);
                if (hudReader.Read(recoveredImage, state.Hud.Mode, token, state.Hud) is { } recoveredHud)
                {
                    state = ReadBoard(recoveredImage, recoveredHud, recovery: branch.Rescanned);
                    if (ClearSelection(state))
                    {
                        using var deselectedFrame = desktop.Capture(window);
                        var deselectedImage = new PixelImage(deselectedFrame);
                        state = ReadBoard(deselectedImage, hudReader.Read(deselectedImage, state.Hud.Mode, token, recoveredHud) ?? recoveredHud, recovery: branch.Rescanned);
                    }
                    branch.Refresh(state.Moves);
                }
            }

        }
        return HoldForReview(state, "No solution was found in the explored moves.");
    }

    private bool CommitConfirmedMove(Move move, Hud live, Hud next, PixelImage after,
        Branch branch, Stack<Branch> history, ref State state, bool alreadySettled)
    {
        applied++;
        rereads = 0;
        consecutiveSkips = 0;
        if (live.Mode == GameMode.ScoreAttack)
        {
            var suit = MovePlanner.ClassifySuit(move.First);
            if (suit == MovePlanner.SuitGroup.Unknown) suit = MovePlanner.ClassifySuit(move.Second);
            lastScoreSuit = suit;
        }
        EvictRejectedNear(move.A, move.B, state.Board.TileWidth);
        Console.Error.WriteLine($"Move {applied}: {DescribeMove(move)}");
        bool fastTimed = Timed(live.Mode);
        var settledImage = alreadySettled ? after : WaitForSettledBoard(after, live.Board, fastTimed);
        bool lastDailyPair = next.Mode == GameMode.DailyClassic && state.Board.Faces.Length == 2;
        bool scoreGoal = next.Mode == GameMode.ScoreAttack && next.Target > 0 && next.Score >= next.Target;
        bool lightningGoal = next.Mode == GameMode.LightningTiles && live.Counters.Length == 1 && move.Special
            && next.Counters.Length == 0;
        bool nearEnd = lastDailyPair || scoreGoal || lightningGoal
            || next.Remaining is <= 4
            || (next.Mode == GameMode.ScoreAttack && next.Target > 0 && next.Score >= next.Target - 400)
            || (next.Mode == GameMode.MatchAttack && next.Target > 0 && next.Progress >= next.Target - 1)
            || (next.Mode == GameMode.LightningTiles && live.Counters.Length <= 1);
        var settledHud = !alreadySettled && (nearEnd || HudStripChanged(after, settledImage, live.Board))
            ? hudReader.Read(settledImage, next.Mode, token, next)
            : next;
        lightningGoal = next.Mode == GameMode.LightningTiles && live.Counters.Length == 1 && move.Special
            && (settledHud?.Counters.Length ?? next.Counters.Length) == 0;
        if ((settledHud?.ReachedGoal == true && ConfirmGoalWin(settledHud, settledImage))
            || settledHud is null && hudReader.IsWin(settledImage, next.Mode, token)
            || (lastDailyPair || scoreGoal || lightningGoal) && WaitForWin(next.Mode, settledImage))
        {
            Console.Error.WriteLine($"Game completed after {applied} verified moves.");
            return true;
        }
        state = ReadBoard(settledImage, settledHud ?? next);
        if (state.Board.TileWidth != 0 && state.Moves.Length > 0
            && Math.Abs(state.Board.TileWidth - branch.TileWidth) > branch.TileWidth * .12)
        {
            using var zoomed = WaitForFrame();
            var zoomedImage = new PixelImage(zoomed);
            state = ReadBoard(zoomedImage, hudReader.Read(zoomedImage, next.Mode, token, state.Hud) ?? state.Hud);
            Console.Error.WriteLine($"Board scale {state.Board.TileWidth}px.");
        }
        bool deadEnd = state.Moves.Length == 0 || state.Board.TileWidth < branch.TileWidth * .58;
        if (deadEnd && ConfirmedDeadEnd(state.Image))
            state = state with { Moves = [] };
        bool scaleZoomed = !deadEnd && state.Board.TileWidth > 0
            && Math.Abs(state.Board.TileWidth - branch.TileWidth) > branch.TileWidth * .12;
        ulong childHash = NextStateHash(branch, move, out bool childCanonical);
        childCanonical &= !scaleZoomed;
        bool exhausted = !deadEnd && WasBoardExhausted(childCanonical, childHash, state);
        history.Push(new Branch(state.Hud, exhausted ? [] : state.Moves, state.Board.TileWidth)
        {
            Rescanned = exhausted,
            StateHash = childHash,
            HasCanonicalHash = childCanonical
        });
        return false;
    }

    private Move? ReadHint(State state, out bool clicked)
    {
        clicked = false;
        using var original = desktop.Capture(window);
        var before = new PixelImage(original);
        Rectangle board = state.Hud.Board;
        var button = new Point(board.Width * 36 / 1000, board.Bottom - board.Width * 354 / 1000);
        if (!board.Contains(button)) return null;
        // The classic bulb glyph is white on all four themed sidebars.
        int white = 0;
        for (int y = -board.Width / 76; y <= board.Width / 76; y += 2)
        for (int x = -board.Width / 115; x <= board.Width / 115; x += 2)
        {
            Rgb p = before[button.X + x, button.Y + y];
            if (Math.Min(p.Red, Math.Min(p.Green, p.Blue)) >= 205) white++;
        }
        if (white < board.Width / 65) return null;
        clicked = true;
        desktop.Click(window, button);
        desktop.MovePointer(window, Gutter(state.Hud));
        for (int i = 0; i < 6; i++)
        {
            using var active = WaitForFrame();
            var spots = HintReader.Find(before, new PixelImage(active), board, state.Board.TileWidth);
            if (spots.Length != 2) continue;
            Face a = FromHint(spots[0]), b = FromHint(spots[1]);
            Console.Error.WriteLine("Verified two highlighted tiles from the in-game hint.");
            return new Move(a, b, 0, false, 0);
        }
        ClearSelection(state);
        WaitMs(250);
        return null;
    }

    private static Face FromHint(Rectangle bounds)
        => new(bounds, FaceKind.Regular, true, [], 0);

    private State ReadLightningPreview(State state)
    {
        int width = state.Image.Width;
        Point lamp = new(width * 946 / 1000, state.Hud.ThemeSampleY + width * 74 / 1000);
        if (state.Board.Faces.Count(face => face.Kind == FaceKind.Regular) > 2)
        {
            var frameColor = state.Image[lamp.X - width / 24, lamp.Y];
            if (frameColor.Red > 160 && frameColor.Red - frameColor.Blue > 65)
            {
                desktop.Click(window, lamp);
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    using var captured = WaitForFrame();
                    var image = new PixelImage(captured);
                    state = ReadBoard(image, state.Hud);
                    if (state.Board.Faces.Count(face => face.Kind == FaceKind.Regular) <= 2
                        && state.Board.Faces.Any(face => face.Lightning is not null)) break;
                }
            }
        }

        bool previewActive = state.Board.Faces.Count(face => face.Kind == FaceKind.Regular) <= 2;
        if (previewActive)
        {
            lightningPreview = state.Board.Faces.Where(face => face.Lightning is not null).ToArray();
            if (lightningPreview.Length > 0)
                Console.Error.WriteLine($"Located {lightningPreview.Length} lightning tiles from preview.");
            desktop.Click(window, lamp);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                using var restored = WaitForFrame();
                var normalImage = new PixelImage(restored);
                state = ReadBoard(normalImage, hudReader.Read(normalImage, state.Hud.Mode, token, state.Hud) ?? state.Hud);
                if (state.Board.Faces.Count(face => face.Kind == FaceKind.Regular) > 2) break;
            }
        }
        return state;
    }

    private bool ClearSelection(State state)
    {
        if (state.Board.TileWidth == 0 && state.Hud.Mode != GameMode.LightningTiles) return false;
        int margin = Math.Max(8, state.Board.TileWidth / 2);
        foreach (Point gutter in ClearPoints(state.Hud))
        {
            if (!state.Hud.Board.Contains(gutter)) continue;
            if (state.Board.Faces.Any(f => Rectangle.Inflate(f.Bounds, margin, margin).Contains(gutter))) continue;
            if (state.Image[gutter.X, gutter.Y].Lightness > 165) continue;
            desktop.Click(window, gutter);
            WaitMs(90);
            return true;
        }
        return false;
    }

    private static IEnumerable<Point> ClearPoints(Hud hud)
    {
        Rectangle board = hud.Board;
        yield return Gutter(hud);
        yield return new(board.Left + board.Width / 28, board.Top + board.Height / 6);
        yield return new(board.Right - board.Width / 22, board.Top + board.Height / 3);
        yield return new(board.Left + board.Width / 2, board.Top + board.Height / 14);
        yield return new(board.Left + board.Width / 18, board.Bottom - board.Height / 5);
    }

    private static Point Gutter(Hud hud)
        => new(hud.Board.Right - hud.Board.Width / 30, hud.Board.Top + hud.Board.Height / 6);

    private bool WasBoardExhausted(bool hasCanonical, ulong stateHash, State state)
        => TryGetSearchScore(state.Hud, out int score)
            && exhaustedBoards.TryGetValue(hasCanonical ? stateHash : BoardFingerprint(state), out int passedScore)
            && passedScore >= score;

    private void MarkBoardExhausted(Branch branch, State state)
    {
        if (!TryGetSearchScore(state.Hud, out int score) || (!branch.HasCanonicalHash && state.Board.TileWidth == 0)) return;
        ulong fingerprint = branch.HasCanonicalHash ? branch.StateHash : BoardFingerprint(state);
        exhaustedBoards[fingerprint] = Math.Max(score, exhaustedBoards.GetValueOrDefault(fingerprint));
    }

    internal static ulong Mix64(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    private ulong SlotHash(Point p, int tileWidth)
    {
        if (tileWidth <= 0) return 0;
        if (slotScale == 0) slotScale = tileWidth;
        if (Math.Abs(tileWidth - slotScale) > slotScale * .15) return 0;
        double tol = slotScale * .45;
        for (int i = 0; i < knownSlots.Count; i++)
        {
            Point s = knownSlots[i];
            if (Math.Abs(s.X - p.X) <= tol && Math.Abs(s.Y - p.Y) <= tol)
                return Mix64((ulong)(i + 1));
        }
        knownSlots.Add(p);
        return Mix64((ulong)knownSlots.Count);
    }

    private ulong NextStateHash(Branch branch, Move move, out bool hasCanonical)
    {
        if (!branch.HasCanonicalHash)
        {
            hasCanonical = false;
            return 0;
        }
        ulong a = SlotHash(move.A, branch.TileWidth);
        ulong b = SlotHash(move.B, branch.TileWidth);
        if (a == 0 || b == 0)
        {
            hasCanonical = false;
            return 0;
        }
        hasCanonical = true;
        return branch.StateHash ^ a ^ b;
    }

    private static bool TryGetSearchScore(Hud hud, out int score)
    {
        switch (hud.Mode)
        {
            case GameMode.ScoreAttack:
                score = hud.Score.GetValueOrDefault();
                return hud.Score.HasValue;
            case GameMode.LightningTiles:
                score = hud.Counters.Sum(c => c.MovesLeft);
                return hud.Counters.Length > 0;
            case GameMode.DailyClassic:
            case GameMode.Classic:
            case GameMode.GoldenTiles:
            case GameMode.MatchAttack:
                score = hud.Progress.GetValueOrDefault();
                return true;
            default:
                score = 0;
                return false;
        }
    }

    private static bool HudStripChanged(PixelImage a, PixelImage b, Rectangle board)
    {
        int topHeight = Math.Max(1, board.Top);
        int changed = 0;
        for (int y = 1; y <= 7; y++)
        for (int x = 1; x <= 39; x++)
        {
            int px = a.Width * x / 40, py = topHeight * y / 8;
            if (a[px, py].Difference(b[px, py]) > 24 && ++changed > 2) return true;
        }
        return false;
    }

    private static ulong BoardFingerprint(State state)
    {
        ulong hash = 14695981039346656037;
        int tileWidth = state.Board.TileWidth;
        if (tileWidth > 0 && state.Board.Faces.Length > 0)
        {
            int step = Math.Max(8, tileWidth / 2);
            foreach (var key in state.Board.Faces
                .Select(f => (X: f.Center.X / step, Y: f.Center.Y / step, A: f.Available ? 1 : 0))
                .OrderBy(k => k.Y).ThenBy(k => k.X).ThenBy(k => k.A))
            {
                hash ^= (ulong)(key.X * 73856093 ^ key.Y * 19349663 ^ key.A);
                hash *= 1099511628211;
            }
            return hash;
        }
        Rectangle board = state.Hud.Board;
        for (int y = 1; y < 50; y++)
        for (int x = 1; x < 60; x++)
        {
            if (x is < 9 or > 51) continue;
            var pixel = state.Image[board.X + board.Width * x / 60, board.Y + board.Height * y / 50];
            hash ^= (ulong)(pixel.Red / 20 + pixel.Green / 20 * 16 + pixel.Blue / 20 * 256);
            hash *= 1099511628211;
        }
        return hash;
    }

    private PixelImage WaitForSettledBoard(PixelImage previous, Rectangle board, bool fastTimed = false)
    {
        int maxAttempts = fastTimed ? 7 : 9;
        int delayMs = fastTimed ? 40 : 60;
        int threshold = fastTimed ? 8 : 5;
        int stableFrames = 0;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            WaitMs(delayMs);
            using var shot = desktop.Capture(window);
            var current = new PixelImage(shot);
            int changed = BoardGridDiff(previous, current, board);
            bool stable = changed <= threshold && !UndoTray.Changed(previous, current, board);
            stableFrames = stable ? stableFrames + 1 : 0;
            previous = current;
            if (stableFrames >= 2) break;
        }
        return previous;
    }

    private static int BoardGridDiff(PixelImage a, PixelImage b, Rectangle board)
    {
        int changed = 0;
        for (int y = 1; y < 21; y++)
        for (int x = 1; x < 31; x++)
        {
            int px = board.X + board.Width * x / 31, py = board.Y + board.Height * y / 21;
            if (a[px, py].Difference(b[px, py]) > 27) changed++;
        }
        return changed;
    }

    private Bitmap WaitForFrame(bool fast = false)
    {
        WaitMs(fast ? 25 : 75);
        return desktop.Capture(window);
    }

    private static bool Timed(GameMode mode)
        => mode is GameMode.LightningTiles or GameMode.MatchAttack or GameMode.ScoreAttack;

    private bool IsCascadeOrWin(PixelImage frame, GameMode mode)
        => hudReader.IsWin(frame, mode, token)
            || (hudReader.IsAutoCompleting(frame, mode, token) && WaitForWin(mode, frame, 45));

    private bool ConfirmGoalWin(Hud hud, PixelImage image)
    {
        if (hud.Mode == GameMode.Classic) return true;
        if (WaitForWin(hud.Mode, image)) return true;
        using var screenshot = desktop.Capture(window);
        return hudReader.Read(new PixelImage(screenshot), hud.Mode, token, hud) is null;
    }

    private bool WaitForWin(GameMode mode, PixelImage image, int maxAttempts = 28)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (hudReader.IsWin(image, mode, token)) return true;
            WaitMs(210);
            using var screenshot = desktop.Capture(window);
            image = new PixelImage(screenshot);
        }
        return false;
    }

    private bool CheckStop()
    {
        if (control is not null) return control.Check();
        token.ThrowIfCancellationRequested();
        if (WindowsDesktop.KeyIsDown(0x1B)) throw new OperationCanceledException();
        return false;
    }

    private void WaitMs(int ms)
    {
        if (control is not null)
        {
            if (control.Wait(ms))
                window = desktop.WaitForGame(TimeSpan.FromSeconds(settings.TimeoutSeconds), token);
            return;
        }
        token.WaitHandle.WaitOne(ms);
        token.ThrowIfCancellationRequested();
    }

    private State ReadBoard(PixelImage image, Hud hud, bool recovery = false)
    {
        bool allowGold = hud.Mode is GameMode.GoldenTiles or GameMode.Auto;
        var board = boardReader.Read(image, hud.Board, settings.Theme, settings.Style, token, hud.ThemeSampleY, hud.Counters, recovery, allowGold);
        if (lightningPreview.Length > 0)
            board = AddVisibleLightning(image, hud, board);
        var moves = MovePlanner.Find(board, hud.Mode, token, hud.Counters, lightningPreview, recovery,
                hud.Mode == GameMode.ScoreAttack ? lastScoreSuit : MovePlanner.SuitGroup.Unknown,
                deadEndMemory, hud.Board)
            .Where(move => !WasRejected(image, move, board.TileWidth)).ToArray();
        return new State(image, hud, board, moves);
    }

    private bool WasRejected(PixelImage image, Move move, int tileWidth)
    {
        if (move.Special && move.First.Lightning is { MovesLeft: <= 2 }) return false;
        int tolerance = Math.Max(18, tileWidth / 3);
        foreach (var ((first, second), rejected) in rejectedPairs)
        {
            bool direct = NearPoint(first, move.A, tolerance) && NearPoint(second, move.B, tolerance);
            bool swapped = NearPoint(first, move.B, tolerance) && NearPoint(second, move.A, tolerance);
            if (!direct && !swapped) continue;
            if (direct && SameSample(image, move.First, rejected.First) && SameSample(image, move.Second, rejected.Second)
                || swapped && SameSample(image, move.First, rejected.Second) && SameSample(image, move.Second, rejected.First))
                return true;
        }
        return false;

        static bool NearPoint(Point p, Point q, int tol) => Math.Abs(p.X - q.X) <= tol && Math.Abs(p.Y - q.Y) <= tol;

        static bool SameSample(PixelImage img, Face face, Rgb[] prior)
        {
            if (Difference(prior, Sample(img, face)) <= 8) return true;
            if (face.Lightning is not { } counter) return false;
            int hue = LightningReader.FaceHue(img, face.Bounds);
            return hue >= 0 && LightningReader.HueDistance(hue, counter.Hue) <= 28;
        }
    }

    private void EvictRejectedNear(Point movedA, Point movedB, int tileWidth)
    {
        if (rejectedPairs.Count == 0) return;
        foreach (var key in rejectedPairs.Keys.ToArray())
        {
            if (ShouldEvictRejected(key.First, key.Second, movedA, movedB, tileWidth))
                rejectedPairs.Remove(key);
        }
    }

    internal static bool ShouldEvictRejected(Point rejectedA, Point rejectedB, Point movedA, Point movedB, int tileWidth)
    {
        int reach = Math.Max(120, (int)(tileWidth * 2.5));
        return Within(rejectedA, movedA, reach) || Within(rejectedA, movedB, reach)
            || Within(rejectedB, movedA, reach) || Within(rejectedB, movedB, reach);

        static bool Within(Point p, Point q, int r) => Math.Abs(p.X - q.X) <= r && Math.Abs(p.Y - q.Y) <= r;
    }

    private BoardView AddVisibleLightning(PixelImage image, Hud hud, BoardView board)
    {
        var faces = board.Faces.ToList();
        foreach (Face preview in lightningPreview)
        {
            if (preview.Lightning is not { } bolt) continue;
            var current = hud.Counters.FirstOrDefault(counter =>
                LightningReader.HueDistance(counter.Hue, bolt.Hue) <= 20);
            if (current is null || faces.Any(face => face.Bounds.Contains(preview.Center))) continue;
            int hue = LightningReader.FaceHue(image, preview.Bounds, bolt.Hue is > 33 and < 78);
            if (hue < 0 || LightningReader.HueDistance(current.Hue, hue) > 28) continue;
            faces.Add(preview with { Lightning = current, Available = BoardReader.IsLightningAvailable(preview, faces, image) });
        }
        return board with { Faces = faces.ToArray() };
    }

    private State? Rollback(State deadState, Stack<Branch> history, int requestedSteps, out int actualUndone)
    {
        actualUndone = 0;
        if (requestedSteps <= 0 || history.Count <= 1) return null;
        Rectangle board = deadState.Hud.Board;
        using var originalFrame = desktop.Capture(window);
        var collapsed = new PixelImage(originalFrame);
        var dialog = hudReader.ReadNoMovesDialog(collapsed, token);
        // OCR often misses this card. The white heading on the teal panel is enough to know it is in the way.
        bool covered = dialog.Present || HudReader.LooksLikeNoMovesPanel(collapsed);
        if (covered)
        {
            Point resume = dialog.ContinueButton
                ?? new Point(collapsed.Width * 38 / 100, collapsed.Height * 62 / 100);
            Console.Error.WriteLine("No more matches on the board. Continuing, then undoing.");
            desktop.Click(window, resume);
            using var resumed = WaitForFrame();
            collapsed = WaitForSettledBoard(new PixelImage(resumed), board);
        }

        // Record all currently visible paired tiles & their up/down/left/right neighbors on the unobstructed dead-end board.
        bool allowGold = deadState.Hud.Mode is GameMode.GoldenTiles or GameMode.Auto;
        BoardView deadBoard = covered || deadState.Board.Faces.Length == 0
            ? boardReader.Read(collapsed, board, settings.Theme, settings.Style, token,
                deadState.Hud.ThemeSampleY, deadState.Hud.Counters, allowGold: allowGold)
            : deadState.Board;
        var undonePreview = history.Skip(1).Take(requestedSteps)
            .Where(b => b.Last is not null)
            .Select(b => (b.Last!.A, b.Last!.B))
            .ToArray();
        deadEndMemory.RecordDeadEnd(deadBoard, board, deadState.Hud.Mode, undonePreview);

        int stepsTarget = requestedSteps;
        bool retriedClick = false;
        bool listOpen = false;
        while (history.Count > 1 && actualUndone < stepsTarget)
        {
            int remaining = stepsTarget - actualUndone;
            if (!listOpen)
                desktop.Click(window, UndoTray.Button(board));
            listOpen = false;
            PixelImage? expanded = null;
            int bestRows = 0;
            int stableRows = 0;
            int wantedRows = Math.Min(Math.Max(remaining, 1), UndoTray.VisiblePage);
            for (int attempt = 0; attempt < 8; attempt++)
            {
                using var showing = WaitForFrame();
                var image = new PixelImage(showing);
                int rows = UndoTray.RowTops(collapsed, image, board).Length;
                if (rows > bestRows)
                {
                    bestRows = rows;
                    stableRows = 0;
                    expanded = image;
                }
                else if (rows == bestRows && rows > 0)
                {
                    stableRows++;
                    expanded = image;
                }
                if (stableRows >= 2 && rows >= wantedRows) break;
                if (stableRows >= 2 && attempt >= 5 && rows >= 1) break;
            }
            if (expanded is null) return null;
            Point? newest = UndoTray.FindNewest(collapsed, expanded, board);
            if (newest is null) return null;

            int reliable = 0;
            foreach (Branch olderBranch in history.Skip(1))
            {
                if (olderBranch.Last is null || olderBranch.Before is null) break;
                reliable++;
            }
            int depth = Math.Min(remaining, reliable);
            int batch = 1;
            Point clickAt = newest.Value;
            bool sought = false;
            if (!retriedClick && depth > 1)
            {
                sought = true;
                UndoSelection? older = SeekUndoRow(collapsed, expanded, board, depth);
                if (older is { } hit)
                {
                    clickAt = hit.Point;
                    batch = hit.Pairs;
                    Console.Error.WriteLine($"Undo {batch} pairs at once, back through the earlier pair.");
                }
            }
            if (sought && batch == 1)
            {
                Point? fresh = null;
                for (int attempt = 0; attempt < 4 && fresh is null; attempt++)
                {
                    using var showing = WaitForFrame();
                    var image = new PixelImage(showing);
                    fresh = UndoTray.FindNewest(collapsed, image, board);
                }
                if (fresh is null) return null;
                clickAt = fresh.Value;
            }

            Branch[] stack = history.ToArray();
            if (batch >= stack.Length) return null;
            Branch? parent = null;
            Move? move = null;
            (Rgb[] First, Rgb[] Second)? original = null;
            var undoneMoves = new List<Move>(batch);
            for (int step = 1; step <= batch; step++)
            {
                parent = stack[step];
                if (parent.Last is not { } played || parent.Before is not { } before) return null;
                move = played;
                original = before;
                undoneMoves.Add(played);
            }
            if (parent is null || move is null || original is null) return null;
            var restored = original.Value;

            desktop.Click(window, clickAt);
            desktop.MovePointer(window, Gutter(deadState.Hud));

            PixelImage? verifiedFrame = null;
            PixelImage? lastImage = null;
            int maxAttempts = Math.Clamp(8 + batch, 10, 24);
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                using var frame = WaitForFrame();
                var image = new PixelImage(frame);
                lastImage = image;
                bool trayChanged = UndoTray.Changed(collapsed, image, board);
                bool tilesRestored = IsRestoredFaceMatch(image, move.First, restored.First)
                    && IsRestoredFaceMatch(image, move.Second, restored.Second);
                if (tilesRestored && (trayChanged
                    || (FaceChange(collapsed, image, move.First) > 18 && FaceChange(collapsed, image, move.Second) > 18)))
                {
                    verifiedFrame = image;
                    break;
                }
                if (!trayChanged && BoardGridDiff(collapsed, image, board) < 6) continue;
                var hudCheck = hudReader.Read(image, parent.Hud.Mode, token, parent.Hud);
                if (hudCheck is not null && (!parent.Hud.Remaining.HasValue || hudCheck.Remaining == parent.Hud.Remaining))
                {
                    var observedBoard = boardReader.Read(image, hudCheck.Board, settings.Theme, settings.Style, token,
                        hudCheck.ThemeSampleY, hudCheck.Counters, parent.Rescanned, allowGold);
                    Face? first = FindRestoredFace(move.First, observedBoard);
                    Face? second = FindRestoredFace(move.Second, observedBoard);
                    if (first is not null && second is not null && first != second)
                    {
                        verifiedFrame = image;
                        break;
                    }
                }
            }
            if (verifiedFrame is null)
            {
                bool boardSame = lastImage is not null && BoardGridDiff(collapsed, lastImage, board) <= 5;
                if (!retriedClick && boardSame)
                {
                    // Opening the list changes the well even when the click misses a row.
                    // Leave that list open and click the row again.
                    retriedClick = true;
                    listOpen = lastImage is not null && UndoTray.RowTops(collapsed, lastImage, board).Length > 1;
                    continue;
                }
                if (lastImage is not null && UndoTray.RowTops(collapsed, lastImage, board).Length > 1)
                    desktop.Click(window, UndoTray.Button(board));
                return null;
            }

            for (int step = 0; step < batch; step++) history.Pop();
            retriedClick = false;
            actualUndone += batch;
            foreach (Move undone in undoneMoves)
                EvictRejectedNear(undone.A, undone.B, deadState.Board.TileWidth);

            bool isFinalStep = actualUndone >= stepsTarget || history.Count == 1;
            if (!isFinalStep)
            {
                collapsed = WaitForUndoTraySettled(verifiedFrame, board);
                continue;
            }

            var settled = WaitForSettledBoard(verifiedFrame, board);
            var settledHud = hudReader.Read(settled, parent.Hud.Mode, token, parent.Hud);
            if (settledHud is null || (parent.Hud.Remaining.HasValue && settledHud.Remaining != parent.Hud.Remaining))
                return null;
            var replannedState = ReadBoard(settled, settledHud, recovery: parent.Rescanned);
            parent.Refresh(replannedState.Moves);
            if (parent.Next() is null && history.Count > 1)
            {
                collapsed = settled;
                // The planned chunk is still a dead end. Take another visible page.
                // Adding one pair here made every later click undo only the newest row.
                stepsTarget = actualUndone + FollowUpUndo(history.Count - 1);
                continue;
            }
            return replannedState;
        }
        return null;
    }

    // The open list shows the newest pair on top. Clicking a lower row restores that
    // pair and every newer pair above it. When the target is below the window, the
    // wheel stays on a history tile so the board does not zoom.
    private UndoSelection? SeekUndoRow(PixelImage collapsed, PixelImage opened, Rectangle board, int depth)
    {
        PixelImage view = opened;
        int[] tops = UndoTray.RowTops(collapsed, view, board);
        if (tops.Length == 0 || depth < 1) return null;
        int scrolled = depth > tops.Length
            ? ScrollTowardOlder(collapsed, ref view, ref tops, board, depth)
            : 0;
        var (pairs, row) = BulkUndoTarget(depth, tops.Length, scrolled);
        if (pairs < 1 || (uint)row >= (uint)tops.Length) return null;
        return new UndoSelection(UndoTray.SlotCenter(board, tops[row]), pairs);
    }

    internal static int FollowUpUndo(int historyLeft)
    {
        if (historyLeft <= 0) return 0;
        int half = (historyLeft + 1) / 2;
        return Math.Min(historyLeft, Math.Max(UndoTray.VisiblePage, half));
    }

    // `scrolled` is how many newer pairs the wheel has moved off the top of the list.
    internal static (int Pairs, int Row) BulkUndoTarget(int depth, int visible, int scrolled)
    {
        if (visible <= 0 || depth < 1) return (0, 0);
        int pairs = Math.Min(depth, scrolled + visible);
        int row = pairs - scrolled - 1;
        if ((uint)row >= (uint)visible)
        {
            row = visible - 1;
            pairs = Math.Min(depth, scrolled + visible);
        }
        return (pairs, row);
    }

    private int ScrollTowardOlder(PixelImage collapsed, ref PixelImage view, ref int[] tops, Rectangle board, int depth)
    {
        int scrolled = 0;
        int direction = -1;
        bool flipped = false;
        int budget = Math.Min(24, Math.Max(0, depth - tops.Length));
        for (int i = 0; i < budget; i++)
        {
            CheckStop();
            if (tops.Length == 0 || scrolled + tops.Length >= depth) break;
            Point anchor = UndoTray.WheelAnchor(board, tops[0]);
            if (!UndoTray.FaceUnder(view, board, anchor))
            {
                anchor = UndoTray.SlotCenter(board, tops[0]);
                if (!UndoTray.FaceUnder(view, board, anchor)) break;
            }
            desktop.ScrollWheel(window, anchor, direction);
            WaitMs(150);
            using var shot = desktop.Capture(window);
            var next = new PixelImage(shot);
            if (UndoTray.BoardShifted(view, next, board))
            {
                desktop.ScrollWheel(window, anchor, -direction);
                WaitMs(150);
                break;
            }
            if (!UndoTray.ListMoved(view, next, board, tops))
            {
                if (flipped) break;
                flipped = true;
                direction = -direction;
                continue;
            }
            scrolled++;
            view = next;
            tops = UndoTray.RowTops(collapsed, view, board);
        }
        return scrolled;
    }

    private readonly record struct UndoSelection(Point Point, int Pairs);

    private PixelImage WaitForUndoTraySettled(PixelImage previous, Rectangle board)
    {
        int stable = 0;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            WaitMs(55);
            using var shot = desktop.Capture(window);
            var current = new PixelImage(shot);
            bool quiet = !UndoTray.Changed(previous, current, board);
            stable = quiet ? stable + 1 : 0;
            previous = current;
            if (stable >= 2) break;
        }
        return previous;
    }

    private static Face? FindRestoredFace(Face original, BoardView restored)
        => original.Pattern.Length == 0 ? null : restored.Faces
            .Where(face => Math.Abs(face.Center.X - original.Center.X) < original.Bounds.Width * 2
                && Math.Abs(face.Center.Y - original.Center.Y) < original.Bounds.Height * 2)
            .Select(face => (Face: face, Error: BoardReader.Compare(face.Pattern, original.Pattern)))
            .Where(match => match.Error < .18)
            .OrderBy(match => match.Error + .0004 * (Math.Abs(match.Face.Center.X - original.Center.X)
                + Math.Abs(match.Face.Center.Y - original.Center.Y)))
            .Select(match => match.Face).FirstOrDefault();

    internal static bool SameProgress(Hud a, Hud b)
        => a.Remaining == b.Remaining && a.Matches == b.Matches
            && (!a.Target.HasValue || !b.Target.HasValue || a.Target == b.Target)
            && (a.Progress == b.Progress
                || (!b.Progress.HasValue && a.Progress.HasValue)
                || (a.Mode == GameMode.ScoreAttack
                    && a.Progress.HasValue && b.Progress.HasValue && a.Progress >= b.Progress))
            && (a.Mode != GameMode.LightningTiles
                || (a.Counters.Length == b.Counters.Length
                    && a.Counters.Sum(c => c.MovesLeft) == b.Counters.Sum(c => c.MovesLeft)))
            && (a.Mode is GameMode.DailyClassic or GameMode.ScoreAttack or GameMode.LightningTiles
                || a.Progress.HasValue && b.Progress.HasValue
                || a.Score == b.Score || (!b.Score.HasValue && a.Score.HasValue));

    internal static bool Accepted(Hud before, Hud after)
        => before.Remaining is { } count ? after.Remaining == count - 2
            : before.Mode == GameMode.LightningTiles && before.Counters.Length > 0
                ? after.Counters.Length < before.Counters.Length
                    || after.Counters.Any(a => before.Counters.Any(b => LightningReader.HueDistance(a.Hue, b.Hue) <= 20
                        && a.MovesLeft == b.MovesLeft - 1))
                : before.Mode == GameMode.MatchAttack && before.Progress.HasValue
                    ? after.Progress > before.Progress
                    : after.Score > before.Score || after.Progress > before.Progress;

    // A missed undo used to end the challenge even when pairs were still on the board.
    internal static bool ResumeAfterUnverifiedUndo(int liveMoves, int rescues)
        => liveMoves > 0 && rescues < 3;

    private bool ResumeFromLiveBoard(Stack<Branch> history, ref State state)
    {
        using var shot = desktop.Capture(window);
        var image = new PixelImage(shot);
        if (hudReader.Read(image, state.Hud.Mode, token, state.Hud) is not { } hud) return false;
        rejectedPairs.Clear();
        var live = ReadBoard(image, hud, recovery: true);
        if (ClearSelection(live))
        {
            using var cleared = desktop.Capture(window);
            image = new PixelImage(cleared);
            hud = hudReader.Read(image, state.Hud.Mode, token, hud) ?? hud;
            live = ReadBoard(image, hud, recovery: true);
        }
        if (!ResumeAfterUnverifiedUndo(live.Moves.Length, undoRescues)) return false;
        undoRescues++;
        consecutiveSkips = 0;
        history.Clear();
        history.Push(new Branch(live.Hud, live.Moves, live.Board.TileWidth));
        state = live;
        Console.Error.WriteLine($"Undo was not verified. Continuing with {live.Moves.Length} pairs still on the board.");
        return true;
    }

    internal static bool IsRestoredFaceMatch(PixelImage current, Face tile, Rgb[] prior)
    {
        Rgb[] cur = Sample(current, tile);
        if (Difference(prior, cur) <= 28 || TrimmedDifference(prior, cur, trimHighest: 8) <= 20)
            return true;
        if (tile.Lightning is not { } counter) return false;
        int hue = LightningReader.FaceHue(current, tile.Bounds);
        return hue >= 0 && LightningReader.HueDistance(hue, counter.Hue) <= 28;
    }

    internal static bool LooksLikeSameFace(PixelImage before, PixelImage after, Face face)
    {
        Rgb[] sBefore = Sample(before, face);
        Rgb[] sAfter = Sample(after, face);
        if (Difference(sBefore, sAfter) <= 14 || TrimmedDifference(sBefore, sAfter, trimHighest: 8) <= 9)
            return true;
        if (face.Lightning is not { } counter) return false;
        int current = LightningReader.FaceHue(after, face.Bounds);
        return current >= 0 && LightningReader.HueDistance(current, counter.Hue) <= 28;
    }

    private static double FaceChange(PixelImage before, PixelImage after, Face tile)
        => Difference(Sample(before, tile), Sample(after, tile));

    private static double Difference(Rgb[] before, Rgb[] after)
    {
        int total = 0;
        for (int i = 0; i < before.Length; i++) total += before[i].Difference(after[i]);
        return total / (double)before.Length;
    }

    private static double TrimmedDifference(Rgb[] before, Rgb[] after, int trimHighest)
    {
        int len = before.Length;
        if (len <= trimHighest) return Difference(before, after);
        Span<int> diffs = stackalloc int[len];
        for (int i = 0; i < len; i++) diffs[i] = before[i].Difference(after[i]);
        diffs.Sort();
        int keep = len - trimHighest;
        int total = 0;
        for (int i = 0; i < keep; i++) total += diffs[i];
        return total / (double)keep;
    }

    private static Rgb[] Sample(PixelImage image, Face tile)
    {
        var result = new Rgb[49];
        var rect = tile.Bounds;
        for (int y = 1; y <= 7; y++)
        for (int x = 1; x <= 7; x++)
            result[(y - 1) * 7 + x - 1] = image[rect.Left + rect.Width * x / 8, rect.Top + rect.Height * y / 8];
        return result;
    }

    private void RememberVisibleDeadEnd(State state)
    {
        if (deadEndMemory.HasRecords && applied == 0) return;
        try
        {
            using var frame = desktop.Capture(window);
            var image = new PixelImage(frame);
            var dialog = hudReader.ReadNoMovesDialog(image, token);
            // 继续游戏 on 「没有更多的匹配」undoes the last pair. Record the board and leave that button alone.
            bool deadEndCard = dialog.UndoesLastPair || HudReader.LooksLikeDeadEndCard(image);
            if (!deadEndCard && (dialog.Present || HudReader.LooksLikeNoMovesPanel(image)))
            {
                Point resume = dialog.ContinueButton
                    ?? new Point(image.Width * 38 / 100, image.Height * 62 / 100);
                Console.Error.WriteLine("No more matches on the board. Continuing, then restarting from the recorded tiles.");
                desktop.Click(window, resume);
                using var resumed = WaitForFrame();
                image = WaitForSettledBoard(new PixelImage(resumed), state.Hud.Board);
            }
            bool allowGold = state.Hud.Mode is GameMode.GoldenTiles or GameMode.Auto;
            BoardView deadBoard = deadEndCard && state.Board.Faces.Length > 0
                ? state.Board
                : boardReader.Read(image, state.Hud.Board, settings.Theme, settings.Style, token,
                    state.Hud.ThemeSampleY, state.Hud.Counters, allowGold: allowGold);
            deadEndMemory.RecordDeadEnd(deadBoard, state.Hud.Board, state.Hud.Mode);
        }
        catch (GameWindowFocusException)
        {
            // The navigator restores the window before it starts the challenge again.
        }
    }

    private int RestartInsteadOfUndo(State state, string reason)
    {
        RememberVisibleDeadEnd(state);
        Console.Error.WriteLine($"Recorded {deadEndMemory.LastPairedTileCount} paired + {deadEndMemory.LastRelatedTileCount} related tiles before restarting.");
        return GiveUp(reason);
    }

    private bool ConfirmedDeadEnd(PixelImage image)
        => HudReader.IsDeadEndPopup(image, hudReader.ReadNoMovesDialog(image, token));

    private static string DescribeMove(Move move)
        => $"{MovePlanner.DescribeFace(move.First)} ({move.A.X},{move.A.Y}) + {MovePlanner.DescribeFace(move.Second)} ({move.B.X},{move.B.Y})";

    // The solver may miss a pair. That is not a dead end unless the game shows 「没有更多的匹配」.
    private int HoldForReview(State state, string reason)
    {
        try
        {
            using var frame = desktop.Capture(window);
            var image = new PixelImage(frame);
            if (ConfirmedDeadEnd(image))
            {
                Console.Error.WriteLine("The game reported no more matches.");
                return RestartInsteadOfUndo(state, "The game reported no more matches.");
            }
            string path = SaveUnresolved(image, state, reason);
            return Stop($"Could not confirm a dead end from the game dialog. Saved {path} for review.");
        }
        catch (GameWindowFocusException)
        {
            return Stop("Could not confirm a dead end from the game dialog.");
        }
    }

    private string SaveUnresolved(PixelImage image, State state, string reason)
    {
        string directory = Path.Combine(Path.GetTempPath(), "mahjong-sweep", "unresolved");
        Directory.CreateDirectory(directory);
        string stem = Path.Combine(directory, $"unresolved-{DateTime.Now:yyyyMMdd-HHmmss}");
        string png = stem + ".png";
        using (var bitmap = desktop.Capture(window))
            bitmap.Save(png, ImageFormat.Png);

        Hud? hud = hudReader.Read(image, state.Hud.Mode, token, state.Hud);
        BoardView board = state.Board;
        Move[] moves = state.Moves;
        if (hud is not null)
        {
            bool allowGold = hud.Mode is GameMode.GoldenTiles or GameMode.Auto;
            board = boardReader.Read(image, hud.Board, settings.Theme, settings.Style, token,
                hud.ThemeSampleY, hud.Counters, allowGold: allowGold);
            moves = MovePlanner.Find(board, hud.Mode, token, hud.Counters);
        }

        var record = new
        {
            Reason = reason,
            Mode = (hud ?? state.Hud).Mode.ToString(),
            Screenshot = png,
            Faces = board.Faces.Select(face => new
            {
                face.Bounds.X,
                face.Bounds.Y,
                face.Bounds.Width,
                face.Bounds.Height,
                Kind = face.Kind.ToString(),
                face.Available,
                Label = MovePlanner.DescribeFace(face),
                face.Rank
            }),
            Moves = moves.Select(move => new
            {
                First = MovePlanner.DescribeFace(move.First),
                Second = MovePlanner.DescribeFace(move.Second),
                Ax = move.A.X,
                Ay = move.A.Y,
                Bx = move.B.X,
                By = move.B.Y,
                Distance = Math.Round(move.Distance, 4)
            })
        };
        string json = stem + ".json";
        File.WriteAllText(json, JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
        Console.Error.WriteLine($"Saved unresolved board {png}");
        return png;
    }

    private int GiveUp(string reason)
    {
        if (applied > 0 || deadEndMemory.HasRecords)
        {
            RestartRequested = true;
            StopReason = reason;
            return 2;
        }
        return Stop(reason);
    }

    private int Stop(string reason)
    {
        StopReason = reason;
        Console.Error.WriteLine(reason);
        return 2;
    }

    private sealed record State(PixelImage Image, Hud Hud, BoardView Board, Move[] Moves);

    internal sealed class Branch(Hud hud, Move[] moves, int tileWidth)
    {
        private Move[] candidates = moves;
        private readonly List<Move> tried = [];

        public Hud Hud { get; } = hud;
        public int TileWidth { get; } = tileWidth;
        public (Rgb[] First, Rgb[] Second)? Before { get; set; }
        public Move? Last { get; set; }
        public bool HintUsed { get; set; }
        public bool Rescanned { get; set; }
        public ulong StateHash { get; init; }
        public bool HasCanonicalHash { get; init; } = true;

        public Move? Next()
            => candidates.FirstOrDefault(move => !tried.Any(prior => SamePair(prior, move)));

        public void RecordAttempt(Move move)
        {
            tried.Add(move);
            Last = move;
        }

        public void Refresh(Move[] refreshed) => candidates = refreshed;

        public void ResetForReplan(Move[] refreshed)
        {
            candidates = refreshed;
            if (Last is { } previous && refreshed.Length > 1)
            {
                tried.Clear();
                tried.Add(previous);
            }
        }

        private static bool SamePair(Move a, Move b)
            => Near(a.First, b.First) && Near(a.Second, b.Second)
                || Near(a.First, b.Second) && Near(a.Second, b.First);

        private static bool Near(Face a, Face b)
        {
            int tolerance = Math.Max(10, Math.Min(a.Bounds.Width, b.Bounds.Width) / 3);
            return Math.Abs(a.Center.X - b.Center.X) <= tolerance && Math.Abs(a.Center.Y - b.Center.Y) <= tolerance;
        }
    }
}
