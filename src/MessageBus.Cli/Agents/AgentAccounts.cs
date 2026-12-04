using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MessageBus.Cli.Connect;
using MessageBus.Cli.Runner.Agents;
using MessageBus.Contracts.Machines;

namespace MessageBus.Cli.Agents;

/// <summary>One more account of a coding agent on this machine, added with <c>mbus account add</c>.</summary>
/// <param name="Id">Its id on this machine, from its name (<c>max-2</c>); unique per kind.</param>
/// <param name="Kind">Claude Code or Codex.</param>
/// <param name="Label">The name its owner gave it (<c>Max 2</c>).</param>
/// <param name="AddedAt">When it was added.</param>
internal sealed record AgentAccount(string Id, AgentKind Kind, string Label, DateTimeOffset AddedAt);

/// <summary>
/// The extra accounts of Claude Code and Codex this machine runs as. Each account is the agent's own settings folder in
/// its own place (<c>CLAUDE_CONFIG_DIR</c>, <c>CODEX_HOME</c>), signed in with the agent's own login, so its credentials
/// never leave the machine and nothing is swapped under a running agent. The list lives in mbus's settings folder; the
/// folders under <c>~/.mbus-accounts</c>, a hidden folder of the home folder that run sandboxes let agents use like
/// <c>~/.claude</c> and <c>~/.codex</c>.
/// </summary>
internal sealed partial class AgentAccountStore(string configDirectory, string homeDirectory, Action<string, byte[]>? write = null)
{
    /// <summary>The list, in mbus's settings folder.</summary>
    public const string FileName = "agent-accounts.json";

    /// <summary>Where the accounts' folders are, under the home folder.</summary>
    public const string FolderName = ".mbus-accounts";

    /// <summary>Most accounts one machine keeps.</summary>
    public const int MaxAccounts = 20;

    private static readonly object Gate = new();
    private string FilePath => Path.Combine(configDirectory, FileName);

    /// <summary>The kinds that can have more accounts: those whose settings folder moves with one variable.</summary>
    public static bool Supports(AgentKind kind) => kind is AgentKind.ClaudeCode or AgentKind.Codex;

    /// <summary>The variable that points the agent at an account's folder.</summary>
    public static string Variable(AgentKind kind) => kind switch
    {
        AgentKind.ClaudeCode => "CLAUDE_CONFIG_DIR",
        AgentKind.Codex => "CODEX_HOME",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only Claude Code and Codex have more accounts."),
    };

    /// <summary>The accounts, in the order they were added; none when there is no list or it can't be read.</summary>
    public IReadOnlyList<AgentAccount> Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return [];
                return (JsonSerializer.Deserialize(File.ReadAllBytes(FilePath), AccountJsonContext.Default.ListAgentAccount) ?? [])
                    .Where(a => a is not null && Supports(a.Kind) && IdPattern().IsMatch(a.Id ?? ""))
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return []; }
        }
    }

    /// <summary>The account's settings folder.</summary>
    public string FolderOf(AgentAccount account) => Path.Combine(homeDirectory, FolderName, AgentKinds.Name(account.Kind), account.Id);

    /// <summary>The account <paramref name="nameOrId"/> of <paramref name="kind"/> (any kind when null), by id or name.</summary>
    public AgentAccount? Find(string nameOrId, AgentKind? kind = null) =>
        Load().FirstOrDefault(a => (kind is null || a.Kind == kind)
            && (a.Id == nameOrId.Trim() || string.Equals(a.Label, nameOrId.Trim(), StringComparison.OrdinalIgnoreCase)));

    /// <summary>Adds an account named <paramref name="label"/> and creates its folder (empty until its login).</summary>
    public AgentAccount Add(AgentKind kind, string label, DateTimeOffset now)
    {
        if (!Supports(kind)) throw new CliException("Only Claude Code and Codex can have more accounts.");
        label = label.Trim();
        if (label.Length is 0 or > 40) throw new CliException("Give the account a name of 1 to 40 characters, such as Max 2.");
        lock (Gate)
        {
            var all = Load().ToList();
            if (all.Count >= MaxAccounts) throw new CliException($"A machine can have up to {MaxAccounts} accounts. Remove one with mbus account remove.");
            if (all.Any(a => a.Kind == kind && string.Equals(a.Label, label, StringComparison.OrdinalIgnoreCase)))
                throw new CliException($"There is already a {AgentKinds.DisplayName(kind)} account named {label}.");
            var slug = Slug(label);
            var id = slug;
            for (var n = 2; all.Any(a => a.Kind == kind && a.Id == id); n++) id = $"{slug}-{n}";
            var account = new AgentAccount(id, kind, label, now);
            all.Add(account);
            Save(all);
            Directory.CreateDirectory(FolderOf(account));
            return account;
        }
    }

    /// <summary>Removes the account from the list and deletes its folder, its sign-in included.</summary>
    public bool Remove(AgentAccount account)
    {
        lock (Gate)
        {
            var all = Load().ToList();
            if (all.RemoveAll(a => a.Kind == account.Kind && a.Id == account.Id) == 0) return false;
            Save(all);
        }
        try { if (Directory.Exists(FolderOf(account))) Directory.Delete(FolderOf(account), recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The list no longer names it; the folder is harmless. */ }
        return true;
    }

    /// <summary><paramref name="env"/> with the agent pointed at <paramref name="account"/>'s folder.</summary>
    public Func<string, string?> EnvironmentFor(AgentAccount account, Func<string, string?> env)
    {
        var variable = Variable(account.Kind);
        var folder = FolderOf(account);
        return name => name == variable ? folder : env(name);
    }

    /// <summary>
    /// A one-way hash of the vendor account the agent's settings folder is signed in to, the same on every machine: Claude
    /// Code's <c>oauthAccount.accountUuid</c> in <c>.claude.json</c>, Codex's <c>tokens.account_id</c> in <c>auth.json</c>.
    /// Null when the settings don't name one (an API key, no sign-in yet).
    /// </summary>
    public static string? AccountKey(AgentKind kind, AgentLocations locations)
    {
        var id = kind switch
        {
            AgentKind.ClaudeCode => Text(JsonConfigFile.TryRead(locations.ClaudeUserConfig)?["oauthAccount"]?["accountUuid"]),
            AgentKind.Codex => Text(JsonConfigFile.TryRead(locations.CodexAuth)?["tokens"]?["account_id"]),
            _ => null,
        };
        if (id is null) return null;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"messagebus.ai account v1\n{AgentKinds.Name(kind)}\n{id}"));
        return Convert.ToHexStringLower(bytes)[..32];
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    private void Save(List<AgentAccount> all)
    {
        Configuration.DurableProfileFile.CreatePrivateDirectory(configDirectory);
        var json = JsonSerializer.SerializeToUtf8Bytes(all, AccountJsonContext.Default.ListAgentAccount);
        if (write is not null) write(FilePath, json);
        else File.WriteAllBytes(FilePath, json);
    }

    private static string Slug(string label)
    {
        var slug = SlugPattern().Replace(label.ToLowerInvariant(), "-").Trim('-');
        return slug.Length == 0 ? "account" : slug.Length > 32 ? slug[..32].TrimEnd('-') : slug;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex SlugPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,40}$")]
    private static partial Regex IdPattern();
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(List<AgentAccount>))]
internal partial class AccountJsonContext : JsonSerializerContext;
