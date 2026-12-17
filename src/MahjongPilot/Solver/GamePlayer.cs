using System.Drawing;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed class GamePlayer(WindowsDesktop desktop, WindowPosition window, Settings settings, CancellationToken token, RunControl? control = null)
{
    private readonly HudReader hudReader = new();
    private readonly BoardReader boardReader = new();
    private int applied, backtracks, rereads, consecutiveSkips;
    private int lastRollbackTargetPairs, totalUndonePairs, rootReplanResets;
    private Face[] lightningPreview = [];
    private MovePlanner.SuitGroup lastScoreSuit;
    private readonly DeadEndMemory deadEndMemory = new();
    private readonly List<Point> knownSlots = [];
    private int slotScale;
    private readonly Dictionary<ulong, int> exhaustedBoards = [];
    private readonly Dictionary<(Point First, Point Second), (Rgb[] First, Rgb[] Second)> rejectedPairs = [];

    public int AppliedMoves => applied;
    public string? StopReason { get; private set; }

    public int Run()
    {
        using var screenshot = desktop.Capture(window);
        var image = new PixelImage(screenshot);
        var hud = hudReader.Read(image, settings.Mode, token)
            ?? throw new InvalidOperationException("Could not confirm the game HUD. Open a board and close menus or dialogs.");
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
                Console.WriteLine($"Stopped after {applied} verified moves.");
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
                        Console.WriteLine("Found another candidate after rescanning the board.");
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
                        Console.WriteLine($"Game completed after {applied} verified moves.");
                        return 0;
                    }
                    using var liveCheck = desktop.Capture(window);
                    var liveCheckImage = new PixelImage(liveCheck);
                    if (IsCascadeOrWin(liveCheckImage, state.Hud.Mode))
                    {
                        Console.WriteLine($"Game completed after {applied} verified moves.");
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
                            Console.WriteLine($"Game completed after {applied} verified moves.");
                            return 0;
                        }
                    }
                }
                MarkBoardExhausted(branch, state);
                int maxUndoneCap = Math.Max(settings.Backtracks * 4, 160);
                if (settings.Backtracks <= backtracks || history.Count == 1 || totalUndonePairs >= maxUndoneCap)
                    return Stop("No further reliable matching pair was found.");

                int availableDepth = history.Count - 1;
                var (stepsToUndo, nextTarget) = DeadEndMemory.PlanRollbackSteps(
                    availableDepth, lastRollbackTargetPairs, state.Hud.Mode);
                lastRollbackTargetPairs = nextTarget;
                var restored = Rollback(state, history, stepsToUndo, out int actualUndone);
                if (restored is null) return Stop("The previous pair could not be verified after undo.");

                backtracks++;
                totalUndonePairs += actualUndone;
                consecutiveSkips = 0;
                lastScoreSuit = MovePlanner.SuitGroup.Unknown;
                state = restored;
                Branch targetBranch = history.Peek();
                targetBranch.Refresh(state.Moves);
                if (targetBranch.Next() is null && history.Count == 1 && state.Moves.Length > 1 && rootReplanResets < 3)
                {
                    rootReplanResets++;
                    targetBranch.ResetForReplan(state.Moves);
                }
                Console.WriteLine($"Verified rollback #{backtracks}: undid {actualUndone} pairs ({actualUndone * 2} tiles, target {nextTarget} pairs); recorded {deadEndMemory.LastPairedTileCount} paired + {deadEndMemory.LastRelatedTileCount} related tiles.");
                continue;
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
                    Console.WriteLine($"Game completed after {applied} verified moves.");
                    return 0;
                }
                // The explosion card hides the countdown. A missing HUD used to abandon the
                // challenge while 继续游戏 was still on screen.
                if (hudReader.ReadNoMovesDialog(before, token).Present)
                {
                    Console.WriteLine("No more matches on the board. Undoing.");
                    branch.Refresh([]);
                    continue;
                }
                return Stop("The HUD could not be verified before the planned move.");
            }
            if (HudReader.LooksLikeNoMovesPanel(before) && hudReader.ReadNoMovesDialog(before, token).Present)
            {
                Console.WriteLine("No more matches on the board. Undoing.");
                branch.Refresh([]);
                continue;
            }
            if (!SameProgress(live, state.Hud)
                || !hinted && (!LooksLikeSameFace(state.Image, before, move.First) || !LooksLikeSameFace(state.Image, before, move.Second)))
            {
                if (applied > 10 && state.Hud.Mode is GameMode.DailyClassic or GameMode.Classic
                    && IsCascadeOrWin(before, state.Hud.Mode))
                {
                    Console.WriteLine($"Game completed after {applied} verified moves.");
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
                    Console.WriteLine($"Game completed after {++applied} verified moves.");
                    return 0;
                }
                if (changed && !checkedLightningWin && live.Mode == GameMode.LightningTiles
                    && live.Counters.Length == 1 && move.Special && next is { Counters.Length: 0 })
                {
                    checkedLightningWin = true;
                    if (WaitForWin(live.Mode, after))
                    {
                        Console.WriteLine($"Game completed after {++applied} verified moves.");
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
                    Console.WriteLine($"Game completed after {++applied} verified moves.");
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
                if (HudReader.LooksLikeNoMovesPanel(retryImage) && hudReader.ReadNoMovesDialog(retryImage, token).Present)
                {
                    Console.WriteLine("No more matches on the board. Undoing.");
                    branch.Refresh([]);
                    continue;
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
                        if (HudReader.LooksLikeNoMovesPanel(retryImage) && hudReader.ReadNoMovesDialog(retryImage, token).Present)
                        {
                            Console.WriteLine("No more matches on the board. Undoing.");
                            branch.Refresh([]);
                            continue;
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
                    Console.WriteLine("Exhausted branch after repeated unconfirmed pair attempts.");
                    continue;
                }
                state = ReadBoard(resetImage, resetHud);
                branch.Refresh(state.Moves);
                Console.WriteLine($"Skipped unchanged pair ({move.A.X},{move.A.Y}) + ({move.B.X},{move.B.Y}).");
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
        return Stop("No solution was found in the explored moves.");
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
        Console.WriteLine($"Move {applied}: ({move.A.X},{move.A.Y}) + ({move.B.X},{move.B.Y})");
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
            Console.WriteLine($"Game completed after {applied} verified moves.");
            return true;
        }
        state = ReadBoard(settledImage, settledHud ?? next);
        if (state.Board.TileWidth != 0 && state.Moves.Length > 0
            && Math.Abs(state.Board.TileWidth - branch.TileWidth) > branch.TileWidth * .12)
        {
            using var zoomed = WaitForFrame();
            var zoomedImage = new PixelImage(zoomed);
            state = ReadBoard(zoomedImage, hudReader.Read(zoomedImage, next.Mode, token, state.Hud) ?? state.Hud);
            Console.WriteLine($"Board scale {state.Board.TileWidth}px.");
        }
        bool deadEnd = state.Moves.Length == 0 || state.Board.TileWidth < branch.TileWidth * .58;
        if (deadEnd && hudReader.ReadNoMovesDialog(state.Image, token).Present)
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
            Console.WriteLine("Verified two highlighted tiles from the in-game hint.");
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
                Console.WriteLine($"Located {lightningPreview.Length} lightning tiles from preview.");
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
        if (dialog.Present)
        {
            Point resume = dialog.ContinueButton
                ?? new Point(collapsed.Width * 38 / 100, collapsed.Height * 62 / 100);
            Console.WriteLine("No more matches on the board. Continuing, then undoing.");
            desktop.Click(window, resume);
            using var resumed = WaitForFrame();
            collapsed = WaitForSettledBoard(new PixelImage(resumed), board);
        }

        // Record all currently visible paired tiles & their up/down/left/right neighbors on the unobstructed dead-end board.
        bool allowGold = deadState.Hud.Mode is GameMode.GoldenTiles or GameMode.Auto;
        BoardView deadBoard = dialog.Present || deadState.Board.Faces.Length == 0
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
        while (history.Count > 1 && actualUndone < stepsTarget)
        {
            int remaining = stepsTarget - actualUndone;
            Branch[] chain = history.Skip(1).Take(remaining)
                .Where(b => b.Last is not null && b.Before is not null).ToArray();

            desktop.Click(window, UndoTray.Button(board));
            PixelImage? expanded = null;
            Point? newest = null;
            Rectangle slot0 = UndoTray.Slot(board, 0);
            int slotCenterY = slot0.Y + slot0.Height / 2;
            for (int attempt = 0; attempt < 4 && newest is null; attempt++)
            {
                using var showing = WaitForFrame();
                var image = new PixelImage(showing);
                newest = UndoTray.FindNewest(collapsed, image, board);
                if (newest is not null && attempt < 2
                    && Math.Abs(newest.Value.Y - slotCenterY) <= 3
                    && !UndoTray.Changed(collapsed, image, board)
                    && UndoTray.RowTops(collapsed, image, board).Length <= 1)
                {
                    newest = null;
                    continue;
                }
                if (newest is not null) expanded = image;
            }
            if (expanded is null || newest is null) return null;

            int batch = 1;
            Point clickAt = newest.Value;
            bool sought = false;
            if (!retriedClick && remaining > 1 && chain.Length == remaining && chain[^1].Last is { } oldest)
            {
                sought = true;
                Point? older = SeekUndoRow(collapsed, expanded, board, oldest, remaining);
                if (older is not null)
                {
                    clickAt = older.Value;
                    batch = remaining;
                    Console.WriteLine($"Undo {batch} pairs at once, back through the earlier pair.");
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
            int maxAttempts = batch > 1 ? 16 : 10;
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
                if (!retriedClick && lastImage is not null
                    && !UndoTray.Changed(collapsed, lastImage, board)
                    && BoardGridDiff(collapsed, lastImage, board) <= 5)
                {
                    retriedClick = true;
                    continue;
                }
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
                stepsTarget = actualUndone + 1;
                continue;
            }
            return replannedState;
        }
        return null;
    }

    // The open list shows the newest pair on top. Scrolling the wheel reaches older pairs.
    // Clicking one restores that pair and every newer pair above it.
    private Point? SeekUndoRow(PixelImage collapsed, PixelImage opened, Rectangle board, Move target, int depth)
    {
        int[] tops = UndoTray.RowTops(collapsed, opened, board);
        int scrolled = 0;
        Point? matched = UndoTray.ClickConfirmed(opened, board, tops, target, settings.Style, depth, scrolled);
        if (matched is not null) return matched;
        bool canMatch = target.First.Pattern.Length > 0 && target.Second.Pattern.Length > 0;
        if (!canMatch)
            return UndoTray.ClickForDepth(collapsed, opened, board, depth);
        int index = UndoTray.VisibleIndex(depth, scrolled);
        if (tops.Length == 0 || (index >= 0 && index < tops.Length)) return null;

        Point anchor = UndoTray.WheelAnchor(board, tops[0]);
        // Positive notches move this list toward older pairs. Negative notches move back toward the newest.
        int direction = index >= tops.Length ? 1 : -1;
        bool flipped = false;
        var deltas = new List<int>();
        PixelImage view = opened;
        int budget = UndoTray.NotchesToReach(depth, tops.Length) + 2;
        for (int i = 0; i < budget; i++)
        {
            CheckStop();
            desktop.ScrollWheel(window, anchor, direction);
            using var shot = WaitForFrame();
            var next = new PixelImage(shot);
            if (UndoTray.BoardShifted(view, next, board))
            {
                desktop.ScrollWheel(window, anchor, -direction);
                break;
            }
            if (!UndoTray.ListMoved(view, next, board, tops))
            {
                if (flipped) break;
                flipped = true;
                direction = -direction;
                desktop.ScrollWheel(window, anchor, direction);
                using var retry = WaitForFrame();
                next = new PixelImage(retry);
                if (UndoTray.BoardShifted(view, next, board))
                {
                    desktop.ScrollWheel(window, anchor, -direction);
                    break;
                }
                if (!UndoTray.ListMoved(view, next, board, tops)) break;
                // The wheel sign was opposite the first guess, so the notch count no longer
                // names a history depth. Put the list back and undo one pair instead.
                deltas.Add(direction);
                break;
            }
            deltas.Add(direction);
            scrolled += direction;
            view = next;
            tops = UndoTray.RowTops(collapsed, view, board);
            if (tops.Length > 0) anchor = UndoTray.WheelAnchor(board, tops[0]);
            Point? match = UndoTray.ClickConfirmed(view, board, tops, target, settings.Style, depth, scrolled);
            if (match is not null) return match;
            index = UndoTray.VisibleIndex(depth, scrolled);
            if (index >= 0 && index < tops.Length) break;
            direction = index >= tops.Length ? 1 : -1;
        }

        for (int i = deltas.Count - 1; i >= 0; i--)
            desktop.ScrollWheel(window, anchor, -deltas[i]);
        if (deltas.Count > 0) WaitMs(120);
        return null;
    }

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
