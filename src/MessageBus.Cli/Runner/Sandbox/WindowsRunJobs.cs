using System.Collections.Concurrent;

namespace MessageBus.Cli.Runner.Sandbox;

// Process ownership applies even when file/network isolation is disabled.
internal sealed class WindowsRunJobs(TextWriter log)
{
    private readonly ConcurrentDictionary<string, WindowsJob>? _jobs = OperatingSystem.IsWindows() ? new() : null;

    internal ProcessLaunch Wrap(ProcessLaunch launch, string root)
    {
        if (!OperatingSystem.IsWindows()) return launch;
        // GetOrAdd's factory can run more than once; avoid leaking an unused job handle.
        lock (_jobs!)
        {
            if (!_jobs!.TryGetValue(root, out var job)) _jobs[root] = job = WindowsJob.Create();
            return launch with { WindowsJob = job };
        }
    }

    internal void End(string root)
    {
        if (!OperatingSystem.IsWindows() || !_jobs!.TryRemove(root, out var job)) return;
        using (job)
        {
            try { job.StopLeftovers(log); }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // Closing the job (kill-on-close) still ends what is left; cleanup must not fail the run.
                log.WriteLine($"Couldn't stop the task's leftover processes: {ex.Message}");
            }
        }
    }
}
