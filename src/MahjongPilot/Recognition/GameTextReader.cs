using System.Drawing;
using MahjongPilot.Capture;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;

namespace MahjongPilot.Recognition;

internal sealed record TextWord(string Text, Rectangle Bounds);

internal sealed class GameTextReader
{
    private readonly OcrEngine engine = OcrEngine.TryCreateFromUserProfileLanguages() ?? OcrEngine.TryCreateFromLanguage(new Language("en-US"))
        ?? throw new InvalidOperationException("The Windows English OCR language is unavailable.");

    public string Read(PixelImage image, Rectangle region, CancellationToken cancellationToken)
        => Recognize(image, region, cancellationToken).Result.Text;

    public TextWord[][] ReadWords(PixelImage image, Rectangle region, CancellationToken cancellationToken)
    {
        var (result, scale) = Recognize(image, region, cancellationToken);
        return result.Lines.Select(line => line.Words.Select(word =>
        {
            var bounds = word.BoundingRect;
            return new TextWord(word.Text, Rectangle.Ceiling(new RectangleF(
                region.X + (float)bounds.X * scale, region.Y + (float)bounds.Y * scale,
                (float)bounds.Width * scale, (float)bounds.Height * scale)));
        }).ToArray()).ToArray();
    }

    public string ReadScaledText(PixelImage image, Rectangle region, CancellationToken token, int scale = 2)
    {
        token.ThrowIfCancellationRequested();
        Rectangle clipped = Rectangle.Intersect(region, new Rectangle(0, 0, image.Width, image.Height));
        if (clipped.Width <= 0 || clipped.Height <= 0) return "";
        int factor = Math.Max(1, scale);
        int width = clipped.Width * factor;
        int height = clipped.Height * factor;
        var grayscale = new byte[checked(width * height)];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            double sy = Math.Clamp((y + 0.5) / factor - 0.5, 0, clipped.Height - 1);
            int y0 = (int)sy, y1 = Math.Min(y0 + 1, clipped.Height - 1);
            double fy = sy - y0;
            for (int x = 0; x < width; x++)
            {
                double sx = Math.Clamp((x + 0.5) / factor - 0.5, 0, clipped.Width - 1);
                int x0 = (int)sx, x1 = Math.Min(x0 + 1, clipped.Width - 1);
                double fx = sx - x0;
                double top = image[clipped.Left + x0, clipped.Top + y0].Lightness * (1 - fx)
                    + image[clipped.Left + x1, clipped.Top + y0].Lightness * fx;
                double bottom = image[clipped.Left + x0, clipped.Top + y1].Lightness * (1 - fx)
                    + image[clipped.Left + x1, clipped.Top + y1].Lightness * fx;
                grayscale[y * width + x] = (byte)Math.Clamp((int)Math.Round(top * (1 - fy) + bottom * fy), 0, 255);
            }
        }
        return RecognizeGrayscale(grayscale, width, height, token).Text.Replace(" ", "");
    }

    public string ReadBrightText(PixelImage image, Rectangle region, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Rectangle ink = InkBounds(image, region, neutralInk: false);
        if (ink.IsEmpty) return "";
        const int scale = 3, padding = 12;
        int segment = ink.Width * scale + 4;
        int height = ink.Height * scale + 2 * padding;
        string ReadCopies(int copies)
        {
            int width = segment * copies + 2 * padding;
            var pixels = new byte[width * height];
            Array.Fill(pixels, (byte)255);
            for (int copy = 0; copy < copies; copy++)
            for (int y = 0; y < ink.Height * scale; y++)
            for (int x = 0; x < ink.Width * scale; x++)
            {
                var rgb = image[ink.X + x / scale, ink.Y + y / scale];
                int shade = NumericShade(rgb, neutralInk: false);
                pixels[(y + padding) * width + x + padding + copy * segment] =
                    (byte)(255 - Math.Clamp((shade - 176) * 5, 0, 255));
            }
            return RecognizeGrayscale(pixels, width, height, token).Text.Replace(" ", "");
        }

        string single = ReadCopies(1);
        if (single.Length > 0) return single;
        string repeated = ReadCopies(3);
        if (repeated.Length >= 3 && repeated.Length % 3 == 0)
        {
            int length = repeated.Length / 3;
            string first = repeated[..length];
            if (repeated.AsSpan(length, length).SequenceEqual(first)
                && repeated.AsSpan(2 * length).SequenceEqual(first))
                return first;
        }
        return single;
    }

    public string ReadNumeric(PixelImage image, Rectangle region, CancellationToken token, bool neutralInk = false)
    {
        token.ThrowIfCancellationRequested();
        Rectangle ink = InkBounds(image, region, neutralInk);
        if (ink.IsEmpty) return "";
        const int scale = 3, padding = 12;
        int segment = ink.Width * scale + 4;
        int height = ink.Height * scale + 2 * padding;
        string ReadCopies(int copies)
        {
            int width = segment * copies + 2 * padding;
            var pixels = new byte[width * height];
            Array.Fill(pixels, (byte)255);
            for (int copy = 0; copy < copies; copy++)
            for (int y = 0; y < ink.Height * scale; y++)
            for (int x = 0; x < ink.Width * scale; x++)
            {
                var rgb = image[ink.X + x / scale, ink.Y + y / scale];
                int shade = NumericShade(rgb, neutralInk);
                pixels[(y + padding) * width + x + padding + copy * segment] =
                    (byte)(255 - Math.Clamp((shade - 176) * 5, 0, 255));
            }

            return RecognizeGrayscale(pixels, width, height, token).Text.Replace(" ", "").Replace('O', '0');
        }

        string single = ReadCopies(1);
        if (single.Length > 1 && single.Any(char.IsAsciiDigit)) return single;
        string result = ReadCopies(3);
        if (result.Length >= 3 && result.Length % 3 == 0)
        {
            int length = result.Length / 3;
            string first = result[..length];
            if (result.AsSpan(length, length).SequenceEqual(first) && result.AsSpan(2 * length).SequenceEqual(first))
                return first;
        }
        return single;
    }

    private static Rectangle InkBounds(PixelImage image, Rectangle region, bool neutralInk)
    {
        int left = region.Right, top = region.Bottom, right = region.Left, bottom = region.Top;
        for (int y = region.Top; y < region.Bottom; y++)
        for (int x = region.Left; x < region.Right; x++)
        {
            if (NumericShade(image[x, y], neutralInk) < 190) continue;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x + 1);
            bottom = Math.Max(bottom, y + 1);
        }
        return right > left && bottom > top ? Rectangle.FromLTRB(left, top, right, bottom) : Rectangle.Empty;
    }

    private static int NumericShade(Rgb color, bool neutralInk)
    {
        int minimum = Math.Min(color.Red, Math.Min(color.Green, color.Blue));
        return neutralInk && Math.Max(color.Red, Math.Max(color.Green, color.Blue)) - minimum > 23 ? 0 : minimum;
    }

    private (OcrResult Result, int Scale) Recognize(PixelImage image, Rectangle region, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int divisor = Math.Max(1, (int)Math.Ceiling(Math.Max(region.Width, region.Height) / (double)OcrEngine.MaxImageDimension));
        int width = Math.Max(1, region.Width / divisor);
        int height = Math.Max(1, region.Height / divisor);
        var grayscale = new byte[checked(width * height)];
        for (int y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
                grayscale[y * width + x] = (byte)image[region.Left + x * divisor, region.Top + y * divisor].Lightness;
        }

        return (RecognizeGrayscale(grayscale, width, height, cancellationToken), divisor);
    }

    private OcrResult RecognizeGrayscale(byte[] grayscale, int width, int height, CancellationToken cancellationToken)
    {
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(CryptographicBuffer.CreateFromByteArray(grayscale),
            BitmapPixelFormat.Gray8, width, height);
        return engine.RecognizeAsync(bitmap).AsTask(cancellationToken).GetAwaiter().GetResult();
    }
}

