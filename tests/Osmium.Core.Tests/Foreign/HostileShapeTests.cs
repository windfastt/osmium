using System.Buffers.Binary;
using Osmium.Core.Archives;
using Osmium.Core.Pipeline;

namespace Osmium.Core.Tests.Foreign;

/// <summary>Crafted files in the other formats: opening them ends at once, in a result or a refusal, and memory is
/// charged before a decoder is built.</summary>
public class HostileShapeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs <paramref name="action"/> and fails when it does not finish within 10 seconds.</summary>
    private static T Within<T>(Func<T> action)
    {
        var task = Task.Run(action, Ct);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10), Ct), "the operation did not finish");
        return task.Result;
    }

    private static Exception? Within(Action action) => Within<Exception?>(() =>
    {
        try { action(); return null; }
        catch (Exception e) { return e; }
    });

    [Fact]
    public void AZstdSkippableFrameWhoseSizeWrapsIsRefused()
    {
        using var t = new TempDir();
        var skippable = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(skippable, 0x184D2A50);
        BinaryPrimitives.WriteUInt32LittleEndian(skippable.AsSpan(4), 0xFFFFFFF8);
        string path = ForeignData.Write(t, "x.zst", [.. ForeignData.Zstd(ForeignData.Text(1000)), .. skippable]);
        var e = Within(() => ArchiveSources.Open(path, null, Ct).Dispose());
        Assert.IsType<CorruptDataException>(e);
    }
}
