using System.Globalization;

namespace MessageBus.Cli.Runner.Resources;

/// <summary>How much memory this machine, or the container it runs in, has: for the dashboard's slot suggestion.</summary>
internal static class MachineMemory
{
    /// <summary>
    /// The memory in bytes. .NET's own figure (<see cref="GCMemoryInfo.TotalAvailableMemoryBytes"/>) is its heap's share
    /// of a container's limit, 75% by default, so on Linux it reads the limit itself: the smaller of the container's cgroup
    /// limit and the machine's total. Elsewhere, or when neither can be read, .NET's figure.
    /// </summary>
    public static long TotalBytes() =>
        OperatingSystem.IsLinux() ? FromLinux(ReadOrNull) ?? Fallback() : Fallback();

    private static long Fallback() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>The smaller of the cgroup limit (v2, then v1) and MemTotal, or null when neither can be read.</summary>
    internal static long? FromLinux(Func<string, string?> read)
    {
        var total = MemTotal(read("/proc/meminfo"));
        var limit = Bytes(read("/sys/fs/cgroup/memory.max")) ?? Bytes(read("/sys/fs/cgroup/memory/memory.limit_in_bytes"));
        return (total, limit) switch
        {
            ({ } t, { } l) => Math.Min(t, l),
            ({ } t, null) => t,
            (null, { } l) => l,
            _ => null,
        };
    }

    private static long? MemTotal(string? meminfo)
    {
        foreach (var line in (meminfo ?? "").Split('\n'))
        {
            if (!line.StartsWith("MemTotal:", StringComparison.Ordinal)) continue;
            var parts = line["MemTotal:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var kb) && kb > 0
                && kb <= long.MaxValue / 1024 ? kb * 1024 : null;
        }
        return null;
    }

    // "max" (v2) means no limit; v1 shows no limit as a number near long.MaxValue, which MemTotal then wins over.
    private static long? Bytes(string? text) =>
        long.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;

    private static string? ReadOrNull(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
