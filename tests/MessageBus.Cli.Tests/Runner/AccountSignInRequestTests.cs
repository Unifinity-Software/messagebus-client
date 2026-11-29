using MessageBus.Cli.Runner;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Runner;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class AccountSignInRequestTests
{
    private sealed class FakeWindow(bool available = true) : ITerminalWindow
    {
        public List<(string Executable, IReadOnlyList<string> Arguments)> Opened { get; } = [];
        public bool Available => available;
        public void Open(string executable, IReadOnlyList<string> arguments) => Opened.Add((executable, arguments));
    }

    [Fact]
    public async Task Add_account_from_the_dashboard_opens_one_window_running_the_central_sign_in()
    {
        using var machine = new TestMachine();
        machine.InstallAgent("claude", "2.1.3 (Claude Code)");
        var ct = TestContext.Current.CancellationToken;
        var window = new FakeWindow();
        var requests = new AccountSignInRequests(machine.CreateHost(), window);
        var ask = new AccountSignInRequest { Agent = AgentKind.ClaudeCode, Label = "Max 2 & co", Machines = ["mch_a", "mch_b"], RequestedBy = "Ada Lovelace" };

        var result = await requests.RequestAsync(ask, ct);

        Assert.Equal(AccountSignInStatus.Opened, result.Status);
        var (_, arguments) = Assert.Single(window.Opened);
        // The name is one argument, never part of a command line a shell reads.
        Assert.Equal(["account", "add", "claude", "--central", "--name", "Max 2 & co", "--machines", "mch_a,mch_b", "--from-dashboard"],
            arguments.SkipWhile(a => a != "account").ToArray());

        Assert.Equal(AccountSignInStatus.NotInstalled, (await requests.RequestAsync(ask with { Agent = AgentKind.Codex }, ct)).Status);
        Assert.Equal(AccountSignInStatus.Unsupported, (await requests.RequestAsync(ask with { Label = "two\nlines" }, ct)).Status);
        Assert.Equal(AccountSignInStatus.Unsupported, (await requests.RequestAsync(ask with { Machines = ["mch a;rm"] }, ct)).Status);
        Assert.Equal(AccountSignInStatus.Unsupported,
            (await new AccountSignInRequests(machine.CreateHost(), new FakeWindow(available: false)).RequestAsync(ask, ct)).Status);
        Assert.Single(window.Opened);
    }

    [Fact]
    public void A_mac_window_quotes_each_argument_for_the_shell() =>
        Assert.Equal("'it'\\''s; rm -rf ~'", SystemTerminalWindow.ShellQuote("it's; rm -rf ~"));
}
