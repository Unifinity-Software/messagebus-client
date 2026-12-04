using MessageBus.Cli.Tests.Infrastructure;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class RunnerSecretCommandTests
{
    [Fact]
    public async Task Saves_lists_and_removes_a_secret_without_printing_the_value()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "The CLI test uses a temporary file store or Windows DPAPI.");
        using var machine = new TestMachine { Input = "fake-per-command-secret\n" };

        var set = await machine.RunAsync("runner", "secret", "set", "APP_TEST_PASSWORD", "--stdin");
        Assert.Equal(0, set.ExitCode);
        Assert.Contains("Saved APP_TEST_PASSWORD", set.Output);
        Assert.DoesNotContain("fake-per-command-secret", set.Output + set.Error);

        var list = await machine.RunAsync("runner", "secret", "list");
        Assert.Equal(0, list.ExitCode);
        Assert.Contains("APP_TEST_PASSWORD", list.Output);
        Assert.DoesNotContain("fake-per-command-secret", list.Output + list.Error);

        var removed = await machine.RunAsync("runner", "secret", "remove", "APP_TEST_PASSWORD");
        Assert.Equal(0, removed.ExitCode);
        Assert.Contains("Removed APP_TEST_PASSWORD", removed.Output);
        Assert.DoesNotContain("APP_TEST_PASSWORD", (await machine.RunAsync("runner", "secret", "list")).Output);
    }
}
