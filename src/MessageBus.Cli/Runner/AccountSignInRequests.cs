using System.Diagnostics;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Hosting;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Runner;

namespace MessageBus.Cli.Runner;

/// <summary>Opens a visible terminal window on this computer that runs one command.</summary>
public interface ITerminalWindow
{
    /// <summary>False where no window can be opened (an operating system without one the runner knows how to open).</summary>
    bool Available { get; }

    /// <summary>Opens the window running <paramref name="executable"/> with <paramref name="arguments"/>, each passed as one argument.</summary>
    void Open(string executable, IReadOnlyList<string> arguments);
}

/// <summary>
/// A new console window on Windows (the runner's scheduled task runs in the signed-in person's session), and Terminal on
/// macOS (the runner is a launchd agent in their session), through a script that deletes itself. Arguments are passed
/// as arguments on Windows and quoted for the shell on macOS, so the account's name never runs as a command.
/// </summary>
public sealed class SystemTerminalWindow(string scriptDirectory) : ITerminalWindow
{
    public bool Available => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    public void Open(string executable, IReadOnlyList<string> arguments)
    {
        if (OperatingSystem.IsWindows())
        {
            // ShellExecute gives a console program a window of its own, in the person's session.
            var start = new ProcessStartInfo(executable) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Normal };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            Process.Start(start)?.Dispose();
            return;
        }
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("No terminal window to open on this system.");
        Directory.CreateDirectory(scriptDirectory);
        var script = Path.Combine(scriptDirectory, $"account-sign-in-{Guid.NewGuid():N}.command");
        File.WriteAllText(script, "#!/bin/sh\nrm -f -- \"$0\"\nexec " + string.Join(' ', new[] { executable }.Concat(arguments).Select(ShellQuote)) + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var open = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
        foreach (var argument in new[] { "-a", "Terminal", script }) open.ArgumentList.Add(argument);
        Process.Start(open)?.Dispose();
    }

    /// <summary>One shell word: single quotes, with each single quote written as '\''.</summary>
    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";
}

/// <summary>
/// The runner's side of "Add account" on the dashboard: opens a window on this computer that runs
/// <c>mbus account add &lt;agent&gt; --central</c> for the account the person named, so they sign in in their browser here and
/// the sign-in is sealed to the machines they picked. Nothing is copied or pasted, and nothing happens without the person
/// signing in. The request is answered at once.
/// </summary>
public sealed class AccountSignInRequests(CliHost host, ITerminalWindow window)
{
    private const int MaxLabel = 80;

    public async Task<AccountSignInResult> RequestAsync(AccountSignInRequest request, CancellationToken cancellationToken)
    {
        if (request.Agent is not (AgentKind.ClaudeCode or AgentKind.Codex))
            return Unsupported("Only Claude Code and Codex accounts can be added.");
        var label = request.Label?.Trim() ?? "";
        if (label.Length is 0 or > MaxLabel || label.Any(char.IsControl))
            return Unsupported($"Give the account a name of up to {MaxLabel} characters.");
        var machines = request.Machines ?? [];
        if (machines.Any(m => m.Length is 0 or > 100 || !m.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
            return Unsupported("A machine id isn't valid.");
        var name = AgentScanner.DisplayName(request.Agent);
        var found = (await AgentScanner.ScanAsync(host, cancellationToken).ConfigureAwait(false)).FirstOrDefault(a => a.Kind == request.Agent);
        if (found is not { Found: true })
            return new() { Status = AccountSignInStatus.NotInstalled, Message = $"{name} isn't installed on {host.MachineName}. Install it there, or pick another computer." };
        // A Windows service runs where nobody sees a window.
        if (!window.Available || host.WindowsService is not null)
            return Unsupported($"The runner on {host.MachineName} can't open a window. Run mbus account add there.");

        // This mbus, as the agents start it, without the trailing "mcp".
        var mbus = host.MbusCommand;
        var executable = mbus.Command;
        List<string> arguments = [.. mbus.Args.Count > 0 && mbus.Args[^1] == "mcp" ? mbus.Args.Take(mbus.Args.Count - 1) : mbus.Args,
            "account", "add", request.Agent == AgentKind.ClaudeCode ? "claude" : "codex", "--central", "--name", label];
        if (machines.Count > 0) arguments.AddRange(["--machines", string.Join(',', machines)]);
        arguments.Add("--from-dashboard");
        try
        {
            window.Open(executable, arguments);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return Unsupported($"The runner on {host.MachineName} couldn't open a window ({ex.Message}). Run mbus account add there.");
        }
        return new() { Status = AccountSignInStatus.Opened, Message = $"A window opened on {host.MachineName}. Sign in to the {name} account in the browser there." };
    }

    private static AccountSignInResult Unsupported(string message) => new() { Status = AccountSignInStatus.Unsupported, Message = message };
}
