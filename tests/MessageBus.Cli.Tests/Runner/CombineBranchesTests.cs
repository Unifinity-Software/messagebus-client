using MessageBus.Attachments.Client;
using MessageBus.Cli.Runner;
using MessageBus.Contracts.Roles;
using MessageBus.Mcp;
using ModelContextProtocol.Protocol;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class CombineBranchesTests
{
    private const string First = "refs/remotes/mbus/first";
    private const string Second = "refs/remotes/mbus/second";
    private const string Third = "refs/remotes/mbus/third";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Publishes_one_branch_with_merges_in_the_requested_order_from_a_detached_checkout()
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync();
        var baseCommit = await fixture.GitAsync("rev-parse", "HEAD");
        await fixture.GitAsync("update-ref", "--no-deref", "HEAD", baseCommit);

        var response = await fixture.CombineAsync(First, Third, Second);
        Assert.False(response.IsError == true, response.StructuredContent?.GetRawText());
        var result = response.StructuredContent!.Value;
        Assert.Equal("combined", result.GetProperty("status").GetString());
        var branch = result.GetProperty("branch").GetString()!;
        var head = result.GetProperty("commit").GetString();
        Assert.Equal(head, await fixture.GitAsync("rev-parse", branch));
        Assert.Equal(await fixture.GitAsync("rev-parse", Second), await fixture.GitAsync("rev-parse", branch + "^2"));
        Assert.Equal(await fixture.GitAsync("rev-parse", Third), await fixture.GitAsync("rev-parse", branch + "^1^2"));
        Assert.Equal(await fixture.GitAsync("rev-parse", First), await fixture.GitAsync("rev-parse", branch + "^1^1"));
        Assert.Equal(baseCommit, await fixture.GitAsync("rev-parse", "HEAD"));
        Assert.Equal("", await fixture.GitAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task Reports_conflicting_input_and_files_without_publishing_a_partial_branch()
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync(conflict: true);
        var refs = await fixture.GitAsync("show-ref");
        File.WriteAllText(Path.Combine(fixture.Workspace.WorkTree, "notes.txt"), "work in progress");

        var response = await fixture.CombineAsync(First, Second, Third);
        Assert.False(response.IsError == true, response.StructuredContent?.GetRawText());
        var result = response.StructuredContent!.Value;
        Assert.Equal("conflict", result.GetProperty("status").GetString());
        Assert.Equal(Third, result.GetProperty("branch").GetString());
        Assert.Equal([First, Second], result.GetProperty("mergedBranches").EnumerateArray().Select(refName => refName.GetString()));
        Assert.Equal("shared notes.txt", Assert.Single(result.GetProperty("files").EnumerateArray()).GetString());
        Assert.Equal(refs, await fixture.GitAsync("show-ref"));
        Assert.Equal("?? notes.txt", await fixture.GitAsync("status", "--porcelain"));
        Assert.Equal("work in progress", File.ReadAllText(Path.Combine(fixture.Workspace.WorkTree, "notes.txt")));
    }

    [Fact]
    public async Task Refuses_revision_expressions_and_forced_calls_from_a_role_without_the_tool()
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync();
        var refs = await fixture.GitAsync("show-ref");
        var invalid = await fixture.CombineAsync(First, Second + "^");
        Assert.True(invalid.IsError);
        Assert.Equal("invalid-input", invalid.StructuredContent!.Value.GetProperty("code").GetString());
        Assert.Equal("branches", invalid.StructuredContent!.Value.GetProperty("field").GetString());

        var forbidden = await fixture.CombineAsync(false, First);
        Assert.True(forbidden.IsError);
        Assert.Equal("forbidden", forbidden.StructuredContent!.Value.GetProperty("code").GetString());
        Assert.Equal(refs, await fixture.GitAsync("show-ref"));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly RunnerHarness _runner = new();
        private readonly ApprovalImpactTests.Harness _server = new();
        internal RunWorkspace Workspace { get; }

        internal Fixture() => Workspace = RunWorkspace.Create(_runner.WorkRoot, "dlv_combine", 1);

        internal async Task InitializeAsync(bool conflict = false)
        {
            Assert.SkipWhen(CommandLocator.Find("git", Environment.GetEnvironmentVariable, []) is null, "git isn't installed.");
            Directory.CreateDirectory(Workspace.WorkTree);
            await GitAsync("init", "--quiet", "--initial-branch=main");
            await Git.RunAsync(Workspace.WorkTree, ["fast-import", "--quiet"],
                [.. Commit("refs/heads/main", 1, "base", "shared notes.txt"),
                    .. Commit(First, 2, "first", "shared notes.txt", ":1"),
                    .. Commit(Second, 3, "second", "second.txt", ":1"),
                    .. Commit(Third, 4, "third", conflict ? "shared notes.txt" : "third.txt", ":1")], Ct);
            await GitAsync("reset", "--hard", "HEAD");
        }

        private static string[] Commit(string branch, int mark, string content, string path, string? parent = null) =>
            [$"commit {branch}", $"mark :{mark}", "committer Tester <test@example.invalid> 1700000000 +0000",
                "data <<END", content, "END", .. parent is null ? Array.Empty<string>() : new[] { "from " + parent },
                $"M 100644 inline {path}", "data <<END", content, "END", ""];

        internal async Task<string> GitAsync(params string[] args) =>
            (await Git.RunAsync(Workspace.WorkTree, RunnerGit.Arguments(args), Ct)).Trim();

        internal Task<CallToolResult> CombineAsync(params string[] branches) => CombineAsync(true, branches);

        internal async Task<CallToolResult> CombineAsync(bool allowed, params string[] branches)
        {
            var delivery = _runner.Task("dlv_combine");
            var request = new RunToolsRequest(Workspace, delivery, new PermissionProfile { Name = "worker" }, launch => launch);
            var options = request.WithRunTools(_server.Options with
            {
                Scope = RunToolScope.For(delivery, Workspace.Root) with { CanCombineBranches = allowed },
            }, git: null);
            await using var tools = new LocalTools(options);
            return await ApprovalImpactTests.CallAsync(tools, RunToolScope.CombineBranches,
                System.Text.Json.JsonSerializer.Serialize(new { branches }));
        }

        public async ValueTask DisposeAsync()
        {
            Workspace.Dispose();
            _server.Dispose();
            await _runner.DisposeAsync();
        }
    }
}
