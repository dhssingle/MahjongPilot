using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;

namespace MahjongPilot.Solver;

internal sealed class GamePlayer(WindowsDesktop desktop, WindowPosition window, Settings settings, CancellationToken token,
    RunControl? control = null, DeadEndMemory? carriedMemory = null,
    GamePlayer.ClassicBudget? carriedClassicBudget = null, string? unresolvedDirectory = null,
    PuzzleLayout? knownLayout = null, DailyChallengeDeal? mcDeal = null)
{
    private readonly HudReader hudReader = new();
    private readonly BoardReader boardReader = new();
    private PuzzleLayout? lockedLayout = mcDeal?.ToPuzzleLayout() ?? knownLayout;
    private BoardProjection? lockedProjection;
    private bool layoutInitialized;
    private int layoutInitAttempts;
    private int applied, rereads, consecutiveSkips, undoRescues, dailyBacktracks;
    private readonly ClassicBudget classicBudget = carriedClassicBudget ?? new(settings.Backtracks);
    private Face[] lightningPreview = [];
    private MovePlanner.SuitGroup lastScoreSuit;
    private int scoreStreak;
    private readonly DeadEndMemory deadEndMemory = carriedMemory ?? new();
    private readonly List<Point> knownSlots = [];
    private int slotScale;
    private readonly Dictionary<ulong, int> exhaustedBoards = [];
    private readonly Stack<Branch> history = new();
    private readonly Dictionary<(Point First, Point Second), (Rgb[] First, Rgb[] Second)> rejectedPairs = [];
    private string? currentStateKey;
    private string? pendingStateKey;
    private Move? pendingMove;
    private int pendingTileWidth;
    private Rectangle pendingBoardArea;
    private GameMode pendingMode;
    private int checkpointIndex;
    private int pendingCheckpointIndex = -1;
    private KnownBoardModel.RunTracker? boardTracker;
    private OfflinePlan? activeOfflinePlan;
    private int offlinePlanStep;
    private bool modelDirty;
    private int offlineResolves;
    private int fastLaneStreak;
    private bool lastMoveWasFastLane;
    private readonly HashSet<(int, int)> blockedOfflineRootPairs = [];

    internal static bool CanUseMcFastLane(bool isFullDealSeeded, bool hasProjection,
        OfflinePlan? plan, int planStep, bool nearEnd, int streak,
        GameMode mode = GameMode.DailyClassic)
        => mode != GameMode.LightningTiles
            && isFullDealSeeded && hasProjection && plan is not null
            && (plan.FullClear || plan.UnlockedAllDeadEnds)
            && planStep < plan.Steps.Length
            && !nearEnd
            && streak < 12;

    internal static (int MinX, int MaxX, int MinY, int MaxY)? GetActiveModelBounds(KnownBoardModel.RunTracker tracker)
    {
        int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
        bool any = false;
        var tiles = tracker.Model.Tiles;
        for (int i = 0; i < tiles.Count; i++)
        {
            KnownTile t = tiles[i];
            if (tracker.RemovedIds.Contains(t.Id) || t.GridX is not { } gx || t.GridY is not { } gy) continue;
            if (gx < minX) minX = gx;
            if (gx > maxX) maxX = gx;
            if (gy < minY) minY = gy;
            if (gy > maxY) maxY = gy;
            any = true;
        }
        return any ? (minX, maxX, minY, maxY) : null;
    }

    public int AppliedMoves => applied;
    public int UndonePairs { get; private set; }
    public int Shuffles { get; private set; }
    public string? StopReason { get; private set; }
    public bool RestartRequested { get; private set; }
    public bool NeedsRetry { get; private set; }
    public DeadEndMemory DeadEnds => deadEndMemory;
    public Dictionary<ulong, int> ExhaustedBoards => exhaustedBoards;

    internal static bool ShouldRestartAfterUndos(int restartsUsed, int restartLimit = 10)
        => restartsUsed < restartLimit;

    internal static bool ShouldRestartAfterUnverified(bool needsRetry, int appliedMoves,
        int restartsUsed, int restartLimit = 10)
        => needsRetry && appliedMoves > 0 && ShouldRestartAfterUndos(restartsUsed, restartLimit);

    internal static bool ShouldUseHint(bool enabled, bool hintUsed,
        bool hasReliableCandidate, bool canReadHint)
        => enabled && !hintUsed && !hasReliableCandidate && canReadHint;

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
        if (hud.Mode == GameMode.ScoreAttack && mcDeal is { TargetScore: >= 500 } && hud.Target != mcDeal.TargetScore)
        {
            hud = hud with { Target = mcDeal.TargetScore };
            hud = hudReader.Read(image, settings.Mode, token, hud) ?? hud;
        }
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

        history.Push(new Branch(state.Hud, state.Moves, state.Board.TileWidth)
        {
            StateKey = currentStateKey,
            BoardArea = state.Hud.Board
        });
        deadEndMemory.DeferPersistence = true;
        try
        {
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

            Move? move = branch.Next(allowUncertain: false);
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
                    move = branch.Next(allowUncertain: false);
                    if (move is not null)
                        Console.Error.WriteLine("Found another candidate after rescanning the board.");
                }
            }
            bool hinted = false;
            if (move is null && ShouldUseHint(settings.Hints, branch.HintUsed,
                branch.HasReliableNext(), CanReadHint(state.Hud)))
            {
                move = ReadHint(state, out bool clicked);
                if (clicked) branch.HintUsed = true;
                hinted = move is not null;
                if (hinted) branch.Last = move;
            }
            if (move is null)
            {
                move = branch.Next(allowUncertain: true);
                if (move?.Uncertain == true)
                    Console.Error.WriteLine("Trying a low-confidence pair after reliable pairs and hints were exhausted.");
            }
            if (move is null)
            {
                if (CanRecoverClassic(state.Hud.Mode) && TryRecoverClassic(history, ref state))
                    continue;
                if (applied > 0 || (state.Hud.Mode is GameMode.DailyClassic or GameMode.Classic && state.Board.Faces.Length == 0))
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
                        && (state.Board.Faces.Length == 0 || (applied >= 15 && state.Board.Faces.Length <= 18)))
                    {
                        WaitMs(180);
                        using var liveCheck2 = desktop.Capture(window);
                        var check2Image = new PixelImage(liveCheck2);
                        if ((state.Board.Faces.Length == 0 || BoardGridDiff(liveCheckImage, check2Image, state.Hud.Board) >= 14)
                            && WaitForWin(state.Hud.Mode, check2Image, 45))
                        {
                            Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                            return 0;
                        }
                    }
                }
                MarkBoardExhausted(branch, state);
                if (CanBacktrackDaily(state.Hud.Mode))
                {
                    if (TryBacktrackDaily(ref state, out bool continued)) continue;
                    if (continued) return RestartInsteadOfUndo(state, "The daily undo could not be verified.");
                }
                return HoldForReview(state, "No further reliable matching pair was found.", history);
            }

            using var current = desktop.Capture(window);
            var before = new PixelImage(current);
            bool unchanged = applied > 0 && !hinted
                && LooksLikeSameFace(state.Image, before, move.First)
                && LooksLikeSameFace(state.Image, before, move.Second)
                && !UndoTray.Changed(state.Image, before, state.Hud.Board);
            var live = unchanged ? state.Hud : hudReader.Read(before, state.Hud.Mode, token, state.Hud);
            if (IsClassicSecondChance(before, state.Hud.Mode, requireColors: live is not null)
                && DeferClassicDeadEnd(branch, state.Hud.Mode)) continue;
            if (live is null)
            {
                if (applied > 0 && hudReader.IsWin(before, state.Hud.Mode, token))
                {
                    Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                    return 0;
                }
                if (IsDeadEndOrNonLightningNoMoves(before, state.Hud.Mode))
                {
                    if (DeferDeadEnd(branch, state.Hud.Mode)) continue;
                    Console.Error.WriteLine("The game reported no more matches.");
                    return RestartInsteadOfUndo(state, "The game reported no more matches.");
                }
                // The explosion card hides the countdown. A missing HUD used to abandon the
                // challenge while 继续游戏 was still on screen.
                if (ShouldContinueWarning(state.Hud.Mode, HudReader.LooksLikeNoMovesPanel(before), confirmedDeadEnd: false)
                    && TryContinueWarning(ref state, branch, before))
                    continue;
                // The HUD can disappear before the dead-end or result card has finished fading in.
                if (++rereads <= 4)
                {
                    WaitMs(150);
                    continue;
                }
                if (applied > 0) NeedsRetry = true;
                return Stop("The HUD could not be verified before the planned move.");
            }
            if ((live is not { Mode: GameMode.Classic, Matches: > 0 } || HudReader.LooksLikeNoMovesPanel(before))
                && ConfirmedDeadEnd(before))
            {
                if (DeferDeadEnd(branch, live.Mode)) continue;
                Console.Error.WriteLine("The game reported no more matches.");
                return RestartInsteadOfUndo(state, "The game reported no more matches.");
            }
            if (!SameProgress(live, state.Hud)
                || !hinted && (!LooksLikeSameFace(state.Image, before, move.First) || !LooksLikeSameFace(state.Image, before, move.Second)))
            {
                if (applied > 0 && IsCascadeOrWin(before, state.Hud.Mode))
                {
                    Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                    return 0;
                }
                if (++rereads > 5 || applied == 0 && UndoTray.Changed(state.Image, before, live.Board))
                {
                    if (applied > 0 && IsCascadeOrWin(before, live.Mode)
                        || live.Mode == GameMode.DailyClassic && applied >= 15 && state.Board.Faces.Length <= 18
                        && WaitForWin(live.Mode, before))
                    {
                        Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                        return 0;
                    }
                    if (applied > 0) NeedsRetry = true;
                    return Stop(!SameProgress(live, state.Hud)
                        ? "The HUD progress changed before the planned move."
                        : "The visible tiles changed before the planned move.");
                }
                lastMoveWasFastLane = false;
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
            pendingStateKey = currentStateKey;
            pendingMove = move;
            pendingTileWidth = state.Board.TileWidth;
            pendingBoardArea = state.Hud.Board;
            pendingMode = state.Hud.Mode;
            pendingCheckpointIndex = deadEndMemory.IsCheckpointMove(checkpointIndex,
                currentStateKey ?? "", move, pendingTileWidth, pendingBoardArea, pendingMode)
                ? checkpointIndex : -1;
            bool timed = Timed(live.Mode);
            desktop.Click(window, move.A);
            WaitMs(timed ? 16 : 22);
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
                    {
                        RecordPendingOutcome(true);
                        return 0;
                    }
                    RecordPendingOutcome(true);
                    confirmed = true;
                    break;
                }
            }
            if (!confirmed)
            {
                using var unsettled = desktop.Capture(window);
                var retryImage = WaitForSettledBoard(new PixelImage(unsettled), live.Board, timed);
                var currentHud = hudReader.Read(retryImage, live.Mode, token, live);
                if (IsClassicSecondChance(retryImage, live.Mode, requireColors: currentHud is not null)
                    && DeferClassicDeadEnd(branch, live.Mode)) continue;
                bool bothVanished = FaceChange(before, retryImage, move.First) > 18 && FaceChange(before, retryImage, move.Second) > 18;
                if (currentHud is null && bothVanished && WaitForWin(live.Mode, retryImage))
                {
                    Console.Error.WriteLine($"Game completed after {++applied} verified moves.");
                    return 0;
                }
                bool retryTrayChanged = UndoTray.Changed(before, retryImage, live.Board);
                bool classicCountUnchanged = live.Mode == GameMode.Classic && live.Remaining is { } remaining
                    && currentHud?.Remaining == remaining;
                bool classicPairInTray = live.Mode == GameMode.Classic && retryTrayChanged
                    && currentHud is not null && Accepted(live, currentHud)
                    && UndoTray.ContainsPair(retryImage, live.Board, move, settings.Style);
                if ((bothVanished || classicPairInTray) && currentHud is not null
                    && ((Accepted(live, currentHud) && (live.Remaining.HasValue || retryTrayChanged))
                        || (live.Remaining is null && retryTrayChanged && (bothVanished || UndoTray.ContainsPair(retryImage, live.Board, move, settings.Style)))))
                {
                    if (CommitConfirmedMove(move, live, currentHud, retryImage, branch, history, ref state, alreadySettled: true))
                    {
                        RecordPendingOutcome(true);
                        return 0;
                    }
                    RecordPendingOutcome(true);
                    continue;
                }
                bool stillPresent = LooksLikeSameFace(before, retryImage, move.First)
                    || LooksLikeSameFace(before, retryImage, move.Second);
                bool progress = currentHud is not null && Accepted(live, currentHud);
                if (IsDeadEndOrNonLightningNoMoves(retryImage, live.Mode))
                {
                    if (DeferDeadEnd(branch, live.Mode)) continue;
                    RecordPendingOutcome(false);
                    Console.Error.WriteLine("The game reported no more matches.");
                    return RestartInsteadOfUndo(state, "The game reported no more matches.");
                }
                if (ShouldContinueWarning(live.Mode, HudReader.LooksLikeNoMovesPanel(retryImage), confirmedDeadEnd: false)
                    && TryContinueWarning(ref state, branch, retryImage))
                    continue;
                // Selection and tray animations can change pixels even when the classic tile count stays put.
                if (classicCountUnchanged || !retryTrayChanged && !progress)
                {
                    if (currentHud is null) currentHud = live;
                }
                else
                {
                    bool trayAbort = retryTrayChanged && (!stillPresent || progress);
                    if (trayAbort || (currentHud is not null && live.Remaining.HasValue && live.Remaining != currentHud.Remaining))
                    {
                        if (applied > 0 && hudReader.IsWin(retryImage, live.Mode, token))
                        {
                            Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                            return 0;
                        }
                        if (applied > 0) NeedsRetry = true;
                        return Stop($"The game did not confirm the pair ({move.A.X},{move.A.Y}) + ({move.B.X},{move.B.Y}).");
                    }
                    if (currentHud is null && !stillPresent)
                    {
                        if (applied > 0 && hudReader.IsWin(retryImage, live.Mode, token))
                        {
                            Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                            return 0;
                        }
                        if (ConfirmedDeadEnd(retryImage))
                        {
                            if (DeferDeadEnd(branch, live.Mode)) continue;
                            Console.Error.WriteLine("The game reported no more matches.");
                            return RestartInsteadOfUndo(state, "The game reported no more matches.");
                        }
                        if (applied > 0) NeedsRetry = true;
                        return Stop($"The game did not confirm the pair ({move.A.X},{move.A.Y}) + ({move.B.X},{move.B.Y}).");
                    }
                    if (currentHud is null) currentHud = live;
                }
                bool wasFastLane = lastMoveWasFastLane;
                lastMoveWasFastLane = false;
                // A blocked gutter used to end the challenge. The pair is still on the board;
                // drop the selection and let the planner try something else.
                if (!ClearSelection(state))
                {
                    desktop.Click(window, move.B);
                    WaitMs(80);
                }
                using var reset = WaitForFrame();
                var resetImage = WaitForSettledBoard(new PixelImage(reset), live.Board, timed);
                if (IsDeadEndOrNonLightningNoMoves(resetImage, live.Mode))
                {
                    if (DeferDeadEnd(branch, live.Mode)) continue;
                    RecordPendingOutcome(false);
                    Console.Error.WriteLine("The game reported no more matches.");
                    return RestartInsteadOfUndo(state, "The game reported no more matches.");
                }
                if (ShouldContinueWarning(live.Mode, HudReader.LooksLikeNoMovesPanel(resetImage), confirmedDeadEnd: false)
                    && TryContinueWarning(ref state, branch, resetImage))
                    continue;
                Hud? resetHud = hudReader.Read(resetImage, live.Mode, token, live);
                bool resetStillPresent = LooksLikeSameFace(before, resetImage, move.First)
                    || LooksLikeSameFace(before, resetImage, move.Second);
                bool resetCountUnchanged = classicCountUnchanged && resetHud?.Remaining == live.Remaining;
                bool resetTrayAbort = !resetCountUnchanged && UndoTray.Changed(before, resetImage, live.Board)
                    && (!resetStillPresent || (resetHud is not null && Accepted(live, resetHud)));
                if (resetTrayAbort || (resetHud is null && !resetStillPresent))
                {
                    if (applied > 0 && hudReader.IsWin(resetImage, live.Mode, token))
                    {
                        Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                        return 0;
                    }
                    if (applied > 0) NeedsRetry = true;
                    return Stop("The board could not be verified after clearing the selection.");
                }
                if (resetHud is null) resetHud = currentHud ?? live;
                bool trayQuiet = !UndoTray.Changed(before, resetImage, live.Board);
                if (!hinted && !wasFastLane && (trayQuiet || resetCountUnchanged) && resetStillPresent)
                {
                    rejectedPairs[(move.A, move.B)] = branch.Before.Value;
                    RecordPendingOutcome(false);
                }
                if (++consecutiveSkips >= 12)
                {
                    consecutiveSkips = 0;
                    branch.Rescanned = true;
                    branch.Refresh([]);
                    Console.Error.WriteLine("Exhausted branch after repeated unconfirmed pair attempts.");
                    continue;
                }
                lockedProjection = null;
                state = ReadBoard(resetImage, resetHud);
                fastLaneStreak = 0;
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
        return HoldForReview(state, "No solution was found in the explored moves.", history);
        }
        finally
        {
            deadEndMemory.DeferPersistence = false;
            deadEndMemory.Flush();
        }
    }

    private bool CanRecoverClassic(GameMode mode)
        => mode == GameMode.Classic && (settings.Shuffle || classicBudget.BacktracksLeft > 0);

    private bool IsClassicSecondChance(PixelImage image, GameMode mode, bool requireColors)
        => CanRecoverClassic(mode) && (!requireColors || ClassicScreen.LooksLikeShuffleDialog(image))
            && ClassicScreen.IsSecondChance(GameScreen.Read(new GameTextReader(), image, token));

    private bool DeferClassicDeadEnd(Branch branch, GameMode mode)
        => CanRecoverClassic(mode) && DeferBoardReview(branch);

    private bool DeferDeadEnd(Branch branch, GameMode mode)
        => (CanRecoverClassic(mode) || CanBacktrackDaily(mode)) && DeferBoardReview(branch);

    private static bool DeferBoardReview(Branch branch)
    {
        branch.Refresh([]);
        branch.Rescanned = branch.HintUsed = true;
        return true;
    }

    private bool CanBacktrackDaily(GameMode mode)
    {
        // Daily retries restart the deterministic challenge and reuse the route ledger.
        // The in-board undo tray is reserved for the explicit classic command, where
        // the tray can be verified precisely.
        _ = mode;
        return false;
    }

    private bool TryBacktrackDaily(ref State state, out bool continued)
    {
        continued = false;
        using var frame = desktop.Capture(window);
        var before = new PixelImage(frame);
        var dialog = hudReader.ReadNoMovesDialog(before, token);
        if (!HudReader.IsDeadEndPopup(before, dialog)) return false;

        Branch child = history.Peek();
        Branch parent = history.Skip(1).First();
        Branch pivot = child.Last is not null && child.Before is not null ? child : parent;
        if (pivot.Last is not { } last || pivot.Before is not { } previous) return false;
        int depth = ClassicUndoDepth(history);
        dailyBacktracks++;
        continued = true;
        Point resume = dialog.ContinueButton ?? new Point(before.Width * 38 / 100, before.Height * 62 / 100);
        desktop.Click(window, resume);
        using var next = WaitForFrame();
        var image = WaitForSettledBoard(new PixelImage(next), state.Hud.Board);
        var live = hudReader.Read(image, state.Hud.Mode, token);
        if (live is null || !IsRestoredFaceMatch(image, last.First, previous.First)
            || !IsRestoredFaceMatch(image, last.Second, previous.Second))
            return false;

        if (pivot == parent) history.Pop();
        UndonePairs++;
        EvictRejectedNear(last.A, last.B, state.Board.TileWidth);
        state = ReadBoard(image, live, recovery: true);
        pivot.Refresh(state.Moves);
        if (depth > 1 || pivot.Next() is null)
        {
            int earlier = Math.Clamp(depth - (pivot == parent ? 1 : 0), 1, UndoTray.VisiblePage);
            State? restored = Rollback(state, history, earlier, out int undone);
            UndonePairs += undone;
            if (restored is null) return ResumeFromLiveBoard(history, ref state);
            state = restored;
            Console.Error.WriteLine($"Verified daily undo of {undone + 1} pairs.");
        }
        else
        {
            Console.Error.WriteLine("Verified daily undo of the last pair.");
        }
        history.Peek().PreferAlternative();
        rereads = consecutiveSkips = 0;
        return true;
    }

    private bool TryRecoverClassic(Stack<Branch> history, ref State state)
    {
        var text = new GameTextReader();
        Rectangle boardArea = state.Hud.Board;
        GameScreen screen = ReadScreen(text);
        bool secondChance = ClassicScreen.IsSecondChance(screen);
        Rectangle? deadEnd = screen.LeaveDeadEnd();
        Hud? pile = hudReader.Read(screen.Image, GameMode.Classic, token, state.Hud);
        if (!secondChance && deadEnd is null && pile is not { Remaining: > 0, Matches: 0 }) return false;

        int undoDepth = classicBudget.BacktracksLeft > 0 ? ClassicUndoDepth(history) : 0;
        bool tryUndoFirst = undoDepth > 0 && undoDepth <= 14 && state.Hud.Remaining <= 40;
        int? stock = secondChance ? 0 : ClassicScreen.ShuffleStock(screen.Image, state.Hud.Board);
        if (deadEnd is not null)
        {
            Rectangle resume = screen.ContinueGame() ?? screen.Area(.27, .585, .53, .665);
            desktop.Click(window, GameScreen.Center(resume));
            WaitMs(450);
            screen = ReadScreen(text);
            stock = ClassicScreen.ShuffleStock(screen.Image, state.Hud.Board);
            secondChance = ClassicScreen.IsSecondChance(screen);
        }

        if (tryUndoFirst || (undoDepth > 0 && (!settings.Shuffle || stock != 1)))
        {
            if (secondChance && ClassicScreen.DialogButton(screen, accept: false) is { } decline)
            {
                desktop.Click(window, GameScreen.Center(decline));
                WaitMs(450);
                screen = ReadScreen(text);
            }
            if (screen.LeaveDeadEnd() is not null)
            {
                Rectangle continueGame = screen.ContinueGame() ?? screen.Area(.27, .585, .53, .665);
                desktop.Click(window, GameScreen.Center(continueGame));
                WaitMs(450);
                screen = ReadScreen(text);
            }
            pile = hudReader.Read(screen.Image, GameMode.Classic, token, state.Hud);
            if (pile is { Remaining: > 0, Matches: 0 } && pile.Remaining == state.Hud.Remaining)
            {
                classicBudget.BacktracksLeft--;
                MarkBoardExhausted(history.Peek(), state);
                var restored = Rollback(state, history, undoDepth, out int actualUndone);
                UndonePairs += actualUndone;
                if (restored is not null)
                {
                    state = restored;
                    history.Peek().PreferAlternative();
                    consecutiveSkips = rereads = 0;
                    Console.Error.WriteLine($"Verified classic undo of {actualUndone} pairs. Replanning with the previous pairing excluded.");
                    return true;
                }
                if (ResumeFromLiveBoard(history, ref state)) return true;
                screen = ReadScreen(text);
                secondChance = ClassicScreen.IsSecondChance(screen);
                stock = ClassicScreen.ShuffleStock(screen.Image, state.Hud.Board);
            }
        }

        if (!settings.Shuffle || classicBudget.Shuffles >= 3) return false;
        if (stock != 1 && settings.SecondChance && classicBudget.BonusRequests < 2)
        {
            if (!secondChance && hudReader.Read(screen.Image, GameMode.Classic, token) is { Remaining: > 0, Matches: 0 })
            {
                desktop.Click(window, ClassicScreen.ShuffleButton(state.Hud.Board));
                screen = WaitForClassicScreen(text, ClassicScreen.IsSecondChance) ?? screen;
            }
            if (ClassicScreen.IsSecondChance(screen) && ClassicScreen.DialogButton(screen, accept: true) is { } accept)
            {
                classicBudget.BonusRequests++;
                desktop.Click(window, GameScreen.Center(accept));
                Console.Error.WriteLine("Requested the game's second-chance shuffle.");
                if (WaitForClassicScreen(text, frame => !ClassicScreen.IsSecondChance(frame)
                    && ClassicScreen.ShuffleStock(frame.Image, boardArea) == 1) is not { } awarded) return false;
                screen = awarded;
                stock = 1;
            }
        }
        if (stock != 1 || hudReader.Read(screen.Image, GameMode.Classic, token) is not { Remaining: > 0, Matches: 0 } before)
            return false;

        desktop.Click(window, ClassicScreen.ShuffleButton(before.Board));
        if (WaitForClassicScreen(text, frame => ClassicScreen.ShuffleConfirm(frame) is not null) is not { } confirm
            || ClassicScreen.ShuffleConfirm(confirm) is not { } button) return false;
        desktop.Click(window, GameScreen.Center(button));
        WaitMs(1100);
        var shuffled = WaitForClassicScreen(text, frame => ClassicScreen.ShuffleStock(frame.Image, before.Board) == 0
            && hudReader.Read(frame.Image, GameMode.Classic, token) is { Matches: > 0 } after
            && after.Remaining == before.Remaining);
        if (shuffled is null) return false;

        Shuffles++;
        classicBudget.Shuffles++;
        var image = WaitForSettledBoard(shuffled.Image, before.Board);
        var hud = hudReader.Read(image, GameMode.Classic, token) ?? before;
        rejectedPairs.Clear();
        knownSlots.Clear();
        exhaustedBoards.Clear();
        slotScale = consecutiveSkips = rereads = 0;
        state = ReadBoard(image, hud, recovery: true);
        history.Clear();
        history.Push(new Branch(state.Hud, state.Moves, state.Board.TileWidth)
        {
            StateKey = currentStateKey,
            BoardArea = state.Hud.Board
        });
        Console.Error.WriteLine($"Verified classic shuffle #{classicBudget.Shuffles}, with {hud.Remaining} tiles still on the board.");
        return true;
    }

    private GameScreen ReadScreen(GameTextReader text)
    {
        using var frame = desktop.Capture(window);
        return GameScreen.Read(text, new PixelImage(frame), token);
    }

    private GameScreen? WaitForClassicScreen(GameTextReader text, Func<GameScreen, bool> expected)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            GameScreen screen = ReadScreen(text);
            if (expected(screen)) return screen;
            WaitMs(250);
        }
        while (timer.Elapsed < TimeSpan.FromSeconds(settings.TimeoutSeconds));
        return null;
    }

    internal static int ClassicUndoDepth(IEnumerable<Branch> history)
    {
        int depth = 0, fallback = 0;
        foreach (Branch branch in history.Skip(1))
        {
            depth++;
            if (depth > 20 || branch.Last is null || branch.Before is null) break;
            if (branch.HasAlternative()) return depth;
            if (fallback == 0 && branch.Next() is not null) fallback = depth;
        }
        return fallback;
    }

    private bool CommitConfirmedMove(Move move, Hud live, Hud next, PixelImage after,
        Branch branch, Stack<Branch> history, ref State state, bool alreadySettled)
    {
        applied++;
        rereads = 0;
        consecutiveSkips = 0;
        if (pendingCheckpointIndex == checkpointIndex)
            checkpointIndex++;
        pendingCheckpointIndex = -1;
        bool boundsShrank = false;
        if (boardTracker is not null)
        {
            var boundsBefore = boardTracker.Model.HasExactTopology ? GetActiveModelBounds(boardTracker) : null;
            if (activeOfflinePlan is not null && offlinePlanStep < activeOfflinePlan.Steps.Length
                && boardTracker.TryResolveMoveIds(move, state.Board, state.Hud.Board, out int ma, out int mb))
            {
                var (pa, pb) = activeOfflinePlan.Steps[offlinePlanStep];
                if ((ma == pa && mb == pb) || (ma == pb && mb == pa))
                    offlinePlanStep++;
                else
                    activeOfflinePlan = null;
            }
            boardTracker.RecordConfirmedMove(move, state.Board, state.Hud.Board);
            var boundsAfter = boardTracker.Model.HasExactTopology ? GetActiveModelBounds(boardTracker) : null;
            boundsShrank = boundsBefore.HasValue && boundsAfter.HasValue && boundsBefore.Value != boundsAfter.Value;
            if (boundsShrank)
            {
                lockedProjection = null;
                fastLaneStreak = 0;
            }
            blockedOfflineRootPairs.Clear();
        }
        if (live.Mode == GameMode.ScoreAttack)
        {
            var suit = MovePlanner.ClassifySuit(move.First);
            if (suit == MovePlanner.SuitGroup.Unknown) suit = MovePlanner.ClassifySuit(move.Second);
            if (suit != MovePlanner.SuitGroup.Unknown)
            {
                scoreStreak = suit == lastScoreSuit ? scoreStreak + 1 : 1;
                lastScoreSuit = suit;
            }
            else
            {
                scoreStreak = 0;
                lastScoreSuit = MovePlanner.SuitGroup.Unknown;
            }
        }
        EvictRejectedNear(move.A, move.B, state.Board.TileWidth);
        Console.Error.WriteLine($"Move {applied}: {DescribeMove(move)}");
        bool fastTimed = Timed(live.Mode);
        bool isGoldMove = move.Special || move.First.Kind == FaceKind.Gold || move.Second.Kind == FaceKind.Gold;
        int remainingModelGold = boardTracker is { Model.HasExactTopology: true } goldTracker && goldTracker.Model.Tiles.Count > 0
            ? CountRemainingModelTiles(goldTracker, FaceKind.Gold)
            : -1;
        int removedCount = boardTracker is { Model.HasExactTopology: true } ? boardTracker.RemovedIds.Count : 0;
        int totalModelTiles = boardTracker is { Model.HasExactTopology: true } ? boardTracker.Model.Tiles.Count : 0;
        bool lastDailyPair = next.Mode == GameMode.DailyClassic
            && (state.Board.Faces.Length <= 2 || (totalModelTiles > 0 && removedCount >= totalModelTiles));
        bool goldenGoal = IsGoalCompletionMove(next.Mode, live, next, isGoldMove, remainingModelGold,
            state.Board.Faces.Length, removedCount, totalModelTiles) && next.Mode == GameMode.GoldenTiles;
        bool matchGoal = IsGoalCompletionMove(next.Mode, live, next, isGoldMove, remainingModelGold,
            state.Board.Faces.Length, removedCount, totalModelTiles) && next.Mode == GameMode.MatchAttack;
        bool scoreGoal = IsGoalCompletionMove(next.Mode, live, next, isGoldMove, remainingModelGold,
            state.Board.Faces.Length, removedCount, totalModelTiles) && next.Mode == GameMode.ScoreAttack;
        bool lightningGoal = IsGoalCompletionMove(next.Mode, live, next, isGoldMove, remainingModelGold,
            state.Board.Faces.Length, removedCount, totalModelTiles) && next.Mode == GameMode.LightningTiles;
        bool planCompleted = activeOfflinePlan is { FullClear: true } && offlinePlanStep >= activeOfflinePlan.Steps.Length;
        bool nextPlanStepIsGold = false;
        if (next.Mode == GameMode.GoldenTiles && activeOfflinePlan is not null
            && offlinePlanStep < activeOfflinePlan.Steps.Length && boardTracker is not null)
        {
            var (npa, npb) = activeOfflinePlan.Steps[offlinePlanStep];
            var modelTiles = boardTracker.Model.Tiles;
            nextPlanStepIsGold = (uint)npa < (uint)modelTiles.Count && modelTiles[npa].Kind == FaceKind.Gold
                || (uint)npb < (uint)modelTiles.Count && modelTiles[npb].Kind == FaceKind.Gold;
        }
        bool nearEnd = lastDailyPair || goldenGoal || matchGoal || scoreGoal || lightningGoal || planCompleted
            || next.Remaining is <= 4
            || (next.Mode == GameMode.GoldenTiles && (nextPlanStepIsGold || activeOfflinePlan is not { FullClear: true })
                && ((next.Target > 0 && next.Progress >= next.Target - 1) || remainingModelGold is >= 0 and <= 2))
            || (next.Mode == GameMode.ScoreAttack && next.Target > 0 && next.Score >= next.Target - 500)
            || (next.Mode == GameMode.MatchAttack && next.Target > 0 && next.Progress >= next.Target - 1)
            || (next.Mode == GameMode.LightningTiles && live.Counters.Length <= 1);

        if (!alreadySettled && CanUseMcFastLane(deadEndMemory.BoardModel.IsFullDealSeeded,
            lockedProjection is { TileWidth: > 0 }, activeOfflinePlan, offlinePlanStep,
            nearEnd || boundsShrank, fastLaneStreak, next.Mode))
        {
            var (npa, npb) = activeOfflinePlan!.Steps[offlinePlanStep];
            if (TrySynthesizeMcMove(npa, npb, state.Board, next, after) is { } nextMove)
            {
                PixelImage fastPrev = after;
                PixelImage fastImg = after;
                bool fastAborted = false;
                for (int fi = 0; fi < 4; fi++)
                {
                    WaitMs(30);
                    using var shot = desktop.Capture(window);
                    fastImg = new PixelImage(shot);
                    BoardGridDiff(after, fastImg, live.Board, out int fastStrongChanged, ignoreTrayCorner: true);
                    if (fastStrongChanged >= 6)
                    {
                        fastAborted = true;
                        lockedProjection = null;
                        fastLaneStreak = 0;
                        break;
                    }
                    bool targetsSettled = FaceChange(fastPrev, fastImg, nextMove.First) <= 10
                        && FaceChange(fastPrev, fastImg, nextMove.Second) <= 10;
                    fastPrev = fastImg;
                    if (targetsSettled) break;
                }
                if (!fastAborted)
                {
                    var fastHud = HudStripChanged(after, fastImg, live.Board)
                        ? (hudReader.Read(fastImg, next.Mode, token, next) ?? next)
                        : next;
                    if (fastHud.ReachedGoal == true && ConfirmGoalWin(fastHud, fastImg))
                    {
                        Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                        return true;
                    }
                    ulong fastHash = NextStateHash(branch, move, out bool fastCanonical);
                    fastLaneStreak++;
                    lastMoveWasFastLane = true;
                    state = new State(fastImg, fastHud, state.Board, [nextMove]);
                    history.Push(new Branch(fastHud, [nextMove], branch.TileWidth)
                    {
                        StateKey = currentStateKey,
                        BoardArea = fastHud.Board,
                        StateHash = fastHash,
                        HasCanonicalHash = fastCanonical
                    });
                    return false;
                }
            }
        }

        lastMoveWasFastLane = false;
        fastLaneStreak = 0;
        var settledImage = alreadySettled ? after : WaitForSettledBoard(after, live.Board, fastTimed);
        var settledHud = !alreadySettled && (nearEnd || HudStripChanged(after, settledImage, live.Board))
            ? hudReader.Read(settledImage, next.Mode, token, next)
            : next;
        Hud effectiveHud = settledHud ?? next;
        goldenGoal = IsGoalCompletionMove(next.Mode, live, effectiveHud, isGoldMove, remainingModelGold,
            state.Board.Faces.Length, removedCount, totalModelTiles) && next.Mode == GameMode.GoldenTiles;
        matchGoal = IsGoalCompletionMove(next.Mode, live, effectiveHud, isGoldMove, remainingModelGold,
            state.Board.Faces.Length, removedCount, totalModelTiles) && next.Mode == GameMode.MatchAttack;
        scoreGoal = IsGoalCompletionMove(next.Mode, live, effectiveHud, isGoldMove, remainingModelGold,
            state.Board.Faces.Length, removedCount, totalModelTiles) && next.Mode == GameMode.ScoreAttack;
        lightningGoal = IsGoalCompletionMove(next.Mode, live, effectiveHud, isGoldMove, remainingModelGold,
            state.Board.Faces.Length, removedCount, totalModelTiles) && next.Mode == GameMode.LightningTiles;
        if ((settledHud?.ReachedGoal == true && ConfirmGoalWin(settledHud, settledImage))
            || (settledHud is null && WaitForWin(next.Mode, settledImage, nearEnd ? 28 : 6))
            || ((lastDailyPair || goldenGoal || matchGoal || scoreGoal || lightningGoal || planCompleted)
                && WaitForWin(next.Mode, settledImage)))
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
        bool shrunk = branch.TileWidth > 0 && state.Board.TileWidth < branch.TileWidth * .58;
        // A result card can be mistaken for a small board while the old HUD is still visible underneath.
        if ((shrunk || state.Moves.Length == 0 || (lockedLayout is not null && state.Board.Alignment is null))
            && hudReader.IsWin(state.Image, next.Mode, token))
        {
            Console.Error.WriteLine($"Game completed after {applied} verified moves.");
            return true;
        }
        bool deadEnd = state.Moves.Length == 0 || shrunk;
        if (deadEnd && ConfirmedDeadEnd(state.Image))
            state = state with { Moves = [] };
        bool scaleZoomed = !deadEnd && state.Board.TileWidth > 0
            && Math.Abs(state.Board.TileWidth - branch.TileWidth) > branch.TileWidth * .12;
        ulong childHash = NextStateHash(branch, move, out bool childCanonical);
        childCanonical &= !scaleZoomed;
        bool exhausted = !deadEnd && WasBoardExhausted(childCanonical, childHash, state);
        history.Push(new Branch(state.Hud, exhausted ? [] : state.Moves, state.Board.TileWidth)
        {
            StateKey = currentStateKey,
            BoardArea = state.Hud.Board,
            Rescanned = exhausted,
            StateHash = childHash,
            HasCanonicalHash = childCanonical
        });
        SaveSearchCheckpoint(history);
        return false;
    }

    private void SaveSearchCheckpoint(IEnumerable<Branch> branches)
    {
        var route = branches.Reverse()
            .Where(branch => branch.Last is not null && branch.StateKey is { Length: > 0 })
            .Select(branch => deadEndMemory.EdgeKeyFor(branch.StateKey!, branch.Last!,
                branch.TileWidth, branch.BoardArea, branch.Hud.Mode));
        deadEndMemory.SaveSearchRoute(route);
    }

    private Move? ReadHint(State state, out bool clicked)
    {
        clicked = false;
        using var original = desktop.Capture(window);
        var before = new PixelImage(original);
        if (HudReader.LooksLikeNoMovesPanel(before)) return null;
        Rectangle board = state.Hud.Board;
        int tileWidth = state.Board.TileWidth > 0 ? state.Board.TileWidth
            : slotScale > 0 ? slotScale : board.Width * 42 / 1000;
        var button = new Point(board.Width * 36 / 1000, board.Bottom - board.Width * 354 / 1000);
        if (!board.Contains(button) || tileWidth < 14) return null;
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
        for (int i = 0; i < 10; i++)
        {
            using var active = WaitForFrame();
            var after = new PixelImage(active);
            var spots = HintReader.Find(before, after, board, tileWidth);
            // An earlier hint can still be lit when reopening a board. Its pulse can dim as well as brighten.
            if (spots.Length != 2 && i >= 4)
                spots = HintReader.Find(after, before, board, tileWidth);
            if (spots.Length != 2) continue;
            BoardView? boardWithKinds = state.Hud.Mode == GameMode.Classic ? null : state.Board;
            Face? a = FromHint(spots[0], boardWithKinds), b = FromHint(spots[1], boardWithKinds);
            if (a is null || b is null || a.Center == b.Center) continue;
            Console.Error.WriteLine("Verified two highlighted tiles from the in-game hint.");
            bool special = a.Kind == FaceKind.Gold && b.Kind == FaceKind.Gold
                || a.Lightning is not null && b.Lightning is not null;
            return new Move(a, b, 0, special, 0);
        }
        ClearSelection(state);
        WaitMs(250);
        return null;
    }

    private static bool CanReadHint(Hud hud)
        => hud.Mode switch
        {
            GameMode.Classic => hud.Matches > 0,
            GameMode.DailyClassic or GameMode.GoldenTiles or GameMode.MatchAttack or GameMode.LightningTiles => true,
            _ => false
        };

    private static Face? FromHint(Rectangle bounds, BoardView? board)
    {
        if (board is null) return new Face(bounds, FaceKind.Regular, true, [], 0);
        var center = GameScreen.Center(bounds);
        return board.Faces.Where(face => face.Bounds.Contains(center) && bounds.Contains(face.Center))
            .MinBy(face => Math.Abs(face.Center.X - center.X) + Math.Abs(face.Center.Y - center.Y));
    }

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
        int maxAttempts = fastTimed ? 10 : 12;
        int delayMs = fastTimed ? 28 : 40;
        int threshold = fastTimed ? 4 : 3;
        int stableFrames = 0;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            WaitMs(delayMs);
            using var shot = desktop.Capture(window);
            var current = new PixelImage(shot);
            int changed = BoardGridDiff(previous, current, board, out int strongChanged, ignoreTrayCorner: true);
            bool stable = changed <= threshold && strongChanged <= 1
                && !UndoTray.Changed(previous, current, board);
            stableFrames = stable ? stableFrames + 1 : 0;
            previous = current;
            if (stableFrames >= 2) break;
        }
        return previous;
    }

    private static int BoardGridDiff(PixelImage a, PixelImage b, Rectangle board)
        => BoardGridDiff(a, b, board, out _, ignoreTrayCorner: false);

    private static int BoardGridDiff(PixelImage a, PixelImage b, Rectangle board, out int strongChanged, bool ignoreTrayCorner = false)
    {
        int changed = 0;
        strongChanged = 0;
        for (int y = 1; y < 21; y++)
        for (int x = 1; x < 31; x++)
        {
            if (ignoreTrayCorner && x >= 22 && y >= 13) continue;
            int px = board.X + board.Width * x / 31, py = board.Y + board.Height * y / 21;
            int diff = a[px, py].Difference(b[px, py]);
            if (diff > 27) changed++;
            if (diff > 55) strongChanged++;
        }
        return changed;
    }

    internal static bool TrayApproachChanged(PixelImage a, PixelImage b, Rectangle board)
    {
        if (board.Width < 20 || board.Height < 20) return false;
        int x0 = Math.Clamp(board.X + board.Width * 68 / 100, 0, Math.Min(a.Width, b.Width) - 1);
        int x1 = Math.Clamp(board.Right - 4, x0, Math.Min(a.Width, b.Width) - 1);
        int y0 = Math.Clamp(board.Y + board.Height * 58 / 100, 0, Math.Min(a.Height, b.Height) - 1);
        int y1 = Math.Clamp(board.Bottom - 4, y0, Math.Min(a.Height, b.Height) - 1);
        if (x1 <= x0 || y1 <= y0) return false;

        int strong = 0;
        for (int yi = 0; yi < 10; yi++)
        {
            int py = y0 + (y1 - y0) * yi / 9;
            for (int xi = 0; xi < 14; xi++)
            {
                int px = x0 + (x1 - x0) * xi / 13;
                if (a[px, py].Difference(b[px, py]) > 45 && ++strong >= 2)
                    return true;
            }
        }
        return false;
    }

    private Bitmap WaitForFrame(bool fast = false)
    {
        WaitMs(fast ? 20 : 40);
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

    internal static bool IsGoalCompletionMove(GameMode mode, Hud live, Hud next,
        bool isSpecialOrGoldMove, int remainingModelGold, int facesBeforeMove,
        int removedCount, int totalModelTiles)
        => mode switch
        {
            GameMode.DailyClassic => facesBeforeMove <= 2 || (totalModelTiles > 0 && removedCount >= totalModelTiles),
            GameMode.GoldenTiles => (next.Target > 0
                && (next.Progress >= next.Target || (isSpecialOrGoldMove && live.Progress >= next.Target - 1)))
                || (isSpecialOrGoldMove && remainingModelGold == 0),
            GameMode.MatchAttack => next.Target > 0
                && (next.Progress >= next.Target || live.Progress >= next.Target - 1),
            GameMode.ScoreAttack => next.Target > 0 && next.Score >= next.Target,
            GameMode.LightningTiles => live.Counters.Length == 1 && isSpecialOrGoldMove && next.Counters.Length == 0,
            _ => false
        };

    private static int CountRemainingModelTiles(KnownBoardModel.RunTracker tracker, FaceKind kind)
    {
        int count = 0;
        var tiles = tracker.Model.Tiles;
        for (int i = 0; i < tiles.Count; i++)
        {
            if (tiles[i].Kind == kind && !tracker.RemovedIds.Contains(tiles[i].Id))
                count++;
        }
        return count;
    }

    private bool WaitForWin(GameMode mode, PixelImage image, int maxAttempts = 28)
    {
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (hudReader.IsWin(image, mode, token)) return true;
            if (HudReader.LooksLikeNoMovesPanel(image)) return false;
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
        bool[]? removedSlots = lockedLayout is not null && boardTracker is not null
            ? boardTracker.BuildRemovedArray(lockedLayout.Slots.Length)
            : null;
        var board = boardReader.Read(image, hud.Board, settings.Theme, settings.Style, token, hud.ThemeSampleY,
            hud.Counters, recovery, allowGold, knownLayout: lockedLayout, removedSlots: removedSlots,
            knownProjection: recovery ? null : lockedProjection);
        if (lightningPreview.Length > 0)
            board = AddVisibleLightning(image, hud, board);

        if (board.Alignment is { } frameAlign)
            lockedProjection = frameAlign.Projection;

        if (!layoutInitialized && board.Faces.Length >= 6 && board.TileWidth > 0)
        {
            if (mcDeal is not null && lockedLayout is not null)
            {
                LayoutAlignment? dealAlign = LayoutMatcher.FitKnownLayout(
                    lockedLayout, board.Faces, board.TileWidth, removedSlots: removedSlots, dealHint: mcDeal);
                if (dealAlign is not null)
                {
                    layoutInitialized = true;
                    lockedProjection = dealAlign.Projection;
                    if (!deadEndMemory.BoardModel.IsFullDealSeeded
                        || !string.Equals(deadEndMemory.BoardModel.LayoutKey, lockedLayout.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        deadEndMemory.BoardModel.SeedFromDailyDeal(mcDeal, dealAlign.Projection, hud.Board);
                        modelDirty = true;
                    }
                    Face[] tagged = new Face[board.Faces.Length];
                    for (int i = 0; i < board.Faces.Length; i++)
                    {
                        int sid = dealAlign.SlotByFaceIndex[i];
                        tagged[i] = sid >= 0
                            ? board.Faces[i] with { SlotId = sid, GridPos = (lockedLayout.Slots[sid].X, lockedLayout.Slots[sid].Y, lockedLayout.Slots[sid].Z) }
                            : board.Faces[i];
                    }
                    board = board with { Faces = tagged, Alignment = dealAlign };
                    Console.Error.WriteLine($"[mc-assist] Aligned {mcDeal.Date:yyyy-MM-dd} {mcDeal.Mode} ({lockedLayout.Key}, rms={dealAlign.RmsError:F1}px, inliers={dealAlign.InlierRatio:P0}).");
                }
                else if (++layoutInitAttempts >= 4)
                {
                    layoutInitialized = true;
                }
            }
            else
            {
                LayoutAlignment? align = board.Alignment;
                if (lockedLayout is null)
                {
                    align = LayoutMatcher.IdentifyLayout(board.Faces, board.TileWidth, expectedRemaining: hud.Remaining);
                    if (align is not null)
                    {
                        lockedLayout = align.Layout;
                        lockedProjection = align.Projection;
                        Face[] tagged = new Face[board.Faces.Length];
                        for (int i = 0; i < board.Faces.Length; i++)
                        {
                            int sid = align.SlotByFaceIndex[i];
                            tagged[i] = sid >= 0
                                ? board.Faces[i] with { SlotId = sid, GridPos = (lockedLayout.Slots[sid].X, lockedLayout.Slots[sid].Y, lockedLayout.Slots[sid].Z) }
                                : board.Faces[i];
                        }
                        board = board with { Faces = tagged, Alignment = align };
                        Console.Error.WriteLine($"[layout-3d] Identified {lockedLayout.Key} (rms={align.RmsError:F1}px, inliers={align.InlierRatio:P0}).");
                    }
                }
                if (lockedLayout is not null && align is not null)
                {
                    layoutInitialized = true;
                    lockedProjection = align.Projection;
                    if (UsesOfflineDealModel(hud.Mode) && !deadEndMemory.BoardModel.HasExactTopology)
                    {
                        deadEndMemory.BoardModel.SeedFromLayout(lockedLayout, align.Projection, hud.Board);
                        modelDirty = true;
                    }
                }
                else if (++layoutInitAttempts >= 4)
                {
                    layoutInitialized = true;
                }
            }
        }
        else if (mcDeal is not null && lockedLayout is not null && board.Alignment is null && board.Faces.Length >= 4 && board.TileWidth > 0)
        {
            LayoutAlignment? dealAlign = LayoutMatcher.FitKnownLayout(
                lockedLayout, board.Faces, board.TileWidth, removedSlots: removedSlots, dealHint: mcDeal);
            if (dealAlign is not null)
            {
                lockedProjection = dealAlign.Projection;
                Face[] tagged = new Face[board.Faces.Length];
                for (int i = 0; i < board.Faces.Length; i++)
                {
                    int sid = dealAlign.SlotByFaceIndex[i];
                    tagged[i] = sid >= 0
                        ? board.Faces[i] with { SlotId = sid, GridPos = (lockedLayout.Slots[sid].X, lockedLayout.Slots[sid].Y, lockedLayout.Slots[sid].Z) }
                        : board.Faces[i];
                }
                board = board with { Faces = tagged, Alignment = dealAlign };
            }
        }

        if (boardTracker is null && UsesOfflineDealModel(hud.Mode))
            boardTracker = deadEndMemory.BoardModel.StartRun();
        if (boardTracker is not null && boardTracker.ObserveBoard(board, hud.Board, hud.Mode))
            modelDirty = true;
        currentStateKey = deadEndMemory.ObserveState(board, hud.Board, hud.Mode);
        var moves = MovePlanner.Find(board, hud.Mode, token, hud.Counters, lightningPreview, recovery,
                hud.Mode == GameMode.ScoreAttack ? lastScoreSuit : MovePlanner.SuitGroup.Unknown,
                deadEndMemory, hud.Board)
            .Where(move => !WasRejected(image, move, board.TileWidth)).ToArray();
        if (UsesSeededReplanning(hud.Mode))
            moves = deadEndMemory.OrderAfterReopening(currentStateKey, moves, board, hud.Board, hud.Mode);
        if (currentStateKey is not null)
            moves = deadEndMemory.OrderRecordedRoutes(currentStateKey, moves, board, hud.Board, hud.Mode);
        bool usedOfflinePlan = TryApplyOfflinePlan(image, ref moves, board, hud);
        if (!usedOfflinePlan && currentStateKey is not null && checkpointIndex < deadEndMemory.SearchRouteCount
            && deadEndMemory.FindCheckpointMove(checkpointIndex, currentStateKey, moves,
                board, hud.Board, hud.Mode) is { } checkpointMove)
        {
            moves = [checkpointMove, .. moves.Where(move => !move.SameSlots(checkpointMove))];
        }
        else if (!usedOfflinePlan && checkpointIndex < deadEndMemory.SearchRouteCount)
        {
            // The saved path no longer matches this board. Let normal route memory
            // choose the next branch instead of forcing a stale prefix.
            checkpointIndex = deadEndMemory.SearchRouteCount;
        }
        if (currentStateKey is not null)
            deadEndMemory.RecordCandidates(currentStateKey, moves, board, hud.Board, hud.Mode);
        if ((recovery || deadEndMemory.HasRecords)
            && hud.Mode is (GameMode.Classic or GameMode.DailyClassic) && moves.Length > 0)
        {
            string top = string.Join(" | ", moves.Take(5).Select(move =>
                $"{DescribeMove(move)} score={move.Opens} uncertain={move.Uncertain}"));
            Console.Error.WriteLine($"Retry candidate frontier: {top}");
        }
        return new State(image, hud, board, moves);
    }

    private bool TryApplyOfflinePlan(PixelImage image, ref Move[] moves, BoardView board, Hud hud)
    {
        if (boardTracker is null) return false;
        if (mcDeal is null && deadEndMemory.BoardModel.IsFullDealSeeded) return false;
        bool fullSeeded = mcDeal is not null && deadEndMemory.BoardModel.IsFullDealSeeded;
        if (moves.Length == 0 && !(fullSeeded && lockedProjection.HasValue)) return false;
        if (!deadEndMemory.BoardModel.HasTiles
            || (!fullSeeded
                && deadEndMemory.EpisodeCount == 0 && deadEndMemory.BoardModel.DeadEndCount == 0))
            return false;

        var livePairs = boardTracker.MapLiveLegalPairs(moves, board, hud.Board);
        if (livePairs.Count == 0 && !(fullSeeded && lockedProjection.HasValue)) return false;

        bool needSolve = activeOfflinePlan is null
            || offlinePlanStep >= activeOfflinePlan.Steps.Length
            || modelDirty;

        if (!needSolve && activeOfflinePlan is not null)
        {
            var (pa, pb) = activeOfflinePlan.Steps[offlinePlanStep];
            var key = pa < pb ? (pa, pb) : (pb, pa);
            if (!livePairs.ContainsKey(key) && !(fullSeeded && TrySynthesizeMcMove(pa, pb, board, hud, image) is not null))
            {
                blockedOfflineRootPairs.Add(key);
                needSolve = true;
            }
        }

        if (needSolve && offlineResolves < 24 && (fullSeeded || livePairs.Count > 1))
        {
            int? matchRemaining = hud.Mode == GameMode.MatchAttack && hud.Target.HasValue
                ? Math.Max(1, hud.Target.Value - hud.Progress.GetValueOrDefault())
                : null;
            int? goldenRemaining = hud.Mode == GameMode.GoldenTiles && hud.Target.HasValue
                ? Math.Max(1, hud.Target.Value - hud.Progress.GetValueOrDefault())
                : null;
            bool timedMode = Timed(hud.Mode);
            int maxStates = fullSeeded
                ? (offlineResolves == 0 ? 300_000 : 120_000)
                : timedMode
                    ? (offlineResolves == 0 ? 90_000 : 40_000)
                    : (offlineResolves == 0 ? 300_000 : 100_000);
            int maxMs = fullSeeded
                ? (offlineResolves == 0 ? 1500 : 600)
                : timedMode
                    ? (offlineResolves == 0 ? 350 : 120)
                    : (offlineResolves == 0 ? 1500 : 350);
            activeOfflinePlan = OfflineDealSolver.Solve(
                deadEndMemory.BoardModel,
                boardTracker.BuildRemovedMask(),
                hud.Mode,
                fullSeeded ? null : livePairs.Keys.ToHashSet(),
                blockedOfflineRootPairs,
                matchRemaining,
                token,
                maxStates,
                maxMs,
                goldenRemaining,
                hud.Mode == GameMode.ScoreAttack ? lastScoreSuit : MovePlanner.SuitGroup.Unknown,
                hud.Mode == GameMode.ScoreAttack ? scoreStreak : 0,
                hud.Mode == GameMode.ScoreAttack && hud.Target is > 0
                    ? Math.Max(1, hud.Target.Value - hud.Score.GetValueOrDefault())
                    : null);
            offlineResolves++;
            offlinePlanStep = 0;
            modelDirty = false;
            if (activeOfflinePlan is { } solved)
            {
                Console.Error.WriteLine($"[offline-plan] fullClear={solved.FullClear} unlocked={solved.UnlockedAllDeadEnds} "
                    + $"mustClear={solved.ClearedMustClearCount}/{solved.TotalMustClearCount} steps={solved.Steps.Length} "
                    + $"states={solved.StatesExplored} ms={solved.ElapsedMs}");
            }
        }

        if (activeOfflinePlan is not null && offlinePlanStep < activeOfflinePlan.Steps.Length)
        {
            var (pa, pb) = activeOfflinePlan.Steps[offlinePlanStep];
            var key = pa < pb ? (pa, pb) : (pb, pa);
            if (livePairs.TryGetValue(key, out Move? plannedMove))
            {
                moves = [plannedMove, .. moves.Where(m => !m.SameSlots(plannedMove))];
                return true;
            }
            if (fullSeeded && TrySynthesizeMcMove(pa, pb, board, hud, image) is { } synthMove)
            {
                moves = [synthMove, .. moves.Where(m => !m.SameSlots(synthMove))];
                return true;
            }
        }

        return false;
    }

    private Move? TrySynthesizeMcMove(int idA, int idB, BoardView board, Hud hud, PixelImage image)
    {
        if (boardTracker is null || idA == idB) return null;
        int lo = Math.Min(idA, idB), hi = Math.Max(idA, idB);
        if (blockedOfflineRootPairs.Contains((lo, hi))) return null;
        if ((uint)idA >= (uint)deadEndMemory.BoardModel.Tiles.Count
            || (uint)idB >= (uint)deadEndMemory.BoardModel.Tiles.Count)
            return null;
        if (boardTracker.RemovedIds.Contains(idA) || boardTracker.RemovedIds.Contains(idB))
            return null;

        Face? ResolveOrSynthesize(int id)
        {
            KnownTile t = deadEndMemory.BoardModel.Tiles[id];
            Face? existing = board.Faces.FirstOrDefault(f => f.SlotId == id);
            if (existing is not null)
            {
                if (existing.Kind == FaceKind.Lightning && existing.Lightning is null && hud.Counters.Length > 0)
                {
                    int exHue = t.LightningHue ?? LightningReader.FaceHue(image, existing.Bounds);
                    LightningCounter? exCounter = exHue >= 0
                        ? hud.Counters.FirstOrDefault(c => LightningReader.HueDistance(c.Hue, exHue) <= 28)
                        : null;
                    return existing with { Available = true, Lightning = exCounter };
                }
                return existing with { Available = true };
            }
            if (lockedProjection is not { TileWidth: > 0 } proj || t.GridX is not { } gx || t.GridY is not { } gy || t.GridZ is not { } gz)
                return null;
            Rectangle rect = proj.ProjectBounds(gx, gy, gz);
            if (!hud.Board.Contains(rect) || BoardReader.InControlArea(rect, hud.Board))
                return null;
            int litPixels = 0;
            for (int gyi = 1; gyi <= 3; gyi++)
            for (int gxi = 1; gxi <= 3; gxi++)
            {
                int px = rect.X + rect.Width * gxi / 4;
                int py = rect.Y + rect.Height * gyi / 4;
                if ((uint)px < (uint)image.Width && (uint)py < (uint)image.Height
                    && image[px, py].Lightness >= 95)
                    litPixels++;
            }
            if (litPixels < 3)
                return null;
            LightningCounter? counter = null;
            if (t.Kind == FaceKind.Lightning && hud.Counters.Length > 0)
            {
                int hue = t.LightningHue ?? LightningReader.FaceHue(image, rect);
                counter = hue >= 0
                    ? hud.Counters.FirstOrDefault(c => LightningReader.HueDistance(c.Hue, hue) <= 28)
                    : null;
            }
            return new Face(rect, t.Kind, true, [], 180)
            {
                Name = t.Name,
                NameScore = t.NameScore,
                Lightning = counter,
                SlotId = id,
                GridPos = (gx, gy, gz)
            };
        }

        Face? fa = ResolveOrSynthesize(idA);
        Face? fb = ResolveOrSynthesize(idB);
        if (fa is null || fb is null) return null;
        if (!hud.Board.Contains(fa.Bounds) || !hud.Board.Contains(fb.Bounds)
            || BoardReader.InControlArea(fa.Bounds, hud.Board) || BoardReader.InControlArea(fb.Bounds, hud.Board))
            return null;

        bool special = (hud.Mode == GameMode.GoldenTiles && fa.Kind == FaceKind.Gold && fb.Kind == FaceKind.Gold)
            || (fa.Kind == FaceKind.Lightning && fb.Kind == FaceKind.Lightning);
        var synth = new Move(fa, fb, special ? 0.03 : 0.05, special, 0);
        int checkW = board.TileWidth > 0 ? board.TileWidth : fa.Bounds.Width;
        return WasRejected(image, synth, checkW) ? null : synth;
    }

    private static bool UsesOfflineDealModel(GameMode mode)
        => mode is GameMode.DailyClassic or GameMode.GoldenTiles or GameMode.LightningTiles
            or GameMode.MatchAttack or GameMode.ScoreAttack;

    private void RecordPendingOutcome(bool confirmed)
    {
        if (pendingStateKey is null || pendingMove is null) return;
        if (pendingTileWidth > 0)
            deadEndMemory.RecordMoveOutcome(pendingStateKey, pendingMove,
                new BoardView(Theme.Auto, [], pendingTileWidth), pendingBoardArea,
                confirmed, pendingMode);
        pendingStateKey = null;
        pendingMove = null;
        pendingTileWidth = 0;
        pendingBoardArea = default;
        pendingCheckpointIndex = -1;
    }

    internal static bool ShouldContinueWarning(GameMode mode, bool looksLikeNoMovesPanel, bool confirmedDeadEnd)
        => mode == GameMode.LightningTiles && looksLikeNoMovesPanel && !confirmedDeadEnd;

    private bool IsDeadEndOrNonLightningNoMoves(PixelImage image, GameMode mode)
        => ConfirmedDeadEnd(image)
            || (mode != GameMode.LightningTiles && HudReader.LooksLikeNoMovesPanel(image));

    private bool TryContinueWarning(ref State state, Branch branch, PixelImage image)
    {
        if (state.Hud.Mode != GameMode.LightningTiles || ConfirmedDeadEnd(image)) return false;
        GameScreen screen = GameScreen.Read(new GameTextReader(), image, token);
        Point resume = screen.ContinueGame() is { } button
            ? GameScreen.Center(button)
            : new Point(image.Width * 38 / 100, image.Height * 62 / 100);
        desktop.Click(window, resume);
        WaitMs(600);
        using var frame = desktop.Capture(window);
        var resumed = new PixelImage(frame);
        Hud? hud = hudReader.Read(resumed, state.Hud.Mode, token, state.Hud);
        if (hud is null) return false;
        state = ReadBoard(resumed, hud, recovery: true);
        branch.Refresh(state.Moves);
        rereads = consecutiveSkips = 0;
        Console.Error.WriteLine("Continued after the lightning warning and replanned the board.");
        return true;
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
            if (!LightningReader.LooksLikeLightningFace(image, preview.Bounds)) continue;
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
            if (deadState.Hud.Mode == GameMode.Classic) depth = Math.Min(depth, UndoTray.VisiblePage);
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
        // Scrolling the undo tray uses a mouse wheel event. Microsoft Mahjong can
        // route that event to the playfield and zoom the board, which invalidates
        // tile coordinates and the persisted search state. Leave deep undo to the
        // outer retry/restart path instead of ever sending a board wheel event.
        _ = collapsed;
        _ = view;
        _ = tops;
        _ = board;
        _ = depth;
        Console.Error.WriteLine("Skipping deep undo because automatic board zoom is disabled.");
        return 0;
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
        history.Push(new Branch(live.Hud, live.Moves, live.Board.TileWidth)
        {
            StateKey = currentStateKey,
            BoardArea = live.Hud.Board
        });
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
            boardTracker?.MarkDeadEnd(deadBoard, state.Hud.Board);
            deadEndMemory.Save();
        }
        catch (GameWindowFocusException)
        {
            // The navigator restores the window before it starts the challenge again.
        }
    }

    internal void RecordTimeoutDeadEnd()
    {
        try
        {
            using var frame = desktop.Capture(window);
            var image = new PixelImage(frame);
            if (hudReader.Read(image, settings.Mode, CancellationToken.None) is not { } hud) return;
            BoardView visible = boardReader.Read(image, hud.Board, settings.Theme, settings.Style,
                CancellationToken.None, hud.ThemeSampleY, hud.Counters,
                recovery: true, allowGold: hud.Mode == GameMode.GoldenTiles);
            deadEndMemory.RecordDeadEnd(visible, hud.Board, hud.Mode);
            boardTracker?.MarkDeadEnd(visible, hud.Board);
            var pivots = RecordFailedFrontier(deadEndMemory, history);
            deadEndMemory.Save();
            Console.Error.WriteLine($"Recorded timeout dead-end frontier with {pivots.Count} ancestor alternative(s).");
        }
        catch (Exception ex) when (ex is GameWindowFocusException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not record timeout dead-end frontier: {ex.Message}");
        }
    }

    private int RestartInsteadOfUndo(State state, string reason)
    {
        RememberVisibleDeadEnd(state);
        if (UsesSeededReplanning(state.Hud.Mode))
        {
            // Persist the nearest branch with an untried alternative so the next process
            // resumes the search frontier instead of replaying the same prefix.
            var pivots = RecordFailedFrontier(deadEndMemory, history);
            if (pivots.Count > 0)
                Console.Error.WriteLine($"Will try {pivots.Count} ancestor alternative(s) after reopening. Nearest: {DescribeMove(pivots[0])}.");
        }
        Console.Error.WriteLine($"Recorded {deadEndMemory.LastPairedTileCount} paired + {deadEndMemory.LastRelatedTileCount} related tiles before restarting.");
        return GiveUp(reason);
    }

    internal static Move? RecordNearestFailedChoice(DeadEndMemory memory, IEnumerable<Branch> history)
    {
        return RecordFailedFrontier(memory, history, 1).FirstOrDefault();
    }

    internal static IReadOnlyList<Move> RecordFailedFrontier(DeadEndMemory memory,
        IEnumerable<Branch> history, int maxChoices = 4)
    {
        var stack = history as Branch[] ?? history.ToArray();
        if (stack.Length == 0) return [];
        memory.MarkStateExhausted(stack[0].StateKey);

        var recordedChoices = new List<Move>(maxChoices);
        int pivotIndex = -1;
        bool propagatingExhausted = true;

        for (int i = 1; i < stack.Length; i++)
        {
            Branch branch = stack[i];
            if (branch.Last is not { Special: false } last) continue;

            bool hasSharedAlt = branch.HasAlternative();
            bool hasAnyUntried = branch.HasUntriedReliable(memory);

            if (propagatingExhausted || hasSharedAlt)
            {
                bool wasRecorded = branch.StateKey is { Length: > 0 } stateKey
                    ? memory.RecordFailedChoice(stateKey, last,
                        new BoardView(Theme.Auto, [], branch.TileWidth), branch.BoardArea, branch.Hud.Mode)
                    : memory.RecordFailedChoice(last);
                if (wasRecorded) recordedChoices.Add(last);
            }

            // Re-check whether this branch still has any untried reliable candidate after
            // marking branch.Last as failed. If not, the entire subtree under this branch
            // is exhausted, so keep propagating upward past maxChoices.
            bool stillHasUntried = branch.HasUntriedReliable(memory);
            if (!stillHasUntried)
            {
                memory.MarkStateExhausted(branch.StateKey);
                continue;
            }

            if (pivotIndex < 0) pivotIndex = i;
            propagatingExhausted = false;
            if (recordedChoices.Count >= maxChoices) break;
        }

        // Save searchRoute ONLY strictly before the nearest non-exhausted pivot so the
        // next retry replays up to the pivot and immediately takes an untried sibling
        // instead of replaying the dead tail.
        if (pivotIndex >= 0)
        {
            var prefix = new List<string>();
            for (int i = stack.Length - 1; i > pivotIndex; i--)
            {
                Branch b = stack[i];
                if (b.Last is not null && b.StateKey is { Length: > 0 } && b.TileWidth > 0)
                    prefix.Add(memory.EdgeKeyFor(b.StateKey, b.Last, b.TileWidth, b.BoardArea, b.Hud.Mode));
            }
            memory.SaveSearchRoute(prefix);
        }

        return recordedChoices;
    }

    private bool ConfirmedDeadEnd(PixelImage image)
        => HudReader.IsDeadEndPopup(image, hudReader.ReadNoMovesDialog(image, token));

    private static bool UsesSeededReplanning(GameMode mode)
        => mode is GameMode.Classic or GameMode.DailyClassic or GameMode.GoldenTiles
            or GameMode.LightningTiles or GameMode.MatchAttack or GameMode.ScoreAttack;

    private static string DescribeMove(Move move)
        => $"{MovePlanner.DescribeFace(move.First)} ({move.A.X},{move.A.Y}) + {MovePlanner.DescribeFace(move.Second)} ({move.B.X},{move.B.Y})";

    // The solver may miss a pair. That is not a dead end unless the game shows 「没有更多的匹配」.
    private int HoldForReview(State state, string reason, Stack<Branch>? history = null)
    {
        try
        {
            using var frame = desktop.Capture(window);
            var image = new PixelImage(frame);
            if (applied > 0 && IsCascadeOrWin(image, state.Hud.Mode))
            {
                Console.Error.WriteLine($"Game completed after {applied} verified moves.");
                return 0;
            }
            if (ConfirmedDeadEnd(image))
            {
                Console.Error.WriteLine("The game reported no more matches.");
                return RestartInsteadOfUndo(state, "The game reported no more matches.");
            }
            // A missing or unreadable dead-end dialog still means the current search
            // attempt cannot proceed. Preserve the explored prefix and its nearest
            // untried sibling so a retry does not replay the same route forever.
            if (history is not null && applied > 0 && UsesSeededReplanning(state.Hud.Mode))
            {
                RememberVisibleDeadEnd(state);
                var pivots = RecordFailedFrontier(deadEndMemory, history);
                if (pivots.Count > 0)
                    Console.Error.WriteLine($"Recorded an unverified dead-end frontier with {pivots.Count} ancestor alternative(s). Nearest: {DescribeMove(pivots[0])}.");
            }
            string path = SaveUnresolved(image, state, reason);
            NeedsRetry = applied > 0;
            return Stop($"Could not confirm a dead end from the game dialog. Saved {path} for review.");
        }
        catch (GameWindowFocusException)
        {
            return Stop("Could not confirm a dead end from the game dialog.");
        }
    }

    private string SaveUnresolved(PixelImage image, State state, string reason)
    {
        string directory = unresolvedDirectory ?? Path.Combine(Path.GetTempPath(), "mahjong-sweep", "unresolved");
        Directory.CreateDirectory(directory);
        string stem = Path.Combine(directory, $"unresolved-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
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

    internal sealed class ClassicBudget(int backtracks)
    {
        public int BacktracksLeft { get; set; } = backtracks;
        public int Shuffles { get; set; }
        public int BonusRequests { get; set; }
    }

    internal sealed class Branch(Hud hud, Move[] moves, int tileWidth)
    {
        private Move[] candidates = moves;
        private readonly List<Move> tried = [];

        public Hud Hud { get; } = hud;
        public int TileWidth { get; } = tileWidth;
        public string? StateKey { get; set; }
        public Rectangle BoardArea { get; set; }
        public (Rgb[] First, Rgb[] Second)? Before { get; set; }
        public Move? Last { get; set; }
        public bool HintUsed { get; set; }
        public bool Rescanned { get; set; }
        public ulong StateHash { get; init; }
        public bool HasCanonicalHash { get; init; } = true;

        public Move? Next(bool allowUncertain = true)
            => candidates.FirstOrDefault(move => !tried.Any(move.SameSlots)
                && (allowUncertain || !move.Uncertain));

        public bool HasReliableNext()
            => Next(allowUncertain: false) is not null;

        public bool HasUncertainNext()
            => candidates.Any(move => move.Uncertain && !tried.Any(move.SameSlots));

        public void RecordAttempt(Move move)
        {
            tried.Add(move);
            Last = move;
        }

        public void Refresh(Move[] refreshed) => candidates = refreshed;

        public bool HasAlternative() => Last is { } previous && candidates.Any(move =>
            previous.SharesSlot(move) && !tried.Any(move.SameSlots));

        public bool HasUntriedReliable(DeadEndMemory memory) => candidates.Any(move =>
            !move.Uncertain
            && !tried.Any(move.SameSlots)
            && !memory.IsFailedChoice(StateKey, move, TileWidth, BoardArea, Hud.Mode));

        public void PreferAlternative()
        {
            if (Last is { } previous)
                candidates = candidates.OrderByDescending(previous.SharesSlot).ToArray();
        }

        public void ResetForReplan(Move[] refreshed)
        {
            candidates = refreshed;
            if (Last is { } previous && refreshed.Length > 1)
            {
                tried.Clear();
                tried.Add(previous);
            }
        }

    }
}
