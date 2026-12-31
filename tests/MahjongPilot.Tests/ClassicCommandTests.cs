using System.Drawing;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;
using Xunit;

namespace MahjongPilot.Tests;

public sealed class ClassicCommandTests
{
    [Theory]
    [InlineData("easy", "卷发", 35, "curls")]
    [InlineData("简单", "101", 16, "101")]
    [InlineData("medium", "Coffee_Cups", 9, "coffee_cups")]
    [InlineData("困难", "25", 25, "sandwich")]
    [InlineData("expert", "龙", 5, "classic_dragon")]
    [InlineData("专家", "07", 7, "ray")]
    public void SelectsOnlyRequestedLayoutWithOriginalNumber(string difficulty, string selector, int number, string key)
    {
        var options = ClassicCommand.Parse(["--difficulty", difficulty, "--layout", selector, "--restarts", "0"]);
        var layout = Assert.Single(options.Layouts);
        Assert.Equal(number, layout.Number);
        Assert.Equal(key, layout.Key);
        Assert.Equal(0, options.Settings.Restarts);
        Assert.Equal(GameMode.Classic, options.Settings.Mode);
    }

    [Fact]
    public void ListCoversEveryPageAndKeepsExpertShortcut()
    {
        var options = ClassicCommand.Parse(["--list"]);
        Assert.True(options.List);
        Assert.Equal(new[] { 39, 29, 25, 18 }, options.Layouts.GroupBy(l => l.Difficulty).Select(group => group.Count()));
        Assert.Equal(options.Layouts.Length, options.Layouts.Select(l => l.Key).Distinct().Count());
        foreach (var layout in options.Layouts)
        {
            Assert.Equal(layout, ClassicLayout.Resolve(layout.Difficulty, layout.Key));
            Assert.Equal(layout, ClassicLayout.Resolve(layout.Difficulty, layout.Number.ToString()));
        }
        Assert.Equal(ClassicCommand.Parse(["--difficulty", "expert"]).Layouts, ClassicCommand.Parse(["--expert"]).Layouts);
        Assert.Equal(5, Assert.Single(ClassicCommand.Parse(["--expert", "--layout", "龙"]).Layouts).Number);
        Assert.Equal(29, ClassicCommand.Parse(["--list", "--difficulty", "medium"]).Layouts.Length);
    }

    [Theory]
    [InlineData("简单", "easy", 39)]
    [InlineData("中等", "medium", 29)]
    [InlineData("困难", "hard", 25)]
    [InlineData("专家", "expert", 18)]
    public void EntireDifficultyFollowsSelectionPageOrder(string name, string difficulty, int count)
    {
        var layouts = ClassicCommand.Parse(["--difficulty", name]).Layouts;
        Assert.Equal(Enumerable.Range(1, count), layouts.Select(layout => layout.Number));
        Assert.All(layouts, layout => Assert.Equal(difficulty, layout.Difficulty.ToString().ToLowerInvariant()));
        Assert.Equal(layouts, ClassicCommand.Parse(["--difficulty", difficulty, "--list"]).Layouts);
    }

    [Fact]
    public void StrictOrderSavesTheFailedLayoutAndResumesFromIt()
    {
        var options = ClassicCommand.Parse(["--difficulty", "专家", "--strict-order"]);
        Assert.True(options.StrictOrder);
        var queue = ClassicCommand.BuildQueue(options.Layouts);
        var visited = new List<int>();
        var directory = Directory.CreateTempSubdirectory();
        string report = Path.Combine(directory.FullName, "classic-report.json");
        try
        {
            int code = ClassicCommand.RunLayouts(queue, "expert", [], report, options.StrictOrder, Play);
            Assert.Equal(2, code);
            Assert.Equal(new[] { 1, 2 }, visited);
            var results = ClassicCommand.ReadReport(report);
            Assert.Equal(new[] { true, false }, results.Select(r => r.Won));

            var resume = ClassicCommand.Parse(["--expert", "--strict-order", "--output", directory.FullName, "--resume"]);
            code = ClassicCommand.RunLayouts(ClassicCommand.BuildQueue(resume.Layouts), "expert", results, report,
                resume.StrictOrder, Play);
            Assert.Equal(0, code);
            Assert.Equal(new[] { 1, 2 }.Concat(Enumerable.Range(2, 17)), visited);
            Assert.Equal(18, results.Count);
            Assert.All(results, result => Assert.True(result.Won));
        }
        finally { directory.Delete(recursive: true); }

        void Play(ClassicCommand.RunItem item, string progress, List<ClassicCommand.Result> results)
        {
            visited.Add(item.Layout.Number);
            item.Record(results, visited.Count != 2, 1, 1, 0, 0, null, "failed");
        }
    }

    [Fact]
    public void ByDefaultAnUnfinishedLayoutDoesNotBlockTheNextOne()
    {
        var options = ClassicCommand.Parse(["--layout", "蝴蝶", "海龟"]);
        var queue = ClassicCommand.BuildQueue(options.Layouts);
        var results = new List<ClassicCommand.Result>();
        string report = Path.GetTempFileName();
        try
        {
            int code = ClassicCommand.RunLayouts(queue, "mixed", results, report, options.StrictOrder,
                (item, _, records) => item.Record(records, item == queue[1], 1, 1, 0, 0, null, "failed"));
            Assert.Equal(2, code);
            Assert.Equal(new[] { false, true }, results.Select(r => r.Won));
        }
        finally { File.Delete(report); }
    }

    [Fact]
    public void InfersDifficultyForEveryKeyAndUniqueName()
    {
        var layouts = ClassicCommand.Parse(["--list"]).Layouts;
        foreach (var layout in layouts)
            Assert.Equal(layout, Assert.Single(ClassicCommand.Parse(["--layout", layout.Key]).Layouts));

        foreach (var group in layouts.GroupBy(layout => layout.Name))
        {
            string[] args = ["--layout", group.Key, "--restarts", "0"];
            if (group.Count() == 1)
            {
                var options = ClassicCommand.Parse(args);
                Assert.Equal(group.Single(), Assert.Single(options.Layouts));
                Assert.Equal(0, options.Settings.Restarts);
            }
            else
            {
                var error = Assert.Throws<ArgumentException>(() => ClassicCommand.Parse(args));
                foreach (var layout in group)
                    Assert.Contains($"--layout {layout.Key} ({layout.Difficulty} #{layout.Number})", error.Message);
            }
        }
    }

    [Theory]
    [InlineData("--layout 5")]
    [InlineData("--layout unknown")]
    [InlineData("--layout 龙,")]
    [InlineData("--layout 龙,,卷发")]
    [InlineData("--layout 龙 --layout")]
    [InlineData("--layout 龙 卷发 波浪")]
    [InlineData("--layout 龙 unknown")]
    [InlineData("--layout 龙 --list --resume")]
    [InlineData("--layout 龙 --repeat")]
    [InlineData("--layout 龙 --repeat 0")]
    [InlineData("--layout 龙 --repeat -1")]
    [InlineData("--layout 龙 --repeat 1.5")]
    [InlineData("--layout 龙 --repeat 2 --repeat 3")]
    [InlineData("--layout 龙 --repeat 2147483647")]
    [InlineData("--layout 龙:")]
    [InlineData("--layout 龙:0")]
    [InlineData("--layout 龙:2:3")]
    [InlineData("--layout 波浪:2")]
    [InlineData("--layout 龙:5000 海龟 --repeat 2")]
    [InlineData("--repeat 3")]
    [InlineData("--expert --strict-order --strict-order")]
    [InlineData("--restarts 0")]
    [InlineData("--expert --difficulty easy")]
    [InlineData("--difficulty easy --difficulty easy")]
    [InlineData("--difficulty unknown")]
    [InlineData("--expert --layout")]
    [InlineData("--expert --layout --resume")]
    [InlineData("--expert --layout 0")]
    [InlineData("--expert --layout 19")]
    [InlineData("--expert --layout 卷发")]
    [InlineData("--expert --layout 1 卷发")]
    [InlineData("--expert --resume")]
    public void RejectsInvalidSelectionBeforeOpeningGame(string command)
        => Assert.Throws<ArgumentException>(() => ClassicCommand.Parse(command.Split(' ')));

    [Fact]
    public void PreservesOrderAcrossArgumentsCommasAndRepeatedOptions()
    {
        string[] args = ["--layout", "龙", "卷发, waves， 资本 X", "--layout", "classic_dragon", "蝴蝶"];
        var options = ClassicCommand.Parse(args);
        Assert.Equal(new[] { "classic_dragon", "curls", "waves", "capitalx", "classic_dragon", "butterfly" },
            options.Layouts.Select(layout => layout.Key));
        var preview = ClassicCommand.Parse(["--list", .. args]);
        Assert.True(preview.List);
        Assert.Equal(options.Layouts, preview.Layouts);
    }

    [Fact]
    public void DifficultyAppliesToEveryNumberRegardlessOfOptionOrder()
    {
        var options = ClassicCommand.Parse(["--layout", "10,5", "--expert", "--layout", "1", "--restarts", "0"]);
        Assert.Equal(new[] { "金字塔", "龙", "战士" }, options.Layouts.Select(layout => layout.Name));
        Assert.Equal(0, options.Settings.Restarts);
    }

    [Fact]
    public void RepeatCountsTotalPlaysAndKeepsRetryBudgetIndependent()
    {
        var options = ClassicCommand.Parse(["--layout", "龙", "--repeat", "3", "--restarts", "0"]);
        Assert.Equal(0, options.Settings.Restarts);
        Assert.Equal(ClassicCommand.Parse(["--layout", "龙", "龙", "龙"]).Layouts, options.Layouts);
        var queue = ClassicCommand.BuildQueue(options.Layouts);
        Assert.Equal(new[] { 1, 2, 3 }, queue.Select(item => item.Occurrence));
        Assert.Equal(3, queue.Select(item => item.FileStem).Distinct().Count());
        var results = new List<ClassicCommand.Result>();
        queue[0].Record(results, true, 1, 55, 0, 0, null, null);
        queue[1].Record(results, false, 1, 20, 0, 0, null, "stopped");
        var resumed = ClassicCommand.Parse(["--repeat", "3", "--layout", "龙", "--resume", "--output", "run"]);
        Assert.Equal(queue.Skip(1), ClassicCommand.BuildQueue(resumed.Layouts).Where(item => !item.HasWon(results)));
    }

    [Fact]
    public void RepeatsOrderedRoundsAfterExpandingIndividualCounts()
    {
        string[] args = ["--repeat", "2", "--layout", "蝴蝶:2,海龟", "--layout", "ray：2", "龙"];
        var layouts = ClassicCommand.Parse(args).Layouts;
        string[] round = ["蝴蝶", "蝴蝶", "海龟", "鳐鱼", "鳐鱼", "龙"];
        Assert.Equal(round.Concat(round), layouts.Select(layout => layout.Name));
        Assert.Equal(layouts, ClassicCommand.Parse([.. args, "--list"]).Layouts);
        Assert.Equal(new[] { 1, 2, 1, 1, 2, 1, 3, 4, 2, 3, 4, 2 },
            ClassicCommand.BuildQueue(layouts).Select(item => item.Occurrence));
    }

    [Fact]
    public void RepeatWorksWithNumberedLayoutsAndDifficultyPages()
    {
        var numbered = ClassicCommand.Parse(["--expert", "--layout", "5:2", "10", "--repeat", "1"]);
        Assert.Equal(new[] { "龙", "龙", "金字塔" }, numbered.Layouts.Select(layout => layout.Name));
        var page = ClassicCommand.Parse(["--expert"]).Layouts;
        Assert.Equal(page.Concat(page), ClassicCommand.Parse(["--expert", "--repeat", "2", "--list"]).Layouts);
    }

    [Fact]
    public void ResumeTracksEachOccurrenceAndKeepsOrderAcrossDifficultiesWithSameNumber()
    {
        var options = ClassicCommand.Parse(["--layout", "卷发", "龙", "纸娃娃", "classic_dragon"]);
        var queue = ClassicCommand.BuildQueue(options.Layouts);
        Assert.Equal(new[] { 35, 5, 5, 5 }, queue.Select(item => item.Layout.Number));
        Assert.Equal(new[] { 1, 1, 1, 2 }, queue.Select(item => item.Occurrence));
        Assert.Equal(queue.Length, queue.Select(item => item.FileStem).Distinct().Count());
        var results = new List<ClassicCommand.Result>();
        queue[0].Record(results, true, 1, 40, 0, 0, null, null);
        queue[1].Record(results, true, 1, 55, 0, 0, null, null);
        Assert.False(queue[2].HasWon(results));
        Assert.False(queue[3].HasWon(results));
        queue[2].Record(results, false, 1, 5, 0, 0, null, "stopped");
        queue[3].Record(results, true, 1, 55, 0, 0, null, null);
        Assert.Equal(queue[2], Assert.Single(queue, item => !item.HasWon(results)));
        queue[2].Record(results, true, 1, 51, 0, 0, null, null);
        Assert.All(queue, item => Assert.True(item.HasWon(results)));
        Assert.Equal(new[] { "卷发", "龙", "纸娃娃", "龙" }, results.Select(result => result.Layout));
        Assert.Equal(new[] { "easy", "expert", "easy", "expert" }, results.Select(result => result.Difficulty));
        Assert.Equal(new[] { 1, 1, 1, 2 }, results.Select(result => result.Occurrence));
    }

    [Fact]
    public void DuplicateNameRequiresDisambiguationWithinDifficulty()
    {
        var error = Assert.Throws<ArgumentException>(() => ClassicLayout.Resolve(ClassicDifficulty.Easy, "螺旋"));
        Assert.Contains("--layout helix", error.Message);
        Assert.Contains("--layout spirals", error.Message);
        Assert.Equal("linked", ClassicLayout.Resolve(ClassicDifficulty.Easy, "连接").Key);
        Assert.Equal("connections", ClassicLayout.Resolve(ClassicDifficulty.Expert, "连接").Key);
    }

    [Fact]
    public void ResumeRequiresMatchingDifficultyLayoutAndWin()
    {
        var old = new ClassicCommand.Result(7, "鳄鱼", true, 1, 72, 0, 0, null, null);
        var queue = ClassicCommand.BuildQueue(ClassicCommand.Parse(["--layout", "鳐鱼", "龙", "鳐鱼"]).Layouts);
        Assert.True(queue[0].HasWon([old]));
        Assert.False(queue[0].HasWon([old with { Difficulty = "easy" }]));
        Assert.False(queue[0].HasWon([old with { Won = false }]));
        Assert.False(queue[0].HasWon([old with { Number = 8 }]));
        Assert.False(queue[1].HasWon([old]));
        Assert.False(queue[2].HasWon([old]));
    }

    [Theory]
    [InlineData("easy", 65, 116, 11)]
    [InlineData("medium", 136, 113, 0)]
    [InlineData("hard", 134, 56, 43)]
    [InlineData("expert", 111, 36, 141)]
    public void DetectsActiveTabOnlyOnSelectionPage(string value, int r, int g, int b)
    {
        using var bitmap = new Bitmap(1000, 800);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(r, g, b));
        var image = new PixelImage(bitmap);
        var screen = new GameScreen(image, [[Header], [new TextWord("专家", new Rectangle(760, 115, 40, 20))]]);
        var difficulty = ClassicLayout.ParseDifficulty(value);
        Assert.Equal(difficulty, Assert.Single(Enum.GetValues<ClassicDifficulty>(), d => ClassicScreen.Selected(screen, d)));
        Assert.False(ClassicScreen.Selected(new GameScreen(image, []), difficulty));
        Assert.NotNull(ClassicScreen.DifficultyTab(screen, ClassicDifficulty.Expert));
        Assert.Null(ClassicScreen.DifficultyTab(screen, ClassicDifficulty.Medium));
    }

    private static readonly TextWord Header = new("选择牌局", new Rectangle(140, 30, 120, 32));

    [Fact]
    public void UsesVisibleCaptionsToLocateScrolledRowOrScrollInEitherDirection()
    {
        using var bitmap = new Bitmap(1000, 800);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.FromArgb(65, 116, 11));
        graphics.FillRectangle(Brushes.GreenYellow, 46, 280, 907, 136);
        graphics.FillRectangle(Brushes.GreenYellow, 46, 435, 907, 136);
        var image = new PixelImage(bitmap);
        var labels = new TextWord("水果软糖 对称 叶子", new Rectangle(50, 392, 380, 14));
        var screen = new GameScreen(image, [[Header], [labels]]);
        var page = ClassicLayout.For(ClassicDifficulty.Easy);
        var (card, scroll) = ClassicScreen.LocateLayout(screen, page[22]);
        Assert.Equal(0, scroll);
        Assert.NotNull(card);
        Assert.InRange(GameScreen.Center(card.Value).X, 730, 734);
        Assert.InRange(GameScreen.Center(card.Value).Y, 343, 347);
        Assert.True(ClassicScreen.LocateLayout(screen, page[0]).Scroll > 0);
        Assert.True(ClassicScreen.LocateLayout(screen, page[^1]).Scroll < 0);
        Assert.Null(ClassicScreen.LocateLayout(screen, page[30]).Card); // empty cell
        Assert.Null(ClassicScreen.LocateLayout(screen, ClassicLayout.For(ClassicDifficulty.Expert)[0]).Card);
        foreach (string text in new[] { "对称", "对称 海龟", "螺旋" })
        {
            var uncertain = new GameScreen(image, [[Header], [labels with { Text = text }]]);
            Assert.Equal((null, 0), ClassicScreen.LocateLayout(uncertain, page[22]));
        }
    }
}
