using System.Diagnostics;
using System.Text;

namespace MessageBus.Cli.Tests.Infrastructure;

internal static class TestExecutable
{
    public static void Write(string path, string script)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, script);
            return;
        }

        // A concurrent fork in the test host can inherit an open writer until exec,
        // causing ETXTBSY when another thread launches the script. Open the file only
        // in the child, and wait for the child to close it before making it executable.
        using var writer = Process.Start(new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            ArgumentList = { "-c", "exec /bin/cat > \"$1\"", "write-test-executable", path },
        }) ?? throw new IOException("Could not start the test executable writer.");
        using (var input = writer.StandardInput)
        {
            input.Write(script);
        }
        writer.WaitForExit();
        if (writer.ExitCode != 0)
        {
            throw new IOException($"Could not write test executable '{path}' (exit code {writer.ExitCode}).");
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
