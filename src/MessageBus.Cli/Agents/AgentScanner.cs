using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MessageBus.Cli.Connect;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Readiness;
using MessageBus.Contracts.Machines;

namespace MessageBus.Cli.Agents;

/// <summary>One agent as the scan found it, with a caution that doesn't stop it taking work.</summary>
/// <param name="Agent">What is reported to the service.</param>
/// <param name="Warning">Something that may still go wrong (shown by <c>mbus doctor</c>), or null.</param>
internal sealed record AgentScan(DetectedAgent Agent, string? Warning);

/// <summary>Everything the machine scan found: agents and toolchains.</summary>
internal sealed record MachineScan(IReadOnlyList<AgentScan> Agents, IReadOnlyList<ToolStatus> Tools)
{
    /// <summary>git, which every task with a repository needs.</summary>
    public ToolStatus Git => Tools.First(t => t.Name == MachineTools.Git);
}

/// <summary>
/// The read-only machine scan behind <c>mbus login</c>, <c>mbus connect --rescan</c>, <c>mbus doctor</c>
/// and the runner: for each agent, whether it is installed, its version, whether it is on PATH, whether
/// its MCP settings point at <c>mbus</c>, and whether it can use its sign-in from this session (the
/// agent's own status command where it has one, else its saved sign-in or API key variable); and which
/// toolchains work (<see cref="MachineTools"/>). It runs <c>--version</c> and status commands, never a
/// model call; it changes nothing.
/// </summary>
internal static partial class AgentScanner
{
    private sealed record AgentSpec(
        AgentKind Kind,
        string Command,
        string? Vendor,
        Func<AgentLocations, Func<string, string?>, bool> McpConfigured,
        Func<AgentLocations, Func<string, string?>, bool> SignedIn,
        Func<string, SignInEnvironment, CancellationToken, Task<SignInCheck?>>? CheckSignIn = null);

    private static readonly AgentSpec[] Specs =
    [
        new(AgentKind.ClaudeCode, "claude", "anthropic",
            (loc, _) => JsonConfigFile.HasEntry(loc.ClaudeUserConfig, "mcpServers"),
            (loc, env) => HasAny(env, "ANTHROPIC_API_KEY", "CLAUDE_CODE_OAUTH_TOKEN")
                || File.Exists(loc.ClaudeCredentials)
                // macOS keeps the token in the Keychain; the account Claude Code signed in with is in .claude.json everywhere.
                || JsonConfigFile.TryRead(loc.ClaudeUserConfig)?["oauthAccount"] is JsonObject,
            SignInChecks.ClaudeAsync),
        new(AgentKind.Codex, "codex", "openai",
            (loc, _) => CodexTomlConfig.HasMbus(loc.CodexConfig),
            (loc, _) => File.Exists(loc.CodexAuth),
            SignInChecks.CodexAsync),
        new(AgentKind.Copilot, "copilot", "github",
            (loc, _) => JsonConfigFile.HasEntry(loc.CopilotMcpConfig, "mcpServers"),
            (loc, env) => HasAny(env, "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN")
                || JsonConfigFile.TryRead(loc.CopilotConfig)?["logged_in_users"] is JsonArray { Count: > 0 }),
        new(AgentKind.OpenCode, "opencode", null,
            (loc, _) => OpenCodeConfig.HasMbus(loc.OpenCodeConfig),
            (loc, _) => File.Exists(loc.OpenCodeAuth)),
        new(AgentKind.Antigravity, "agy", "google",
            (loc, _) => JsonConfigFile.HasEntry(loc.AntigravityMcpConfig, "mcpServers"),
            IsAntigravitySignedIn),
    ];

    private static bool IsAntigravitySignedIn(AgentLocations loc, Func<string, string?> env)
    {
        if (string.Equals(env("AGY_ADC_AUTH"), "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (JsonConfigFile.TryRead(loc.AntigravityConfig)?["userSettings"] is JsonObject userSettings
            && userSettings["enableAdc"] is JsonValue adc && adc.TryGetValue<bool>(out var adcEnabled) && adcEnabled)
        {
            return true;
        }
        if (HasAny(env, "GEMINI_API_KEY")
            && JsonConfigFile.TryRead(loc.AntigravitySettings)?["modelProvider"] is JsonValue provider
            && provider.TryGetValue<string>(out var providerName)
            && string.Equals(providerName, "gemini", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return JsonConfigFile.TryRead(loc.AntigravityOnboarding)?["onboardingComplete"] is JsonValue onboarded
            && onboarded.TryGetValue<bool>(out var complete) && complete;
    }

    /// <summary>The command each agent kind is started with.</summary>
    public static string CommandFor(AgentKind kind) => Specs.First(s => s.Kind == kind).Command;

    [GeneratedRegex(@"\d+\.\d+(?:\.\d+)?(?:[-+][0-9A-Za-z.\-]+)?")]
    private static partial Regex VersionPattern();

    /// <summary>Scans every agent kind mbus knows, in parallel.</summary>
    public static async Task<IReadOnlyList<DetectedAgent>> ScanAsync(CliHost host, CancellationToken cancellationToken) =>
        [.. (await ScanAgentsAsync(host, cancellationToken).ConfigureAwait(false)).Select(a => a.Agent)];

    /// <summary>
    /// Agents and toolchains, at once. An agent can't take work while git doesn't work (every task with a
    /// repository needs it), so then each found agent is not ready, with git's problem and fix.
    /// </summary>
    public static async Task<MachineScan> ScanMachineAsync(CliHost host, CancellationToken cancellationToken)
    {
        var agents = ScanAgentsAsync(host, cancellationToken);
        var tools = MachineTools.CheckAsync(host.GetEnvironmentVariable, host.HomeDirectory, cancellationToken);
        var scan = new MachineScan(await agents.ConfigureAwait(false), await tools.ConfigureAwait(false));
        if (scan.Git is { Works: false } git)
        {
            var problem = git.Problem ?? "git doesn't work on this machine.";
            scan = scan with
            {
                Agents = [.. scan.Agents.Select(a => a.Agent is { Found: true, NotReady: null } ? a with { Agent = a.Agent with { NotReady = problem } } : a)],
            };
        }
        return scan;
    }

    /// <summary>A full inventory for the service.</summary>
    public static async Task<MachineInventory> BuildInventoryAsync(CliHost host, string? machineId, string? location, CancellationToken cancellationToken)
    {
        var scan = await ScanMachineAsync(host, cancellationToken).ConfigureAwait(false);
        var agents = scan.Agents.Select(a => a.Agent).ToList();
        var os = OperatingSystem.IsWindows() ? MachineOs.Windows : OperatingSystem.IsMacOS() ? MachineOs.MacOs : MachineOs.Linux;
        var capabilities = new List<string>
        {
            CapabilityNames.Format(CapabilityNames.OsPrefix, os == MachineOs.MacOs ? "macos" : os.ToString()),
        };
        capabilities.AddRange(AgentCapabilities(agents, requireSignIn: true));
        capabilities.AddRange(MachineTools.Capabilities(scan.Tools));
        capabilities = [.. capabilities.Distinct(StringComparer.Ordinal)];

        return new MachineInventory
        {
            // Empty until enrollment assigns one; the service fills it from the request's credentials.
            MachineId = machineId ?? "",
            HostName = host.MachineName,
            Os = os,
            OsVersion = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? CpuArchitecture.Arm64 : CpuArchitecture.X64,
            Target = DeploymentTargets.Current(host.GetEnvironmentVariable),
            Deployment = DeploymentTargets.Details(host.GetEnvironmentVariable),
            Location = location,
            CliVersion = CliHost.Version,
            Capabilities = capabilities,
            Agents = agents,
            ScannedAt = host.Time.GetUtcNow(),
        };
    }

    internal static IEnumerable<string> AgentCapabilities(IEnumerable<DetectedAgent> agents, bool requireSignIn) =>
        agents.Where(a => a is { Found: true, NotReady: null } && (!requireSignIn || a.SignedIn))
            .Select(a => CapabilityNames.Format(CapabilityNames.AgentPrefix, KindName(a.Kind)));

    /// <summary>The contract name of an agent kind (<c>claude-code</c>).</summary>
    public static string KindName(AgentKind kind) => kind switch
    {
        AgentKind.ClaudeCode => "claude-code",
        AgentKind.Codex => "codex",
        AgentKind.Copilot => "copilot",
        AgentKind.OpenCode => "opencode",
        AgentKind.Antigravity => "antigravity",
        _ => "custom",
    };

    /// <summary>How people know the agent.</summary>
    public static string DisplayName(AgentKind kind) => kind switch
    {
        AgentKind.ClaudeCode => "Claude Code",
        AgentKind.Codex => "Codex",
        AgentKind.Copilot => "GitHub Copilot CLI",
        AgentKind.OpenCode => "OpenCode",
        AgentKind.Antigravity => "Antigravity CLI",
        _ => "Custom agent",
    };

    private static async Task<IReadOnlyList<AgentScan>> ScanAgentsAsync(CliHost host, CancellationToken cancellationToken)
    {
        var locations = new AgentLocations(host);
        // the original issue: what the runner's agents see, with the sign-ins stored for the runner service.
        var env = new SignInEnvironment(host.GetEnvironmentVariable, Runner.Service.AgentEnvironmentStore.ReadFrom(host.ConfigDirectory));
        var scans = Specs.Select(async spec =>
        {
            var scan = await ScanOneAsync(host, env, locations, spec, cancellationToken).ConfigureAwait(false);
            return AgentAccountStore.Supports(spec.Kind) && scan.Agent.Found
                ? scan with { Agent = scan.Agent with { AccountKey = AgentAccountStore.AccountKey(spec.Kind, locations) } }
                : scan;
        }).ToList();
        // Each account added with mbus account add is scanned as its own agent, in its own settings folder.
        var accounts = new AgentAccountStore(host.ConfigDirectory, host.HomeDirectory);
        foreach (var account in accounts.Load())
        {
            var spec = Specs.First(s => s.Kind == account.Kind);
            var folder = accounts.FolderOf(account);
            var accountEnv = env.ForAccount(account, folder);
            var accountLocations = new AgentLocations(host, accountEnv.Get);
            scans.Add(Task.Run(async () =>
            {
                var scan = await ScanOneAsync(host, accountEnv, accountLocations, spec, cancellationToken).ConfigureAwait(false);
                return scan with
                {
                    Agent = scan.Agent with
                    {
                        Account = account.Id, AccountLabel = account.Label,
                        AccountKey = AgentAccountStore.AccountKey(account.Kind, accountLocations),
                    },
                };
            }, cancellationToken));
        }
        return await Task.WhenAll(scans).ConfigureAwait(false);
    }

    private static async Task<AgentScan> ScanOneAsync(CliHost host, SignInEnvironment env, AgentLocations locations, AgentSpec spec, CancellationToken cancellationToken)
    {
        var located = ExecutableLocator.Find(host, spec.Command);
        if (located is null)
        {
            return new(new DetectedAgent { Kind = spec.Kind, Found = false, Vendor = spec.Vendor }, null);
        }

        if (host.WindowsService is not null)
        {
            var names = Runner.Service.ServiceAgentTokens.For(spec.Kind);
            if (!names.Any(name => env.Stored.ContainsKey(name)))
            {
                var reason = names.Length == 0 ? "This agent has no supported Windows service token configuration."
                    : "No token is configured. Use mbus runner env --save --service.";
                return new(new DetectedAgent
                {
                    Kind = spec.Kind, Found = true, OnPath = located.OnPath, ExecutablePath = located.Path,
                    Vendor = spec.Vendor, SignedIn = false, NotReady = reason,
                }, null);
            }
        }

        string? version = null;
        if (await CommandRunner.RunAsync(located.Path, ["--version"], cancellationToken).ConfigureAwait(false) is { } run)
        {
            var match = VersionPattern().Match(run.Output);
            version = match.Success ? match.Value : null;
            if (version is null && run.ExitCode != 0)
            {
                // cmd.exe ignores a PATH it can't read, so a batch file (npm's codex.cmd) can't find node: installed, but it can't start.
                if (IsBatchFile(located.Path) && CmdPathTooLong(host.GetEnvironmentVariable) is { } length)
                {
                    return new(new DetectedAgent
                    {
                        Kind = spec.Kind, Found = true, OnPath = located.OnPath, ExecutablePath = located.Path,
                        Vendor = spec.Vendor, SignedIn = spec.SignedIn(locations, env.Get),
                        McpConfigured = spec.McpConfigured(locations, host.GetEnvironmentVariable),
                        NotReady = $"Windows can't start {DisplayName(spec.Kind)}: {LongPathProblem(length)}",
                    }, null);
                }
                // A shim that only says the agent isn't installed (VS Code puts a 'copilot' one on PATH).
                return new(new DetectedAgent { Kind = spec.Kind, Found = false, Vendor = spec.Vendor }, null);
            }
        }

        // The agent's own answer when it has a status command; its saved files only when it can't say.
        var checking = spec.CheckSignIn is null ? Task.FromResult<SignInCheck?>(null) : spec.CheckSignIn(located.Path, env, cancellationToken);
        // the original issue: its default model and the models it lists, read alongside the sign-in check.
        var models = await ModelCatalog.ReadAsync(spec.Kind, located.Path, version, locations, env, cancellationToken).ConfigureAwait(false);
        var check = await checking.ConfigureAwait(false);
        if (spec.Kind == AgentKind.OpenCode)
        {
            var settings = OpenCodeSettings.Read(env.Get, host.HomeDirectory, version);
            models = settings.Inventory;
            check = await OpenCodeReadiness.ScanAsync(settings, File.Exists(locations.OpenCodeAuth), cancellationToken,
                host.CreateLocalModelHttpHandler, host.Time).ConfigureAwait(false);
        }
        var configured = spec.McpConfigured(locations, host.GetEnvironmentVariable);
        var agent = new DetectedAgent
        {
            Kind = spec.Kind,
            Found = true,
            Version = version,
            OnPath = located.OnPath,
            ExecutablePath = located.Path,
            McpConfigured = configured,
            SignedIn = check?.SignedIn ?? spec.SignedIn(locations, env.Get),
            NotReady = check?.NotReady,
            Vendor = spec.Vendor,
            DefaultModel = models.Default,
            Models = models.Models,
            ModelsPartial = models.Partial,
        };
        if (agent.Kind == AgentKind.Antigravity && configured)
            agent = await AntigravityReadiness.CheckAsync(agent, host.CreateAntigravityHttpHandler, host.Time, cancellationToken).ConfigureAwait(false);
        return new(agent, check?.Warning);
    }

    /// <summary>The longest environment variable cmd.exe reads; it ignores a longer PATH entirely.</summary>
    internal const int CmdPathLimit = 8191;

    /// <summary>True for a file only cmd.exe runs (<c>.cmd</c>, <c>.bat</c>).</summary>
    internal static bool IsBatchFile(string? path) =>
        path is not null && (path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The length of PATH when it is too long for cmd.exe, else null. This is the PATH every process here gets (the
    /// user PATH added to the system PATH), so it is what an agent's batch file and its own commands would see.
    /// </summary>
    internal static int? CmdPathTooLong(Func<string, string?> getEnvironmentVariable) =>
        getEnvironmentVariable("PATH") is { Length: > CmdPathLimit } path ? path.Length : null;

    /// <summary>What is wrong with a PATH of <paramref name="length"/> characters, and what to do about it.</summary>
    internal static string LongPathProblem(int length) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"your PATH is longer than the command prompt can read ({length:N0} of {CmdPathLimit:N0} characters). Remove folders you no longer need from your user PATH.");

    private static bool HasAny(Func<string, string?> env, params string[] names) =>
        names.Any(name => !string.IsNullOrWhiteSpace(env(name)));
}
