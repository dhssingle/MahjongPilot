using System.Text.Json;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;
using Xunit;

namespace MahjongPilot.Tests;

public sealed class ReportJsonTests
{
    [Fact]
    public void LegacyClassicReportDefaultsToFirstExpertOccurrence()
    {
        const string legacy = """
            [{"Number":5,"Layout":"龙","Won":true,"Deals":1,"Moves":72,"UndonePairs":0,"Shuffles":0}]
            """;
        var results = JsonSerializer.Deserialize(legacy, ReportJson.Default.ClassicResults);
        var saved = Assert.Single(Assert.IsType<List<ClassicCommand.Result>>(results));
        Assert.Equal("expert", saved.Difficulty);
        Assert.Equal(1, saved.Occurrence);
        Assert.True(saved.Won);
    }

    [Fact]
    public void DailyReportKeepsDateStringsAndNamedEnums()
    {
        var day = new DateOnly(2026, 12, 31);
        var report = new DailyReport("dryRun", "2026-12", 0, 0, 0, 0, 0,
            [new(day, GameMode.DailyClassic, null, "pending")],
            [new(day, ChallengeAvailability.Pending)], [], null, 10);
        using var json = JsonSerializer.SerializeToDocument(report, ReportJson.Default.DailyReport);
        var result = json.RootElement.GetProperty("Results")[0];
        Assert.Equal("2026-12-31", result.GetProperty("Date").GetString());
        Assert.Equal("DailyClassic", result.GetProperty("Mode").GetString());
        Assert.Equal("Pending", json.RootElement.GetProperty("Calendar")[0].GetProperty("Availability").GetString());
    }

    [Fact]
    public void RouteMemoryKeepsNumericEnums()
    {
        var hotspot = new DeadEndMemory.Hotspot(.25, .75, FaceKind.Green, [], 1, DeadEndMemory.HotspotRole.RowChainBlocker, 2);
        var memory = new DeadEndMemory.Persisted([], [], [], [], [], [], [], [hotspot]);
        using var json = JsonSerializer.SerializeToDocument(memory, RouteJson.Default.Persisted);
        var entry = json.RootElement.GetProperty("Hotspots")[0];
        Assert.Equal((int)hotspot.Kind, entry.GetProperty("Kind").GetInt32());
        Assert.Equal((int)hotspot.Role, entry.GetProperty("Role").GetInt32());
    }
}
