using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Runner.Agents;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Machines;
using MessageBus.Mcp;
using Spectre.Console;

namespace MessageBus.Cli.Commands;

/// <summary>
/// <c>mbus account add --central</c>: signs in once here, with the agent's own login, and hands the sign-in to the service
/// sealed to each assigned machine's key, so the service never sees it and no one signs in on those machines.
/// </summary>
internal static partial class CentralAccountCapture
{
    /// <summary>Captures the credential, seals it to this machine and <paramref name="machines"/>, and adds the account.</summary>
    internal static async Task<CentralAccount> AddAsync(CommandContext context, AgentKind kind, string label, string? credentialKind,
        string? machines, CancellationToken ct)
    {
        var opened = await CentralAccountVault.OpenAsync(context, ct)
                     ?? throw new CliException("Central accounts need this machine signed in with mbus login, to a service that keeps them.");
        using var http = opened.Http;
        using var keys = opened.Keys;
        var credential = credentialKind ?? (kind == AgentKind.ClaudeCode ? CentralCredentialKinds.OAuthToken : CentralCredentialKinds.AuthFile);
        var targets = await MachinesAsync(context, http, machines, ct);
        var (secret, accountKey) = await CaptureAsync(context, kind, credential, ct);
        try
        {
            var account = await keys.CreateCentralAsync(kind, label, credential, credential == CentralCredentialKinds.AuthFile, accountKey,
                secret, targets, ct);
            context.Console.MarkupLineInterpolated(
                $"Added {AgentKinds.DisplayName(kind)} account [bold]{account.Label}[/] for {account.Machines.Count} {(account.Machines.Count == 1 ? "machine" : "machines")}. Its sign-in is sealed to each one; the service can't read it.");
            if (account.Machines.Count > account.Sealed.Count)
                context.Console.MarkupLine("[grey]Machines without a key yet get it from a machine that has it, the next time that one reports.[/]");
            if (credential == CentralCredentialKinds.AuthFile)
                context.Console.MarkupLine("[grey]Codex refreshes this sign-in as it runs, so one machine at a time uses it.[/]");
            return account;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static async Task<(byte[] Secret, string? AccountKey)> CaptureAsync(CommandContext context, AgentKind kind, string credential, CancellationToken ct) =>
        (kind, credential) switch
        {
            (AgentKind.ClaudeCode, CentralCredentialKinds.OAuthToken) => (await ClaudeTokenAsync(context, ct), null),
            (AgentKind.Codex, CentralCredentialKinds.AuthFile) => await CodexAuthFileAsync(context, ct),
            (AgentKind.ClaudeCode or AgentKind.Codex, CentralCredentialKinds.ApiKey) or (AgentKind.Codex, CentralCredentialKinds.AccessToken) =>
                (Encoding.UTF8.GetBytes(ReadHidden(context, credential == CentralCredentialKinds.ApiKey ? "Paste the API key" : "Paste the Codex access token")), null),
            _ => throw new CliException($"{AgentKinds.DisplayName(kind)} can't use a {credential} credential. Use " +
                                        (kind == AgentKind.ClaudeCode ? "oauth-token or api-key." : "auth-file, access-token or api-key.")),
        };

    /// <summary>
    /// <c>claude setup-token</c> opens a browser and prints a one-year subscription token, which it doesn't save anywhere.
    /// Its output is shown as it comes and the token is taken from it; if it can't be found, it is asked for.
    /// </summary>
    private static async Task<byte[]> ClaudeTokenAsync(CommandContext context, CancellationToken ct)
    {
        var executable = Executable(context, AgentKind.ClaudeCode);
        context.Console.MarkupLine("Sign in to the account in the browser that opens. Claude Code then makes a token for it, which goes straight to the sealed copy.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true };
        start.ArgumentList.Add("setup-token");
        string? token = null;
        using (var process = Process.Start(start) ?? throw new CliException("Couldn't start claude."))
        {
            var buffer = new char[1024];
            var seen = new StringBuilder();
            int read;
            while ((read = await process.StandardOutput.ReadAsync(buffer, ct)) > 0)
            {
                seen.Append(buffer, 0, read);
                var text = seen.ToString();
                if (ClaudeTokenPattern().Match(StripAnsi(text)) is { Success: true } match) token = match.Value;
                // Show what it says (the sign-in link above all), never the token.
                context.Host.Out.Write(token is null ? new string(buffer, 0, read) : ClaudeTokenPattern().Replace(new string(buffer, 0, read), "sk-ant-oat…(sealed)"));
                context.Host.Out.Flush();
                if (seen.Length > 64 * 1024) seen.Remove(0, seen.Length - 4096);
            }
            await process.WaitForExitAsync(ct);
        }
        token ??= ReadHidden(context, "Paste the token claude setup-token printed");
        if (!ClaudeTokenPattern().IsMatch(token)) throw new CliException("That isn't a Claude Code token (it starts with sk-ant-oat).");
        return Encoding.UTF8.GetBytes(token);
    }

    /// <summary>
    /// <c>codex login</c> in a fresh home folder of its own, saving to a file, so the sign-in is a separate copy (not this
    /// machine's own Codex login) and is read straight from that file. The folder is deleted afterwards.
    /// </summary>
    private static async Task<(byte[] Secret, string? AccountKey)> CodexAuthFileAsync(CommandContext context, CancellationToken ct)
    {
        var host = context.Host;
        var executable = Executable(context, AgentKind.Codex);
        var folder = Path.Combine(host.HomeDirectory, AgentAccountStore.FolderName, "central", $"capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            context.Console.MarkupLine("Sign in to the account in the browser that opens; come back here when it says you're signed in.");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            foreach (var arg in new[] { "login", "-c", "cli_auth_credentials_store=\"file\"" }) start.ArgumentList.Add(arg);
            start.Environment["CODEX_HOME"] = folder;
            start.Environment.Remove("CODEX_API_KEY");
            start.Environment.Remove("OPENAI_API_KEY");
            using (var process = Process.Start(start) ?? throw new CliException("Couldn't start codex."))
                await process.WaitForExitAsync(ct);
            var auth = Path.Combine(folder, "auth.json");
            if (!File.Exists(auth)) throw new CliException("Codex didn't save a sign-in. Try again, and finish signing in in the browser.");
            var bytes = await File.ReadAllBytesAsync(auth, ct);
            var key = AgentAccountStore.AccountKey(AgentKind.Codex,
                new AgentLocations(host, name => name == "CODEX_HOME" ? folder : host.GetEnvironmentVariable(name)));
            return (bytes, key);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The machines to assign: this one, plus <paramref name="names"/> (comma-separated names or ids), or <c>all</c> for every
    /// machine of this machine's owner.
    /// </summary>
    private static async Task<IReadOnlyList<string>> MachinesAsync(CommandContext context, HttpClient http, string? names, CancellationToken ct)
    {
        var self = context.Settings.Stored.MachineId!;
        if (string.IsNullOrWhiteSpace(names)) return [self];
        var workspace = context.Settings.Stored.WorkspaceId!;
        using var response = await http.GetAsync($"api/w/{Uri.EscapeDataString(workspace)}/machines", ct);
        if (!response.IsSuccessStatusCode) throw new CliException($"Couldn't list the workspace's machines ({(int)response.StatusCode}).");
        var listed = MessageBusJson.Deserialize<IReadOnlyList<MachineInfo>>(await response.Content.ReadAsStringAsync(ct)) ?? [];
        var owner = listed.FirstOrDefault(m => m.MachineId == self)?.OwnerSubjectId;
        if (names.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
            return [.. listed.Where(m => m.OwnerSubjectId == owner).Select(m => m.MachineId).Append(self).Distinct()];
        var chosen = new List<string> { self };
        foreach (var name in names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = listed.FirstOrDefault(m => m.MachineId == name || string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new CliException($"There is no machine named {name} in this workspace.");
            chosen.Add(match.MachineId);
        }
        return chosen.Distinct().ToList();
    }

    private static string Executable(CommandContext context, AgentKind kind)
    {
        var command = AgentKinds.Command(kind);
        return ExecutableLocator.Find(context.Host, command)?.Path
               ?? throw new CliException($"{AgentKinds.DisplayName(kind)} isn't installed here (no '{command}' command was found).");
    }

    private static string ReadHidden(CommandContext context, string prompt)
    {
        context.Host.Out.Write($"{prompt} (it isn't shown): ");
        context.Host.Out.Flush();
        string? value;
        if (!Console.IsInputRedirected && ReferenceEquals(context.Host.In, Console.In))
        {
            var text = new StringBuilder();
            while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
            {
                if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
                else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
            }
            context.Host.Out.WriteLine();
            value = text.ToString();
        }
        else value = context.Host.In.ReadLine();
        return value?.Trim() is { Length: > 0 } typed ? typed : throw new CliException("Nothing was entered.");
    }

    private static string StripAnsi(string text) => AnsiPattern().Replace(text, "");

    [GeneratedRegex(@"sk-ant-oat\d{2}-[A-Za-z0-9_\-]{20,}")]
    private static partial Regex ClaudeTokenPattern();

    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex AnsiPattern();
}
