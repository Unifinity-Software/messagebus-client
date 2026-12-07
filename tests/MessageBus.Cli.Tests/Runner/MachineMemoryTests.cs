using MessageBus.Cli.Runner.Resources;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class MachineMemoryTests
{
    private const long Gb = 1L << 30;

    [Theory]
    [InlineData("8589934592\n", null, 8L)] // a container's v2 limit under a larger host
    [InlineData("max\n", null, 64L)] // v2, no limit
    [InlineData(null, "9223372036854771712\n", 64L)] // v1, no limit
    [InlineData(null, "17179869184\n", 16L)] // v1 limit
    [InlineData(null, null, 64L)] // no cgroup files
    public void A_container_reports_its_whole_limit_not_dotnets_heap_share(string? v2, string? v1, long expectedGb)
    {
        var files = new Dictionary<string, string?>
        {
            ["/proc/meminfo"] = "MemTotal:       67108864 kB\nMemFree:        1000 kB\n",
            ["/sys/fs/cgroup/memory.max"] = v2,
            ["/sys/fs/cgroup/memory/memory.limit_in_bytes"] = v1,
        };

        Assert.Equal(expectedGb * Gb, MachineMemory.FromLinux(path => files.GetValueOrDefault(path)));
    }
}
