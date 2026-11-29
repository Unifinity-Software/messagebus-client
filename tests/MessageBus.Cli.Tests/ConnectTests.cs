using System.Text.Json.Nodes;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Runner;
using Xunit;

namespace MessageBus.Cli.Tests;

/// <summary>Agent detection (<c>mbus connect --rescan</c>) and setup (<c>mbus connect</c>) with fake agent commands.</summary>
public sealed class ConnectTests
{
    [Fact]
    public async Task Aci_scan_reports_a_resource_hint_without_claiming_cloud_authorization()
    {
        using var machine = new TestMachine();
        machine.Env["MBUS_DEPLOYMENT_TARGET"] = "aci";
        const string resource = "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/prototype/providers/Microsoft.ContainerInstance/containerGroups/runner";
        machine.Env["MBUS_AZURE_RESOURCE_ID"] = resource;
        var run = await machine.RunAsync("connect", "--rescan", "--json");
        Assert.Equal(0, run.ExitCode);
        var inventory = MessageBusJson.Deserialize<MachineInventory>(run.Output)!;
        Assert.Equal(DeploymentTarget.Docker, inventory.Target);
        Assert.Equal(DeploymentTarget.AzureContainerInstances, inventory.Deployment?.Target);
        Assert.Equal(resource, inventory.Deployment?.AzureResourceId);
    }

    [Fact]
    public async Task Rescan_reports_found_missing_unconfigured_and_signed_out_agents()
    {
        using var machine = new TestMachine();
        machine.InstallFake("git", new("git version 2.50.1"));
        machine.InstallAgent("claude", "2.1.3 (Claude Code)");
        machine.InstallAgent("codex", "codex-cli 0.50.0");
        // Claude Code: signed in, with mbus as a user MCP server. Codex: no mbus entry, no sign-in.
        machine.WriteHomeFile(".claude.json", """{ "oauthAccount": { "emailAddress": "a@contoso.com" }, "mcpServers": { "mbus": { "command": "mbus", "args": ["mcp"] } } }""");
        machine.WriteHomeFile(".claude/.credentials.json", """{"claudeAiOauth":{"refreshToken":"fixture-refresh"}}""");
        machine.WriteHomeFile(Path.Combine(".codex", "config.toml"), "model = \"gpt-5\"\n[mcp_servers.other]\ncommand = \"other\"\n");
        // the original issue: Claude Code's default is an alias its cached catalog resolves; this Codex has no 'debug models', so its cached catalog counts.
        machine.WriteHomeFile(Path.Combine(".claude", "settings.json"), """{ "model": "opus" }""");
        machine.WriteHomeFile(Path.Combine(".claude", "cache", "model-catalog", "a-cc.json"),
            """{"fetchedAt":1,"catalog":{"surface":"cc","config":{"models":[{"id":"claude-opus-5-5"},{"id":"claude-fable-5-2"}],"provider_alias_targets":{"opus":{"default":"claude-opus-5-5"}}}}}""");
        machine.WriteHomeFile(Path.Combine(".codex", "models_cache.json"), """{"models":[{"slug":"gpt-6.1-sol","visibility":"list","priority":1}]}""");

        var agents = await ScanAsync(machine);

        Assert.Equal(new DetectedAgent
        {
            Kind = AgentKind.ClaudeCode, Found = true, Version = "2.1.3", OnPath = true, McpConfigured = true, SignedIn = true,
            ExecutablePath = agents[AgentKind.ClaudeCode].ExecutablePath, Vendor = "anthropic", DefaultModel = "claude-opus-5-5",
        }, agents[AgentKind.ClaudeCode] with { Models = [] });
        Assert.Equal(["claude-opus-5-5", "claude-fable-5-2"], agents[AgentKind.ClaudeCode].Models);
        Assert.Equal(("gpt-5", false), (agents[AgentKind.Codex].DefaultModel, agents[AgentKind.Codex].ModelsPartial));
        Assert.Equal(["gpt-5", "gpt-6.1-sol"], agents[AgentKind.Codex].Models);
        Assert.Equal((true, "0.50.0", true, false, false),
            (agents[AgentKind.Codex].Found, agents[AgentKind.Codex].Version, agents[AgentKind.Codex].OnPath, agents[AgentKind.Codex].McpConfigured, agents[AgentKind.Codex].SignedIn));
        Assert.False(agents[AgentKind.Copilot].Found);
        Assert.False(agents[AgentKind.OpenCode].Found);
        Assert.False(agents[AgentKind.Antigravity].Found);
    }

    [Fact]
    public async Task Connect_from_the_dashboard_changes_nothing_until_someone_at_the_machine_says_yes()
    {
        using var machine = new TestMachine();
        machine.InstallAgent("claude", "2.1.3 (Claude Code)");
        var claudeJson = machine.WriteHomeFile(".claude.json", """{ "theme": "dark" }""");
        var rescans = 0;
        var ct = TestContext.Current.CancellationToken;
        AgentConnectRequests Requests(string typed, bool terminal) => new(machine.CreateHost(),
            new TerminalConfirmer(new StringReader(typed), TextWriter.Null, terminal, machine.Time), TextWriter.Null, _ =>
            {
                rescans++;
                return Task.CompletedTask;
            });
        bool Connected() => JsonNode.Parse(File.ReadAllText(claudeJson))!["mcpServers"]?["mbus"] is not null;
        var ask = new ConnectAgentRequest { Agent = AgentKind.ClaudeCode, RequestedBy = "Ada Lovelace" };

        // A runner with no terminal (a service, a container) can't ask, so it doesn't change anything.
        Assert.Equal(ConnectAgentStatus.NeedsTerminal, (await Requests("y\n", terminal: false).RequestAsync(ask, ct)).Status);
        Assert.Equal(ConnectAgentStatus.NotInstalled, (await Requests("y\n", true).RequestAsync(ask with { Agent = AgentKind.Codex }, ct)).Status);

        var refused = Requests("n\n", true);
        Assert.Equal(ConnectAgentStatus.Asked, (await refused.RequestAsync(ask, ct)).Status);
        await refused.Pending;
        Assert.False(Connected());

        var allowed = Requests("y\n", true);
        Assert.Equal(ConnectAgentStatus.Asked, (await allowed.RequestAsync(ask, ct)).Status);
        await allowed.Pending;
        Assert.True(Connected());
        Assert.Equal("dark", (string?)JsonNode.Parse(File.ReadAllText(claudeJson))!["theme"]);
        Assert.Equal(1, rescans); // the dashboard hears it is connected
    }

    [Fact]
    public async Task Connect_adds_mbus_to_each_agent_and_keeps_their_other_settings()
    {
        using var machine = new TestMachine();
        machine.InstallAgent("claude", "2.1.3 (Claude Code)");
        machine.InstallAgent("codex", "codex-cli 0.50.0");
        machine.InstallAgent("copilot", "GitHub Copilot CLI 1.0.112.");
        machine.InstallAgent("opencode", "2.3.0");
        machine.InstallAgent("agy", "1.5.14");
        machine.SkillFiles["SKILL.md"] = "---\nname: mbus-orchestrate\n---\n";
        machine.SkillFiles["reference/patterns.md"] = "# Patterns\n";
        var claudeJson = machine.WriteHomeFile(".claude.json", """{ "theme": "dark", "mcpServers": { "other": { "command": "other" } } }""");
        var codexToml = machine.WriteHomeFile(Path.Combine(".codex", "config.toml"),
            "model = \"gpt-5\"\n\n[mcp_servers.mbus]\ncommand = \"old-mbus\"\n\n[mcp_servers.mbus.env]\nX = \"1\"\n\n[mcp_servers.other]\ncommand = \"other\"\n");

        var copilotJson = machine.WriteHomeFile(Path.Combine(".copilot", "mcp-config.json"), """{ "mcpServers": { "playwright": { "type": "local", "command": "npx", "args": [], "tools": ["*"] } } }""");
        // Fresh Antigravity installs leave a 0-byte mcp_config.json; mbus connect handles it cleanly.
        var agyJson = machine.WriteHomeFile(Path.Combine(".gemini", "config", "mcp_config.json"), "");
        // OpenCode 2's own shape (mcp.servers), with a comment, as in an opencode.jsonc it wrote.
        var openCodeJsonc = machine.WriteHomeFile(Path.Combine(".config", "opencode", "opencode.jsonc"), """
            {
              // mine
              "model": "anthropic/claude-sonnet-5-5",
              "mcp": { "servers": { "context7": { "type": "remote", "url": "https://mcp.context7.com/mcp" } } },
            }
            """);

        // Twice: a second connect replaces mbus's entries rather than adding more.
        Assert.Equal(0, (await machine.RunAsync("connect", "--yes")).ExitCode);
        Assert.Equal(0, (await machine.RunAsync("connect", "--yes")).ExitCode);

        var claude = JsonNode.Parse(File.ReadAllText(claudeJson))!;
        Assert.Equal("dark", (string?)claude["theme"]);
        Assert.Equal("other", (string?)claude["mcpServers"]!["other"]!["command"]);
        Assert.Equal(machine.MbusCommand.Command, (string?)claude["mcpServers"]!["mbus"]!["command"]);
        Assert.Equal(["mcp"], claude["mcpServers"]!["mbus"]!["args"]!.AsArray().Select(a => (string?)a));

        var codexLines = File.ReadAllLines(codexToml);
        Assert.Contains("model = \"gpt-5\"", codexLines);
        Assert.Contains("[mcp_servers.other]", codexLines);
        Assert.Single(codexLines, l => l == "[mcp_servers.mbus]");
        Assert.DoesNotContain(codexLines, l => l.Contains("old-mbus") || l.Contains("mcp_servers.mbus.env"));
        Assert.Contains($"command = \"{machine.MbusCommand.Command.Replace("\\", "\\\\")}\"", codexLines);
        Assert.Contains("args = [\"mcp\"]", codexLines);
        Assert.Contains("tool_timeout_sec = 120", codexLines); // Codex's own 60 s would cut a long mbus wait short
        // ...and the local mbus server reads it back, so one call may block for 110 s under Codex, not 55 (the original issue).
        Assert.Equal(110, MessageBus.Mcp.CodexConfig.CallLimitSeconds(Path.Combine(machine.Home, ".codex")));

        // the original issue: Copilot CLI and OpenCode too, each in the shape it reads.
        var copilot = JsonNode.Parse(File.ReadAllText(copilotJson))!["mcpServers"]!;
        Assert.Equal("npx", (string?)copilot["playwright"]!["command"]);
        Assert.Equal(machine.MbusCommand.Command, (string?)copilot["mbus"]!["command"]);
        Assert.Equal(["*"], copilot["mbus"]!["tools"]!.AsArray().Select(a => (string?)a));
        var openCode = JsonNode.Parse(File.ReadAllText(openCodeJsonc))!;
        Assert.Equal("anthropic/claude-sonnet-5-5", (string?)openCode["model"]);
        Assert.Equal("https://mcp.context7.com/mcp", (string?)openCode["mcp"]!["servers"]!["context7"]!["url"]);
        Assert.Equal([machine.MbusCommand.Command, "mcp"], openCode["mcp"]!["servers"]!["mbus"]!["command"]!.AsArray().Select(a => (string?)a));

        var agy = JsonNode.Parse(File.ReadAllText(agyJson))!["mcpServers"]!;
        Assert.Equal(machine.MbusCommand.Command, (string?)agy["mbus"]!["command"]);
        Assert.Equal(["mcp"], agy["mbus"]!["args"]!.AsArray().Select(a => (string?)a));
        Assert.False((bool?)agy["mbus"]!["disabled"]);

        foreach (var skills in new[] { ".claude", ".codex", ".copilot", Path.Combine(".config", "opencode"), Path.Combine(".gemini", "config") }.Select(d => Path.Combine(machine.Home, d, "skills")))
        {
            Assert.True(File.Exists(Path.Combine(skills, "mbus-orchestrate", "SKILL.md")));
            Assert.True(File.Exists(Path.Combine(skills, "mbus-orchestrate", "reference", "patterns.md")));
        }

        var agents = await ScanAsync(machine);
        Assert.True(agents[AgentKind.ClaudeCode].McpConfigured);
        Assert.True(agents[AgentKind.Codex].McpConfigured);
        Assert.True(agents[AgentKind.Copilot].McpConfigured);
        Assert.True(agents[AgentKind.OpenCode].McpConfigured);
        Assert.True(agents[AgentKind.Antigravity].McpConfigured);
    }

    [Fact]
    public async Task Antigravity_connect_rescan_and_model_catalog_parsing()
    {
        using var machine = new TestMachine();
        machine.InstallFake("git", new("git version 2.50.1"));
        machine.InstallAgent("agy", "1.5.14");
        machine.WriteHomeFile(Path.Combine(".gemini", "antigravity-cli", "cache", "onboarding.json"), """{ "onboardingComplete": true }""");
        machine.Env["GEMINI_API_KEY"] = "fixture-key";
        machine.WriteHomeFile(Path.Combine(".gemini", "antigravity-cli", "settings.json"), """{ "model": "Gemini 4 Neon (High)", "modelProvider": "gemini" }""");

        Assert.Equal(0, (await machine.RunAsync("connect", "agy", "--yes")).ExitCode);
        var agents = await ScanAsync(machine);
        var agy = agents[AgentKind.Antigravity];
        Assert.True(agy.Found);
        Assert.Equal("1.5.14", agy.Version);
        Assert.Equal("google", agy.Vendor);
        Assert.True(agy.McpConfigured);
        Assert.True(agy.SignedIn);
        // Without `agy models` output to resolve the display label, a label with spaces is not reported as a --model slug.
        Assert.Null(agy.DefaultModel);

        // When settings.json holds a slug directly, it is reported even without `agy models`.
        machine.WriteHomeFile(Path.Combine(".gemini", "antigravity-cli", "settings.json"), """{ "model": "gemini-4-neon-high" }""");
        var withSlug = (await ScanAsync(machine))[AgentKind.Antigravity];
        Assert.Equal("gemini-4-neon-high", withSlug.DefaultModel);

        // Model catalog parsing resolves display labels back to slugs.
        var parsed = MessageBus.Cli.Agents.ModelCatalog.ParseAntigravityModels(
            "Fetching available models...\ngemini-4-neon-high\tGemini 4 Neon (High)\ngemini-3.8-flash-medium\tGemini 3.8 Flash (Medium)\n");
        Assert.NotNull(parsed);
        Assert.Equal(["gemini-4-neon-high", "gemini-3.8-flash-medium"], parsed.Value.Models);
        Assert.Equal("gemini-4-neon-high", MessageBus.Cli.Agents.ModelCatalog.ResolveAntigravityDefault("Gemini 4 Neon (High)", parsed.Value.Labels));

        Assert.Equal("antigravity", MessageBus.Mcp.LocalTools.AgentKindOf("Antigravity CLI"));
        Assert.Equal("antigravity", MessageBus.Mcp.LocalTools.AgentKindOf("agy"));
    }

    [Fact]
    public async Task Rescan_marks_connected_antigravity_not_ready_when_a_provider_is_unreachable()
    {
        using var machine = new TestMachine
        {
            AntigravityHandler = static () =>
            {
                var playAttempts = 0;
                return new FakeServer().On(HttpMethod.Head, "/", request => request.Uri.Host switch
                {
                    "aicode.googleapis.com" => throw new HttpRequestException("Provider unavailable"),
                    "play.googleapis.com" when Interlocked.Increment(ref playAttempts) == 1 =>
                        throw new HttpRequestException("Transient connection failure"),
                    _ => new(System.Net.HttpStatusCode.ServiceUnavailable),
                });
            },
        };
        machine.InstallFake("git", new("git version 2.50.1"));
        machine.InstallAgent("agy", "1.5.14");
        machine.WriteHomeFile(Path.Combine(".gemini", "antigravity-cli", "cache", "onboarding.json"), """{ "onboardingComplete": true }""");
        machine.Env["GEMINI_API_KEY"] = "fixture-key";
        machine.WriteHomeFile(".gemini/antigravity-cli/settings.json", """{"modelProvider":"gemini"}""");
        Assert.Equal(0, (await machine.RunAsync("connect", "agy", "--yes")).ExitCode);

        var run = await machine.RunAsync("connect", "--rescan", "--json");
        Assert.Equal(0, run.ExitCode);
        var inventory = MessageBusJson.Deserialize<MachineInventory>(run.Output)!;
        var agent = Assert.Single(inventory.Agents, agent => agent.Kind == AgentKind.Antigravity);
        Assert.True(agent.SignedIn);
        Assert.Contains("cannot reach aicode.googleapis.com.", agent.NotReady);
        Assert.DoesNotContain("agent:antigravity", inventory.Capabilities);
    }

    [Fact]
    public async Task Antigravity_inventory_is_gated_by_server_capability_token()
    {
        var fullInventory = new MachineInventory
        {
            MachineId = "m_1", HostName = "box", Os = MachineOs.Windows, Architecture = CpuArchitecture.X64, CliVersion = "1.5.0",
            Capabilities = ["os:windows", "agent:claude-code", "agent:antigravity"],
            Agents =
            [
                new DetectedAgent { Kind = AgentKind.ClaudeCode, Found = true, SignedIn = true, Vendor = "anthropic" },
                new DetectedAgent { Kind = AgentKind.Antigravity, Found = true, SignedIn = true, Vendor = "google" },
            ],
            ScannedAt = DateTimeOffset.UnixEpoch,
        };

        // Server without agentKindAntigravityV1: client omits Antigravity on the first PUT (no 400 retry).
        var legacyBodies = new List<string>();
        using (var legacyHttp = new HttpClient(new CapabilityGatedInventoryHandler(advertisesAntigravity: false, legacyBodies)) { BaseAddress = new Uri("https://bus.example.test/") })
        {
            var runnerClient = new HttpRunnerServiceClient(legacyHttp);
            await runnerClient.InventoryAsync(fullInventory, TestContext.Current.CancellationToken);
        }
        Assert.Single(legacyBodies);
        Assert.DoesNotContain("antigravity", legacyBodies[0], StringComparison.OrdinalIgnoreCase);

        // Server advertising agentKindAntigravityV1: client includes Antigravity on the first PUT.
        var modernBodies = new List<string>();
        using (var modernHttp = new HttpClient(new CapabilityGatedInventoryHandler(advertisesAntigravity: true, modernBodies)) { BaseAddress = new Uri("https://bus.example.test/") })
        {
            var runnerClient = new HttpRunnerServiceClient(modernHttp);
            await runnerClient.InventoryAsync(fullInventory, TestContext.Current.CancellationToken);
        }
        Assert.Single(modernBodies);
        Assert.Contains("antigravity", modernBodies[0], StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CapabilityGatedInventoryHandler(bool advertisesAntigravity, List<string> putBodies) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath.EndsWith("/api/server", StringComparison.Ordinal) == true)
            {
                var caps = advertisesAntigravity ? """["agentKindAntigravityV1"]""" : "[]";
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"product":"messagebus.ai","capabilities":{{caps}}}""", System.Text.Encoding.UTF8, "application/json"),
                };
            }
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            putBodies.Add(body);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task Connect_changes_nothing_unless_the_person_agrees()
    {
        using var machine = new TestMachine();
        machine.InstallAgent("claude", "2.1.3 (Claude Code)");
        machine.Input = "n\n";

        var run = await machine.RunAsync("connect");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(Path.Combine(machine.Home, ".claude.json"), run.Output);
        Assert.False(File.Exists(Path.Combine(machine.Home, ".claude.json")));
    }

    [Fact]
    public async Task An_added_account_is_scanned_as_its_own_agent_with_a_key_shared_by_the_same_account_elsewhere()
    {
        using var machine = new TestMachine();
        machine.InstallFake("git", new("git version 2.50.1"));
        machine.InstallAgent("claude", "2.1.3 (Claude Code)");
        machine.WriteHomeFile(".claude.json", """{ "oauthAccount": { "accountUuid": "account-one" } }""");
        machine.WriteHomeFile(".claude/.credentials.json", """{"claudeAiOauth":{"refreshToken":"fixture-refresh"}}""");

        var added = await machine.RunAsync("account", "add", "claude", "--name", "Max 2", "--no-login");
        Assert.Equal(0, added.ExitCode);
        // Its own login, in its own folder: the same vendor account as the machine's own sign-in here.
        machine.WriteHomeFile(Path.Combine(".mbus-accounts", "claude-code", "max-2", ".claude.json"), """{ "oauthAccount": { "accountUuid": "account-one" } }""");
        machine.WriteHomeFile(".mbus-accounts/claude-code/max-2/.credentials.json", """{"claudeAiOauth":{"refreshToken":"fixture-refresh"}}""");

        var run = await machine.RunAsync("connect", "--rescan", "--json");
        var claude = MessageBusJson.Deserialize<MachineInventory>(run.Output)!.Agents.Where(a => a.Kind == AgentKind.ClaudeCode).ToList();
        Assert.Equal([null, "max-2"], claude.Select(a => a.Account));
        Assert.Equal("Max 2", claude[1].AccountLabel);
        Assert.True(claude[1].SignedIn);
        Assert.NotNull(claude[0].AccountKey);
        Assert.Equal(claude[0].AccountKey, claude[1].AccountKey);
        Assert.DoesNotContain("account-one", run.Output);

        machine.Input = "y\n";
        Assert.Equal(0, (await machine.RunAsync("account", "remove", "Max 2")).ExitCode);
        Assert.False(Directory.Exists(Path.Combine(machine.Home, ".mbus-accounts", "claude-code", "max-2")));
        Assert.Single((await ScanAsync(machine)).Values, a => a.Kind == AgentKind.ClaudeCode);
    }

    private static async Task<Dictionary<AgentKind, DetectedAgent>> ScanAsync(TestMachine machine)
    {
        var run = await machine.RunAsync("connect", "--rescan", "--json");
        Assert.Equal(0, run.ExitCode);
        var inventory = MessageBusJson.Deserialize<MachineInventory>(run.Output)!;
        return inventory.Agents.ToDictionary(a => a.Kind);
    }
}
