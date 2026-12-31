using System.Drawing;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;
using Xunit;

namespace MahjongPilot.Tests;

public sealed class UnderwaterRecognitionTests
{
    [Fact]
    public void ClippedSidesDoNotSetScaleOrMergeAdjacentShells()
    {
        using var bitmap = new Bitmap(480, 220);
        using (var graphics = Graphics.FromImage(bitmap))
        using (var ice = new SolidBrush(Color.FromArgb(220, 235, 245)))
        using (var shells = new SolidBrush(Color.FromArgb(155, 177, 81)))
        using (var bevel = new SolidBrush(Color.FromArgb(109, 117, 64)))
        {
            graphics.Clear(Color.FromArgb(8, 53, 98));
            for (int i = 0; i < 6; i++)
                graphics.FillRectangle(ice, 15 + i * 75, 10, i < 4 ? 47 : 60, 75);
            graphics.FillRectangle(shells, 80, 120, 55, 75);
            graphics.FillRectangle(shells, 136, 120, 55, 75);
            graphics.FillRectangle(bevel, 135, 145, 1, 20);
        }
        var image = new PixelImage(bitmap);
        var candidates = FacePalette.Find(image, new Rectangle(Point.Empty, bitmap.Size),
            Theme.Underwater, 24, 140, default);
        Assert.Equal(2, candidates.Count(c => c.Shape == 190 && c.Bounds.Width == 60));
        Assert.Equal(2, candidates.Count(c => c.Kind == FaceKind.Green && c.Available));
    }

    [Fact]
    public void MarineIconMismatchOnlySuppressesUnderwaterPairs()
    {
        float[] first = new float[22 * 28 * 3], second = new float[first.Length];
        for (int y = 3; y < 25; y++)
        for (int x = 4; x < 15; x++)
        {
            int i = (y * 22 + x) * 3;
            first[i] = second[i] = -140;
            if (x >= 11) second[i + 1] = -132;
        }
        var a = new Face(new Rectangle(20, 30, 40, 54), FaceKind.Regular, true, first, 190)
            { Name = "南", NameScore = .62f };
        var b = new Face(new Rectangle(100, 30, 40, 54), FaceKind.Regular, true, second, 190)
            { Name = "東", NameScore = .64f };
        Move[] Pairs(Theme theme, Face other)
            => MovePlanner.Find(new BoardView(theme, [a, other], 40), GameMode.Classic, default);

        Assert.Empty(Pairs(Theme.Underwater, b));
        Assert.Single(Pairs(Theme.Underwater, b with { Name = a.Name }));
        foreach (var theme in new[] { Theme.Tranquility, Theme.AutumnGlade, Theme.Cosmos })
            Assert.Single(Pairs(theme, b));
    }

    [Theory]
    [InlineData("classic-20261231-115321", "08-蝴蝶-deal-1.png", 72, 31, 85)]
    [InlineData("unresolved", "unresolved-20261231-115354-107.png", 63, 24, 62)]
    public void LocalButterflyScreensMatchHudAndVisibleCombinations(string folder, string file,
        int available, int matches, int combinations)
    {
        string path = Path.Combine(Path.GetTempPath(), "mahjong-sweep", folder, file);
        if (!File.Exists(path) || TileReader.LoadTemplatesForTest(Theme.Underwater) is null) return;

        using var bitmap = new Bitmap(path);
        var image = new PixelImage(bitmap);
        var hud = new HudReader().Read(image, GameMode.Classic, default);
        Assert.NotNull(hud);
        var reader = new BoardReader();
        var board = reader.Read(image, hud.Board, Theme.Auto, TileStyle.Standard, default, hud.ThemeSampleY,
            allowGold: false);
        Check(board);
        if (PuzzleCatalog.TryGetByKey("butterfly", out var layout) && layout is not null)
        {
            var fit = LayoutMatcher.FitKnownLayout(layout, board.Faces, board.TileWidth);
            Check(reader.Read(image, hud.Board, Theme.Underwater, TileStyle.Standard, default, hud.ThemeSampleY,
                allowGold: false, knownLayout: layout, knownProjection: fit?.Projection));
        }

        void Check(BoardView view)
        {
            Assert.Equal(Theme.Underwater, view.Theme);
            Assert.InRange(view.TileWidth, 58, 61);
            var free = view.Faces.Where(f => f.Available).ToArray();
            Assert.Equal(available, free.Length);
            // The HUD counts disjoint pairs. The planner lists every possible combination.
            Assert.Equal(matches, free.GroupBy(f => f.Kind == FaceKind.Regular ? f.Name : f.Kind.ToString())
                .Sum(group => group.Count() / 2));
            var moves = MovePlanner.Find(view, GameMode.Classic, default);
            Assert.Equal(combinations, moves.Length);
            Assert.DoesNotContain(moves, m => m.Uncertain);
        }
    }
}
