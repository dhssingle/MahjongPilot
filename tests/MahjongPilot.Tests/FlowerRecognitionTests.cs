using System.Drawing;
using MahjongPilot.Capture;
using MahjongPilot.Recognition;
using MahjongPilot.Solver;
using Xunit;

namespace MahjongPilot.Tests;

public sealed class FlowerRecognitionTests
{
    [Fact]
    public void TranquilityRejectsGrassButKeepsAllFourFlowerMotifsWithoutNames()
    {
        var templates = TileReader.LoadTemplatesForTest(Theme.Tranquility);
        if (templates is null) return;
        const int width = 60, height = 82;
        using var bitmap = new Bitmap(480, 160);
        using (var graphics = Graphics.FromImage(bitmap))
        using (var grass = new System.Drawing.Drawing2D.LinearGradientBrush(new Point(0, 0), new Point(0, 160),
            Color.FromArgb(135, 184, 42), Color.FromArgb(182, 227, 68)))
            graphics.FillRectangle(grass, 0, 0, bitmap.Width, bitmap.Height);

        var faces = new List<Face>();
        foreach (var tile in templates.Where(t => t.Kind == FaceKind.Green))
        {
            var bounds = new Rectangle(20 + faces.Count * 76, 30, width, height);
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int index = ((y * tile.Height / height) * tile.Width + x * tile.Width / width) * 3;
                bitmap.SetPixel(bounds.X + x, bounds.Y + y,
                    Color.FromArgb(tile.Rgb[index], tile.Rgb[index + 1], tile.Rgb[index + 2]));
            }
            faces.Add(new Face(bounds, FaceKind.Green, true, [], 175));
        }
        var image = new PixelImage(bitmap);
        Assert.Equal((FaceKind.Green, true), BoardReader.Classify(image[350, 70], Theme.Tranquility));
        faces.Add(new Face(new Rectangle(324, 30, width, height), FaceKind.Green, true, [], 175));
        faces.Add(new Face(new Rectangle(400, 30, width, height), FaceKind.Green, true, [], 175));
        BoardReader.RemoveUnconfirmedFlowers(image, faces, Theme.Tranquility, TileStyle.Standard);
        Assert.Equal(4, faces.Count);
        Assert.All(faces, f => Assert.True(f.Bounds.X < 324));
        var moves = MovePlanner.Find(new BoardView(Theme.Tranquility, faces.ToArray(), width), GameMode.Classic, default);
        Assert.Equal(6, moves.Length);
    }

    [Fact]
    public void KeepsNamedFlowersCoveredTilesAndOtherThemes()
    {
        using var bitmap = new Bitmap(480, 160);
        var image = new PixelImage(bitmap);
        var flower = new Face(new Rectangle(80, 30, 60, 82), FaceKind.Green, true, [], 175);
        var faces = new List<Face> { flower with { Name = "菊" }, flower with { Available = false },
            flower with { Kind = FaceKind.Amber } };
        BoardReader.RemoveUnconfirmedFlowers(image, faces, Theme.Tranquility, TileStyle.Standard);
        Assert.Equal(3, faces.Count);
        faces.Add(flower);
        BoardReader.RemoveUnconfirmedFlowers(image, faces, Theme.Cosmos, TileStyle.Standard);
        BoardReader.RemoveUnconfirmedFlowers(image, faces, Theme.Tranquility, TileStyle.Large);
        Assert.Equal(4, faces.Count);
    }
}
