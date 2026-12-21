using System.Diagnostics;

namespace Osmium.Core.Tests.Fuzz;

/// <summary>
/// How much the seeded fuzz tests run. By default a few cases per seed, so that the suite stays fast; environment
/// variables make a longer run (the scheduled fuzz workflow sets them):
/// <list type="bullet">
/// <item><c>OSMIUM_FUZZ_CASES</c>: cases per seed (default <see cref="DefaultCases"/>).</item>
/// <item><c>OSMIUM_FUZZ_SEED</c>: the first random seed (default 1); every case's seed is derived from it, so a failure
/// is reproduced by the same value.</item>
/// <item><c>OSMIUM_FUZZ_OUT</c>: a folder where the input of every failing case is saved.</item>
/// </list>
/// </summary>
internal static class FuzzRun
{
    public const int DefaultCases = 24;

    /// <summary>The longest one case may take; a case that is still running then counts as a hang.</summary>
    public static readonly TimeSpan CaseBudget = TimeSpan.FromSeconds(10);

    public static int Cases => Number("OSMIUM_FUZZ_CASES", DefaultCases);
    public static int Seed => Number("OSMIUM_FUZZ_SEED", 1);

    private static int Number(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int v) && v > 0 ? v : fallback;

    /// <summary>The seed of case <paramref name="index"/> of target <paramref name="target"/>: stable across runs and
    /// platforms (string.GetHashCode is not).</summary>
    public static int CaseSeed(string target, int index)
    {
        uint h = 2166136261;
        foreach (char c in target) h = (h ^ c) * 16777619;
        return (int)((h ^ (uint)Seed * 0x9E3779B9u) + (uint)index * 0x85EBCA6Bu & 0x7FFFFFFF);
    }

    /// <summary>Runs <paramref name="work"/> on a thread of its own, at most <see cref="CaseBudget"/>, and returns what
    /// went wrong (null when nothing did): its message, a hang, or more allocations than <paramref name="maxAllocated"/>
    /// bytes on that thread.</summary>
    public static string? Within(Func<string?> work, long maxAllocated)
    {
        long allocated = 0;
        var task = Task.Factory.StartNew(() =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            try { return work(); }
            finally { allocated = GC.GetAllocatedBytesForCurrentThread() - before; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var watch = Stopwatch.StartNew();
        if (!task.Wait(CaseBudget)) return $"did not finish within {CaseBudget.TotalSeconds:F0} s";
        if (task.Result is { } problem) return problem;
        if (allocated > maxAllocated) return $"allocated {allocated:N0} bytes, more than {maxAllocated:N0} ({watch.ElapsedMilliseconds} ms)";
        return null;
    }

    /// <summary>Saves a failing input where <c>OSMIUM_FUZZ_OUT</c> says, and names it for the message.</summary>
    public static string Keep(string target, int index, byte[] data, string extension)
    {
        string? folder = Environment.GetEnvironmentVariable("OSMIUM_FUZZ_OUT");
        string name = $"{target.Replace('/', '-')}-seed{Seed}-case{index}{extension}";
        if (string.IsNullOrEmpty(folder)) return $"{name} ({data.Length} bytes; set OSMIUM_FUZZ_OUT to keep it)";
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    public static string Describe(Exception e) =>
        $"{e.GetType().Name}: {e.Message}\n{e.StackTrace}{(e.InnerException is { } inner ? $"\n  inner {inner.GetType().Name}: {inner.Message}\n{inner.StackTrace}" : "")}";
}

/// <summary>Seeded changes to a valid input: bit flips, chosen values over length and count fields, cuts, repeats,
/// and splices from other inputs.</summary>
internal sealed class Mutator(Random rnd, IReadOnlyList<byte[]> others)
{
    private static readonly uint[] Interesting =
        [0, 1, 2, 0x7F, 0x80, 0xFF, 0x100, 0x7FFF, 0x8000, 0xFFFF, 0x10000, 0x7FFFFFFF, 0x80000000, 0xFFFFFFFE, 0xFFFFFFFF];

    public byte[] Mutate(byte[] data)
    {
        var d = new List<byte>(data);
        int steps = 1 + rnd.Next(rnd.Next(8) == 0 ? 12 : 4);
        for (int s = 0; s < steps; s++) Step(d);
        return [.. d];
    }

    private void Step(List<byte> d)
    {
        if (d.Count == 0) { d.Add((byte)rnd.Next(256)); return; }
        int at = rnd.Next(d.Count);
        switch (rnd.Next(10))
        {
            case 0: case 1: d[at] ^= (byte)(1 << rnd.Next(8)); break;
            case 2: d[at] = (byte)rnd.Next(256); break;
            case 3: case 4:
            {
                // a length, count or offset field set to a value at an edge, in either byte order
                uint v = Interesting[rnd.Next(Interesting.Length)];
                int width = 1 << rnd.Next(3);
                bool big = rnd.Next(2) == 0;
                for (int i = 0; i < width && at + i < d.Count; i++)
                    d[at + i] = (byte)(v >> (8 * (big ? width - 1 - i : i)));
                break;
            }
            case 5: d.RemoveRange(at, d.Count - at); break;
            case 6: d.RemoveRange(at, Math.Min(d.Count - at, 1 + rnd.Next(64))); break;
            case 7:
            {
                int len = Math.Min(d.Count - at, 1 + rnd.Next(256));
                d.InsertRange(rnd.Next(d.Count + 1), d.GetRange(at, len));
                break;
            }
            case 8: d.Insert(at, (byte)rnd.Next(256)); break;
            default:
            {
                var other = others[rnd.Next(others.Count)];
                if (other.Length == 0) break;
                int from = rnd.Next(other.Length), len = Math.Min(other.Length - from, 1 + rnd.Next(512));
                int to = rnd.Next(d.Count + 1);
                if (rnd.Next(2) == 0) d.InsertRange(to, other.AsSpan(from, len).ToArray());
                else for (int i = 0; i < len && to + i < d.Count; i++) d[to + i] = other[from + i];
                break;
            }
        }
    }
}
