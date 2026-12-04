using System.Net;
using MessageBus.Cli.Runner;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class ActionInventoryTests
{
    [Fact]
    public async Task RescanReportsOnlyAvailableActionsWhenServiceSupportsWorkflows()
    {
        using var cache = new TemporaryBrowserCache();
        var nodeInstalled = true;
        await using var runner = new RunnerHarness(
            environment: new Dictionary<string, string> { ["PLAYWRIGHT_BROWSERS_PATH"] = cache.Path },
            locateCommand: command => command == "node" && nodeInstalled ? "node" : null);
        var workflows = false;
        runner.Service.OnRequest = path => path == "/api/server"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(workflows
                    ? """{"product":"messagebus.ai","capabilities":["workflows"]}"""
                    : """{"product":"messagebus.ai","capabilities":[]}"""),
            }
            : null;

        var browser = Directory.CreateDirectory(Path.Combine(cache.Path, "chromium-1234"));
        Assert.Empty(await ScanAsync());

        workflows = true;
        string[] allActions = ["action:open-pull-request", "action:open-pull-request-repositories-v1", "action:record-walkthrough", "action:run-command", "action:run-command-secrets-v1", "action:run-command-variables-v1"];
        string[] withoutBrowser = ["action:open-pull-request", "action:open-pull-request-repositories-v1", "action:run-command", "action:run-command-secrets-v1", "action:run-command-variables-v1"];
        Assert.Equal(allActions, await ScanAsync());
        Assert.Equal(allActions, await ScanAsync());

        nodeInstalled = false;
        Assert.Equal(withoutBrowser, await ScanAsync());
        nodeInstalled = true;
        browser.Delete();
        Assert.Equal(withoutBrowser, await ScanAsync());

        Directory.CreateDirectory(browser.FullName);
        workflows = false;
        Assert.Empty(await ScanAsync());

        async Task<string[]> ScanAsync()
        {
            await runner.Engine.RescanAsync(TestContext.Current.CancellationToken);
            var inventory = await runner.Service.NextInventoryAsync();
            return [.. inventory.Capabilities.Where(capability => capability.StartsWith("action:", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
        }
    }

    [Fact]
    public async Task Inventory_refreshes_when_runner_secret_names_change()
    {
        var names = new Dictionary<string, string> { ["API_TEST_KEY"] = "fake-not-reported" };
        await using var runner = new RunnerHarness(runnerSecrets: () => names);
        runner.Service.OnRequest = path => path == "/api/server"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"product":"messagebus.ai","capabilities":["workflows"]}"""),
            }
            : null;

        await runner.Engine.RescanAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["API_TEST_KEY"], (await runner.Service.NextInventoryAsync()).SecretNames);
        names.Clear();
        await runner.Engine.HeartbeatAsync();
        Assert.Empty((await runner.Service.NextInventoryAsync()).SecretNames!);
    }

    private sealed class TemporaryBrowserCache : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("mbus-playwright-").FullName;

        public void Dispose() => RunWorkspace.TryDelete(Path);
    }
}
