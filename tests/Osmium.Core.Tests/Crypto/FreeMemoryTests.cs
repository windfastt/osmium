namespace Osmium.Core.Tests.Crypto;

public class FreeMemoryTests
{
    private const string MemInfo = "MemTotal:       16000000 kB\nMemFree:          100000 kB\nMemAvailable:    8000000 kB\n";

    private static Func<string, string?> Files(params (string Path, string Text)[] files) =>
        path => files.FirstOrDefault(f => f.Path == path).Text;

    [Fact]
    public void WithoutACgroupLimitMemAvailableIsFree() =>
        Assert.Equal(8_000_000L * 1024, FreeMemory.Linux(Files(("/proc/meminfo", MemInfo), ("/proc/self/cgroup", "0::/\n"),
            ("/sys/fs/cgroup/memory.max", "max\n"), ("/sys/fs/cgroup/memory.current", "123456\n"))));

    [Fact]
    public void NoFreeMemoryReadsAsZero() =>
        Assert.Equal(0L, FreeMemory.Linux(Files(("/proc/meminfo", "MemAvailable:          0 kB\n"))));

    [Fact]
    public void UnreadableFilesReadAsUnknown() => Assert.Null(FreeMemory.Linux(_ => null));

    [Fact]
    public void ACgroupV2LimitBelowMemAvailableIsWhatIsFree() =>
        Assert.Equal(1L << 30, FreeMemory.Linux(Files(("/proc/meminfo", MemInfo), ("/proc/self/cgroup", "0::/box/job\n"),
            ("/sys/fs/cgroup/box/job/memory.max", "3221225472\n"), ("/sys/fs/cgroup/box/job/memory.current", "2147483648\n"))));

    [Fact]
    public void AParentCgroupsTighterLimitCounts() =>
        Assert.Equal(256L << 20, FreeMemory.Linux(Files(("/proc/meminfo", MemInfo), ("/proc/self/cgroup", "0::/box/job\n"),
            ("/sys/fs/cgroup/box/job/memory.max", "max\n"), ("/sys/fs/cgroup/box/job/memory.current", "1000\n"),
            ("/sys/fs/cgroup/box/memory.max", "1073741824\n"), ("/sys/fs/cgroup/box/memory.current", "805306368\n"))));

    [Fact]
    public void ACgroupAtOrOverItsLimitHasNothingFree() =>
        Assert.Equal(0L, FreeMemory.Linux(Files(("/proc/meminfo", MemInfo), ("/proc/self/cgroup", "0::/\n"),
            ("/sys/fs/cgroup/memory.max", "1048576\n"), ("/sys/fs/cgroup/memory.current", "2097152\n"))));

    [Fact]
    public void ACgroupV1LimitCountsAndItsLargestNumberIsNoLimit() =>
        Assert.Equal(512L << 20, FreeMemory.Linux(Files(("/proc/meminfo", MemInfo),
            ("/proc/self/cgroup", "9:pids:/x\n4:cpu,memory:/box\n0::/\n"),
            ("/sys/fs/cgroup/memory/box/memory.limit_in_bytes", "2147483648\n"), ("/sys/fs/cgroup/memory/box/memory.usage_in_bytes", "1610612736\n"),
            ("/sys/fs/cgroup/memory/memory.limit_in_bytes", "9223372036854771712\n"), ("/sys/fs/cgroup/memory/memory.usage_in_bytes", "6000000000\n"))));

    [Fact]
    public void ACgroupLimitAppliesWithoutMemInfo() =>
        Assert.Equal(1L << 20, FreeMemory.Linux(Files(("/proc/self/cgroup", "0::/\n"),
            ("/sys/fs/cgroup/memory.max", "2097152\n"), ("/sys/fs/cgroup/memory.current", "1048576\n"))));

    [Fact]
    public void InactiveFileCacheInACgroupV2CountsAsFree() =>
        // 3 GiB used of a 4 GiB limit, but 2 GiB of that is inactive file cache the kernel reclaims: 3 GiB are free.
        Assert.Equal(3L << 30, FreeMemory.Linux(Files(("/proc/meminfo", MemInfo), ("/proc/self/cgroup", "0::/box\n"),
            ("/sys/fs/cgroup/box/memory.max", "4294967296\n"), ("/sys/fs/cgroup/box/memory.current", "3221225472\n"),
            ("/sys/fs/cgroup/box/memory.stat", "anon 1073741824\nfile 2147483648\nactive_file 0\ninactive_file 2147483648\n"))));

    [Fact]
    public void InactiveFileCacheInACgroupV1CountsAsFree() =>
        Assert.Equal(3L << 30, FreeMemory.Linux(Files(("/proc/meminfo", MemInfo), ("/proc/self/cgroup", "4:memory:/box\n"),
            ("/sys/fs/cgroup/memory/box/memory.limit_in_bytes", "4294967296\n"), ("/sys/fs/cgroup/memory/box/memory.usage_in_bytes", "3221225472\n"),
            ("/sys/fs/cgroup/memory/box/memory.stat", "cache 2147483648\ninactive_file 1\ntotal_cache 2147483648\ntotal_inactive_file 2147483648\n"))));

    [Fact]
    public void MoreInactiveFileCacheThanUsageLeavesTheWholeLimit() =>
        Assert.Equal(1L << 30, FreeMemory.Linux(Files(("/proc/self/cgroup", "0::/\n"),
            ("/sys/fs/cgroup/memory.max", "1073741824\n"), ("/sys/fs/cgroup/memory.current", "1000\n"),
            ("/sys/fs/cgroup/memory.stat", "inactive_file 5000\n"))));
}
