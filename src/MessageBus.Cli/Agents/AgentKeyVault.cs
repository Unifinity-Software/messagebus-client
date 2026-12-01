using System.Security.Cryptography;
using System.Text;
using MessageBus.Cli.Commands;
using MessageBus.Cli.Server;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Machines;
using MessageBus.Crypto;
using MessageBus.Mcp;

namespace MessageBus.Cli.Agents;

/// <summary>One agent key this machine uses, opened: the value goes only to its agent's runs.</summary>
/// <param name="KeyId">The key's id (<c>akey_…</c>).</param>
/// <param name="Kind">The agent it is for.</param>
/// <param name="Label">The name an admin gave it.</param>
/// <param name="Version">Its version (goes up when the value is replaced).</param>
/// <param name="GroupId">The group it came through; null when it is assigned to this machine itself.</param>
/// <param name="Value">The opened value.</param>
public sealed record AgentKeyInUse(string KeyId, AgentKind Kind, string Label, int Version, string? GroupId, string Value)
{
    /// <summary>Never the value.</summary>
    public override string ToString() => $"{Label} ({KeyId}, version {Version})";
}

/// <summary>This machine's agent keys as last read (docs/protocol.md, "Agent keys").</summary>
/// <param name="Shared">A shared runner: it uses agent keys only.</param>
/// <param name="Keys">The opened keys, one per agent at most.</param>
public sealed record AgentKeyState(bool Shared, IReadOnlyDictionary<AgentKind, AgentKeyInUse> Keys);

/// <summary>The agent keys the runner holds in memory, read from the service.</summary>
public interface IAgentKeys
{
    /// <summary>The keys as last read; null when the service doesn't keep agent keys (the runner behaves as before them).</summary>
    AgentKeyState? Current { get; }

    /// <summary>Reads the keys again; true when they changed. Never throws for a service it can't reach (it keeps what it had).</summary>
    Task<bool> RefreshAsync(CancellationToken cancellationToken);
}

/// <summary>What agent keys change: which agents count as signed in, and what their runs get.</summary>
public static class AgentKeyRules
{
    /// <summary>Why an agent on a shared runner with no key isn't ready.</summary>
    public const string NoKey = "No agent key assigned. Assign one in Fleet, Agent keys.";

    /// <summary>The agents agent keys are for.</summary>
    public static IReadOnlyList<AgentKind> Keyed { get; } = [AgentKind.ClaudeCode, AgentKind.Codex, AgentKind.Copilot];

    /// <summary>The agent of an <see cref="AgentKeyGrant.Kind"/>; null for one this client doesn't know.</summary>
    public static AgentKind? KindOf(string kind) => kind switch
    {
        AgentKeys.ClaudeCode => AgentKind.ClaudeCode,
        AgentKeys.Codex => AgentKind.Codex,
        AgentKeys.Copilot => AgentKind.Copilot,
        _ => null,
    };

    // Each agent's key variable first, then the other sign-in variables its runs lose when it has a key.
    private static readonly IReadOnlyDictionary<AgentKind, string[]> Variables = new Dictionary<AgentKind, string[]>
    {
        [AgentKind.ClaudeCode] = [AgentKeys.AnthropicApiKey, SignInChecks.ClaudeTokenVariable, "ANTHROPIC_AUTH_TOKEN"],
        [AgentKind.Codex] = [AgentKeys.CodexApiKey, CodexAuthentication.OpenAiKey, "CODEX_ACCESS_TOKEN"],
        [AgentKind.Copilot] = [AgentKeys.CopilotGitHubToken, "GH_TOKEN", "GITHUB_TOKEN"],
    };

    // On a shared runner, the sign-ins of the other agents that a run of one agent mustn't see either. Codex's keys are
    // already removed from every process the runner starts; GH_TOKEN and GITHUB_TOKEN reach repositories, not only Copilot.
    private static readonly IReadOnlyDictionary<AgentKind, string[]> OtherAgents = new Dictionary<AgentKind, string[]>
    {
        [AgentKind.ClaudeCode] = [AgentKeys.AnthropicApiKey, SignInChecks.ClaudeTokenVariable, "ANTHROPIC_AUTH_TOKEN"],
        [AgentKind.Codex] = ["CODEX_ACCESS_TOKEN"],
        [AgentKind.Copilot] = [AgentKeys.CopilotGitHubToken],
    };

    /// <summary>
    /// The sign-in variables a run of <paramref name="kind"/> gets from agent keys (an empty value unsets one), or null when
    /// agent keys don't change its run: no state, or a personal machine with no key for it.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? RunVariables(AgentKeyState? state, AgentKind kind)
    {
        if (state is null || !Variables.TryGetValue(kind, out var own)) return null;
        var key = state.Keys.GetValueOrDefault(kind);
        if (key is null && !state.Shared) return null;
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        if (state.Shared)
        {
            foreach (var (other, names) in OtherAgents)
                if (other != kind) foreach (var name in names) variables[name] = "";
        }
        foreach (var name in own) variables[name] = "";
        if (key is not null) variables[own[0]] = key.Value;
        return variables;
    }

    /// <summary>
    /// <paramref name="inventory"/> as agent keys make it: on a shared runner only the agents' own entries (no accounts),
    /// and an agent with no key not ready; an agent with a key signed in (still only where it is installed).
    /// </summary>
    public static MachineInventory Apply(MachineInventory inventory, AgentKeyState? state)
    {
        if (state is null) return inventory;
        var agents = inventory.Agents.Where(a => !state.Shared || a.Account is null).Select(a => Apply(a, state)).ToList();
        return inventory with
        {
            Agents = agents,
            Capabilities = [.. inventory.Capabilities.Where(c => !c.StartsWith(CapabilityNames.AgentPrefix + ":", StringComparison.Ordinal)),
                .. AgentScanner.AgentCapabilities(agents).Distinct(StringComparer.Ordinal)],
        };
    }

    /// <summary>One agent as agent keys make it (an account entry is left as it is).</summary>
    public static DetectedAgent Apply(DetectedAgent agent, AgentKeyState? state)
    {
        if (state is null || agent.Account is not null || !agent.Found || !Keyed.Contains(agent.Kind)) return agent;
        if (state.Keys.ContainsKey(agent.Kind))
            // Its own sign-in check doesn't count: the key is the sign-in. A problem that isn't about signing in stays.
            return agent.SignedIn ? agent : agent with { SignedIn = true, NotReady = null };
        return state.Shared ? agent with { SignedIn = false, NotReady = NoKey } : agent;
    }

    /// <summary>
    /// Which sign-in each installed agent uses, one line each ("Claude Code: agent key Company Anthropic (through a
    /// group)"), for doctor and the runner's start-up summary.
    /// </summary>
    public static IReadOnlyList<string> Describe(IEnumerable<DetectedAgent> agents, AgentKeyState? state)
    {
        var lines = new List<string>();
        foreach (var agent in agents.Where(a => a.Found))
        {
            var name = AgentScanner.DisplayName(agent.Kind);
            if (agent.Account is { } account)
            {
                var label = agent.AccountLabel ?? account;
                lines.Add(account.StartsWith(CentralAccounts.IdPrefix, StringComparison.Ordinal)
                    ? $"{name}: subscription {label}" : $"{name}: account {label} on this computer");
            }
            else if (state?.Keys.GetValueOrDefault(agent.Kind) is { } key)
            {
                lines.Add($"{name}: agent key {key.Label} ({(key.GroupId is null ? "assigned to this machine" : "through its group")})");
            }
            else if (state is { Shared: true } && Keyed.Contains(agent.Kind))
            {
                lines.Add($"{name}: not ready, no agent key assigned");
            }
            else
            {
                lines.Add(agent.SignedIn ? $"{name}: this computer's sign-in" : $"{name}: not signed in");
            }
        }
        return lines;
    }
}

/// <summary>
/// The last answer about this machine's agent keys, kept in <c>agent-keys.json</c> in the mbus settings folder (owner-only)
/// so a runner that restarts while the service is unreachable still has its keys. It holds only sealed values, which
/// open nowhere but on this machine.
/// </summary>
public sealed class AgentKeyCache(string directory, Action<string, byte[]> writeOwnerOnly)
{
    /// <summary>The file's name.</summary>
    public const string FileName = "agent-keys.json";

    /// <summary>Where it is kept.</summary>
    public string Path { get; } = System.IO.Path.Combine(directory, FileName);

    /// <summary>The last answer; null when there is none or it can't be read.</summary>
    public MachineAgentKeys? Load()
    {
        try { return File.Exists(Path) ? MessageBusJson.Deserialize<MachineAgentKeys>(File.ReadAllText(Path)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Keeps <paramref name="answer"/>.</summary>
    public void Save(MachineAgentKeys answer) => writeOwnerOnly(Path, Encoding.UTF8.GetBytes(MessageBusJson.Serialize(answer)));

    /// <summary>Forgets it.</summary>
    public void Delete()
    {
        try { File.Delete(Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* An old answer is only read while the service can't be reached. */ }
    }
}

/// <summary>
/// Reads this machine's agent keys from the service (<c>GET /api/w/{workspaceId}/agent-keys/mine</c>, signed as the
/// machine) and opens each one with its device key. Nothing is read from a service without <see cref="AgentKeys.Capability"/>.
/// </summary>
/// <param name="createClient">A client that signs as this machine.</param>
/// <param name="workspaceId">The workspace.</param>
/// <param name="machineId">This machine.</param>
/// <param name="loadKeyPem">This machine's device key.</param>
/// <param name="cache">The last answer on disk; null keeps none.</param>
/// <param name="log">Where a failed read is said (once until a read works again).</param>
public sealed class AgentKeyVault(Func<HttpClient> createClient, string workspaceId, string machineId, Func<string?> loadKeyPem,
    AgentKeyCache? cache, TextWriter log) : IAgentKeys
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AgentKeyState? _current;
    private string? _seen;
    private bool _read;
    private bool _failureSaid;

    /// <summary>The vault for <paramref name="context"/>'s machine; null when it isn't enrolled.</summary>
    internal static AgentKeyVault? For(CommandContext context, TextWriter log)
    {
        if (context.Settings is not { Server: not null, Stored: { WorkspaceId: { } workspace, MachineId: { } machine } }) return null;
        // Agent keys are read as the machine (sealed to its device key), also where MBUS_API_KEY is set as well.
        var settings = context.Settings with { ApiKey = null };
        return new AgentKeyVault(() => ServerConnection.CreateAuthenticatedClient(context.Host, settings, context.Store, "runner"),
            workspace, machine, context.Store.LoadKeyPem, context.Store.AgentKeyCache, log);
    }

    /// <inheritdoc />
    public AgentKeyState? Current => Volatile.Read(ref _current);

    /// <inheritdoc />
    public async Task<bool> RefreshAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var before = _seen;
            var (known, answer) = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (!known)
            {
                // The service couldn't be asked: keep what is in memory; at start, the last answer kept on disk.
                if (_read) return false;
                answer = cache?.Load();
            }
            else
            {
                if (answer is null) cache?.Delete();
                else if (Fingerprint(answer) != before) TrySave(answer);
            }
            _read = true;
            Volatile.Write(ref _current, answer is null ? null : await OpenAsync(answer).ConfigureAwait(false));
            _seen = answer is null ? null : Fingerprint(answer);
            return _seen != before;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The service's answer: (true, null) when it keeps no agent keys for this machine; (false, null) when it couldn't be asked.</summary>
    private async Task<(bool Known, MachineAgentKeys? Answer)> ReadAsync(CancellationToken ct)
    {
        try
        {
            using var http = createClient();
            switch (await TargetCapabilities.TrySupportsAsync(http, AgentKeys.Capability, ct).ConfigureAwait(false))
            {
                case false: return (true, null);
                case null: await SayOnceAsync("the service couldn't be reached").ConfigureAwait(false); return (false, null);
            }
            using var response = await http.GetAsync(
                $"api/w/{Uri.EscapeDataString(workspaceId)}/agent-keys/mine?machineId={Uri.EscapeDataString(machineId)}", ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                await SayOnceAsync("the service has none for this machine (404)").ConfigureAwait(false);
                return (true, null);
            }
            if (!response.IsSuccessStatusCode)
            {
                await SayOnceAsync($"the service answered {(int)response.StatusCode}").ConfigureAwait(false);
                return (false, null);
            }
            var answer = MessageBusJson.Deserialize<MachineAgentKeys>(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            _failureSaid = false;
            return (true, answer ?? new MachineAgentKeys());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            await SayOnceAsync(ex.Message).ConfigureAwait(false);
            return (false, null);
        }
    }

    private async Task<AgentKeyState> OpenAsync(MachineAgentKeys answer)
    {
        var keys = new Dictionary<AgentKind, AgentKeyInUse>();
        if (answer.Keys.Count == 0) return new AgentKeyState(answer.Shared, keys);
        using var ring = new DeviceKeyRing(loadKeyPem());
        foreach (var grant in answer.Keys)
        {
            if (AgentKeyRules.KindOf(grant.Kind) is not { } kind || keys.ContainsKey(kind)) continue;
            byte[]? value = null;
            try
            {
                value = AccountSealCrypto.OpenText(grant.Sealed, ring);
                keys[kind] = new AgentKeyInUse(grant.KeyId, kind, grant.Label, grant.Version, grant.GroupId, Encoding.UTF8.GetString(value).Trim());
            }
            catch (CryptographicException ex)
            {
                await log.WriteLineAsync($"Couldn't open the agent key {grant.Label} on this machine: {ex.Message}").ConfigureAwait(false);
            }
            finally
            {
                if (value is not null) CryptographicOperations.ZeroMemory(value);
            }
        }
        return new AgentKeyState(answer.Shared, keys);
    }

    private void TrySave(MachineAgentKeys answer)
    {
        try { cache?.Save(answer); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Only a restart while the service is unreachable needs it. */ }
    }

    private async Task SayOnceAsync(string why)
    {
        if (_failureSaid) return;
        _failureSaid = true;
        await log.WriteLineAsync($"Couldn't read this machine's agent keys: {why}.").ConfigureAwait(false);
    }

    private static string Fingerprint(MachineAgentKeys answer) =>
        $"{answer.Shared}|" + string.Join('|', answer.Keys.OrderBy(k => k.Kind, StringComparer.Ordinal)
            .Select(k => $"{k.Kind}:{k.KeyId}:{k.Version}:{k.GroupId}:{k.Label}"));

    /// <summary>This machine's device key, whatever id the seal names: a seal for another key simply doesn't open.</summary>
    private sealed class DeviceKeyRing(string? pem) : IKeyRing, IDisposable
    {
        private readonly KeyPair? _key = pem is null ? null : KeyPair.FromPem(pem);

        public KeyPair? Find(string keyId) => _key;

        public void Dispose() => _key?.Dispose();
    }
}
