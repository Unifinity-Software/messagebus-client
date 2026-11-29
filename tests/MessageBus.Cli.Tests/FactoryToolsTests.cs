using System.Net;
using System.Text.Json;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Mcp;
using MessageBus.Mcp;
using ModelContextProtocol.Protocol;
using Xunit;

namespace MessageBus.Cli.Tests;

/// <summary>The local list_factories tool.</summary>
public sealed class FactoryToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task List_factories_is_listed_only_when_the_service_has_factories_and_marks_viewers(bool supported)
    {
        using var machine = new TestMachine();
        machine.Server.On(HttpMethod.Get, "/api/server", _ => Json(supported
                ? """{"product":"messagebus.ai","capabilities":["factoriesV1"]}"""
                : """{"product":"messagebus.ai","capabilities":[]}"""))
            .On(HttpMethod.Get, "/api/w/ws_test/factories", _ => Json("""
                [{"id":"fac_default","name":"Main","isDefault":true,"repositories":[],"releaseOrder":[],"role":"editor"},
                 {"id":"fac_shop","name":"Shop","isDefault":false,"repositories":[{"platform":"github","repository":"acme/shop","kind":"app","testsFor":[]}],"role":"viewer"}]
                """));
        using var http = new HttpClient(machine.Server, disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url) };
        await using var tools = new LocalTools(new LocalServerOptions
        {
            Http = http, Links = http, WorkspaceId = "ws_test", ConfigDirectory = machine.Home,
            Input = Stream.Null, Output = Stream.Null, Time = machine.Time,
        });

        Assert.Equal(supported, (await tools.ListToolsAsync(null, Ct)).Any(tool => tool.Name == McpToolNames.ListFactories));
        var call = await tools.CallAsync("test", McpToolNames.ListFactories, new Dictionary<string, JsonElement>(), Ct);
        if (!supported)
        {
            Assert.Equal(McpErrorCodes.Unsupported, Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<ListFactoriesResult>(call)).Error.Code);
            return;
        }
        var factories = McpToolCatalog.ReadResult<ListFactoriesResult>(call).Factories;
        Assert.Equal([("Main", true), ("Shop", false)], factories.Select(f => (f.Name, f.CanStartWork)));
        Assert.Equal("acme/shop", Assert.Single(factories[1].Repositories).Repository);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
    };
}
