using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using Osmium.Desktop.Link;
using Osmium.Desktop.Shell;
using Osmium.Tray.Platform;

namespace Osmium.Tray.Tests;

/// <summary>What replaces GDI+ and WinForms in the tray: the ring's frames, the PNG writer, the log file.</summary>
[Collection(TrayCollection.Name)]
public class PlatformTests
{
    private static uint At(uint[] pixels, int size, int x, int y) => pixels[y * size + x];

    [Theory]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(24)]
    [InlineData(32)]
    public void TheRingFillsClockwiseFromTheTop(int size)
    {
        uint fill = RingRasteriser.Token(Desktop.Theming.ColorToken.Live, dark: true);
        var empty = RingRasteriser.Draw(size, 0, false, false, lightTaskbar: false);
        var quarter = RingRasteriser.Draw(size, 7, false, false, lightTaskbar: false);
        var full = RingRasteriser.Draw(size, RingRasteriser.Steps, false, false, lightTaskbar: false);
        int c = size / 2, top = 1, right = size - 2;
        Assert.NotEqual(fill, At(empty, size, c, top));
        Assert.Equal(fill, At(quarter, size, c + 1, top));      // just right of the top: done
        Assert.Equal(fill, At(quarter, size, right, c - 1));    // the quarter
        Assert.NotEqual(fill, At(quarter, size, c, size - 2));  // the bottom: not yet
        Assert.Equal(fill, At(full, size, c - 1, size - 2));
        Assert.Equal(0u, At(full, size, 0, 0));                 // the corners stay clear
        Assert.Equal(255u, At(full, size, c, c) >> 24);         // the dense square
        // Anti-aliased: some edge pixels are partly covered.
        Assert.Contains(full, p => p >> 24 is > 0 and < 255);
    }

    [Fact]
    public void PausedAndFailedFramesHaveTheirOwnColours()
    {
        var paused = RingRasteriser.Draw(16, 25, paused: true, failed: false, lightTaskbar: true);
        var failed = RingRasteriser.Draw(16, 25, paused: false, failed: true, lightTaskbar: true);
        Assert.Equal(RingRasteriser.Token(Desktop.Theming.ColorToken.Warning, dark: false), At(paused, 16, 8, 1));
        Assert.Equal(RingRasteriser.Token(Desktop.Theming.ColorToken.Danger, dark: false), At(failed, 16, 8, 1));
    }

    [Fact]
    public void ThePngWriterWritesWhatAViewerReads()
    {
        var pixels = RingRasteriser.Draw(20, 12, false, false, false);
        var png = Png.Encode(20, 20, pixels);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        int at = 8;
        var chunks = new List<(string Type, byte[] Data)>();
        while (at < png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            string type = System.Text.Encoding.ASCII.GetString(png, at + 4, 4);
            var data = png.AsSpan(at + 8, length).ToArray();
            uint crc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + length));
            Assert.Equal(Crc32.HashToUInt32(png.AsSpan(at + 4, 4 + length)), crc);
            chunks.Add((type, data));
            at += 12 + length;
        }
        Assert.Equal(["IHDR", "IDAT", "IEND"], chunks.Select(c => c.Type));
        Assert.Equal(20, BinaryPrimitives.ReadInt32BigEndian(chunks[0].Data));
        using var z = new ZLibStream(new MemoryStream(chunks[1].Data), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var bytes = raw.ToArray();
        Assert.Equal(20 * (1 + 20 * 4), bytes.Length);
        // The dense square's middle pixel: opaque, straight colour equals the premultiplied one.
        int row = 10 * (1 + 80), px = row + 1 + 10 * 4;
        uint p = pixels[10 * 20 + 10];
        Assert.Equal([(byte)(p >> 16), (byte)(p >> 8), (byte)p, (byte)255], bytes[px..(px + 4)]);
        Assert.Throws<ArgumentException>(() => Png.Encode(2, 2, new uint[3]));
    }

    [Fact]
    public void KeepAwakeIsAskedOnlyWhileBusyAndClearedOtherwise()
    {
        Assert.Equal(Native.EsContinuous | Native.EsSystemRequired, WindowsPlatform.ExecutionState(busy: true, keepAwake: true));
        Assert.Equal(Native.EsContinuous, WindowsPlatform.ExecutionState(busy: true, keepAwake: false)); // turned off mid-job
        Assert.Equal(Native.EsContinuous, WindowsPlatform.ExecutionState(busy: false, keepAwake: false)); // the queue emptied
        Assert.Equal(Native.EsContinuous, WindowsPlatform.ExecutionState(busy: false, keepAwake: true));
    }

    [Fact]
    public void TheFatalLineAndWhatWasQueuedBeforeItAreWrittenAtOnce()
    {
        Work.Isolate();
        var sink = AppLog.Sink;
        try
        {
            string file = LogFile.PathOf(DateTime.Now);
            if (File.Exists(file)) File.Delete(file);
            LogFile.Install();
            string queued = "queued " + Guid.NewGuid().ToString("N");
            AppLog.Info(queued);
            Program.RecordFatal(new InvalidOperationException("the last words"));
            string text = File.ReadAllText(file);
            Assert.Contains(queued, text, StringComparison.Ordinal);
            Assert.Contains("fatal: System.InvalidOperationException: the last words", text, StringComparison.Ordinal);
        }
        finally { AppLog.Sink = sink; }
    }

    [Fact]
    public void TheLogFileGetsOneLinePerEntryInTheDaysFile()
    {
        Work.Isolate();
        var day = new DateTime(2026, 12, 3, 9, 15, 0, DateTimeKind.Local);
        string file = LogFile.PathOf(day);
        if (File.Exists(file)) File.Delete(file);
        LogFile.WriteNow(new LogEntry(day, "info", "first"));
        LogFile.WriteNow(new LogEntry(day.AddSeconds(1), "warn", "second"));
        Assert.Equal(["09:15:00.000 [info] first", "09:15:01.000 [warn] second"], File.ReadAllLines(file));
    }

    [Fact]
    public void TheLogFileNameUsesTheGregorianCalendarUnderEveryRegionalSetting()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            foreach (var name in new[] { "ar-SA", "sv-SE", "tr-TR" })
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(name);
                Assert.Equal("osmium-20261203.log", Path.GetFileName(LogFile.PathOf(new DateTime(2026, 12, 3, 9, 15, 0, DateTimeKind.Local))));
            }
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
    }
}

/// <summary>Both executables take today's arguments.</summary>
[Collection(TrayCollection.Name)]
public class ProgramArgsTests
{
    [Fact]
    public void ASecondTrayProcessForwardsEachCommandAsToday()
    {
        Assert.Equal("quit", Program.ForwardMessage(AppCommand.Parse(["--quit"])).Type);
        Assert.Equal("ping", Program.ForwardMessage(AppCommand.Parse(["--tray"])).Type);
        Assert.Equal("show", Program.ForwardMessage(AppCommand.Parse([])).Type);
        string a = Path.GetFullPath(Path.Combine("x", "a.txt"));
        var invoke = Program.ForwardMessage(AppCommand.Parse(["--shell", "compress-quick", "--profile", "fast", a]));
        Assert.Equal(("invoke", "compress-quick", "fast"), (invoke.Type, invoke.Verb, invoke.Profile));
        Assert.Equal([a], invoke.Args);
        var open = Program.ForwardMessage(AppCommand.Parse([Path.Combine("x", "b.osa")]));
        Assert.Equal(("invoke", "open"), (open.Type, open.Verb));
        var compress = Program.ForwardMessage(AppCommand.Parse([Path.Combine("x", "b.txt")]));
        Assert.Equal("compress-dialog", compress.Verb);
    }

    [Fact]
    public void ASingleInstanceLockLeftByACrashedOsmiumIsTakenOver()
    {
        string name = "Osmium.Test." + Guid.NewGuid().ToString("N");
        var crashed = new Thread(() => new Mutex(true, name, out _)); // owns it and ends without releasing it
        crashed.Start();
        crashed.Join();
        using var mine = new Mutex(true, name, out bool created);
        Assert.False(created);
        Assert.True(Program.TakeAbandoned(mine));

        using var held = new Mutex(true, name + ".held", out _);
        bool otherTook = true;
        var other = new Thread(() => { using var m = new Mutex(false, name + ".held"); otherTook = Program.TakeAbandoned(m); });
        other.Start();
        other.Join();
        Assert.False(otherTook); // a running owner keeps it
    }
}
