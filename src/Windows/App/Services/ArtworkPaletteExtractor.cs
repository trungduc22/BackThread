using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace BackThread.App.Services;

/// <summary>
/// Bounded 512-bin color histogram matching src/Shared/UI/bt_palette.h.
/// Extracts a distinct primary + secondary color pair from album artwork for the
/// Spotify TV-style 2-color ambient gradient and 1-second dimmed desk mood.
/// </summary>
public static class ArtworkPaletteExtractor
{
    public static readonly Color DefaultPrimary = Color.FromArgb(255, 31, 97, 117);
    public static readonly Color DefaultSecondary = Color.FromArgb(255, 56, 44, 108);

    public static async Task<(Color Primary, Color Secondary, Color Accent)> ExtractFromBytesAsync(byte[] imageBytes)
    {
        if (imageBytes is null || imageBytes.Length == 0 || imageBytes.Length > 2 * 1024 * 1024)
            return BuildResult(DefaultPrimary, DefaultSecondary);

        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(imageBytes.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var pixelProvider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Rgba8,
                BitmapAlphaMode.Straight,
                new BitmapTransform { ScaledWidth = 32, ScaledHeight = 32 },
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.DoNotColorManage);

            byte[] pixels = pixelProvider.DetachPixelData();
            return ExtractFromRgba32(pixels, 32 * 32);
        }
        catch
        {
            return BuildResult(DefaultPrimary, DefaultSecondary);
        }
    }

    public static (Color Primary, Color Secondary, Color Accent) ExtractFromRgba32(byte[] pixels, int count)
    {
        if (pixels is null || count <= 0 || count > 4096 || pixels.Length < count * 4)
            return BuildResult(DefaultPrimary, DefaultSecondary);

        Span<uint> n = stackalloc uint[512];
        Span<uint> r = stackalloc uint[512];
        Span<uint> g = stackalloc uint[512];
        Span<uint> b = stackalloc uint[512];

        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            if (pixels[o + 3] < 192) continue;
            int k = ((pixels[o] >> 5) << 6) | ((pixels[o + 1] >> 5) << 3) | (pixels[o + 2] >> 5);
            n[k]++;
            r[k] += pixels[o];
            g[k] += pixels[o + 1];
            b[k] += pixels[o + 2];
        }

        int first = -1;
        double best = -1.0;
        for (int k = 0; k < 512; k++)
        {
            if (n[k] == 0) continue;
            double rr = r[k] / (double)n[k] / 255.0;
            double gg = g[k] / (double)n[k] / 255.0;
            double bb = b[k] / (double)n[k] / 255.0;
            double hi = Math.Max(rr, Math.Max(gg, bb));
            double lo = Math.Min(rr, Math.Min(gg, bb));
            double score = n[k] * (0.18 + (hi - lo));
            if (hi < 0.08 || lo > 0.94) score *= 0.05;
            if (score > best) { best = score; first = k; }
        }

        if (first < 0)
            return BuildResult(DefaultPrimary, DefaultSecondary);

        double pR = r[first] / (double)n[first] / 255.0;
        double pG = g[first] / (double)n[first] / 255.0;
        double pB = b[first] / (double)n[first] / 255.0;

        int second = -1;
        best = -1.0;
        for (int k = 0; k < 512; k++)
        {
            if (n[k] == 0) continue;
            double rr = r[k] / (double)n[k] / 255.0;
            double gg = g[k] / (double)n[k] / 255.0;
            double bb = b[k] / (double)n[k] / 255.0;
            double dr = rr - pR, dg = gg - pG, db = bb - pB;
            double dist = dr * dr + dg * dg + db * db;
            if (dist < 0.08) continue;
            double hi = Math.Max(rr, Math.Max(gg, bb));
            double lo = Math.Min(rr, Math.Min(gg, bb));
            double score = n[k] * dist * (0.18 + (hi - lo));
            if (hi < 0.08 || lo > 0.94) score *= 0.05;
            if (score > best) { best = score; second = k; }
        }

        double sR, sG, sB;
        if (second >= 0)
        {
            sR = r[second] / (double)n[second] / 255.0;
            sG = g[second] / (double)n[second] / 255.0;
            sB = b[second] / (double)n[second] / 255.0;
        }
        else
        {
            sR = Math.Clamp(pR * 0.65 + 0.06, 0, 1);
            sG = Math.Clamp(pG * 0.55 + 0.04, 0, 1);
            sB = Math.Clamp(pB * 0.80 + 0.10, 0, 1);
        }

        return BuildResult(ToColor(pR, pG, pB), ToColor(sR, sG, sB));
    }

    public static (Color Start, Color End) AmbientBlend(Color primary, Color secondary, bool dimmed)
    {
        double gain = dimmed ? 0.21 : 0.48;
        double floor = dimmed ? 0.022 : 0.045;
        var c1 = ToColor(
            Math.Min(1.0, floor + (primary.R / 255.0) * gain),
            Math.Min(1.0, floor + (primary.G / 255.0) * gain),
            Math.Min(1.0, floor + (primary.B / 255.0) * gain));
        var c2 = ToColor(
            Math.Min(1.0, floor * 0.85 + (secondary.R / 255.0) * (gain * 0.90)),
            Math.Min(1.0, floor * 0.85 + (secondary.G / 255.0) * (gain * 0.90)),
            Math.Min(1.0, floor * 0.85 + (secondary.B / 255.0) * (gain * 0.90)));
        return (c1, c2);
    }

    private static (Color Primary, Color Secondary, Color Accent) BuildResult(Color primary, Color secondary)
    {
        var accent = ToColor(
            Math.Clamp(0.55 + ((primary.R + secondary.R) / 510.0) * 0.45, 0, 1),
            Math.Clamp(0.55 + ((primary.G + secondary.G) / 510.0) * 0.45, 0, 1),
            Math.Clamp(0.55 + ((primary.B + secondary.B) / 510.0) * 0.45, 0, 1));
        return (primary, secondary, accent);
    }

    private static Color ToColor(double r, double g, double b) =>
        Color.FromArgb(255, (byte)Math.Round(Math.Clamp(r, 0, 1) * 255), (byte)Math.Round(Math.Clamp(g, 0, 1) * 255), (byte)Math.Round(Math.Clamp(b, 0, 1) * 255));
}
