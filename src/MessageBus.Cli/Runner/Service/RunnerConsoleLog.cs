using System.Text;

namespace MessageBus.Cli.Runner.Service;

// Only the executable's entry point changes Console: in-process command tests keep their own host.
internal sealed class RunnerConsoleLog : IDisposable
{
    internal const string Variable = "MBUS_RUNNER_ERRORS_LOG";
    private readonly TextWriter _output = Console.Out, _error = Console.Error;
    private readonly TextWriter _file;

    private RunnerConsoleLog(TextWriter file)
    {
        _file = TextWriter.Synchronized(file);
        Console.SetOut(_file);
        Console.SetError(_file);
    }

    internal static RunnerConsoleLog? Capture(string[] args)
    {
        if (!OperatingSystem.IsWindows() || !args.Contains("runner", StringComparer.Ordinal)) return null;
        var path = Environment.GetEnvironmentVariable(Variable);
        // Only this runner process uses it: tasks and the mbus commands they run must not write to the service's log.
        Environment.SetEnvironmentVariable(Variable, null);
        var file = Open(path);
        if (file is not null) return new RunnerConsoleLog(file);
        if (!string.IsNullOrEmpty(path))
            Console.Error.WriteLine("Couldn't open the runner's console log; continuing with the runner's own log.");
        return null;
    }

    internal static TextWriter? Open(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            return new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Logging must never prevent the runner from starting, including when an older task holds the file.
            return null;
        }
    }

    public void Dispose()
    {
        Console.SetOut(_output);
        Console.SetError(_error);
        _file.Dispose();
    }
}
