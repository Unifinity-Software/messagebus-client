using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using MessageBus.Cli.Runner;
using Microsoft.Win32.SafeHandles;

if (args.Length >= 3 && args[0] == "--service-attempt")
{
    File.AppendAllText(args[1], "started\n");
    return int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
}
if (OperatingSystem.IsWindows() && args is ["--probe-log-inheritance", var log])
{
    using var file = File.Open(log, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
    using var self = Process.GetCurrentProcess();
    if (!Native.DuplicateHandle(self.Handle, file.SafeFileHandle, self.Handle, out var inherited, 0, true, 2))
        throw new Win32Exception(Marshal.GetLastPInvokeError());
    using (inherited)
    using (var agent = AgentProcess.Start(new ProcessLaunch
    {
        FileName = Environment.ProcessPath!, Arguments = ["--child"], WorkingDirectory = Environment.CurrentDirectory,
    }))
    {
        try
        {
            inherited.Dispose();
            file.Dispose();
            using var reopened = File.Open(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            agent.Kill();
            await agent.WaitForExitAsync();
        }
    }
    return 0;
}
if (args is ["--spawn-orphan"])
{
    if (OperatingSystem.IsWindows())
    {
        // Detach the daemon from this command's streams; tests await process handles, not output timeouts.
        foreach (var stream in new[] { -10, -11, -12 }) _ = Native.SetHandleInformation(Native.GetStdHandle(stream), 1, 0);
    }
    using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--daemon")
    {
        UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
    })!;
    Console.WriteLine(child.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    return 0;
}
if (args is ["--child"] or ["--daemon"])
{
    using var forever = new ManualResetEvent(false);
    forever.WaitOne();
    return 0;
}
return 1;

internal static class Native
{
    [DllImport("kernel32.dll")]
    internal static extern IntPtr GetStdHandle(int stream);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool DuplicateHandle(IntPtr sourceProcess, SafeFileHandle source, IntPtr targetProcess,
        out SafeFileHandle target, uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
}
