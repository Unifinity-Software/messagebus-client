using System.ComponentModel;
using System.Diagnostics;
using MessageBus.Attachments.Client;
using MessageBus.Cli.Runner;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

/// <summary>
/// A workflow step leaves out every remote branch's commit when it returns code. Thousands of them overflow a Windows
/// command line (32,767 characters), so they go to git on standard input.
/// </summary>
public sealed class LongGitListTests
{
    [Fact]
    public async Task Thousands_of_excluded_commits_bundle_and_check_only_the_new_work()
    {
        Assert.SkipWhen(CommandLocator.Find("git", Environment.GetEnvironmentVariable, []) is null, "git isn't installed.");
        var ct = TestContext.Current.CancellationToken;
        var repository = Directory.CreateTempSubdirectory("mbus-long-lists-");
        try
        {
            const int published = 5000;
            await Git.RunAsync(repository.FullName, ["init", "--quiet", "--initial-branch=main"], ct);
            await Git.RunAsync(repository.FullName, ["fast-import", "--quiet"], FastImport(published), ct);
            var exclusions = (await Git.RunAsync(repository.FullName, ["rev-list", "refs/heads/main"], ct))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(published, exclusions.Length);
            var publishedTip = await Git.CommitIdAsync(repository.FullName, "refs/heads/main", ct);
            var work = await Git.CommitIdAsync(repository.FullName, "refs/heads/work", ct);

            var bundle = await GitBundles.CreateAsync(repository.FullName, Path.Combine(repository.FullName, "work.bundle"), "refs/heads/work",
                null, usePublishedBaseFallback: false, exclusions, ct);

            Assert.Equal(work, bundle.HeadCommit);
            Assert.Equal(publishedTip, Assert.Single(bundle.Prerequisites));
            Assert.True(await RunCodeReturn.AreExcludedAsync(repository.FullName, bundle.Prerequisites, exclusions, ct));
            Assert.False(await RunCodeReturn.AreExcludedAsync(repository.FullName, [work], exclusions, ct));
        }
        finally
        {
            RunWorkspace.TryDelete(repository.FullName);
        }

        static IEnumerable<string> FastImport(int count)
        {
            for (var i = 1; i <= count; i++)
                foreach (var line in Commit("refs/heads/main", $"Published {i}")) yield return line;
            foreach (var line in Commit("refs/heads/work", "New work", "from refs/heads/main")) yield return line;
        }

        static string[] Commit(string branch, string subject, params string[] from) =>
            [$"commit {branch}", "committer Test <test@example.invalid> 1700000000 +0000", "data <<END", subject, "END", .. from, ""];
    }

    [Fact]
    public void A_git_that_cannot_start_says_why()
    {
        var start = new ProcessStartInfo("git") { ArgumentList = { "bundle", "create", "--quiet" } };

        Assert.Contains("git wasn't found", Git.StartFailure(start, new Win32Exception(2)), StringComparison.Ordinal);
        var tooLong = Git.StartFailure(start, new Win32Exception(OperatingSystem.IsWindows() ? 206 : 7));
        Assert.Contains("command line was too long (3 arguments", tooLong, StringComparison.Ordinal);
    }
}
