using System.Drawing;

namespace MahjongPilot.Recognition;

internal enum ScreenModalKind
{
    None,
    WinResult,
    EarnedReward,
    FailRetry,
    LeavePrompt,
    DeadEnd,
    LightningWarning,
    StartChallenge
}

internal readonly record struct ScreenModal(
    ScreenModalKind Kind,
    Rectangle? PrimaryAction = null,
    Rectangle? SecondaryAction = null,
    GameMode StartMode = GameMode.Auto);

internal static class ScreenModalClassifier
{
    public static ScreenModal Classify(GameScreen screen, HudReader? hud, GameMode mode, CancellationToken token)
    {
        if ((hud is not null && hud.IsWin(screen.Image, mode, token)) || screen.IsWinResult())
            return new ScreenModal(ScreenModalKind.WinResult, PrimaryAction: screen.ResultDismiss());

        if (screen.HasEarnedChallengeReward())
            return new ScreenModal(ScreenModalKind.EarnedReward, SecondaryAction: screen.CancelStartChallenge());

        if (screen.RetryChallenge() is { } retry)
            return new ScreenModal(ScreenModalKind.FailRetry, PrimaryAction: retry, SecondaryAction: screen.ResultDismiss());

        if (screen.HasLeavePrompt())
            return new ScreenModal(ScreenModalKind.LeavePrompt, PrimaryAction: screen.ConfirmLeave(), SecondaryAction: screen.CancelStartChallenge());

        if (screen.StartChallenge() is { } start)
            return new ScreenModal(ScreenModalKind.StartChallenge, PrimaryAction: start,
                SecondaryAction: screen.CancelStartChallenge(), StartMode: screen.StartChallengeMode());

        if (screen.LeaveDeadEnd() is { } end)
            return new ScreenModal(ScreenModalKind.DeadEnd, PrimaryAction: screen.ContinueGame(), SecondaryAction: end);

        if (ChallengeModePolicy.For(mode).HasLightningWarningPopup)
        {
            Rectangle? cont = screen.ContinueGame();
            if (cont is not null || HudReader.LooksLikeNoMovesPanel(screen.Image))
                return new ScreenModal(ScreenModalKind.LightningWarning,
                    PrimaryAction: cont ?? screen.Area(0.32, 0.57, 0.44, 0.67),
                    SecondaryAction: screen.EndGame());
        }
        else
        {
            if (screen.EndGame() is { } endBtn)
                return new ScreenModal(ScreenModalKind.DeadEnd, PrimaryAction: screen.ContinueGame(), SecondaryAction: endBtn);
            if (HudReader.LooksLikeNoMovesPanel(screen.Image))
                return new ScreenModal(ScreenModalKind.DeadEnd, PrimaryAction: screen.ContinueGame(),
                    SecondaryAction: screen.Area(0.52, 0.58, 0.74, 0.68));
        }

        return new ScreenModal(ScreenModalKind.None);
    }
}
