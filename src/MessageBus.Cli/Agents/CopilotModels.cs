using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Cli.Connect;

namespace MessageBus.Cli.Agents;

/// <summary>Where the Copilot model list comes from: the HTTP handler, the OS keyring and the clock. Tests swap in fakes.</summary>
/// <param name="CreateHandler">The handler the Copilot service calls go through.</param>
/// <param name="ReadKeyring">The token `copilot login` saved in the OS keyring for an account (`{host}:{login}`), or null.</param>
/// <param name="Time">Clock for the timeout and the cache's age.</param>
internal sealed record CopilotModelSource(Func<HttpMessageHandler> CreateHandler,
    Func<string, CancellationToken, Task<string?>> ReadKeyring, TimeProvider Time)
{
    /// <summary>The real handler, keyring and clock.</summary>
    public static CopilotModelSource System { get; } = new(CopilotModels.Handler, CopilotKeyring.ReadAsync, TimeProvider.System);

    /// <summary>The lists read before. A copy made with <c>with</c> shares it, so every scan in this process uses one cache.</summary>
    public CopilotModelCache Cache { get; init; } = new();

    /// <summary>mbus's state folder, where the cache is saved; null keeps it in memory only. The scan sets it.</summary>
    public string? StateDirectory { get; init; }
}

/// <summary>
/// The models the signed-in Copilot account can use, read from GitHub's Copilot service. Copilot CLI 1.0.122 has no
/// command that lists them and no longer prints them in `--help`. Its sign-in, HTTP and keychain code is compiled Rust
/// (`prebuilds/*/runtime.node` in its package), so the facts below come from the names and constants in that binary,
/// from its JavaScript (`cli-main.js`) and from the credentials it saves:
/// <list type="bullet">
/// <item>Token: `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, `GITHUB_TOKEN` (the first one set), and only the token types it accepts
/// (`gho_`, `ghu_`, `github_pat_`; it refuses classic `ghp_` tokens). Otherwise the token `copilot login` saved in the
/// OS keyring for the signed-in user: `lastLoggedInUser` (`{host, login}`) in `config.json`, else the first of
/// `loggedInUsers`, in `COPILOT_HOME` or `~/.copilot`.</item>
/// <item>Keyring: service `copilot-cli`, account `{host}:{login}` (`https://github.com:octocat`). On Windows that is the
/// generic credential `{account}.copilot-cli`; versions that used keytar saved `copilot-cli/{account}`. macOS Keychain
/// and Linux Secret Service use the same service and account.</item>
/// <item>Host: the GitHub API for the login host (`api.github.com`, `api.{tenant}.ghe.com`) answers
/// `GET /copilot_internal/user` with `endpoints.api`, the Copilot API for that account (Business and Enterprise plans have
/// their own). Without that answer: `https://api.githubcopilot.com` for github.com, `https://copilot-api.{tenant}.ghe.com`
/// for GHE.com. `COPILOT_API_URL` overrides it; `COPILOT_GH_HOST`, then `GH_HOST`, name the login host of a token
/// from the environment.</item>
/// <item>Models: `GET {api}/models` with `Authorization: Bearer {GitHub token}` (there is no token exchange),
/// `Copilot-Integration-Id: copilot-developer-cli` and `X-GitHub-Api-Version: 2026-09-21`. Each entry of `data` has
/// `id`, `capabilities.type` (`chat` for chat models), `model_picker_enabled` (shown in the picker) and
/// `policy.state`: `enabled`, `disabled` (by an admin) or `unconfigured` (the user must enable it first). Copilot runs a
/// named model only when `model_picker_enabled` is true and its policy is absent or `enabled`; any other answers "Model X is
/// not available". It always accepts `auto` (it picks the model), so `auto` is always reported, and is the default when the
/// configured one isn't listed.</item>
/// </list>
/// Reading the keyring can make macOS or Linux ask the person to allow it, so the list is cached per account
/// (<see cref="CopilotModelCache"/>): the keyring and the service are read only when the saved list is older than
/// <see cref="FreshFor"/>, or on an explicit scan (<see cref="CopilotModelCache.RefreshNext"/>). When reading fails, the
/// last list read (up to <see cref="KeptFor"/> old) is reported again, so models don't vanish for one failed call; with no
/// list read before, the configured default and Copilot's recently used models (`recentModelIds` in `config.json`)
/// as a partial list. A token is never logged, printed, saved or put in a message.
/// </summary>
internal static class CopilotModels
{
    /// <summary>The keyring service `copilot login` saves its token under.</summary>
    internal const string KeyringService = "copilot-cli";

    /// <summary>What Copilot CLI sends as `Copilot-Integration-Id`.</summary>
    internal const string IntegrationId = "copilot-developer-cli";

    /// <summary>What Copilot CLI 1.0.122 sends as `X-GitHub-Api-Version` to the Copilot API.</summary>
    internal const string ApiVersion = "2026-09-21";

    /// <summary>How long a list read from the service is used without reading it again.</summary>
    internal static readonly TimeSpan FreshFor = TimeSpan.FromHours(6);

    /// <summary>How long a list read before stands in when reading fails (as partial once older than <see cref="FreshFor"/>).</summary>
    internal static readonly TimeSpan KeptFor = TimeSpan.FromDays(7);

    /// <summary>After a failed read, how long automatic scans wait before trying the keyring and the service again.</summary>
    internal static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(15);

    /// <summary>Largest answer read; a model list is far smaller.</summary>
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    private static readonly string[] TokenVariables = ["COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"];

    /// <summary>The real handler: no redirects, so the token is never sent to another host.</summary>
    internal static HttpMessageHandler Handler() => new SocketsHttpHandler { AllowAutoRedirect = false };

    /// <summary>
    /// The usable models and `auto` (complete), the list read before when reading fails, or the configured default and
    /// `recentModelIds` (partial) when there is none. A list from the service has the default first: <paramref name="configured"/>
    /// when the list has it, else `auto`. Never throws, except when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    public static async Task<AgentModels> ReadAsync(string? configured, AgentLocations locations, SignInEnvironment env,
        CopilotModelSource source, CancellationToken cancellationToken)
    {
        if (FindAccount(locations, env) is not { } account)
            return new AgentModels(configured, WithDefault(configured, RecentModels(locations.CopilotConfig)), Partial: true);
        var cacheFile = source.StateDirectory is { } directory ? Path.Combine(directory, CopilotModelCache.FileName) : null;
        var now = source.Time.GetUtcNow();
        var lookup = source.Cache.Look(cacheFile, account.Key, now);
        var age = lookup.Saved is { } saved ? now - saved.ReadAt : TimeSpan.MaxValue;
        if (age >= TimeSpan.Zero && age < FreshFor && !lookup.Refresh)
            return Listed(configured, lookup.Saved!.Models, partial: false);
        if (lookup.Refresh || lookup.MayTry)
        {
            var listed = await TryListAsync(account, env, source, cancellationToken).ConfigureAwait(false);
            source.Cache.Record(cacheFile, account.Key, listed, now);
            if (listed is not null) return Listed(configured, listed, partial: false);
        }
        // Reading failed (or failed a moment ago): the list read before, so a passing failure doesn't make models vanish.
        if (lookup.Saved is { } last && age >= TimeSpan.Zero && age < KeptFor)
            return Listed(configured, last.Models, partial: age >= FreshFor);
        return new AgentModels(configured, WithDefault(configured, RecentModels(locations.CopilotConfig)), Partial: true);
    }

    private static async Task<IReadOnlyList<string>?> TryListAsync(CopilotAccount account, SignInEnvironment env,
        CopilotModelSource source, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ModelCatalog.CodexListTimeout, source.Time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            if (await SignInAsync(account, source.ReadKeyring, linked.Token).ConfigureAwait(false) is not { } signIn) return null;
            using var client = new HttpClient(source.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = MaxResponseBytes };
            var api = HttpsUri(env.Get("COPILOT_API_URL"))
                      ?? await AccountApiAsync(client, signIn, linked.Token).ConfigureAwait(false)
                      ?? DefaultApi(signIn.Host);
            if (api is null) return null;
            using var request = Get(new Uri(api, "models"), signIn.Token);
            request.Headers.Add("Copilot-Integration-Id", IntegrationId);
            request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
            using var response = await client.SendAsync(request, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return ParseModels(await response.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null; // the timeout
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null; // HTTP, keyring or anything else: the fallback list
        }
    }

    /// <summary>
    /// The chat models Copilot runs for the account (`model_picker_enabled` true and a policy that is absent or `enabled`),
    /// in the service's order, then `auto`; only `auto` when none is usable. Null when <paramref name="json"/> isn't a model list.
    /// </summary>
    internal static IReadOnlyList<string>? ParseModels(string? json)
    {
        try
        {
            if (TryParse(json) is not JsonObject root || root["data"] is not JsonArray data) return null;
            var models = new List<string>();
            foreach (var model in data.OfType<JsonObject>())
            {
                if (Str(model["id"]) is not { } id || models.Contains(id, StringComparer.Ordinal)) continue;
                if (model["capabilities"] is not JsonObject capabilities || Str(capabilities["type"]) is not "chat") continue;
                if (model["model_picker_enabled"] is not JsonValue picker || !picker.TryGetValue<bool>(out var shown) || !shown) continue;
                if (model["policy"] is JsonObject policy && Str(policy["state"]) is { } state && state != "enabled") continue;
                models.Add(id);
            }
            return WithAuto(models);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or FormatException)
        {
            return null; // duplicate keys, a value of the wrong kind
        }
    }

    /// <summary>The Copilot API base for <paramref name="host"/> when GitHub doesn't say: github.com and GHE.com only.</summary>
    internal static Uri? DefaultApi(Uri host) =>
        IsGitHubCom(host) ? new Uri("https://api.githubcopilot.com/")
        : IsGheCom(host) ? new Uri("https://copilot-api." + host.Host + "/")
        : null;

    /// <summary>The GitHub REST API for <paramref name="host"/>: api.github.com, api.{tenant}.ghe.com, or {host}/api/v3 (GitHub Enterprise Server).</summary>
    internal static Uri GitHubApi(Uri host) =>
        IsGitHubCom(host) ? new Uri("https://api.github.com/")
        : IsGheCom(host) ? new Uri("https://api." + host.Host + "/")
        : new Uri(host, "/api/v3/");

    /// <summary>`endpoints.api` from `/copilot_internal/user`, when it is an https address on a Copilot or GitHub host.</summary>
    private static async Task<Uri?> AccountApiAsync(HttpClient client, CopilotSignIn signIn, CancellationToken cancellationToken)
    {
        try
        {
            using var request = Get(new Uri(GitHubApi(signIn.Host), "copilot_internal/user"), signIn.Token);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var json = TryParse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var api = HttpsUri(json is JsonObject root && root["endpoints"] is JsonObject endpoints ? Str(endpoints["api"]) : null);
            return api is not null && TrustedApiHost(api, signIn.Host) ? api : null;
        }
        catch (Exception e) when (e is HttpRequestException or ArgumentException or InvalidOperationException)
        {
            return null; // no answer: the host's default Copilot API
        }
    }

    // The token goes only to Copilot's own hosts, GHE.com, or the login host's own domain.
    private static bool TrustedApiHost(Uri api, Uri login) =>
        api.Host.Equals("githubcopilot.com", StringComparison.OrdinalIgnoreCase)
        || api.Host.EndsWith(".githubcopilot.com", StringComparison.OrdinalIgnoreCase)
        || IsGheCom(api)
        || api.Host.Equals(login.Host, StringComparison.OrdinalIgnoreCase)
        || api.Host.EndsWith("." + login.Host, StringComparison.OrdinalIgnoreCase);

    private static HttpRequestMessage Get(Uri uri, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("mbus", null));
        return request;
    }

    /// <summary>
    /// The account Copilot would use, in Copilot's order, found without reading the keyring: a token from the environment,
    /// else the signed-in user in config.json. Null when there is none.
    /// </summary>
    private static CopilotAccount? FindAccount(AgentLocations locations, SignInEnvironment env)
    {
        // A different Copilot API can offer different models, so it is part of the cache key.
        var api = HttpsUri(env.Get("COPILOT_API_URL")) is { } custom ? " " + custom : "";
        var variable = TokenVariables.FirstOrDefault(name => !string.IsNullOrWhiteSpace(env.Get(name)));
        var fromEnv = variable is null ? null : env.Get(variable)!.Trim();
        if (Accepted(fromEnv) && LoginHost(env.Get("COPILOT_GH_HOST") ?? env.Get("GH_HOST") ?? "https://github.com") is { } envHost)
            return new CopilotAccount(envHost, envHost.GetLeftPart(UriPartial.Authority) + " env:" + variable + api, fromEnv, null);
        var config = JsonConfigFile.TryRead(locations.CopilotConfig);
        var user = config?["lastLoggedInUser"] as JsonObject
                   ?? ((config?["loggedInUsers"] ?? config?["logged_in_users"]) as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
        if (user is null || LoginHost(Str(user["host"])) is not { } host || Str(user["login"]) is not { } login || login.Any(char.IsWhiteSpace))
            return null;
        var keyringAccount = host.GetLeftPart(UriPartial.Authority) + ":" + login;
        return new CopilotAccount(host, keyringAccount + api, null, keyringAccount);
    }

    /// <summary>The account's token (from the environment, else the keyring) and host; null when there is no accepted token.</summary>
    private static async Task<CopilotSignIn?> SignInAsync(CopilotAccount account,
        Func<string, CancellationToken, Task<string?>> readKeyring, CancellationToken cancellationToken)
    {
        if (account.EnvironmentToken is { } fromEnv) return new CopilotSignIn(account.Host, fromEnv);
        var saved = (await readKeyring(account.KeyringAccount!, cancellationToken).ConfigureAwait(false))?.Trim();
        return Accepted(saved) ? new CopilotSignIn(account.Host, saved!) : null;
    }

    /// <summary>A token type Copilot accepts: OAuth (`gho_`), GitHub App user (`ghu_`) or fine-grained (`github_pat_`).</summary>
    internal static bool Accepted(string? token) =>
        token is { Length: > 8 } && !token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
        && (token.StartsWith("gho_", StringComparison.Ordinal) || token.StartsWith("ghu_", StringComparison.Ordinal)
            || token.StartsWith("github_pat_", StringComparison.Ordinal));

    private static Uri? LoginHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        return HttpsUri(text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text);
    }

    private static Uri? HttpsUri(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Uri.TryCreate(value.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri
            : null;

    private static bool IsGitHubCom(Uri host) => host.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsGheCom(Uri host) => host.Host.EndsWith(".ghe.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Copilot's recently used models (`recentModelIds` in config.json).</summary>
    private static List<string> RecentModels(string configFile) =>
        JsonConfigFile.TryRead(configFile)?["recentModelIds"] is JsonArray recent
            ? [.. recent.Select(Str).OfType<string>().Select(id => id.Trim()).Where(id => id.Length > 0 && !id.Any(char.IsWhiteSpace)).Distinct(StringComparer.Ordinal)]
            : [];

    /// <summary>What Copilot passes when it picks the model itself; it accepts it whatever models the account has.</summary>
    internal const string Auto = "auto";

    private static List<string> WithAuto(IEnumerable<string> models) =>
        [.. models.Where(m => !string.Equals(m, Auto, StringComparison.Ordinal)), Auto];

    /// <summary>A list from the service: `auto` in it, and the default first, the configured one when listed, else `auto`.</summary>
    private static AgentModels Listed(string? configured, IEnumerable<string> models, bool partial)
    {
        var usable = WithAuto(models);
        var model = configured is not null && usable.Contains(configured, StringComparer.Ordinal) ? configured : Auto;
        return new AgentModels(model, WithDefault(model, usable), partial);
    }

    private static List<string> WithDefault(string? configured, IEnumerable<string> models) =>
        configured is null ? [.. models] : [configured, .. models.Where(m => !string.Equals(m, configured, StringComparison.Ordinal))];

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    private static JsonNode? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Who the models are read for: its host, the cache key (host and login, or host and variable name: never the token),
    /// a token from the environment, or the keyring account to read. ToString shows the key only.
    /// </summary>
    private sealed class CopilotAccount(Uri host, string key, string? environmentToken, string? keyringAccount)
    {
        public Uri Host { get; } = host;
        public string Key { get; } = key;
        public string? EnvironmentToken { get; } = environmentToken;
        public string? KeyringAccount { get; } = keyringAccount;
        public override string ToString() => Key;
    }

    /// <summary>A token and its GitHub host. ToString shows the host only, so the token can't end up in a message.</summary>
    private sealed class CopilotSignIn(Uri host, string token)
    {
        public Uri Host { get; } = host;
        public string Token { get; } = token;
        public override string ToString() => Host.ToString();
    }
}

/// <summary>
/// The Copilot model lists read before, per account (host and login, or host and token variable), in memory and in
/// <see cref="FileName"/> in mbus's state folder, so a restarted runner or another mbus command can use them. The file
/// holds model names and when they were read, never a token.
/// </summary>
internal sealed class CopilotModelCache
{
    /// <summary>The file in mbus's state folder.</summary>
    internal const string FileName = "copilot-models.json";

    private const long MaxFileBytes = 1024 * 1024;
    private const int MaxModels = 500;

    private readonly object _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private int _generation;

    /// <summary>A list and when it was read.</summary>
    internal sealed record Saved(DateTimeOffset ReadAt, IReadOnlyList<string> Models);

    /// <summary>The newest list saved for an account, whether this scan must read it again, and whether it may try.</summary>
    internal readonly record struct Lookup(Saved? Saved, bool Refresh, bool MayTry);

    private sealed class Slot
    {
        public Saved? Saved;
        public int Generation;
        public DateTimeOffset? FailedAt;
    }

    /// <summary>
    /// An explicit scan (runner start, the dashboard's rescan, mbus connect --rescan, mbus doctor): the next read of each
    /// account goes to the keyring and the service, whatever the cache holds.
    /// </summary>
    public void RefreshNext()
    {
        lock (_gate) _generation++;
    }

    /// <summary>What the cache holds for <paramref name="key"/>: the newer of the list in memory and the one in <paramref name="file"/>.</summary>
    public Lookup Look(string? file, string key, DateTimeOffset now)
    {
        lock (_gate)
        {
            var slot = _slots.GetValueOrDefault(SlotKey(file, key));
            var fromFile = file is null ? null : ReadFile(file, key);
            var saved = slot?.Saved is { } inMemory && (fromFile is null || inMemory.ReadAt >= fromFile.ReadAt) ? inMemory : fromFile;
            var mayTry = slot?.FailedAt is not { } failed || now - failed >= CopilotModels.RetryAfterFailure || now < failed;
            return new Lookup(saved, (slot?.Generation ?? 0) < _generation, mayTry);
        }
    }

    /// <summary>The result of a read: the list (saved) or null (a failure, remembered so automatic scans wait before trying again).</summary>
    public void Record(string? file, string key, IReadOnlyList<string>? listed, DateTimeOffset now)
    {
        lock (_gate)
        {
            var id = SlotKey(file, key);
            if (!_slots.TryGetValue(id, out var slot)) _slots[id] = slot = new Slot();
            slot.Generation = _generation;
            if (listed is null)
            {
                slot.FailedAt = now;
                return;
            }
            slot.FailedAt = null;
            slot.Saved = new Saved(now, [.. listed]);
            if (file is not null) WriteFile(file, key, slot.Saved, now);
        }
    }

    // One cache can serve several state folders (tests, account folders), so the folder is part of the key.
    private static string SlotKey(string? file, string key) => (file ?? "") + "\n" + key;

    private static Saved? ReadFile(string file, string key) => Parse(Read(file)?["accounts"] as JsonObject, key);

    private static Saved? Parse(JsonObject? accounts, string key)
    {
        try
        {
            if (accounts?[key] is not JsonObject entry) return null;
            if (entry["readAt"] is not JsonValue at || !at.TryGetValue<string>(out var text)
                || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var readAt)) return null;
            if (entry["models"] is not JsonArray list) return null;
            var models = list.Select(m => m is JsonValue v && v.TryGetValue<string>(out var id) ? id : null)
                .Where(id => id is { Length: > 0 } && !id.Any(char.IsWhiteSpace)).Select(id => id!)
                .Distinct(StringComparer.Ordinal).Take(MaxModels).ToList();
            return models.Count == 0 ? null : new Saved(readAt, models);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or FormatException)
        {
            return null; // not the cache's shape: read as no list
        }
    }

    private static void WriteFile(string file, string key, Saved saved, DateTimeOffset now)
    {
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (Path.GetDirectoryName(file) is not { } directory || !Directory.Exists(directory)) return;
            var accounts = new JsonObject();
            // Keep the other accounts' lists that are still worth reusing.
            if (Read(file)?["accounts"] is JsonObject old)
                foreach (var name in old.Select(pair => pair.Key).ToList())
                    if (name != key && Parse(old, name) is { } other && now - other.ReadAt < CopilotModels.KeptFor && other.ReadAt <= now)
                        accounts[name] = Entry(other);
            accounts[key] = Entry(saved);
            File.WriteAllText(temporary, new JsonObject { ["accounts"] = accounts }.ToJsonString());
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Not saved: the list is still kept in memory.
        }
        finally
        {
            try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static JsonObject Entry(Saved saved) => new()
    {
        ["readAt"] = saved.ReadAt.ToString("o", CultureInfo.InvariantCulture),
        ["models"] = new JsonArray([.. saved.Models.Select(m => (JsonNode?)JsonValue.Create(m))]),
    };

    private static JsonObject? Read(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.Exists && info.Length <= MaxFileBytes ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// Reads the token `copilot login` saved in the OS keyring (service <see cref="CopilotModels.KeyringService"/>). Returns
/// null on any failure; the value is never logged.
/// </summary>
internal static class CopilotKeyring
{
    /// <summary>The saved token for <paramref name="account"/> (`{host}:{login}`), or null.</summary>
    public static async Task<string?> ReadAsync(string account, CancellationToken cancellationToken)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return ReadWindows(account);
            if (OperatingSystem.IsMacOS())
                return Output(await CommandRunner.RunAsync("/usr/bin/security",
                    ["find-generic-password", "-s", CopilotModels.KeyringService, "-a", account, "-w"],
                    cancellationToken, ModelCatalog.CodexListTimeout).ConfigureAwait(false));
            if (OperatingSystem.IsLinux())
            {
                // keyring-rs names the attribute username; keytar, which older Copilot versions used, names it account.
                foreach (var attribute in new[] { "username", "account" })
                {
                    if (Output(await CommandRunner.RunAsync("secret-tool", ["lookup", "service", CopilotModels.KeyringService, attribute, account],
                            cancellationToken, ModelCatalog.CodexListTimeout).ConfigureAwait(false)) is { } token)
                        return token;
                }
            }
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    private static string? Output(CommandResult? run) =>
        run is { ExitCode: 0 } && run.Output.Trim() is { Length: > 0 } text ? text : null;

    private static string? ReadWindows(string account)
    {
        // Copilot's own credential first, then the keytar name older versions saved.
        foreach (var target in new[] { account + "." + CopilotModels.KeyringService, CopilotModels.KeyringService + "/" + account })
        {
            if (!CredRead(target, CredTypeGeneric, 0, out var pointer)) continue;
            try
            {
                var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
                if (credential.CredentialBlobSize <= 0 || credential.CredentialBlob == IntPtr.Zero) continue;
                var blob = new byte[credential.CredentialBlobSize];
                Marshal.Copy(credential.CredentialBlob, blob, 0, blob.Length);
                var token = Decode(blob);
                Array.Clear(blob);
                if (CopilotModels.Accepted(token)) return token;
            }
            finally
            {
                CredFree(pointer);
            }
        }
        return null;
    }

    /// <summary>keyring-rs stores the secret as UTF-16, keytar as UTF-8.</summary>
    internal static string Decode(byte[] blob)
    {
        var utf16 = blob.Length % 2 == 0 && blob.Length > 0;
        for (var i = 1; utf16 && i < blob.Length; i += 2) utf16 = blob[i] == 0;
        return (utf16 ? Encoding.Unicode : Encoding.UTF8).GetString(blob).Trim();
    }

    private const int CredTypeGeneric = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public int Flags;
        public int Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr buffer);
}
