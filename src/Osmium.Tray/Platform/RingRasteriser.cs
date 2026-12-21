using Osmium.Desktop.Theming;

namespace Osmium.Tray.Platform;

/// <summary>
/// Draws the notification-area icon's job-progress frames without GDI+: an anti-aliased ring (a track, and the done part
/// clockwise from the top) around a small dense square, into 32-bit premultiplied BGRA pixels at the icon size for the
/// taskbar's DPI. The done part is Live while a job runs, Warning while it is paused and Danger when it failed; the
/// track and the square follow the taskbar's light or dark colour.
/// </summary>
public static class RingRasteriser
{
    /// <summary>Steps of the ring (a frame per step; <c>TrayText.Bucket</c> maps a fraction to one).</summary>
    public const int Steps = 25;

    /// <summary>The frame's pixels, row by row from the top, each 0xAARRGGBB premultiplied.</summary>
    public static uint[] Draw(int size, int bucket, bool paused, bool failed, bool lightTaskbar)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 8);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 256);
        bucket = Math.Clamp(bucket, 0, Steps);
        var pixels = new uint[size * size];
        uint track = lightTaskbar ? Argb(70, 0, 0, 0) : Argb(90, 255, 255, 255);
        uint fill = Token(failed ? ColorToken.Danger : paused ? ColorToken.Warning : ColorToken.Live, dark: !lightTaskbar);
        uint core = lightTaskbar ? Argb(255, 58, 42, 150) : Argb(255, 220, 228, 255);
        double pen = Math.Max(2.0, size / 7.0);
        double c = size / 2.0;
        double outer = c - 0.5, inner = outer - pen;
        double sweep = 2 * Math.PI * bucket / Steps;
        double half = size * 0.22 / 2;
        const int sub = 4;
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                int ringFill = 0, ringTrack = 0, square = 0;
                for (int sy = 0; sy < sub; sy++)
                    for (int sx = 0; sx < sub; sx++)
                    {
                        double px = x + (sx + 0.5) / sub - c, py = y + (sy + 0.5) / sub - c;
                        if (Math.Abs(px) <= half && Math.Abs(py) <= half) { square++; continue; }
                        double r = Math.Sqrt(px * px + py * py);
                        if (r < inner || r > outer) continue;
                        // Angle clockwise from the top, 0 to 2π.
                        double a = Math.Atan2(px, -py);
                        if (a < 0) a += 2 * Math.PI;
                        if (a < sweep) ringFill++; else ringTrack++;
                    }
                uint p = 0;
                p = Over(p, track, ringTrack, sub * sub);
                p = Over(p, fill, ringFill, sub * sub);
                p = Over(p, core, square, sub * sub);
                pixels[y * size + x] = p;
            }
        return pixels;
    }

    /// <summary>The ring's colour for a state: running Live, paused Warning, failed Danger, from the product's tokens for
    /// the taskbar's light or dark colours.</summary>
    public static uint Token(ColorToken token, bool dark)
    {
        uint rgb = (uint)ColorTokens.Get(token, dark);
        return Argb(255, (int)(rgb >> 16) & 0xFF, (int)(rgb >> 8) & 0xFF, (int)rgb & 0xFF);
    }

    /// <summary>A straight colour as premultiplied 0xAARRGGBB.</summary>
    public static uint Argb(int a, int r, int g, int b) =>
        (uint)a << 24 | (uint)(r * a / 255) << 16 | (uint)(g * a / 255) << 8 | (uint)(b * a / 255);

    /// <summary><paramref name="color"/> at coverage n/total over <paramref name="under"/> (premultiplied).</summary>
    private static uint Over(uint under, uint color, int n, int total)
    {
        if (n == 0) return under;
        uint Channel(int shift)
        {
            double top = ((color >> shift) & 0xFF) * n / (double)total;
            double alphaTop = ((color >> 24) & 0xFF) * n / (double)total / 255.0;
            double bottom = (under >> shift) & 0xFF;
            return (uint)Math.Round(top + bottom * (1 - alphaTop));
        }
        return Channel(24) << 24 | Channel(16) << 16 | Channel(8) << 8 | Channel(0);
    }
}
