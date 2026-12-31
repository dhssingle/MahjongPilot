using System.Text.Json.Serialization;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;

namespace MahjongPilot;

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ClassicCommand.Result), TypeInfoPropertyName = "ClassicResult")]
[JsonSerializable(typeof(List<ClassicCommand.Result>), TypeInfoPropertyName = "ClassicResults")]
internal partial class ReportJson : JsonSerializerContext;
