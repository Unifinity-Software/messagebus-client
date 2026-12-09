using System.Text.Json.Nodes;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Output;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Machines;
using Xunit;

namespace MessageBus.Cli.Tests;

/// <summary>The models each agent CLI reports (the original issue), parsed from what the CLIs wrote, cut down to the fields read.</summary>
public sealed class ModelCatalogTests
{
    // settings.json written by Copilot CLI 1.0.114 running `copilot config model gpt-5.4` in an empty COPILOT_HOME.
    private const string CopilotSettings = """
        {
          "model": "gpt-5.4"
        }
        """;

    [Fact]
    public void Copilot_help_reports_the_wrapped_model_choices_when_the_cli_lists_them()
    {
        // Option excerpts from copilot --help, versions 1.0.0 and 1.0.114 respectively.
        const string listed = """
          --model <model>                     Set the AI model to use (choices:
                                              "claude-sonnet-4.6", "claude-sonnet-4.5",
                                              "claude-haiku-4.5", "claude-opus-4.6",
                                              "claude-opus-4.6-fast", "claude-opus-4.5",
                                              "claude-sonnet-4", "gemini-3-pro-preview",
                                              "gpt-5.4", "gpt-5.3-codex",
                                              "gpt-5.2-codex", "gpt-5.2",
                                              "gpt-5.1-codex-max", "gpt-5.1-codex",
                                              "gpt-5.1", "gpt-5.1-codex-mini",
                                              "gpt-5-mini", "gpt-4.1")
          --mouse [value]                     Enable mouse support in alt screen mode
        """;
        const string unlisted = """
              --model <model>
                  Set the AI model to use (use 'auto' to let Copilot pick
                  automatically)
              --mouse [<value>]
                  Enable mouse support in alt screen mode (on|off)
        """;
        Assert.Equal(
            ["claude-sonnet-4.6", "claude-sonnet-4.5", "claude-haiku-4.5", "claude-opus-4.6", "claude-opus-4.6-fast",
                "claude-opus-4.5", "claude-sonnet-4", "gemini-3-pro-preview", "gpt-5.4", "gpt-5.3-codex",
                "gpt-5.2-codex", "gpt-5.2", "gpt-5.1-codex-max", "gpt-5.1-codex", "gpt-5.1", "gpt-5.1-codex-mini",
                "gpt-5-mini", "gpt-4.1"],
            ModelCatalog.ParseCopilotModels(listed));
        Assert.Null(ModelCatalog.ParseCopilotModels(unlisted));
        Assert.Null(ModelCatalog.ParseCopilotModels(listed[..listed.IndexOf(')')]));
    }

    [Fact]
    public async Task Copilot_reports_its_configured_default_in_inventory_doctor_and_startup()
    {
        using var machine = new TestMachine();
        machine.InstallAgent("copilot", "GitHub Copilot CLI 1.0.114.");
        var home = Path.Combine(machine.Home, "copilot-settings");
        Directory.CreateDirectory(home);
        machine.Env["COPILOT_HOME"] = home;
        File.WriteAllText(Path.Combine(home, "settings.json"), CopilotSettings);

        var scan = await AgentScanner.ScanMachineAsync(machine.CreateHost(), TestContext.Current.CancellationToken);
        var copilot = Assert.Single(scan.Agents, a => a.Agent is { Kind: AgentKind.Copilot, Found: true }).Agent;
        Assert.Equal("gpt-5.4", copilot.DefaultModel);
        Assert.Equal(["gpt-5.4"], copilot.Models);
        Assert.True(copilot.ModelsPartial);

        var doctor = await machine.RunAsync("doctor");
        Assert.Contains("GitHub Copilot CLI models: gpt-5.4 · default: gpt-5.4 · partial", doctor.Output);
        Assert.Contains(RunnerFacts.Agents([copilot], registry: null),
            row => row is { Label: "Models", Value: "gpt-5.4 · default: gpt-5.4 · partial" });
    }

    [Fact]
    public async Task Copilot_that_lists_its_choices_reports_a_complete_catalog_to_the_service_and_doctor()
    {
        using var machine = new TestMachine();
        // copilot --help 1.0.0 (cut to two choices); the configured default isn't one of them, so it leads the list.
        machine.InstallFake("copilot", new("GitHub Copilot CLI 1.0.0."), new Dictionary<string, FakeAnswer>
        {
            ["--help"] = new("""
                  --model <model>                     Set the AI model to use (choices:
                                                      "claude-sonnet-4.5", "gpt-5.1-codex")
                  --mouse [value]                     Enable mouse support in alt screen mode
                """),
        });
        machine.Env["COPILOT_MODEL"] = "custom-model";

        var run = await machine.RunAsync("connect", "--rescan", "--json");
        Assert.Equal(0, run.ExitCode);
        var copilot = JsonNode.Parse(run.Output)!["agents"]!.AsArray().Single(a => (string?)a!["kind"] == "copilot")!;
        Assert.Equal(["custom-model", "claude-sonnet-4.5", "gpt-5.1-codex"], copilot["models"]!.AsArray().Select(m => (string?)m));
        Assert.Equal("custom-model", (string?)copilot["defaultModel"]);
        Assert.False(copilot["modelsPartial"]?.GetValue<bool>() ?? false);

        var doctor = await machine.RunAsync("doctor");
        Assert.Contains("GitHub Copilot CLI models: custom-model, claude-sonnet-4.5, gpt-5.1-codex · default: custom-model" + Environment.NewLine, doctor.Output);
    }

    [Theory]
    [InlineData("1.0.114", "settings.json", " custom-model ", "custom-model")]
    [InlineData("1.0.114", "config.json", null, null)]
    [InlineData("1.0.35", "config.json", null, null)]
    [InlineData("1.0.0", "config.json", " ", "gpt-5.4")]
    public async Task Copilot_prefers_the_environment_and_uses_legacy_config_for_older_versions(
        string version, string settingsFile, string? fromEnv, string? expected)
    {
        using var machine = new TestMachine();
        var env = new SignInEnvironment(name => name == "COPILOT_MODEL" ? fromEnv : null, new Dictionary<string, string>());
        var locations = new AgentLocations(machine.CreateHost(), env.Get);
        Directory.CreateDirectory(locations.CopilotDirectory);
        File.WriteAllText(Path.Combine(locations.CopilotDirectory, settingsFile), CopilotSettings);

        var unavailable = Path.Combine(machine.Bin, "copilot-unavailable");
        var catalog = await ModelCatalog.ReadAsync(AgentKind.Copilot, unavailable, version, locations, env, TestContext.Current.CancellationToken,
            TestMachine.NoCopilotService);

        Assert.Equal(expected, catalog.Default);
        Assert.Equal(expected is null ? [] : new[] { expected }, catalog.Models);
        Assert.True(catalog.Partial);
    }

    /// <summary><c>codex debug models</c> from codex-cli 0.169.0 (first entries; every model has many more fields).</summary>
    private const string CodexDebugModels = """
        {
          "models": [
            { "slug": "gpt-6-astra", "display_name": "GPT-6-Astra", "visibility": "list", "priority": 2, "supported_in_api": true },
            { "slug": "gpt-6.1-sol", "display_name": "GPT-6.1-Sol", "description": "Latest workhorse model for coding and everyday work.",
              "default_reasoning_level": "low", "visibility": "list", "priority": 1, "supported_in_api": true },
            { "slug": "gpt-reserve", "display_name": "GPT-Reserve", "visibility": "hide", "priority": 5, "supported_in_api": true },
            { "slug": "gpt-5.6-luna", "display_name": "GPT-5.6-Luna", "visibility": "list", "priority": 9, "supported_in_api": true },
            { "slug": "codex-auto-review", "display_name": "Codex Auto Review", "visibility": "hide", "priority": 10, "supported_in_api": true }
          ]
        }
        """;

    /// <summary>Claude Code 2.1.325's cached model catalog (<c>~/.claude/cache/model-catalog/…-cc.json</c>), cut down.</summary>
    private const string ClaudeCatalog = """
        {"version":2,"fetchedAt":1794778222303,"staleAt":1794781742125,"catalog":{"surface":"cc","config":{"id":"cc","models":[
          {"id":"claude-opus-5-5","name":"Opus 5.5","short_name":"Opus","section":"main","min_claude_code_version":"2.1.280"},
          {"id":"claude-fable-5-2","name":"Fable 5.2","short_name":"Fable","section":"main","min_claude_code_version":"2.1.290"},
          {"id":"claude-sonnet-5-5","name":"Sonnet 5.5","section":"main"},
          {"id":"claude-opus-4-6","name":"Opus 4.6","section":"overflow"}],
          "provider_alias_targets":{"fable":{"default":"claude-fable-5-2","per_provider":{"gateway":"claude-fable-5"}},
            "opus":{"default":"claude-opus-5-5","per_provider":{"foundry":"claude-opus-4-6"}}}},"state":{}}}
        """;

    [Fact]
    public void Codex_reports_the_models_its_picker_lists_in_its_order()
    {
        Assert.Equal(["gpt-6.1-sol", "gpt-6-astra", "gpt-5.6-luna"], ModelCatalog.ParseCodexModels(CodexDebugModels));
        // An older Codex without the command prints its usage instead: no list, so the report is partial.
        Assert.Null(ModelCatalog.ParseCodexModels("error: unrecognized subcommand 'models'"));
    }

    [Fact]
    public void Claude_code_reports_the_catalog_models_its_version_runs_and_resolves_an_alias_to_one()
    {
        var catalog = ModelCatalog.ParseClaudeCatalog(ClaudeCatalog, "2.1.285")!;
        Assert.Equal(["claude-opus-5-5", "claude-sonnet-5-5", "claude-opus-4-6"], catalog.Models); // Fable needs 2.1.290
        Assert.Equal("claude-fable-5-2[1m]", ModelCatalog.ResolveClaudeAlias("fable[1m]", catalog.Aliases));
        Assert.Equal("claude-opus-4-8", ModelCatalog.ResolveClaudeAlias("claude-opus-4-8", catalog.Aliases));
        // Claude Desktop's catalog sits beside it; only the CLI's counts.
        Assert.Null(ModelCatalog.ParseClaudeCatalog(ClaudeCatalog.Replace("\"surface\":\"cc\"", "\"surface\":\"ccd\"", StringComparison.Ordinal), "2.1.325"));
    }

    [Fact]
    public void A_broken_claude_catalog_reads_as_none()
    {
        // A fetchedAt past what a date can hold, a duplicated key, and plain garbage: no catalog, never an exception.
        Assert.Null(ModelCatalog.ParseClaudeCatalog(ClaudeCatalog.Replace("1794778222303", "99999999999999999", StringComparison.Ordinal), null));
        Assert.Null(ModelCatalog.ParseClaudeCatalog(ClaudeCatalog.Replace("{\"version\":2,", "{\"catalog\":1,", StringComparison.Ordinal), null));
        Assert.Null(ModelCatalog.ParseClaudeCatalog("{\"catalog\":[1,2", null));
    }

    [Fact]
    public async Task Reading_models_that_throws_reports_them_unknown_so_the_scan_goes_on()
    {
        using var machine = new TestMachine();
        var env = new SignInEnvironment(_ => throw new InvalidOperationException("broken"), new Dictionary<string, string>());
        var read = await ModelCatalog.ReadAsync(AgentKind.ClaudeCode, "claude", "2.1.325", new AgentLocations(machine.CreateHost()), env,
            TestContext.Current.CancellationToken);
        Assert.Same(AgentModels.Unknown, read);
    }
}
