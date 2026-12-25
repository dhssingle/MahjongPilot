namespace MahjongPilot.Recognition;

internal readonly record struct ScoreFieldLayout(double Left, double Right, int YOffsetDivisor);

internal abstract class ChallengeModePolicy
{
    private static readonly AutoModePolicy AutoPolicy = new();
    private static readonly ClassicModePolicy ClassicPolicy = new();
    private static readonly DailyClassicModePolicy DailyClassicPolicy = new();
    private static readonly GoldenTilesModePolicy GoldenTilesPolicy = new();
    private static readonly LightningTilesModePolicy LightningTilesPolicy = new();
    private static readonly MatchAttackModePolicy MatchAttackPolicy = new();
    private static readonly ScoreAttackModePolicy ScoreAttackPolicy = new();

    public static ChallengeModePolicy For(GameMode mode) => mode switch
    {
        GameMode.Classic => ClassicPolicy,
        GameMode.DailyClassic => DailyClassicPolicy,
        GameMode.GoldenTiles => GoldenTilesPolicy,
        GameMode.LightningTiles => LightningTilesPolicy,
        GameMode.MatchAttack => MatchAttackPolicy,
        GameMode.ScoreAttack => ScoreAttackPolicy,
        _ => AutoPolicy
    };

    public abstract GameMode Mode { get; }
    public virtual bool AllowGoldFaces => false;
    public virtual bool IsTimed => false;
    public virtual bool UsesFastLane => true;
    public virtual bool HasLightningWarningPopup => false;
    public virtual bool SupportsAutoCompleteCascade => false;
    public virtual bool HasDailyScorePanel => false;
    public virtual ScoreFieldLayout? ScoreField => null;

    public virtual bool AllowFastScore(bool hasDailyScorePanel, int counterCount) => true;

    public virtual bool HasReachedGoal(Hud hud) => hud.Remaining == 0;

    protected static bool CommonHeaderMatch(Hud a, Hud b)
        => a.Remaining == b.Remaining && a.Matches == b.Matches
            && (!a.Target.HasValue || !b.Target.HasValue || a.Target == b.Target);

    protected static bool SameScoreOrBothHaveProgress(Hud a, Hud b)
        => (a.Progress.HasValue && b.Progress.HasValue)
            || a.Score == b.Score || (!b.Score.HasValue && a.Score.HasValue);

    public virtual bool SameProgress(Hud a, Hud b)
        => CommonHeaderMatch(a, b)
            && (a.Progress == b.Progress || (!b.Progress.HasValue && a.Progress.HasValue))
            && SameScoreOrBothHaveProgress(a, b);

    public virtual bool AcceptedMove(Hud before, Hud after)
        => before.Remaining is { } count
            ? after.Remaining == count - 2
            : after.Score > before.Score || after.Progress > before.Progress;

    public virtual bool IsGoalCompletionMove(Hud live, Hud next,
        bool isSpecialOrGoldMove, int remainingModelGold, int facesBeforeMove,
        int removedCount, int totalModelTiles)
        => false;

    public virtual bool IsNearEnd(Hud live, Hud next, bool isGoalMove,
        bool planCompleted, bool nextPlanStepIsGold, bool planFullClear, int remainingModelGold)
        => isGoalMove || planCompleted || next.Remaining is <= 4;

    public virtual int? ExhaustedStateScoreLimit(Hud hud, bool isSpecialMove) => null;

    public virtual Hud ApplyMcStartupOverrides(Hud hud, DailyChallengeDeal? deal, Func<Hud, Hud?> reread) => hud;
}

internal sealed class AutoModePolicy : ChallengeModePolicy
{
    public override GameMode Mode => GameMode.Auto;
    public override bool AllowGoldFaces => true;
    public override ScoreFieldLayout? ScoreField => new(0.308, 0.385, 0);
}

internal sealed class ClassicModePolicy : ChallengeModePolicy
{
    public override GameMode Mode => GameMode.Classic;
    public override bool SupportsAutoCompleteCascade => true;

    public override int? ExhaustedStateScoreLimit(Hud hud, bool isSpecialMove) => 0;
}

internal sealed class DailyClassicModePolicy : ChallengeModePolicy
{
    public override GameMode Mode => GameMode.DailyClassic;
    public override bool SupportsAutoCompleteCascade => true;
    public override bool HasDailyScorePanel => true;
    public override ScoreFieldLayout? ScoreField => new(0.387, 0.469, 290);

    public override bool AllowFastScore(bool hasDailyScorePanel, int counterCount) => hasDailyScorePanel;

    public override bool SameProgress(Hud a, Hud b)
        => CommonHeaderMatch(a, b)
            && (a.Progress == b.Progress || (!b.Progress.HasValue && a.Progress.HasValue));

    public override bool IsGoalCompletionMove(Hud live, Hud next,
        bool isSpecialOrGoldMove, int remainingModelGold, int facesBeforeMove,
        int removedCount, int totalModelTiles)
        => facesBeforeMove <= 2 || (totalModelTiles > 0 && removedCount >= totalModelTiles);

    public override int? ExhaustedStateScoreLimit(Hud hud, bool isSpecialMove) => 0;
}

internal sealed class GoldenTilesModePolicy : ChallengeModePolicy
{
    public override GameMode Mode => GameMode.GoldenTiles;
    public override bool AllowGoldFaces => true;
    public override ScoreFieldLayout? ScoreField => new(0.308, 0.385, 0);

    public override bool HasReachedGoal(Hud hud)
        => hud.Remaining == 0
            || (hud.Progress is { } value && hud.Target is { } target && target > 0 && value >= target);

    public override bool IsGoalCompletionMove(Hud live, Hud next,
        bool isSpecialOrGoldMove, int remainingModelGold, int facesBeforeMove,
        int removedCount, int totalModelTiles)
        => (next.Target > 0
                && (next.Progress >= next.Target || (isSpecialOrGoldMove && live.Progress >= next.Target - 1)))
            || (isSpecialOrGoldMove && remainingModelGold == 0);

    public override bool IsNearEnd(Hud live, Hud next, bool isGoalMove,
        bool planCompleted, bool nextPlanStepIsGold, bool planFullClear, int remainingModelGold)
        => base.IsNearEnd(live, next, isGoalMove, planCompleted, nextPlanStepIsGold, planFullClear, remainingModelGold)
            || ((nextPlanStepIsGold || !planFullClear)
                && ((next.Target > 0 && next.Progress >= next.Target - 1) || remainingModelGold is >= 0 and <= 2));

    public override int? ExhaustedStateScoreLimit(Hud hud, bool isSpecialMove)
        => hud.Progress.GetValueOrDefault() + (isSpecialMove ? 1 : 0);
}

internal sealed class LightningTilesModePolicy : ChallengeModePolicy
{
    public override GameMode Mode => GameMode.LightningTiles;
    public override bool IsTimed => true;
    public override bool UsesFastLane => false;
    public override bool HasLightningWarningPopup => true;
    public override ScoreFieldLayout? ScoreField => new(0.257, 0.337, 0);

    public override bool AllowFastScore(bool hasDailyScorePanel, int counterCount) => counterCount > 0;

    public override bool SameProgress(Hud a, Hud b)
        => CommonHeaderMatch(a, b)
            && (a.Progress == b.Progress || (!b.Progress.HasValue && a.Progress.HasValue))
            && a.Counters.Length == b.Counters.Length
            && a.Counters.Sum(c => c.MovesLeft) == b.Counters.Sum(c => c.MovesLeft);

    public override bool AcceptedMove(Hud before, Hud after)
        => before.Remaining is { } count ? after.Remaining == count - 2
            : before.Counters.Length > 0
                ? after.Counters.Length < before.Counters.Length
                    || after.Counters.Any(a => before.Counters.Any(b =>
                        LightningReader.HueDistance(a.Hue, b.Hue) <= 20 && a.MovesLeft == b.MovesLeft - 1))
                : after.Score > before.Score || after.Progress > before.Progress;

    public override bool IsGoalCompletionMove(Hud live, Hud next,
        bool isSpecialOrGoldMove, int remainingModelGold, int facesBeforeMove,
        int removedCount, int totalModelTiles)
        => live.Counters.Length == 1 && isSpecialOrGoldMove && next.Counters.Length == 0;

    public override bool IsNearEnd(Hud live, Hud next, bool isGoalMove,
        bool planCompleted, bool nextPlanStepIsGold, bool planFullClear, int remainingModelGold)
        => base.IsNearEnd(live, next, isGoalMove, planCompleted, nextPlanStepIsGold, planFullClear, remainingModelGold)
            || live.Counters.Length <= 1;

    public override int? ExhaustedStateScoreLimit(Hud hud, bool isSpecialMove)
        => !isSpecialMove && hud.Counters.Length > 0
            ? hud.Counters.Sum(c => Math.Max(0, c.MovesLeft - 1))
            : null;
}

internal sealed class MatchAttackModePolicy : ChallengeModePolicy
{
    public override GameMode Mode => GameMode.MatchAttack;
    public override bool IsTimed => true;
    public override ScoreFieldLayout? ScoreField => new(0.308, 0.385, 0);

    public override bool HasReachedGoal(Hud hud)
        => hud.Remaining == 0
            || (hud.Progress is { } value && hud.Target is { } target && target > 0 && value >= target);

    public override bool AcceptedMove(Hud before, Hud after)
        => before.Remaining is { } count ? after.Remaining == count - 2
            : before.Progress.HasValue
                ? after.Progress > before.Progress
                : after.Score > before.Score || after.Progress > before.Progress;

    public override bool IsGoalCompletionMove(Hud live, Hud next,
        bool isSpecialOrGoldMove, int remainingModelGold, int facesBeforeMove,
        int removedCount, int totalModelTiles)
        => next.Target > 0 && (next.Progress >= next.Target || live.Progress >= next.Target - 1);

    public override bool IsNearEnd(Hud live, Hud next, bool isGoalMove,
        bool planCompleted, bool nextPlanStepIsGold, bool planFullClear, int remainingModelGold)
        => base.IsNearEnd(live, next, isGoalMove, planCompleted, nextPlanStepIsGold, planFullClear, remainingModelGold)
            || (next.Target > 0 && next.Progress >= next.Target - 1);

    public override int? ExhaustedStateScoreLimit(Hud hud, bool isSpecialMove)
        => hud.Progress.GetValueOrDefault() + 1;
}

internal sealed class ScoreAttackModePolicy : ChallengeModePolicy
{
    public override GameMode Mode => GameMode.ScoreAttack;
    public override bool IsTimed => true;
    public override bool HasDailyScorePanel => true;

    public override bool SameProgress(Hud a, Hud b)
        => CommonHeaderMatch(a, b)
            && (a.Progress == b.Progress
                || (!b.Progress.HasValue && a.Progress.HasValue)
                || (a.Progress.HasValue && b.Progress.HasValue && a.Progress >= b.Progress));

    public override bool IsGoalCompletionMove(Hud live, Hud next,
        bool isSpecialOrGoldMove, int remainingModelGold, int facesBeforeMove,
        int removedCount, int totalModelTiles)
        => next.Target > 0 && next.Score >= next.Target;

    public override bool IsNearEnd(Hud live, Hud next, bool isGoalMove,
        bool planCompleted, bool nextPlanStepIsGold, bool planFullClear, int remainingModelGold)
        => base.IsNearEnd(live, next, isGoalMove, planCompleted, nextPlanStepIsGold, planFullClear, remainingModelGold)
            || (next.Target > 0 && next.Score >= next.Target - 500);

    public override Hud ApplyMcStartupOverrides(Hud hud, DailyChallengeDeal? deal, Func<Hud, Hud?> reread)
    {
        if (deal is { TargetScore: >= 500 } && hud.Target != deal.TargetScore)
        {
            hud = hud with { Target = deal.TargetScore };
            return reread(hud) ?? hud;
        }
        return hud;
    }
}
