using MessageBus.Cli.Agents;
using MessageBus.Cli.Readiness;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Machines;
using Xunit;

namespace MessageBus.Cli.Tests;

public sealed class AgentReadinessTests
{
    [Theory]
    [InlineData(AgentKind.ClaudeCode, "claude")]
    [InlineData(AgentKind.Codex, "codex")]
    [InlineData(AgentKind.Copilot, "copilot")]
    [InlineData(AgentKind.OpenCode, "opencode")]
    [InlineData(AgentKind.Antigravity, "agy")]
    public async Task Container_and_cli_rescans_require_credentials_and_recover_when_they_appear(AgentKind kind, string command)
    {
        using var machine = new TestMachine();
        machine.InstallFake("git", new("git version 2.50.1"));
        machine.InstallAgent(command, "1.0.0"); // No understood auth status command: exercise local evidence.
        machine.Env["MBUS_SERVER"] = "https://bus.example.test";
        machine.WriteHomeFile(".codex/auth.json", "{}");
        machine.WriteHomeFile(".copilot/config.json", """{"logged_in_users":[]}""");
        machine.WriteHomeFile(".local/share/opencode/auth.json", "{}");
        machine.WriteHomeFile(".gemini/antigravity-cli/cache/onboarding.json", """{"onboardingComplete":false}""");
        var host = new EnvironmentRunnerHostContext(machine.Env.GetValueOrDefault, machine.Home, time: machine.Time) { CopilotModels = TestMachine.NoCopilotService };
        var capability = "agent:" + AgentScanner.KindName(kind);
        var ct = TestContext.Current.CancellationToken;

        async Task AssertScan(bool ready)
        {
            var container = await host.BuildInventoryAsync(2, ct);
            var cli = await AgentScanner.BuildInventoryAsync(machine.CreateHost(), null, null, ct);
            foreach (var inventory in new[] { container, cli })
            {
                var agent = Assert.Single(inventory.Agents, a => a.Kind == kind);
                Assert.True(agent.Found);
                Assert.Equal(ready, agent.SignedIn);
                Assert.Equal(ready, agent.NotReady is null);
                Assert.Equal(ready, inventory.Capabilities.Contains(capability));
                if (!ready) Assert.Contains("rescan", agent.NotReady);
                var log = new StringWriter();
                new RunnerReadiness(log, machine.Time).Scanned(inventory, machine.Env.GetValueOrDefault);
                Assert.Equal(ready && kind != AgentKind.Codex, log.ToString().Contains("Ready to run:", StringComparison.Ordinal));
            }
        }

        await AssertScan(false);
        var doctor = await machine.RunAsync("doctor");
        Assert.Contains("rescan", doctor.Output);
        switch (kind)
        {
            case AgentKind.ClaudeCode: machine.Env["ANTHROPIC_API_KEY"] = "fixture-key"; break;
            case AgentKind.Codex: machine.Env["CODEX_API_KEY"] = "fixture-key"; break;
            case AgentKind.Copilot:
                machine.WriteHomeFile(".copilot/config.json", """{"logged_in_users":[{"login":"test-user","host":"https://github.com"}]}""");
                break;
            case AgentKind.OpenCode:
                machine.WriteHomeFile(".local/share/opencode/auth.json", """{"anthropic":{"type":"api","key":"fixture-key"}}""");
                break;
            case AgentKind.Antigravity:
                machine.WriteHomeFile(".gemini/antigravity-cli/cache/onboarding.json", """{"onboardingComplete":true}""");
                break;
        }
        await AssertScan(true); // Same host, fresh scan; no restart or cached negative result.
    }

    [Theory]
    [InlineData("GH_TOKEN", false, "github_pat_fixture", false)]
    [InlineData("GITHUB_TOKEN", false, "github_pat_fixture", false)]
    [InlineData("GH_TOKEN", true, "github_pat_fixture", true)]
    [InlineData("GITHUB_TOKEN", true, "github_pat_fixture", true)]
    [InlineData("COPILOT_GITHUB_TOKEN", false, "github_pat_fixture", true)]
    [InlineData("COPILOT_GITHUB_TOKEN", false, "gho_fixture", true)]
    [InlineData("COPILOT_GITHUB_TOKEN", false, "ghu_fixture", true)]
    [InlineData("COPILOT_GITHUB_TOKEN", false, "ghp_fixture", false)]
    [InlineData("COPILOT_GITHUB_TOKEN", false, "ghs_fixture", false)]
    [InlineData("COPILOT_GITHUB_TOKEN", false, "invalid", false)]
    public async Task Copilot_uses_only_supported_tokens_that_reach_the_agent(string variable, bool pass, string token, bool ready)
    {
        using var machine = new TestMachine();
        machine.InstallFake("git", new("git version 2.50.1"));
        machine.InstallAgent("copilot", "1.0.114");
        machine.Env[variable] = token;
        if (pass) machine.Env["MBUS_RUNNER_PASS_ENV"] = variable;
        var inventory = await AgentScanner.BuildInventoryAsync(machine.CreateHost(), null, null, TestContext.Current.CancellationToken);
        Assert.Equal(ready, inventory.Agents.Single(a => a.Kind == AgentKind.Copilot).SignedIn);
        Assert.Equal(ready, inventory.Capabilities.Contains("agent:copilot"));

        if (!ready)
        {
            // A missing, scrubbed or unsupported environment token must not hide a device-flow login.
            // Copilot 1.0.112 and later name the list loggedInUsers.
            machine.WriteHomeFile(".copilot/config.json", """{"loggedInUsers":[{"login":"test-user"}]}""");
            var recovered = await AgentScanner.BuildInventoryAsync(machine.CreateHost(), null, null, TestContext.Current.CancellationToken);
            Assert.True(recovered.Agents.Single(a => a.Kind == AgentKind.Copilot).SignedIn);
            Assert.Contains("agent:copilot", recovered.Capabilities);
        }
    }

    [Theory]
    [InlineData(".claude/.credentials.json", "{}")]
    [InlineData(".claude.json", "{\"oauthAccount\":{\"accountUuid\":\"test-account\"}}")]
    public async Task Claude_fallback_accepts_saved_sign_in_when_auth_status_is_unavailable(string file, string json)
    {
        using var machine = new TestMachine();
        machine.InstallAgent("claude", "1.0.0");
        machine.WriteHomeFile(file, json);
        var agent = Assert.Single(await AgentScanner.ScanAsync(machine.CreateHost(), TestContext.Current.CancellationToken), a => a.Found);
        Assert.True(agent.SignedIn);
        Assert.Null(agent.NotReady);
    }

    [Theory]
    [InlineData("fixture-key", "", true)]
    [InlineData("", "fixture-token", true)]
    [InlineData("", " ", false)]
    public async Task OpenCode_wellknown_entries_require_a_key_or_token(string key, string token, bool ready)
    {
        using var machine = new TestMachine();
        machine.InstallAgent("opencode", "1.0.0");
        machine.WriteHomeFile(".local/share/opencode/auth.json", $$"""{"https://provider.example.test":{"type":"wellknown","key":"{{key}}","token":"{{token}}"} }""");
        var agent = Assert.Single(await AgentScanner.ScanAsync(machine.CreateHost(), TestContext.Current.CancellationToken), a => a.Found);
        Assert.Equal(ready, agent.SignedIn);
        Assert.Equal(ready, agent.NotReady is null);
    }

    [Fact]
    public async Task OpenCode_expired_saved_access_token_without_a_refresh_token_is_not_a_sign_in()
    {
        using var machine = new TestMachine();
        machine.InstallAgent("opencode", "1.0.0");
        var ct = TestContext.Current.CancellationToken;
        foreach (var expired in new[] { true, false })
        {
            var expires = machine.Time.GetUtcNow().AddMinutes(expired ? -1 : 1).ToUnixTimeMilliseconds();
            machine.WriteHomeFile(".local/share/opencode/auth.json", $$"""{"anthropic":{"type":"oauth","access":"fixture-access","expires":{{expires}} } }""");
            var found = Assert.Single(await AgentScanner.ScanAsync(machine.CreateHost(), ct), a => a.Found);
            Assert.Equal(!expired, found.SignedIn);
            Assert.Equal(expired, found.NotReady is not null);
        }
    }
}
