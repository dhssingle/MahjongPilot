using System.Drawing;
using MahjongPilot.Capture;

namespace MahjongPilot.Recognition;

internal sealed record LightningCounter(int Hue, int MovesLeft);

internal static class LightningReader
{
    public static LightningCounter[] ReadCounters(PixelImage image, int center, GameTextReader text,
        CancellationToken token)
    {
        int width = image.Width;
        int half = Math.Max(4, width / 68);
        var counters = new List<LightningCounter>();
        for (int slot = 0; slot < 6; slot++)
        {
            token.ThrowIfCancellationRequested();
            int x = width * (380 + 48 * slot) / 1000;
            int y = center + width / 320;
            Rgb sample = image[x, y - half * 7 / 10];
            int hue = CounterHue(sample);
            // A gold countdown well sits in the same hue band as the HUD frame. Keep it when the slot shows a digit.
            if (hue < 0) hue = CounterHue(sample, allowWarmMetal: true);
            if (hue < 0) continue;

            var region = Rectangle.FromLTRB(x - half, y - half * 7 / 10, x + half + 1, y + half * 8 / 10);
            int? count = ReadCount(image, region, text, token);
            if (count is > 0 and <= 150) counters.Add(new LightningCounter(hue, count.Value));
        }
        return counters.OrderBy(c => c.MovesLeft).ToArray();
    }

    public static LightningCounter? ReadTile(PixelImage image, Rectangle face, LightningCounter[] counters,
        GameTextReader text, CancellationToken token)
    {
        bool allowWarm = false;
        for (int i = 0; i < counters.Length; i++)
            if (counters[i].Hue is > 33 and < 78) { allowWarm = true; break; }
        int hue = FaceHue(image, face, allowWarm);
        if (hue < 0) return null;
        var region = Rectangle.FromLTRB(face.X + 1, face.Y + 1,
            face.X + face.Width * 3 / 5, face.Y + face.Height * 38 / 100);
        int? count = ReadCount(image, region, text, token);
        if (counters.FirstOrDefault(c => HueDistance(c.Hue, hue) <= 38 && c.MovesLeft == count) is { } exact)
            return exact;
        if (IsDarkLightningFace(image, face) && HasConsistentGlowHue(image, face, out int glowHue, allowWarm))
        {
            var close = counters.Where(c => HueDistance(c.Hue, glowHue) <= 22).ToArray();
            if (close.Length == 1 && counters.All(c => ReferenceEquals(c, close[0]) || HueDistance(c.Hue, glowHue) > 42))
                return close[0];
        }
        if (IsDarkLightningFace(image, face) && MatchOfficialLightningColor(image, face) is { } atlasProfile)
        {
            var byCount = count.HasValue
                ? counters.FirstOrDefault(c => c.MovesLeft == count.Value
                    && (atlasProfile.RepresentativeHue < 0 || HueDistance(c.Hue, atlasProfile.RepresentativeHue) <= 45))
                : null;
            if (byCount is not null) return byCount;
            if (atlasProfile.RepresentativeHue >= 0)
            {
                var close = counters.Where(c => HueDistance(c.Hue, atlasProfile.RepresentativeHue) <= 26).ToArray();
                if (close.Length == 1 && counters.All(c => ReferenceEquals(c, close[0]) || HueDistance(c.Hue, atlasProfile.RepresentativeHue) > 42))
                    return close[0];
            }
        }
        return null;
    }

    internal sealed record OfficialLightningProfile(string ColorName, int RepresentativeHue, float MeanR, float MeanG, float MeanB);

    private static readonly object LightningAtlasGate = new();
    private static OfficialLightningProfile[]? officialProfiles;
    private static bool officialProfilesLoaded;

    internal static OfficialLightningProfile[] LoadOfficialProfiles()
    {
        if (officialProfilesLoaded) return officialProfiles ?? [];
        lock (LightningAtlasGate)
        {
            if (officialProfilesLoaded) return officialProfiles ?? [];
            officialProfilesLoaded = true;
            string[] colorNames = ["black", "blue", "green", "red", "violet", "yellow"];
            var list = new List<OfficialLightningProfile>(6);
            foreach (string color in colorNames)
            {
                byte[]? dds = GameArchive.Read($"sprites/tiles/gamemode/lightning/{color}/atlas0.dds");
                byte[]? idx = GameArchive.Read($"sprites/tiles/gamemode/lightning/{color}/atlas.xatlasindex");
                if (dds is null || idx is null) continue;
                if (!TileReader.DecodeDxt5(dds, out int aw, out int ah, out byte[] rgba)) continue;
                var items = TileReader.ParseAtlas(System.Text.Encoding.UTF8.GetString(idx));
                if (!items.TryGetValue("tile_01", out var item))
                {
                    item = items.Values.FirstOrDefault(v => v.Width >= 24 && v.Height >= 30);
                    if (item.Width == 0) continue;
                }
                double sumR = 0, sumG = 0, sumB = 0;
                int count = 0;
                double sinH = 0, cosH = 0;
                int hueCount = 0;
                int x0 = item.X + item.Width / 5, x1 = item.X + item.Width * 4 / 5;
                int y0 = item.Y + item.Height * 2 / 5, y1 = item.Y + item.Height * 9 / 10;
                for (int y = y0; y < y1 && y < ah; y += 2)
                for (int x = x0; x < x1 && x < aw; x += 2)
                {
                    int o = (y * aw + x) * 4;
                    if (rgba[o + 3] < 200) continue;
                    byte r = rgba[o], g = rgba[o + 1], b = rgba[o + 2];
                    sumR += r; sumG += g; sumB += b; count++;
                    int spread = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
                    if (spread >= 24)
                    {
                        double rad = Color.FromArgb(r, g, b).GetHue() * Math.PI / 180.0;
                        sinH += Math.Sin(rad);
                        cosH += Math.Cos(rad);
                        hueCount++;
                    }
                }
                if (count == 0) continue;
                int repHue = hueCount >= 6
                    ? ((int)Math.Round(Math.Atan2(sinH, cosH) * 180.0 / Math.PI) + 360) % 360
                    : -1;
                list.Add(new OfficialLightningProfile(color, repHue,
                    (float)(sumR / count), (float)(sumG / count), (float)(sumB / count)));
            }
            officialProfiles = list.ToArray();
            return officialProfiles;
        }
    }

    private static OfficialLightningProfile? MatchOfficialLightningColor(PixelImage image, Rectangle face)
    {
        OfficialLightningProfile[] profiles = LoadOfficialProfiles();
        if (profiles.Length == 0 || face.Width < 16 || face.Height < 20) return null;
        double sumR = 0, sumG = 0, sumB = 0;
        int n = 0;
        int x0 = Math.Max(0, face.X + face.Width / 5);
        int x1 = Math.Min(image.Width, face.X + face.Width * 4 / 5);
        int y0 = Math.Max(0, face.Y + face.Height * 2 / 5);
        int y1 = Math.Min(image.Height, face.Y + face.Height * 9 / 10);
        for (int y = y0; y < y1; y += 2)
        for (int x = x0; x < x1; x += 2)
        {
            Rgb p = image.GetUnchecked(x, y);
            sumR += p.Red; sumG += p.Green; sumB += p.Blue; n++;
        }
        if (n < 8) return null;
        float mr = (float)(sumR / n), mg = (float)(sumG / n), mb = (float)(sumB / n);
        OfficialLightningProfile? best = null;
        double bestDist = double.PositiveInfinity, secondDist = double.PositiveInfinity;
        foreach (OfficialLightningProfile p in profiles)
        {
            double dr = mr - p.MeanR, dg = mg - p.MeanG, db = mb - p.MeanB;
            double d = Math.Sqrt(dr * dr + dg * dg + db * db);
            if (d < bestDist) { secondDist = bestDist; bestDist = d; best = p; }
            else if (d < secondDist) { secondDist = d; }
        }
        return best is not null && bestDist <= 68.0 && secondDist - bestDist >= 10.0 ? best : null;
    }

    internal static bool LooksLikeLightningFace(PixelImage image, Rectangle face)
        => IsDarkLightningFace(image, face);

    public static int FaceHue(PixelImage image, Rectangle face, bool allowWarmMetal = false)
    {
        var top = image[face.X + face.Width * 3 / 4, face.Y + face.Height / 5];
        int topSpread = Math.Max(top.Red, Math.Max(top.Green, top.Blue)) - Math.Min(top.Red, Math.Min(top.Green, top.Blue));
        if (top.Lightness > 180 || (top.Lightness > 136 && topSpread < 18)) return -1;
        var lower = image[face.X + face.Width * 2 / 3, face.Y + face.Height * 4 / 5];
        var middle = image[face.X + face.Width * 3 / 4, face.Y + face.Height * 3 / 5];
        var botLeft = image[face.X + face.Width / 4, face.Y + face.Height * 4 / 5];
        int hue = FaceGlowHue(lower, allowWarmMetal);
        if (hue >= 0) return hue;
        hue = FaceGlowHue(middle, allowWarmMetal);
        return hue >= 0 ? hue : FaceGlowHue(botLeft, allowWarmMetal);
    }

    private static bool IsDarkLightningFace(PixelImage image, Rectangle face)
    {
        static bool TooBrightNeutral(Rgb c)
        {
            int s = Math.Max(c.Red, Math.Max(c.Green, c.Blue)) - Math.Min(c.Red, Math.Min(c.Green, c.Blue));
            return c.Lightness > 178 || (c.Lightness > 105 && s < 18);
        }

        if (TooBrightNeutral(image[face.X + face.Width * 50 / 100, face.Y + face.Height * 18 / 100])
            || TooBrightNeutral(image[face.X + face.Width * 72 / 100, face.Y + face.Height * 18 / 100])
            || TooBrightNeutral(image[face.X + face.Width * 85 / 100, face.Y + face.Height * 22 / 100])
            || TooBrightNeutral(image[face.X + face.Width * 50 / 100, face.Y + face.Height * 32 / 100]))
            return false;
        foreach (var (u, v) in new[] { (85, 15), (15, 85), (85, 85) })
        {
            Rgb c = image[face.X + face.Width * u / 100, face.Y + face.Height * v / 100];
            int spread = Math.Max(c.Red, Math.Max(c.Green, c.Blue)) - Math.Min(c.Red, Math.Min(c.Green, c.Blue));
            if (c.Lightness >= 175 && spread <= 22) return false;
        }
        int brightCorner = 0;
        int x0 = face.X + face.Width * 4 / 100, x1 = face.X + face.Width * 48 / 100;
        int y0 = face.Y + face.Height * 4 / 100, y1 = face.Y + face.Height * 36 / 100;
        for (int y = y0; y <= y1; y += 2)
        for (int x = x0; x <= x1; x += 2)
        {
            Rgb px = image[x, y];
            bool digitInk = px.Lightness >= 165 || (px.Red >= 150 && px.Red - px.Green >= 90 && px.Green < 95);
            if (digitInk && ++brightCorner >= 6) return true;
        }
        return false;
    }

    private static bool HasConsistentGlowHue(PixelImage image, Rectangle face, out int hue, bool allowWarmMetal = false)
    {
        Rgb lower = image[face.X + face.Width * 2 / 3, face.Y + face.Height * 4 / 5];
        Rgb middle = image[face.X + face.Width * 3 / 4, face.Y + face.Height * 3 / 5];
        Rgb left = image[face.X + face.Width / 4, face.Y + face.Height * 4 / 5];
        int h1 = FaceGlowHue(lower, allowWarmMetal), h2 = FaceGlowHue(middle, allowWarmMetal), h3 = FaceGlowHue(left, allowWarmMetal);
        if (HasLight(lower, middle, h1, h2)) { hue = h1; return true; }
        if (HasLight(lower, left, h1, h3)) { hue = h1; return true; }
        if (HasLight(middle, left, h2, h3)) { hue = h2; return true; }
        hue = -1;
        return false;

        // Without a matching digit, dark blue seen between neighboring tiles is insufficient evidence.
        static bool HasLight(Rgb a, Rgb b, int first, int second)
            => first >= 0 && second >= 0 && HueDistance(first, second) <= 24
                && Math.Min(a.Lightness, b.Lightness) >= 100 && Math.Max(a.Lightness, b.Lightness) >= 126;
    }

    private static int FaceGlowHue(Rgb p, bool allowWarmMetal = false)
    {
        int spread = Math.Max(p.Red, Math.Max(p.Green, p.Blue)) - Math.Min(p.Red, Math.Min(p.Green, p.Blue));
        if (p.Lightness is < 34 or > 220 || spread < 23) return -1;
        int hue = (int)Color.FromArgb(p.Red, p.Green, p.Blue).GetHue();
        // Gold lightning shares this band with the HUD frame. Callers allow it only when a gold counter is already known.
        return !allowWarmMetal && hue is > 33 and < 78 ? -1 : hue;
    }

    public static int HueDistance(int a, int b)
    {
        int distance = Math.Abs(a - b);
        return Math.Min(distance, 360 - distance);
    }

    private static int CounterHue(Rgb p, bool allowWarmMetal = false)
    {
        int spread = Math.Max(p.Red, Math.Max(p.Green, p.Blue)) - Math.Min(p.Red, Math.Min(p.Green, p.Blue));
        if (p.Lightness is < 34 or > 181 || spread < 23) return -1;
        int hue = (int)Color.FromArgb(p.Red, p.Green, p.Blue).GetHue();
        // The yellow metal of the surrounding HUD is brighter than a gold countdown well. A well is kept
        // only when that slot also shows a digit; see ReadCounters.
        return !allowWarmMetal && hue is > 33 and < 78 ? -1 : hue;
    }

    private static int? ReadCount(PixelImage image, Rectangle box, GameTextReader text, CancellationToken token)
    {
        int? digits = CounterDigits.Read(image, box);
        if (digits is not null) return digits;
        string value = text.ReadNumeric(image, box, token);
        if (value.Length == 0) value = text.Read(image, box, token);
        value = value.Replace('O', '0').Replace('o', '0').Replace(" ", "");
        return int.TryParse(value, out int count) ? count : null;
    }
}
