using System.Globalization;

namespace Osmium.Core.Tests.Crypto;

/// <summary>How much memory this process could get now, for tests that skip when a large work area would not fit.</summary>
internal static class FreeMemory
{
    /// <summary>Memory the machine can give now: on Linux the smaller of MemAvailable (the runtime's memory load counts
    /// the page cache there) and what the process's memory cgroup still allows; the runtime's figure elsewhere. Null
    /// when unknown; 0 when nothing is free.</summary>
    public static long? Now()
    {
        if (OperatingSystem.IsLinux()) return Linux(ReadFile);
        var info = GC.GetGCMemoryInfo();
        return info.TotalAvailableMemoryBytes > 0 ? Math.Max(0, info.TotalAvailableMemoryBytes - info.MemoryLoadBytes) : null;
    }

    private static string? ReadFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// <see cref="Now"/> on Linux, reading files through <paramref name="read"/> (null for a file that cannot be read):
    /// MemAvailable from /proc/meminfo, and for each cgroup from the process's own up to the root, its limit minus its
    /// working set: memory.max minus memory.current (cgroup v2) or memory.limit_in_bytes minus memory.usage_in_bytes
    /// (v1), less the inactive file cache in memory.stat (inactive_file, v1's total_inactive_file), as kubelet, docker
    /// stats and the .NET runtime count it. The usage counts page cache, which a test suite that writes archives fills
    /// up to the limit; the inactive part is what the kernel reclaims first. Active file pages are not counted as free:
    /// they may be in use, dirty or mapped, so counting all of "file" would overstate it. "max", or v1's page-rounded
    /// largest number, is no limit. A cgroup over its limit has 0 left.
    /// </summary>
    public static long? Linux(Func<string, string?> read)
    {
        long? free = null;
        foreach (var line in Lines(read("/proc/meminfo")))
            if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)
                && line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var kib, ..] && Number(kib) is { } k)
                free = k * 1024;

        foreach (var line in Lines(read("/proc/self/cgroup")))
        {
            // "0::/path" is the unified (v2) hierarchy; "4:memory:/path" (or "4:cpu,memory:/path") is v1's memory one.
            var parts = line.Split(':', 3);
            if (parts.Length < 3) continue;
            bool v2 = parts[0] == "0" && parts[1].Length == 0;
            bool v1 = parts[1].Split(',').Contains("memory");
            if (!v2 && !v1) continue;
            string root = v2 ? "/sys/fs/cgroup" : "/sys/fs/cgroup/memory";
            string limitFile = v2 ? "memory.max" : "memory.limit_in_bytes", usageFile = v2 ? "memory.current" : "memory.usage_in_bytes";
            string inactiveKey = v2 ? "inactive_file" : "total_inactive_file";
            for (string path = parts[2].TrimEnd('/'); ; path = path[..path.LastIndexOf('/')])
            {
                if (Number(read(root + path + "/" + limitFile)) is { } limit && limit < 1L << 62
                    && Number(read(root + path + "/" + usageFile)) is { } usage)
                {
                    long working = Math.Max(0, usage - (Stat(read(root + path + "/memory.stat"), inactiveKey) ?? 0));
                    long left = Math.Max(0, limit - working);
                    free = free is { } f ? Math.Min(f, left) : left;
                }
                if (path.Length == 0) break;
            }
        }
        return free;
    }

    /// <summary>The value of <paramref name="key"/> in a memory.stat file ("key value" lines), or null.</summary>
    private static long? Stat(string? text, string key)
    {
        foreach (var line in Lines(text))
            if (line.Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var k, var v] && k == key) return Number(v);
        return null;
    }

    private static string[] Lines(string? text) => text?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];

    private static long? Number(string? text) =>
        long.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : null;
}
