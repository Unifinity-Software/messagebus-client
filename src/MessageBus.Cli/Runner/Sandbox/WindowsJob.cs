using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace MessageBus.Cli.Runner.Sandbox;

/// <summary>
/// A Windows job object holding every process of one run. Processes an agent starts join its job
/// automatically, even ones whose parent has exited (which a process-tree kill can't find), so
/// ending the job at the end of the run ends everything the run left behind. Closing the handle does
/// the same, so a crashed runner leaves nothing running either. No admin rights needed.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsJob : IDisposable
{
    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;
    private const uint DieOnUnhandledException = 0x400;
    private const uint ProcessSetQuota = 0x0100;
    private const uint ProcessTerminate = 0x0001;

    private readonly SafeFileHandle _job;

    internal SafeFileHandle Handle => _job;

    private WindowsJob(SafeFileHandle job)
    {
        _job = job;
    }

    /// <summary>A new job that ends its processes when closed.</summary>
    /// <exception cref="Win32Exception">Windows refused.</exception>
    public static WindowsJob Create()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        var limits = new JobObjectExtendedLimitInformation
        {
            // No crash dialog waiting for someone to click it: a crashing process just exits.
            // Neither breakaway flag is allowed: detached descendants still belong to this task.
            BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = KillOnJobClose | DieOnUnhandledException },
        };
        if (!SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastPInvokeError();
            job.Dispose();
            throw new Win32Exception(error);
        }
        return new WindowsJob(job);
    }

    /// <summary>Puts a running process (and whatever it starts from now on) in the job.</summary>
    /// <exception cref="Win32Exception">The process is gone, or Windows refused.</exception>
    public void Add(int processId)
    {
        using var process = OpenProcess(ProcessSetQuota | ProcessTerminate, false, processId);
        if (process.IsInvalid || !AssignProcessToJobObject(_job, process))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>Ends every process in the job.</summary>
    public void Terminate()
    {
        if (!TerminateJobObject(_job, 1)) throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal void StopLeftovers(TextWriter log)
    {
        var processes = new List<Process>();
        try
        {
            var capacity = 32;
            while (true)
            {
                var size = 8 + IntPtr.Size * capacity;
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!QueryInformationJobObject(_job, 3, buffer, size, out _))
                    {
                        var code = Marshal.GetLastPInvokeError();
                        if (code == 234) { capacity = checked(capacity * 2); continue; }
                        throw new Win32Exception(code);
                    }
                    var count = Marshal.ReadInt32(buffer, 4);
                    for (var i = 0; i < count; i++)
                    {
                        Process? process = null;
                        try
                        {
                            var pid = checked((int)Marshal.ReadIntPtr(buffer, 8 + IntPtr.Size * i));
                            using var membership = OpenProcess(0x0400, false, pid); // PROCESS_QUERY_INFORMATION
                            if (membership.IsInvalid || !IsProcessInJob(membership, _job, out var belongs) || !belongs) continue;
                            process = Process.GetProcessById(pid);
                            if (!process.HasExited)
                            {
                                processes.Add(process);
                                process = null;
                            }
                        }
                        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
                        finally { process?.Dispose(); }
                    }
                    break;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            var names = processes.Select(p =>
            {
                try { return p.ProcessName; }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return "unknown"; }
            }).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
            Terminate();
            foreach (var process in processes) process.WaitForExit();
            if (processes.Count > 0)
                log.WriteLine($"Stopped {processes.Count} leftover processes from the task: {string.Join(", ", names)}");
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    /// <inheritdoc />
    public void Dispose() => _job.Dispose();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobObjectExtendedLimitInformation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool belongs);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}
