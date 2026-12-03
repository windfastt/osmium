using System.Text;

namespace Osmium.Core.Tests.Foreign;

/// <summary>TAR headers written byte by byte, for shapes the usual writers never produce.</summary>
internal static class RawTar
{
    public static byte[] Header(string name, char type = '0', long size = 0, long mtime = 0, string link = "", string prefix = "",
        bool star = false, byte[]? sizeField = null, byte[]? starAtime = null, byte[]? mtimeField = null)
    {
        var h = new byte[512];
        Put(h, 0, name);
        Put(h, 100, "0000644\0");
        Put(h, 108, "0000000\0");
        Put(h, 116, "0000000\0");
        if (sizeField is not null) sizeField.CopyTo(h, 124);
        else Put(h, 124, Convert.ToString(size, 8).PadLeft(11, '0') + "\0");
        if (mtimeField is not null) mtimeField.CopyTo(h, 136);
        else Put(h, 136, Convert.ToString(mtime, 8).PadLeft(11, '0') + "\0");
        h[156] = (byte)type;
        Put(h, 157, link);
        Put(h, 257, "ustar\0");
        Put(h, 263, "00");
        Put(h, 345, prefix);
        if (star)
        {
            (starAtime ?? []).CopyTo(h, 476);
            Put(h, 508, "tar\0");
        }
        Put(h, 148, "        ");
        int sum = h.Sum(b => b);
        Put(h, 148, Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ");
        return h;
    }

    public static byte[] Entry(byte[] header, byte[] data) =>
        [.. header, .. data, .. new byte[(512 - data.Length % 512) % 512]];

    public static byte[] Pax(params (string Key, string Value)[] records)
    {
        var body = new List<byte>();
        foreach (var (k, v) in records)
        {
            string rest = $" {k}={v}\n";
            int len = rest.Length + 1;
            while (len.ToString(System.Globalization.CultureInfo.InvariantCulture).Length + rest.Length != len)
                len = len.ToString(System.Globalization.CultureInfo.InvariantCulture).Length + rest.Length;
            body.AddRange(Encoding.UTF8.GetBytes(len.ToString(System.Globalization.CultureInfo.InvariantCulture) + rest));
        }
        return Entry(Header("PaxHeader", 'x', body.Count), [.. body]);
    }

    public static readonly byte[] End = new byte[1024];

    private static void Put(byte[] h, int at, string s) => Encoding.UTF8.GetBytes(s).CopyTo(h, at);
}
