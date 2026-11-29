using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using MessageBus.Cli.Runner.Sandbox;
using Microsoft.Win32.SafeHandles;

namespace MessageBus.Cli.Runner;

// Task processes get only their pipe handles, never the runner's console/log handles.
// JOB_LIST assigns the run's job as part of CreateProcess, before any user code runs.
[SupportedOSPlatform("windows")]
internal static class WindowsAgentProcess
{
    internal sealed record Started(Process Process, StreamWriter Input, StreamReader Output, StreamReader Error);

    internal static Started Start(ProcessStartInfo info, WindowsJob job)
    {
        using var input = Pipe(parentReads: false);
        using var output = Pipe(parentReads: true);
        using var error = Pipe(parentReads: true);
        using var attributes = new Attributes(input.Child, output.Child, error.Child, job.Handle);
        var startup = new StartupInfoEx
        {
            StartupInfo = new StartupInfo
            {
                Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100, // STARTF_USESTDHANDLES
                Input = input.Child.DangerousGetHandle(), Output = output.Child.DangerousGetHandle(), Error = error.Child.DangerousGetHandle(),
            },
            Attributes = attributes.Pointer,
        };
        var arguments = info.ArgumentList.Count == 0 ? info.Arguments : string.Join(' ', info.ArgumentList.Select(Quote));
        var command = new StringBuilder(Quote(info.FileName) + " " + arguments);
        var environment = string.Join('\0', info.Environment.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => p.Key + "=" + p.Value)) + "\0\0";
        if (!CreateProcessW(null, command, IntPtr.Zero, IntPtr.Zero, true,
            0x08000000 | 0x00080000 | 0x00000400 | 0x4, // NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT | UNICODE_ENVIRONMENT | SUSPENDED
            environment, info.WorkingDirectory, ref startup, out var created))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Couldn't start {info.FileName}.");
        using var processHandle = new SafeProcessHandle(created.Process, ownsHandle: true);
        using var threadHandle = new SafeFileHandle(created.Thread, ownsHandle: true);
        Process? process = null;
        StreamWriter? stdin = null;
        StreamReader? stdout = null;
        StreamReader? stderr = null;
        try
        {
            process = Process.GetProcessById(created.ProcessId);
            // Hold the process handle even if a short-lived child exits before WaitForExitAsync.
            _ = process.SafeHandle;
            stdin = new StreamWriter(input.TakeParent(), info.StandardInputEncoding!, 4096);
            stdout = new StreamReader(output.TakeParent(), info.StandardOutputEncoding!, true, 4096);
            stderr = new StreamReader(error.TakeParent(), info.StandardErrorEncoding!, true, 4096);
            if (ResumeThread(threadHandle) == uint.MaxValue) throw new Win32Exception(Marshal.GetLastPInvokeError());
            return new Started(process, stdin, stdout, stderr);
        }
        catch
        {
            // The child is already in the job; don't leave it running if stream setup failed.
            _ = TerminateProcess(processHandle, 1);
            process?.Dispose();
            stdin?.Dispose(); stdout?.Dispose(); stderr?.Dispose();
            throw;
        }
    }

    // CommandLineToArgvW/CRT quoting: double slashes before quotes and the closing quote.
    private static string Quote(string value)
    {
        if (value.Length > 0 && !value.Any(c => char.IsWhiteSpace(c) || c == '"')) return value;
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in value)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes);
            result.Append(c);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private sealed class PipeHandles(SafeFileHandle parent, SafeFileHandle child, bool parentReads) : IDisposable
    {
        private bool _transferred;
        public SafeFileHandle Child { get; } = child;
        public Stream TakeParent()
        {
            var stream = new FileStream(parent, parentReads ? FileAccess.Read : FileAccess.Write, 4096, isAsync: false);
            _transferred = true;
            return stream;
        }
        public void Dispose() { if (!_transferred) parent.Dispose(); Child.Dispose(); }
    }

    private static PipeHandles Pipe(bool parentReads)
    {
        var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = 1 };
        if (!CreatePipe(out var read, out var write, ref security, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var parent = parentReads ? read : write;
        var child = parentReads ? write : read;
        if (!SetHandleInformation(parent, 1, 0))
        {
            var code = Marshal.GetLastPInvokeError();
            parent.Dispose(); child.Dispose();
            throw new Win32Exception(code);
        }
        return new PipeHandles(parent, child, parentReads);
    }

    private sealed class Attributes : IDisposable
    {
        public IntPtr Pointer { get; }
        private readonly IntPtr _handles;
        private readonly IntPtr _job;
        private bool _initialized;
        internal Attributes(SafeFileHandle input, SafeFileHandle output, SafeFileHandle error, SafeFileHandle job)
        {
            nuint size = 0;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            Pointer = Marshal.AllocHGlobal(checked((int)size));
            _handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
            _job = Marshal.AllocHGlobal(IntPtr.Size);
            try
            {
                if (!InitializeProcThreadAttributeList(Pointer, 2, 0, ref size)) throw new Win32Exception(Marshal.GetLastPInvokeError());
                _initialized = true;
                Marshal.WriteIntPtr(_handles, 0, input.DangerousGetHandle());
                Marshal.WriteIntPtr(_handles, IntPtr.Size, output.DangerousGetHandle());
                Marshal.WriteIntPtr(_handles, IntPtr.Size * 2, error.DangerousGetHandle());
                Marshal.WriteIntPtr(_job, job.DangerousGetHandle());
                if (!UpdateProcThreadAttribute(Pointer, 0, 0x20002, _handles, (nuint)(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero)
                    || !UpdateProcThreadAttribute(Pointer, 0, 0x2000d, _job, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            catch { Dispose(); throw; }
        }
        public void Dispose()
        {
            if (_initialized) DeleteProcThreadAttributeList(Pointer);
            Marshal.FreeHGlobal(Pointer); Marshal.FreeHGlobal(_handles); Marshal.FreeHGlobal(_job);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Size; public IntPtr Descriptor; public int Inherit; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr ReservedBytes, Input, Output, Error;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo StartupInfo; public IntPtr Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes attributes, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size, IntPtr previous, IntPtr returnedSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string? application, StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, string environment, string directory, ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
}
