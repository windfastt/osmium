using Osmium.Core.IO;
using Osmium.Core.Planning;

namespace Osmium.Core.Tests;

public sealed class AtomicFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "osm-atomic-" + Guid.NewGuid().ToString("N")[..8]);

    public AtomicFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public void SavesAtOnceNeverShareATemporaryFileAndLeaveAWholeFile()
    {
        string path = Path.Combine(_dir, "rules.json");
        Parallel.For(0, 32, i =>
        {
            var rs = new RuleSet { Rules = [new Rule { Id = "r" + i, Match = new RuleMatch { Globs = ["*.x" + i] } }] };
            for (int attempt = 0; ; attempt++)
            {
                // A writer may find the file held by another's move for a moment on Windows: the save is retried.
                try { rs.Save(path); break; }
                catch (UnauthorizedAccessException) when (attempt < 20) { Thread.Sleep(5); }
                catch (IOException) when (attempt < 20) { Thread.Sleep(5); }
            }
        });
        Assert.Single(RuleSet.Load(path).Rules);
        Assert.Equal(["rules.json"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void WriteReplacesTheFileWhole()
    {
        string path = Path.Combine(_dir, "a.json");
        AtomicFile.WriteAllText(path, "old");
        AtomicFile.WriteAllText(path, "new");
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(_dir));
    }
}
