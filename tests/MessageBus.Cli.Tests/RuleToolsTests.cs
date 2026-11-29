using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Cli.Tests.Runner;
using MessageBus.Contracts.Http;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Runner;
using MessageBus.Mcp;
using ModelContextProtocol.Protocol;
using Xunit;

namespace MessageBus.Cli.Tests;

/// <summary>The rule book tools, and a workflow step's values and applied rules on settle.</summary>
public sealed class RuleToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rule_tools_and_rulesApplied_are_listed_only_when_the_service_has_a_rule_book(bool supported)
    {
        using var machine = new TestMachine();
        SetCapability(machine, supported);
        using var http = Client(machine);
        await using var tools = Tools(machine, http);

        var listed = await tools.ListToolsAsync(null, Ct);

        Assert.Equal(supported, listed.Any(tool => tool.Name == McpToolNames.RulesSearch));
        Assert.Equal(supported, listed.Any(tool => tool.Name == McpToolNames.RulesPropose));
        var result = Assert.Single(listed, tool => tool.Name == McpToolNames.Settle).InputSchema.GetProperty("properties").GetProperty("result").GetProperty("properties");
        Assert.True(result.TryGetProperty("outputs", out _));
        Assert.Equal(supported, result.TryGetProperty("rulesApplied", out _));
        if (!supported)
        {
            var call = await Call(tools, McpToolNames.RulesSearch, """{"query":"flaky"}""");
            var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<RulesSearchResult>(call));
            Assert.Equal(McpErrorCodes.Unsupported, error.Error.Code);
            Assert.All(machine.Server.Requests, request => Assert.Equal("/api/server", request.Uri.AbsolutePath));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_and_propose_use_the_agent_rule_routes(bool tidyUp)
    {
        using var machine = new TestMachine();
        SetCapability(machine, true);
        machine.Server
            .On(HttpMethod.Get, "/api/w/ws_test/agent-rules/search", _ => Json("""
                [{"id":"rul_test","version":2,"state":"active","kind":"known-issue","title":"Flaky login test","text":"Retry it once.",
                  "scope":{"repo":"gh:owner/repo"},"tags":["tests"],"updatedBy":"usr_test","source":"person","uses":3,"unused":false}]
                """))
            .On(HttpMethod.Post, "/api/w/ws_test/agent-rules/proposals", _ => Json("""
                {"id":"rpr_test","action":"add","state":"pending","ruleIds":[],"source":"agent","proposedBy":"agt_test",
                 "proposedAt":"2026-01-01T00:00:00Z","current":[]}
                """, HttpStatusCode.Created));
        using var http = Client(machine);
        await using var tools = Tools(machine, http);

        var found = McpToolCatalog.ReadResult<RulesSearchResult>(await Call(tools, McpToolNames.RulesSearch,
            """{"query":"login test","tags":["tests"," ci "],"kind":"known-issue"}"""));
        var proposal = JsonNode.Parse("""
            {"action":"add","rule":{"kind":"tip","title":"Seed the database","text":"Run the seed script before the API tests."},
             "reason":"Tests failed without it."}
            """)!;
        if (tidyUp)
            proposal["rule"]!["scope"] = new JsonObject { ["factory"] = "fac_test" };
        else
            proposal["jobId"] = "job_test";
        var proposed = McpToolCatalog.ReadResult<RuleProposalResult>(await Call(tools, McpToolNames.RulesPropose, proposal.ToJsonString()));

        var rule = Assert.Single(found.Rules);
        Assert.Equal(("rul_test", 2, "gh:owner/repo"), (rule.Id, rule.Version, rule.Scope!.Repo));
        var search = machine.Server.Single(HttpMethod.Get, "/api/w/ws_test/agent-rules/search");
        Assert.Equal("?q=login%20test&tags=tests%2Cci&kind=known-issue", search.Uri.Query);
        Assert.Null(search.Header(MbusHeaders.Agent));
        Assert.Equal(("rpr_test", "pending"), (proposed.Id, proposed.State));
        var request = machine.Server.Single(HttpMethod.Post, "/api/w/ws_test/agent-rules/proposals");
        Assert.Null(request.Header(MbusHeaders.Agent));
        var body = JsonNode.Parse(request.BodyText)!;
        proposal["rule"]!["tags"] = new JsonArray();
        Assert.True(JsonNode.DeepEquals(body, proposal));

        var invalid = await Call(tools, McpToolNames.RulesPropose, """{"action":"retire"}""");
        Assert.Equal("ruleIds", Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<RuleProposalResult>(invalid)).Error.Field);
    }

    [Fact]
    public async Task Rule_requests_send_the_delivered_task_agent_id()
    {
        using var machine = new TestMachine();
        await using var runner = new RunnerHarness();
        var delivery = runner.Task("dlv_test", agent: "agt_rule_worker");
        SetCapability(machine, true);
        const string searchPath = "/api/w/ws_test/agent-rules/search";
        const string proposalsPath = "/api/w/ws_test/agent-rules/proposals";
        machine.Server
            .On(HttpMethod.Get, searchPath, _ => Json("[]"))
            .On(HttpMethod.Post, proposalsPath, _ => Json("""
                {"id":"rpr_test","action":"retire","state":"pending"}
                """, HttpStatusCode.Created));
        using var http = Client(machine);
        await using var tools = Tools(machine, http, delivery);

        McpToolCatalog.ReadResult<RulesSearchResult>(await Call(tools, McpToolNames.RulesSearch, "{}"));
        McpToolCatalog.ReadResult<RuleProposalResult>(await Call(tools, McpToolNames.RulesPropose,
            """{"action":"retire","ruleIds":["rul_test"]}"""));

        Assert.Equal(delivery.AgentId, machine.Server.Single(HttpMethod.Get, searchPath).Header(MbusHeaders.Agent));
        Assert.Equal(delivery.AgentId, machine.Server.Single(HttpMethod.Post, proposalsPath).Header(MbusHeaders.Agent));
    }

    [Fact]
    public async Task Settle_forwards_step_values_and_applied_rules()
    {
        using var machine = new TestMachine();
        SetCapability(machine, true);
        var forwarded = new List<JsonNode>();
        machine.Server.On(HttpMethod.Post, "/mcp", request =>
        {
            var rpc = JsonNode.Parse(request.BodyText)!;
            if (rpc["id"] is not { } id) return new(HttpStatusCode.Accepted);
            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
            switch ((string?)rpc["method"])
            {
                case "server/discover":
                    response["error"] = JsonNode.Parse("""{"code":-32601,"message":"Method not found"}""");
                    break;
                case "initialize":
                    response["result"] = JsonNode.Parse("""{"capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}""");
                    response["result"]!["protocolVersion"] = rpc["params"]!["protocolVersion"]!.DeepClone();
                    break;
                case "tools/call":
                    forwarded.Add(rpc["params"]!["arguments"]!.DeepClone());
                    response["result"] = JsonNode.Parse("""{"content":[],"structuredContent":{"status":"settled"}}""");
                    break;
                default:
                    throw new InvalidOperationException(request.BodyText);
            }
            return Json(response.ToJsonString());
        });
        using var http = Client(machine);
        await using var tools = Tools(machine, http);

        var nested = await Call(tools, McpToolNames.Settle, """
            {"threadId":"thr_test","deliveryId":"dlv_test","result":{"status":"succeeded","summary":"Done.",
             "outputs":{"pr-number":42,"approach":null},"rulesApplied":["rul_test"]}}
            """);
        var beside = await Call(tools, McpToolNames.Settle, """
            {"threadId":"thr_test","deliveryId":"dlv_test","result":{"status":"succeeded","summary":"Done."},"outputs":{"approved":true}}
            """);

        Assert.False(nested.IsError == true, nested.StructuredContent?.GetRawText());
        Assert.False(beside.IsError == true, beside.StructuredContent?.GetRawText());
        Assert.True(JsonNode.DeepEquals(forwarded[0]["result"]!["outputs"], JsonNode.Parse("""{"pr-number":42,"approach":null}""")));
        Assert.Equal("rul_test", (string?)forwarded[0]["result"]!["rulesApplied"]![0]);
        Assert.True(JsonNode.DeepEquals(forwarded[1]["result"]!["outputs"], JsonNode.Parse("""{"approved":true}""")));
    }

    [Fact]
    public void The_runner_reports_step_values_only_for_a_succeeded_run()
    {
        SettleResult Run(SettleStatus status) => AgentRun.Compose(StopReason.None, null, null, 0, null, new SettleInput
        {
            ThreadId = "thr_test",
            Result = new SettleResult
            {
                Status = status, Summary = "Done.", RulesApplied = ["rul_test"],
                Outputs = new Dictionary<string, JsonElement?> { ["approved"] = JsonDocument.Parse("true").RootElement },
            },
        }, [], TimeSpan.Zero);

        Assert.True(Run(SettleStatus.Succeeded).Outputs!["approved"]!.Value.GetBoolean());
        Assert.Null(Run(SettleStatus.Failed).Outputs);
        Assert.Equal(["rul_test"], Run(SettleStatus.Failed).RulesApplied);
    }

    private static Task<CallToolResult> Call(LocalTools tools, string name, string args)
    {
        using var doc = JsonDocument.Parse(args);
        return tools.CallAsync("test", name, doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()), Ct);
    }

    private static void SetCapability(TestMachine machine, bool supported) =>
        machine.Server.On(HttpMethod.Get, "/api/server", _ => Json(supported
            ? """{"product":"messagebus.ai","capabilities":["ruleBookV1"]}"""
            : """{"product":"messagebus.ai","capabilities":[]}"""));

    private static HttpClient Client(TestMachine machine) =>
        new(machine.Server, disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url) };

    private static LocalTools Tools(TestMachine machine, HttpClient http, TaskDelivery? delivery = null) => new(new LocalServerOptions
    {
        Http = http, Links = http, WorkspaceId = "ws_test", ConfigDirectory = machine.Home,
        Input = Stream.Null, Output = Stream.Null, Time = machine.Time, Delivery = delivery,
    });

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
    };
}
