using System.Drawing;
using System.Drawing.Text;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal static class CounterDigits
{
    private const int GridWidth = 12, GridHeight = 20;
    private static readonly Lazy<Template[]> Templates = new(CreateTemplates);

    public static int? Read(PixelImage image, Rectangle region)
    {
        string? result = ReadGlyphs(image, region, Ink, false) ?? ReadGlyphs(image, region, IsUrgentInk, false);
        return int.TryParse(result, out int value) ? value : null;
    }

    // Large-print ranks are rendered as a single, dark or saturated glyph in the
    // top left. Require its height and location before interpreting it as a digit.
    public static int? ReadRank(PixelImage image, Rectangle face)
    {
        var region = Rectangle.FromLTRB(face.Left + face.Width / 15, face.Top + face.Height / 18,
            face.Left + face.Width * 47 / 100, face.Top + face.Height * 47 / 100);
        bool InkRank(Rgb p) => p.Lightness < 167 && Math.Max(p.Red, Math.Max(p.Green, p.Blue))
            - Math.Min(p.Red, Math.Min(p.Green, p.Blue)) >= 22;
        var glyphs = FindGlyphs(image, region, InkRank);
        if (glyphs.Count != 1) return null;
        var glyph = glyphs[0];
        if (glyph.Height < face.Height * .24 || glyph.Top > face.Top + face.Height * .18
            || glyph.Left > face.Left + face.Width * .24) return null;
        string? rank = ReadGlyphs(image, region, InkRank, false);
        return int.TryParse(rank, out int value) && value is >= 1 and <= 9 ? value : null;
    }

    public static string ReadRatio(PixelImage image, Rectangle region)
        => ReadGlyphs(image, region, Ink, true) ?? "";

    private static string? ReadGlyphs(PixelImage image, Rectangle region, Func<Rgb, bool> ink, bool slash)
    {
        var components = FindGlyphs(image, region, ink);
        if (components.Count == 0) return null;
        int height = components.Max(g => g.Height);
        Rectangle[] glyphs = components.Where(g => g.Height >= height * .61).ToArray();
        if (glyphs.Length is < 1 or > 14) return null;
        var result = new System.Text.StringBuilder(glyphs.Length);
        Template[] templates = Templates.Value;
        Span<double> bestByDigit = stackalloc double[11];
        int digitLimit = slash ? 11 : 10;
        foreach (Rectangle glyph in glyphs)
        {
            bool[] observed = Raster(image, glyph, ink);
            double aspect = glyph.Width / (double)glyph.Height;
            for (int d = 0; d < digitLimit; d++) bestByDigit[d] = double.PositiveInfinity;

            for (int ti = 0; ti < templates.Length; ti++)
            {
                Template pattern = templates[ti];
                if (pattern.Digit >= digitLimit) continue;
                double err = Error(observed, pattern.Pattern) + 22 * Math.Abs(pattern.Aspect - aspect);
                if (err < bestByDigit[pattern.Digit]) bestByDigit[pattern.Digit] = err;
            }

            int bestDigit = -1;
            double bestErr = double.PositiveInfinity, secondErr = double.PositiveInfinity;
            for (int d = 0; d < digitLimit; d++)
            {
                double err = bestByDigit[d];
                if (err < bestErr)
                {
                    secondErr = bestErr;
                    bestErr = err;
                    bestDigit = d;
                }
                else if (err < secondErr)
                {
                    secondErr = err;
                }
            }
            if (bestDigit < 0 || bestErr > 73 || secondErr - bestErr < 4) return null;
            result.Append(bestDigit == 10 ? '/' : (char)('0' + bestDigit));
        }
        return result.ToString();
    }

    private static List<Rectangle> FindGlyphs(PixelImage image, Rectangle region, Func<Rgb, bool> ink)
    {
        var result = new List<Rectangle>();
        int x0 = Math.Max(0, region.Left), x1 = Math.Min(image.Width, region.Right);
        int y0 = Math.Max(0, region.Top), y1 = Math.Min(image.Height, region.Bottom);
        if (x1 <= x0 || y1 <= y0) return result;

        int left = -1, top = y1, bottom = y0;
        for (int x = x0; x <= x1; x++)
        {
            bool any = false;
            if (x < x1)
            {
                for (int y = y0; y < y1; y++)
                {
                    if (!ink(image.GetUnchecked(x, y))) continue;
                    any = true;
                    if (y < top) top = y;
                    if (y + 1 > bottom) bottom = y + 1;
                }
            }
            if (any)
            {
                if (left < 0) left = x;
            }
            else if (left >= 0)
            {
                int width = x - left, height = bottom - top;
                if (height >= 5 && width <= height && width >= 2)
                    result.Add(Rectangle.FromLTRB(left, top, x, bottom));
                left = -1;
                top = y1;
                bottom = y0;
            }
        }
        return result;
    }

    private static bool Ink(Rgb rgb) => Math.Min(rgb.Red, Math.Min(rgb.Green, rgb.Blue)) >= 181;

    private static bool IsUrgentInk(Rgb rgb) => rgb.Red >= 150 && rgb.Red - rgb.Green >= 95 && rgb.Green < 90;

    private static bool[] Raster(PixelImage image, Rectangle glyph, Func<Rgb, bool> ink)
    {
        var result = new bool[GridWidth * GridHeight];
        for (int y = 0; y < GridHeight; y++)
        {
            int py = glyph.Y + (2 * y + 1) * glyph.Height / (2 * GridHeight);
            int rowOff = y * GridWidth;
            for (int x = 0; x < GridWidth; x++)
                result[rowOff + x] = ink(image.GetUnchecked(glyph.X + (2 * x + 1) * glyph.Width / (2 * GridWidth), py));
        }
        return result;
    }

    private static int Error(bool[] a, bool[] b)
    {
        int differences = 0;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) differences++;
        return differences;
    }

    private static Template[] CreateTemplates()
    {
        var templates = new List<Template>();
        using var bitmap = new Bitmap(50, 55);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
        foreach (string family in new[] { "Segoe UI", "Arial", "Tahoma" })
        foreach (FontStyle style in new[] { FontStyle.Regular, FontStyle.Bold })
        {
            using var font = new Font(family, 35, style, GraphicsUnit.Pixel);
            for (int digit = 0; digit <= 10; digit++)
            {
                graphics.Clear(Color.Black);
                graphics.DrawString(digit == 10 ? "/" : digit.ToString(), font, Brushes.White, 3, 2);
                var image = new PixelImage(bitmap);
                var box = FindGlyphs(image, new Rectangle(0, 0, image.Width, image.Height), Ink).Single();
                templates.Add(new Template(digit, box.Width / (double)box.Height, Raster(image, box, Ink)));
            }
        }
        return templates.ToArray();
    }

    private sealed record Template(int Digit, double Aspect, bool[] Pattern);
}
