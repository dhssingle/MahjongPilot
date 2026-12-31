using System.Text.Json.Serialization;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;

namespace MahjongPilot;

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(BoardReport))]
[JsonSerializable(typeof(UnresolvedReport))]
[JsonSerializable(typeof(ClassicCommand.Result), TypeInfoPropertyName = "ClassicResult")]
[JsonSerializable(typeof(List<ClassicCommand.Result>), TypeInfoPropertyName = "ClassicResults")]
[JsonSerializable(typeof(DailyCommand.Result), TypeInfoPropertyName = "DailyResult")]
[JsonSerializable(typeof(List<DailyCommand.Result>), TypeInfoPropertyName = "DailyResults")]
[JsonSerializable(typeof(DailyReport))]
[JsonSerializable(typeof(McEvalCommand.ImageEvalResult))]
[JsonSerializable(typeof(AuditReport))]
[JsonSerializable(typeof(BenchmarkReport))]
internal partial class ReportJson : JsonSerializerContext;

// Route files predate the public reports and store enum values as integers.
[JsonSerializable(typeof(DeadEndMemory.Persisted))]
internal partial class RouteJson : JsonSerializerContext;

internal sealed record BoardReport(string Mode, string Theme, int? Remaining, int? Matches, int? Score,
    int? Progress, int? Target, LightningCounter[] Counters, int TileWidth, ReportFace[] Faces, ReportMove[] Moves);
internal sealed record ReportFace(int X, int Y, int Width, int Height, string Kind, bool Available,
    int? Rank, string? Name, LightningCounter? Lightning);
internal readonly record struct ReportPoint(int X, int Y);
internal sealed record ReportMove(ReportPoint First, ReportPoint Second, double Distance, bool Special);

internal sealed record UnresolvedReport(string Reason, string Mode, string Screenshot,
    UnresolvedFace[] Faces, UnresolvedMove[] Moves);
internal sealed record UnresolvedFace(int X, int Y, int Width, int Height, string Kind, bool Available,
    string Label, int? Rank);
internal sealed record UnresolvedMove(string First, string Second, int Ax, int Ay, int Bx, int By, double Distance);

internal sealed record DailyReport(string Status, string Month, int Completed, int AlreadyComplete, int Failed,
    int Unverified, int Unavailable, List<DailyCommand.Result> Results, ReportDay[]? Calendar, DateOnly[] Unscanned,
    string? Reason, double ElapsedMilliseconds);
internal sealed record ReportDay(DateOnly Date, ChallengeAvailability Availability);

internal sealed record AuditReport(string Directory, int ImagesEvaluated, int TotalMatchedSlots,
    double OverallNameAccuracy, double OverallKindAccuracy, double AvgRmsErrorPx, List<McEvalCommand.ImageEvalResult> Results);
internal sealed record BenchmarkReport(string Month, int TotalDeals, double ElapsedMs, List<McEvalCommand.ModeBenchSummary> Modes);
