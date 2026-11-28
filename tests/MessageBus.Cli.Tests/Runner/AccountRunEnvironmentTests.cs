using MessageBus.Cli.Agents;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Runner.Agents;
using MessageBus.Contracts.Machines;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

/// <summary>A run as an added account (mbus account add) uses that account's own login, whatever token the runner has.</summary>
public sealed class AccountRunEnvironmentTests
{
    [Fact]
    public void A_run_as_an_account_points_at_its_folder_and_drops_tokens_that_would_win_over_its_login()
    {
        var session = new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = "machine-token" };
        var own = new SignInEnvironment(n => session.GetValueOrDefault(n), new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "stored-key" });
        var account = own with { Account = SignInEnvironment.AccountVariables(AgentKind.ClaudeCode, "/home/a/.mbus-accounts/claude-code/max-2") };
        var run = new Dictionary<string, string?> { ["CLAUDE_CODE_OAUTH_TOKEN"] = "machine-token" };

        var env = AgentRun.AgentEnvironment(run, new ClaudeCodeAdapter(), account);

        Assert.Equal("/home/a/.mbus-accounts/claude-code/max-2", env["CLAUDE_CONFIG_DIR"]);
        Assert.Null(env["CLAUDE_CODE_OAUTH_TOKEN"]);
        Assert.Null(env["ANTHROPIC_API_KEY"]);
        // The machine's own agent keeps its token.
        Assert.Equal("stored-key", AgentRun.AgentEnvironment(run, new ClaudeCodeAdapter(), own)["ANTHROPIC_API_KEY"]);
    }
}
