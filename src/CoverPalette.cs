using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lumi;

/// <summary>Three vivid colours taken from a cover, tuned to glow on the dark aurora background.</summary>
internal static class CoverPalette
{
    public static readonly Color[] Default = [Color.FromRgb(0x8B, 0x5C, 0xF6), Color.FromRgb(0xEC, 0x48, 0x99), Color.FromRgb(0xFF, 0x9F, 0x0A)];

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly Dictionary<string, Color[]> Cache = new();

    public static async Task<Color[]> ForVideoAsync(string videoId)
    {
        lock (Cache)
            if (Cache.TryGetValue(videoId, out var cached)) return cached;
        try
        {
            var bytes = await Http.GetByteArrayAsync(YouTube.ThumbnailUrl(videoId));
            var colors = await Task.Run(() => Extract(bytes));
            lock (Cache) Cache[videoId] = colors;
            return colors;
        }
        catch
        {
            return Default;
        }
    }

    private static Color[] Extract(byte[] imageBytes)
    {
        using var stream = new MemoryStream(imageBytes);
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var bitmap = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bitmap.CopyPixels(pixels, stride, 0);

        // Hue histogram weighted by how vivid each pixel is; greys and near-black are ignored.
        const int Buckets = 24;
        var weight = new double[Buckets];
        var sumR = new double[Buckets];
        var sumG = new double[Buckets];
        var sumB = new double[Buckets];
        for (var y = 0; y < height; y += 3)
        {
            for (var x = 0; x < width; x += 3)
            {
                var i = y * stride + x * 4;
                double b = pixels[i] / 255.0, g = pixels[i + 1] / 255.0, r = pixels[i + 2] / 255.0;
                var max = Math.Max(r, Math.Max(g, b));
                var min = Math.Min(r, Math.Min(g, b));
                var saturation = max <= 0 ? 0 : (max - min) / max;
                if (max < 0.18 || saturation < 0.22) continue;
                var hue = Hue(r, g, b, max, min);
                var bucket = (int)(hue / 360.0 * Buckets) % Buckets;
                var w = saturation * saturation * max;
                weight[bucket] += w;
                sumR[bucket] += r * w;
                sumG[bucket] += g * w;
                sumB[bucket] += b * w;
            }
        }

        var picked = new List<int>();
        foreach (var bucket in Enumerable.Range(0, Buckets).OrderByDescending(b => weight[b]))
        {
            if (weight[bucket] <= 0 || picked.Count == 3) break;
            if (picked.All(p => CircularDistance(p, bucket, Buckets) >= 3)) picked.Add(bucket);
        }
        if (picked.Count == 0) return Default;

        var colors = picked.Select(b => Vivid(sumR[b] / weight[b], sumG[b] / weight[b], sumB[b] / weight[b])).ToList();
        // Not enough distinct hues: derive neighbours so the aurora still has three tones.
        while (colors.Count < 3) colors.Add(RotateHue(colors[0], colors.Count == 1 ? 38 : -42));
        return colors.ToArray();
    }

    private static int CircularDistance(int a, int b, int n) => Math.Min(Math.Abs(a - b), n - Math.Abs(a - b));

    private static double Hue(double r, double g, double b, double max, double min)
    {
        var delta = max - min;
        if (delta <= 0) return 0;
        double hue = max == r ? (g - b) / delta % 6 : max == g ? (b - r) / delta + 2 : (r - g) / delta + 4;
        hue *= 60;
        return hue < 0 ? hue + 360 : hue;
    }

    /// <summary>Same hue, but saturated and bright enough to glow.</summary>
    private static Color Vivid(double r, double g, double b)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var hue = Hue(r, g, b, max, min);
        return FromHsl(hue, 0.82, 0.6);
    }

    private static Color RotateHue(Color color, double degrees)
    {
        double r = color.R / 255.0, g = color.G / 255.0, b = color.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        return FromHsl((Hue(r, g, b, max, min) + degrees + 360) % 360, 0.8, 0.6);
    }

    private static Color FromHsl(double h, double s, double l)
    {
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        var m = l - c / 2;
        (double r, double g, double b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }
}
