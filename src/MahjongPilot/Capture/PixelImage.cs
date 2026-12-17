using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MahjongPilot.Capture;

internal readonly record struct Rgb(byte Red, byte Green, byte Blue)
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Difference(Rgb other) => Math.Max(Math.Abs(Red - other.Red),
        Math.Max(Math.Abs(Green - other.Green), Math.Abs(Blue - other.Blue)));

    public int Lightness
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Red * 299 + Green * 587 + Blue * 114) / 1000;
    }
}

internal sealed class PixelImage
{
    private readonly byte[] pixels;
    private readonly int stride;

    public PixelImage(Bitmap source)
    {
        Width = source.Width;
        Height = source.Height;
        var bounds = new Rectangle(0, 0, Width, Height);
        Bitmap? converted = null;
        Bitmap target = source;
        if (source.PixelFormat != PixelFormat.Format24bppRgb)
        {
            converted = new Bitmap(Width, Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(converted))
            {
                graphics.PageUnit = GraphicsUnit.Pixel;
                graphics.Clear(Color.White);
                graphics.DrawImage(source, bounds, 0, 0, Width, Height, GraphicsUnit.Pixel);
            }
            target = converted;
        }

        try
        {
            BitmapData data = target.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                stride = Math.Abs(data.Stride);
                int totalBytes = checked(stride * Height);
                pixels = new byte[totalBytes];
                if (data.Stride == stride && data.Stride > 0)
                {
                    Marshal.Copy(data.Scan0, pixels, 0, totalBytes);
                }
                else
                {
                    for (int row = 0; row < Height; row++)
                        Marshal.Copy(data.Scan0 + row * data.Stride, pixels, row * stride, stride);
                }
            }
            finally
            {
                target.UnlockBits(data);
            }
        }
        finally
        {
            converted?.Dispose();
        }
    }

    public int Width { get; }
    public int Height { get; }
    internal byte[] RawPixels => pixels;
    internal int Stride => stride;

    public Rgb this[int x, int y]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            int cx = Math.Clamp(x, 0, Width - 1);
            int cy = Math.Clamp(y, 0, Height - 1);
            int index = cy * stride + cx * 3;
            return new Rgb(pixels[index + 2], pixels[index + 1], pixels[index]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Rgb GetUnchecked(int x, int y)
    {
        int index = y * stride + x * 3;
        return new Rgb(pixels[index + 2], pixels[index + 1], pixels[index]);
    }
}

