using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;

namespace Osmium.Tray.Platform;

/// <summary>
/// A small PNG writer for the self-test's captures of the tray (its progress frames and menu): 8-bit RGBA, one zlib
/// stream, no filtering. The tray process has no imaging library; this is all it needs.
/// </summary>
public static class Png
{
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Encodes premultiplied 0xAARRGGBB pixels, row by row from the top.</summary>
    public static byte[] Encode(int width, int height, ReadOnlySpan<uint> pixels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((long)width * height, 1L << 26);
        if (pixels.Length != width * height) throw new ArgumentException("The pixels do not match the size.", nameof(pixels));
        var raw = new byte[height * (1 + width * 4)];
        int o = 0;
        for (int y = 0; y < height; y++)
        {
            raw[o++] = 0; // filter: none
            for (int x = 0; x < width; x++)
            {
                uint p = pixels[y * width + x];
                int a = (int)(p >> 24);
                raw[o++] = Straight((p >> 16) & 0xFF, a);
                raw[o++] = Straight((p >> 8) & 0xFF, a);
                raw[o++] = Straight(p & 0xFF, a);
                raw[o++] = (byte)a;
            }
        }
        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw);

        using var png = new MemoryStream();
        png.Write(Signature);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;  // bit depth
        header[9] = 6;  // RGBA
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", compressed.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static byte Straight(uint c, int a) => a == 0 ? (byte)0 : (byte)Math.Min(255, (c * 255 + a / 2) / (uint)a);

    private static void Chunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(four, data.Length);
        s.Write(four);
        Span<byte> name = stackalloc byte[4];
        for (int i = 0; i < 4; i++) name[i] = (byte)type[i];
        s.Write(name);
        s.Write(data);
        var crc = new Crc32();
        crc.Append(name);
        crc.Append(data);
        BinaryPrimitives.WriteUInt32BigEndian(four, crc.GetCurrentHashAsUInt32());
        s.Write(four);
    }
}
