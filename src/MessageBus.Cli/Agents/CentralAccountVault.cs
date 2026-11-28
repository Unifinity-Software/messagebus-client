using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MessageBus.Cli.Commands;
using MessageBus.Cli.Runner.Agents;
using MessageBus.Cli.Server;
using MessageBus.Contracts.Machines;
using MessageBus.Mcp;

namespace MessageBus.Cli.Agents;

/// <summary>
/// Central agent accounts on this machine (docs/protocol.md, "Central agent accounts"): accounts the service keeps
/// sealed to assigned machines, so no one signs in on each machine. They show up as agents with the account's id, the
/// runner opens its seal for a run, and this machine passes a credential on to machines assigned since.
/// </summary>
internal static class CentralAccountVault
{
    /// <summary>
    /// The central accounts this machine holds, as one agent each (next to the agent's own entry, which must be found),
    /// after sealing each one to the assigned machines that don't have it yet. None when the service doesn't keep central
    /// accounts, this machine isn't enrolled, or the service can't be reached.
    /// </summary>
    internal static async Task<IReadOnlyList<DetectedAgent>> AgentsAsync(CommandContext context, IReadOnlyList<DetectedAgent> scanned, CancellationToken ct)
    {
        try
        {
            if (await OpenAsync(context, ct).ConfigureAwait(false) is not { } opened) return [];
            using var http = opened.Http;
            using var keys = opened.Keys;
            var accounts = await keys.CentralAccountsAsync(ct).ConfigureAwait(false);
            if (accounts.Count == 0) return [];
            var mine = await keys.CentralSealsAsync(ct).ConfigureAwait(false);
            await keys.SealPendingCentralAsync(accounts, mine, ct).ConfigureAwait(false);
            var agents = new List<DetectedAgent>();
            foreach (var account in accounts)
            {
                if (!mine.Any(s => s.AccountId == account.AccountId && s.Version == account.Version)) continue;
                if (scanned.FirstOrDefault(a => a.Kind == account.Kind && a.Account is null) is not { Found: true } own) continue;
                agents.Add(own with
                {
                    Account = account.AccountId, AccountLabel = account.Label, AccountKey = account.AccountKey,
                    SignedIn = true, NotReady = null,
                });
            }
            return agents;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await context.Host.Error.WriteLineAsync($"Couldn't read central accounts: {ex.Message}").ConfigureAwait(false);
            return [];
        }
    }

    /// <summary><paramref name="inventory"/> with the central accounts this machine holds added to its agents.</summary>
    internal static async Task<MachineInventory> WithCentralAsync(CommandContext context, MachineInventory inventory, CancellationToken ct)
    {
        var central = await AgentsAsync(context, inventory.Agents, ct).ConfigureAwait(false);
        return central.Count == 0 ? inventory : inventory with { Agents = [.. inventory.Agents, .. central] };
    }

    /// <summary>The machine's signed client and keys, when it is enrolled and the service keeps central accounts.</summary>
    internal static async Task<(HttpClient Http, MachineKeys Keys)?> OpenAsync(CommandContext context, CancellationToken ct)
    {
        if (context.Settings.Stored is not { WorkspaceId: { } workspace, MachineId: { } machine } || context.Settings.ApiKey is not null) return null;
        var http = ServerConnection.CreateAuthenticatedClient(context.Host, context.Settings, context.Store, "runner");
        if (!await TargetCapabilities.SupportsAsync(http, CentralAccounts.Capability, ct).ConfigureAwait(false))
        {
            http.Dispose();
            return null;
        }
        return (http, new MachineKeys(http, workspace, machine, context.Store.Directory, context.Host.Error, context.Host.Time, context.Store.LoadKeyPem));
    }
}

/// <summary>Opens a central account's credential for one run.</summary>
public interface ICentralCredentials
{
    /// <summary>The variables a run of <paramref name="kind"/> as <paramref name="accountId"/> gets; dispose when the run ends.</summary>
    Task<CentralRunCredential> OpenAsync(string accountId, AgentKind kind, CancellationToken ct);
}

/// <summary>
/// A central account's credential for one run: the variables the agent gets (an empty value unsets one), and, for Codex's
/// <c>auth.json</c>, the folder it lives in for the run. Disposing seals a refreshed file back as a new version and deletes
/// the folder.
/// </summary>
public sealed class CentralRunCredential(IReadOnlyDictionary<string, string> variables, Func<Task>? finish = null) : IAsyncDisposable
{
    /// <summary>The agent's sign-in variables for the run.</summary>
    public IReadOnlyDictionary<string, string> Variables { get; } = variables;

    public async ValueTask DisposeAsync()
    {
        if (finish is not null) await finish().ConfigureAwait(false);
    }
}

/// <summary>Central credentials through the service, for this machine's runner.</summary>
internal sealed class CentralCredentials(CommandContext context) : ICentralCredentials
{
    private const string ClaudeToken = "CLAUDE_CODE_OAUTH_TOKEN";
    private const string CodexAccessToken = "CODEX_ACCESS_TOKEN";

    public async Task<CentralRunCredential> OpenAsync(string accountId, AgentKind kind, CancellationToken ct)
    {
        var opened = await CentralAccountVault.OpenAsync(context, ct).ConfigureAwait(false)
                     ?? throw new CliException("The service doesn't keep central accounts, or this machine isn't enrolled.");
        using var http = opened.Http;
        using var keys = opened.Keys;
        var account = (await keys.CentralAccountsAsync(ct).ConfigureAwait(false)).FirstOrDefault(a => a.AccountId == accountId)
                      ?? throw new CliException($"Account {accountId} was removed, or this machine is no longer assigned to it.");
        // An exclusive account (Codex's auth.json, which refreshes itself) runs one run at a time across its machines.
        var lease = account.Exclusive
            ? await keys.LeaseCentralAsync(accountId, ct).ConfigureAwait(false)
              ?? throw new CliException($"{account.Label} is in use by another run; it runs one at a time.")
            : null;
        byte[]? credential = null;
        try
        {
            // Read after taking the lease, so a version the last run sealed back is the one used.
            var seal = (await keys.CentralSealsAsync(ct).ConfigureAwait(false)).FirstOrDefault(s => s.AccountId == accountId && s.Version >= account.Version)
                       ?? throw new CliException($"This machine has no copy of {account.Label}'s current sign-in yet.");
            credential = await keys.OpenCentralAsync(seal, ct).ConfigureAwait(false);
            var run = For(account with { Version = seal.Version }, kind, credential);
            return lease is null ? run : new CentralRunCredential(run.Variables, async () =>
            {
                try { await run.DisposeAsync().ConfigureAwait(false); }
                finally { await ReleaseAsync(account, lease).ConfigureAwait(false); }
            });
        }
        catch
        {
            if (lease is not null) await ReleaseAsync(account, lease).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (credential is not null) CryptographicOperations.ZeroMemory(credential);
        }
    }

    private async Task ReleaseAsync(CentralAccount account, CentralAccountLease lease)
    {
        try
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if (await CentralAccountVault.OpenAsync(context, cancel.Token).ConfigureAwait(false) is not { } opened) return;
            using var http = opened.Http;
            using var keys = opened.Keys;
            await keys.ReleaseCentralAsync(account.AccountId, lease.LeaseId, cancel.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await context.Host.Error.WriteLineAsync($"Couldn't give {account.Label} back; it frees itself at {lease.Until:t}: {ex.Message}").ConfigureAwait(false);
        }
    }

    private CentralRunCredential For(CentralAccount account, AgentKind kind, byte[] credential)
    {
        var text = Encoding.UTF8.GetString(credential).Trim();
        return (kind, account.Credential) switch
        {
            (AgentKind.ClaudeCode, CentralCredentialKinds.OAuthToken) => new(new Dictionary<string, string>(StringComparer.Ordinal)
                { [ClaudeToken] = text, ["ANTHROPIC_API_KEY"] = "", ["ANTHROPIC_AUTH_TOKEN"] = "" }),
            (AgentKind.ClaudeCode, CentralCredentialKinds.ApiKey) => new(new Dictionary<string, string>(StringComparer.Ordinal)
                { ["ANTHROPIC_API_KEY"] = text, [ClaudeToken] = "", ["ANTHROPIC_AUTH_TOKEN"] = "" }),
            (AgentKind.Codex, CentralCredentialKinds.ApiKey) => new(new Dictionary<string, string>(StringComparer.Ordinal)
                { [CodexAuthentication.CodexKey] = text, [CodexAuthentication.OpenAiKey] = "", [CodexAccessToken] = "" }),
            (AgentKind.Codex, CentralCredentialKinds.AccessToken) => new(new Dictionary<string, string>(StringComparer.Ordinal)
                { [CodexAccessToken] = text, [CodexAuthentication.CodexKey] = "", [CodexAuthentication.OpenAiKey] = "" }),
            (AgentKind.Codex, CentralCredentialKinds.AuthFile) => CodexHome(account, credential),
            _ => throw new CliException($"{account.Label} holds a {account.Credential} credential, which {AgentKinds.DisplayName(kind)} can't use."),
        };
    }

    /// <summary>
    /// Codex reads <c>auth.json</c> from its home folder and refreshes it there, so the run gets a folder of its own under
    /// <c>~/.mbus-accounts</c> (run sandboxes let agents use it) with the account's file and the machine's Codex settings.
    /// A refreshed file goes back to the service, sealed to every assigned machine, as the next version.
    /// </summary>
    private CentralRunCredential CodexHome(CentralAccount account, byte[] credential)
    {
        var host = context.Host;
        var folder = Path.Combine(host.HomeDirectory, AgentAccountStore.FolderName, "central", $"{account.AccountId}-{Guid.NewGuid():N}"[..48]);
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var own = new AgentLocations(host).CodexHome;
        foreach (var name in new[] { "config.toml", "AGENTS.md" })
        {
            var source = Path.Combine(own, name);
            if (File.Exists(source)) File.Copy(source, Path.Combine(folder, name), overwrite: true);
        }
        var authFile = Path.Combine(folder, "auth.json");
        File.WriteAllBytes(authFile, credential);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(authFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var original = SHA256.HashData(credential);
        return new CentralRunCredential(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["CODEX_HOME"] = folder, [CodexAuthentication.CodexKey] = "", [CodexAuthentication.OpenAiKey] = "", [CodexAccessToken] = "",
        }, async () =>
        {
            byte[]? refreshed = null;
            try
            {
                if (File.Exists(authFile) && (refreshed = File.ReadAllBytes(authFile)) is { Length: > 0 }
                    && !SHA256.HashData(refreshed).AsSpan().SequenceEqual(original) && IsCodexAuth(refreshed))
                    await SaveVersionAsync(account, refreshed).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await host.Error.WriteLineAsync($"Couldn't send {account.Label}'s refreshed Codex sign-in back: {ex.Message}").ConfigureAwait(false);
            }
            finally
            {
                if (refreshed is not null) CryptographicOperations.ZeroMemory(refreshed);
                try { Directory.Delete(folder, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Retried by nothing; the folder is under the user's home. */ }
            }
        });
    }

    private async Task SaveVersionAsync(CentralAccount account, byte[] refreshed)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        if (await CentralAccountVault.OpenAsync(context, cancel.Token).ConfigureAwait(false) is not { } opened) return;
        using var http = opened.Http;
        using var keys = opened.Keys;
        var version = account.Version + 1;
        var (seals, _) = await keys.SealCentralAsync(account.AccountId, version, refreshed, account.Machines, cancel.Token).ConfigureAwait(false);
        await keys.PutCentralSealsAsync(account.AccountId, version, seals, cancel.Token).ConfigureAwait(false);
    }

    private static bool IsCodexAuth(byte[] json)
    {
        try { return JsonNode.Parse(json) is JsonObject { } root && root["tokens"] is JsonObject; }
        catch (System.Text.Json.JsonException) { return false; }
    }
}
