using System.Security.Cryptography;
using System.Text;
using MessageBus.Mcp;

namespace MessageBus.Cli.Runner;

/// <summary>Runner-owned dependency snapshots. A run receives copies of files and its own relative links.</summary>
internal sealed class ReadyCopyStore(string workRoot, TimeProvider time, long capacity = 4L * 1024 * 1024 * 1024)
{
    // A fixed number of gates bounds memory even when many different lockfiles pass through.
    // Different keys on the same gate wait for the full preparation, including install.
    private static readonly SemaphoreSlim[] Preparations = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task<IDisposable> LockPreparationAsync(string key, CancellationToken ct)
    {
        var index = Convert.ToByte(ReadyDependencies.Hash(_root, key)[..2], 16);
        var gate = Preparations[index];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new Preparation(gate);
    }

    private sealed class Preparation(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
    private static readonly TimeSpan KeepFor = TimeSpan.FromDays(14);
    private readonly string _root = Path.Combine(workRoot, ".ready-copies");

    // Runs in the same runner wait for copies in progress before attempting the cross-process lock.
    private static readonly object[] StoreGates = Enumerable.Range(0, 256).Select(_ => new object()).ToArray();
    private object StoreGate => StoreGates[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(_root) % StoreGates.Length];

    internal sealed record Artifact(string Path, string Boundary, string Name);

    internal bool Restore(string key, IReadOnlyList<Artifact> artifacts, CancellationToken ct)
    {
        lock (StoreGate)
        {
            ct.ThrowIfCancellationRequested();
            return RestoreUnderLock(key, artifacts, ct);
        }
    }

    private bool RestoreUnderLock(string key, IReadOnlyList<Artifact> artifacts, CancellationToken ct)
    {
        using var gate = Open(create: false);
        if (gate is null) return false;
        var snapshot = Path.Combine(_root, key);
        var stamp = Path.Combine(snapshot, "fingerprint");
        if (!IsDirectory(snapshot) || !RunToolScope.IsInside(snapshot, stamp) || !File.Exists(stamp)
            || File.GetLastWriteTimeUtc(stamp) <= time.GetUtcNow() - KeepFor)
            return false;

        var pending = new List<Artifact>();
        try
        {
            // Check all destinations before copying any. Tracked or pre-existing output belongs to the run.
            foreach (var artifact in artifacts)
            {
                var path = Path.Combine(snapshot, artifact.Name);
                if (!RunToolScope.IsInside(snapshot, path)) return false;
                if (!Directory.Exists(path)) continue;
                if (!RunToolScope.IsInside(artifact.Boundary, artifact.Path) || Path.Exists(artifact.Path)) return false;
                pending.Add(artifact);
            }
            var expected = File.ReadAllText(stamp);
            var created = new List<string>();
            try
            {
                foreach (var artifact in pending)
                {
                    created.Add(artifact.Path);
                    CopyTree(new DirectoryInfo(Path.Combine(snapshot, artifact.Name)), artifact.Path, artifact.Boundary, ct);
                }
                if (pending.Count > 0 && expected == Checksum(key, pending, ct))
                {
                    File.SetLastWriteTimeUtc(stamp, time.GetUtcNow().UtcDateTime);
                    return true;
                }
                foreach (var path in created) RunWorkspace.TryDelete(path);
                return false;
            }
            catch
            {
                foreach (var path in created) RunWorkspace.TryDelete(path);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal void Save(string key, IReadOnlyList<Artifact> artifacts, CancellationToken ct)
    {
        lock (StoreGate)
        {
            ct.ThrowIfCancellationRequested();
            SaveUnderLock(key, artifacts, ct);
        }
    }

    private void SaveUnderLock(string key, IReadOnlyList<Artifact> artifacts, CancellationToken ct)
    {
        using var gate = Open(create: true);
        if (gate is null) return;
        var sources = artifacts.Where(item => Directory.Exists(item.Path)).ToArray();
        if (sources.Length == 0 || sources.Any(item => !RunToolScope.IsInside(item.Boundary, item.Path))) return;
        var snapshot = Path.Combine(_root, key);
        var staging = Path.Combine(_root, "staging");
        if (!RunWorkspace.TryDelete(staging)) return;

        // Reserve space before making a copy. The global file lock covers reservation, publication and copying out.
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in sources)
            for (var parent = Path.GetDirectoryName(item.Name); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                parents.Add(parent);
        var required = sources.Sum(item => Size(new DirectoryInfo(item.Path), ct)) + 4096L * (parents.Count + 2);
        if (required > capacity || !RunWorkspace.TryDelete(snapshot)) return;
        var entries = Entries().OrderByDescending(LastUsed).ToArray();
        var free = capacity - required;
        foreach (var entry in entries)
        {
            var bytes = Size(entry, ct);
            if (LastUsed(entry) > time.GetUtcNow() - KeepFor && bytes <= free)
                free -= bytes;
            else if (!RunWorkspace.TryDelete(entry.FullName))
                free -= bytes;
        }
        if (free < 0) return;
        try
        {
            var checksum = Checksum(key, sources, ct);
            foreach (var item in sources)
                CopyTree(new DirectoryInfo(item.Path), Path.Combine(staging, item.Name), staging, ct,
                    sourceBoundary: item.Boundary);
            var stamp = Path.Combine(staging, "fingerprint");
            File.WriteAllText(stamp, checksum);
            File.SetLastWriteTimeUtc(stamp, time.GetUtcNow().UtcDateTime);
            Directory.Move(staging, snapshot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A cache with unsupported links or unreadable files is disposable.
        }
        finally
        {
            RunWorkspace.TryDelete(staging);
        }
    }

    internal static void Sweep(string workRoot, DateTimeOffset now)
    {
        var store = new ReadyCopyStore(workRoot, TimeProvider.System);
        lock (store.StoreGate)
            store.SweepUnderLock(now);
    }

    private void SweepUnderLock(DateTimeOffset now)
    {
        using var gate = Open(create: false);
        if (gate is null) return;
        try
        {
            RunWorkspace.TryDelete(Path.Combine(_root, "staging"));
            var cutoff = now - KeepFor;
            foreach (var entry in Entries())
                if (LastUsed(entry) <= cutoff)
                    RunWorkspace.TryDelete(entry.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Housekeeping retries when the cache becomes accessible.
        }
    }

    private static bool IsDirectory(string path) => new DirectoryInfo(path) is { Exists: true, LinkTarget: null } info
        && !info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private IEnumerable<DirectoryInfo> Entries() => new DirectoryInfo(_root).EnumerateDirectories()
        .Where(entry => entry.Name.Length == 64 && entry.Name.All(char.IsAsciiHexDigit) && IsDirectory(entry.FullName));

    private static DateTimeOffset LastUsed(DirectoryInfo entry) => File.GetLastWriteTimeUtc(Path.Combine(entry.FullName, "fingerprint"));

    private FileStream? Open(bool create)
    {
        try
        {
            if (create && !Path.Exists(_root))
            {
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_root);
                else Directory.CreateDirectory(_root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            if (!IsDirectory(_root)) return null;
            var path = Path.Combine(_root, "lock");
            return RunToolScope.IsInside(_root, path)
                ? new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Entries belong to one sender in one workspace. A stable checksum detects incomplete or
    // damaged snapshots while allowing reuse after runner restart.
    private static string Checksum(string key, IEnumerable<Artifact> artifacts, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(key);
        foreach (var artifact in artifacts.OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            Append(artifact.Name);
            AppendTree(new DirectoryInfo(artifact.Path));
        }
        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(string value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }

        void AppendTree(DirectoryInfo directory)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                Append(entry.Name);
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    Append("link");
                    Append(entry.LinkTarget ?? "");
                }
                else if (entry is DirectoryInfo child)
                {
                    Append("directory");
                    AppendTree(child);
                }
                else
                {
                    Append("file");
                    if (!OperatingSystem.IsWindows())
                        Append(File.GetUnixFileMode(entry.FullName).ToString());
                    using var file = File.OpenRead(entry.FullName);
                    hash.AppendData(SHA256.HashData(file));
                }
            }
            Append("");
        }
    }

    private static long Size(DirectoryInfo directory, CancellationToken ct)
    {
        var bytes = 4096L;
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            bytes += entry.Attributes.HasFlag(FileAttributes.ReparsePoint) ? 4096 : entry is DirectoryInfo child
                ? Size(child, ct)
                : Math.Max(4096, ((FileInfo)entry).Length);
        }
        return bytes;
    }

    private static void CopyTree(DirectoryInfo source, string destination, string destinationBoundary, CancellationToken ct,
        string? sourceBoundary = null)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(destination, entry.Name);
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // Workspace and package links can be moved with the checkout when their relative target stays inside it.
                var target = entry.LinkTarget;
                var link = sourceBoundary is null ? path : entry.FullName;
                var boundary = sourceBoundary ?? destinationBoundary;
                if (target is null || Path.IsPathRooted(target) ||
                    Path.GetRelativePath(boundary, Path.GetFullPath(target, Path.GetDirectoryName(link)!))
                        .Split(Path.DirectorySeparatorChar)[0] == "..")
                    throw new IOException("The installed dependencies contain a link outside the checkout.");
                if (entry is DirectoryInfo) Directory.CreateSymbolicLink(path, target);
                else File.CreateSymbolicLink(path, target);
            }
            else if (entry is DirectoryInfo directory)
                CopyTree(directory, path, destinationBoundary, ct, sourceBoundary);
            else
                File.Copy(entry.FullName, path);
        }
    }
}
