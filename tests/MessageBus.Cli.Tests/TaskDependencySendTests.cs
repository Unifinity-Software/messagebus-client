using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Http;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Mcp;
using Xunit;

namespace MessageBus.Cli.Tests;

/// <summary>
/// <c>dependsOn</c> reaches the service only when it lists <see cref="TaskDependencies.Capability"/>; a task is never
/// sent with its prerequisites silently dropped.
/// </summary>
public sealed class TaskDependencySendTests
{
    private const string Task = """{"to":"role:developer","type":"task.implement","projectId":"prj_test","labels":{"task":"T2"},"body":{"summary":"Build it."},"dependsOn":["T1-review"]}""";

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task DependsOn_is_forwarded_only_to_a_server_that_holds_tasks(bool batch, bool supported)
    {
        using var machine = new TestMachine();
        Serve(machine.Server, supported);
        await using var tools = Tools(machine, out var http);
        using var _ = http;

        var result = await Call(tools, batch, Task);

        var calls = ToolCalls(machine.Server).ToArray();
        if (supported)
        {
            Assert.False(result.IsError == true, result.StructuredContent?.GetRawText());
            var sent = Assert.Single(calls)["arguments"]!;
            var message = batch ? sent["messages"]![0]! : sent;
            Assert.Equal(["T1-review"], message["dependsOn"]!.AsArray().Select(label => (string?)label));
            return;
        }
        var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<SendResult>(result)).Error;
        Assert.Equal(McpErrorCodes.InvalidInput, error.Code);
        Assert.Equal(batch ? "messages[0].dependsOn" : "dependsOn", error.Field);
        Assert.Equal(TaskDependencies.Unsupported, error.Message);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData("""{"dependsOn":["T2"]}""", "dependsOn")]
    [InlineData("""{"dependsOn":[" "]}""", "dependsOn")]
    [InlineData("""{"projectId":null}""", "projectId")]
    [InlineData("""{"dependsOn":"many"}""", "dependsOn")]
    public async Task A_supported_server_still_never_gets_a_malformed_dependency(string change, string field)
    {
        using var machine = new TestMachine();
        Serve(machine.Server, supported: true);
        await using var tools = Tools(machine, out var http);
        using var _ = http;
        var message = JsonNode.Parse(Task)!.AsObject();
        foreach (var (name, value) in JsonNode.Parse(change)!.AsObject())
            message[name] = value is JsonValue many && (string?)many == "many"
                ? new JsonArray(Enumerable.Range(0, TaskDependencies.MaxLabels + 1).Select(i => (JsonNode)JsonValue.Create($"T{i}-review")!).ToArray())
                : value?.DeepClone();
        if (message["projectId"] is null) message.Remove("projectId");

        var result = await Call(tools, batch: false, message.ToJsonString());

        var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<SendResult>(result)).Error;
        Assert.Equal((McpErrorCodes.InvalidInput, field), (error.Code, error.Field));
        Assert.Empty(ToolCalls(machine.Server));
    }

    [Fact]
    public async Task An_empty_dependsOn_sends_as_before_on_an_older_server()
    {
        using var machine = new TestMachine();
        Serve(machine.Server, supported: false);
        await using var tools = Tools(machine, out var http);
        using var _ = http;
        var message = JsonNode.Parse(Task)!.AsObject();
        message["dependsOn"] = new JsonArray();

        var result = await Call(tools, batch: false, message.ToJsonString());

        Assert.False(result.IsError == true, result.StructuredContent?.GetRawText());
        Assert.False(Assert.Single(ToolCalls(machine.Server))["arguments"]!.AsObject().ContainsKey("dependsOn"));
    }

    [Fact]
    public async Task A_batch_with_one_dependent_message_sends_nothing_on_an_older_server()
    {
        using var machine = new TestMachine();
        Serve(machine.Server, supported: false);
        await using var tools = Tools(machine, out var http);
        using var _ = http;
        var ordinary = JsonNode.Parse(Task)!.AsObject();
        ordinary.Remove("dependsOn");
        ordinary["labels"] = new JsonObject { ["task"] = "T1" };

        var result = await tools.CallAsync(null, McpToolNames.SendMany,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("{\"messages\":[" + ordinary.ToJsonString() + "," + Task + "]}"),
            TestContext.Current.CancellationToken);

        var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<SendManyResult>(result)).Error;
        Assert.Equal((McpErrorCodes.InvalidInput, "messages[1].dependsOn"), (error.Code, error.Field));
        Assert.Empty(ToolCalls(machine.Server));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retry_keeps_the_task_prerequisites_or_is_refused(bool supported)
    {
        using var machine = new TestMachine();
        var body = MessageBusJson.Serialize(new MessageBody { Summary = "Build it." });
        var root = new MessageEnvelope
        {
            Id = "msg_source", Type = "task.implement", Source = "person://ws_test/person_test",
            Time = machine.Time.GetUtcNow(), WorkspaceId = "ws_test", ProjectId = "prj_test",
            Target = new RoleTarget { Role = "developer" }, ThreadId = "thr_source",
            Sender = new SenderIdentity { Kind = SenderKind.Person, SubjectId = "person_test" },
            Labels = new Dictionary<string, string> { ["task"] = "T2" }, DependsOn = ["T1-review"],
            Body = new BodyRef
            {
                ContentType = MessageLimits.BodyContentType, SizeBytes = Encoding.UTF8.GetByteCount(body), Sha256 = "",
                Data = Convert.ToBase64String(Encoding.UTF8.GetBytes(body)),
            },
        };
        Serve(machine.Server, supported, root);
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/threads/thr_source/messages",
            _ => Json(JsonNode.Parse("[" + MessageBusJson.Serialize(root) + "]")!));
        await using var tools = Tools(machine, out var http);
        using var _ = http;

        var result = await tools.CallAsync(null, McpToolNames.Retry,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"threadId":"thr_source"}"""), TestContext.Current.CancellationToken);

        var sends = ToolCalls(machine.Server).Where(call => (string?)call["name"] == McpToolNames.Send).ToArray();
        if (supported)
        {
            Assert.False(result.IsError == true, result.StructuredContent?.GetRawText());
            var sent = Assert.Single(sends)["arguments"]!;
            Assert.Equal("thr_source", (string?)sent["sourceThreadId"]);
            Assert.Equal(["T1-review"], sent["dependsOn"]!.AsArray().Select(label => (string?)label));
            return;
        }
        var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<SendResult>(result)).Error;
        Assert.Equal((McpErrorCodes.InvalidInput, "threadId"), (error.Code, error.Field));
        Assert.Contains(TaskDependencies.Unsupported, error.Message, StringComparison.Ordinal);
        Assert.Empty(sends);
    }

    private static Task<ModelContextProtocol.Protocol.CallToolResult> Call(LocalTools tools, bool batch, string message) =>
        tools.CallAsync(null, batch ? McpToolNames.SendMany : McpToolNames.Send,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(batch ? "{\"messages\":[" + message + "]}" : message),
            TestContext.Current.CancellationToken);

    private static LocalTools Tools(TestMachine machine, out HttpClient http)
    {
        http = new HttpClient(machine.Server, disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url) };
        return new LocalTools(new LocalServerOptions
        {
            Http = http, Links = machine.Server.Links, WorkspaceId = "ws_test", ConfigDirectory = machine.MbusFolder,
            Input = Stream.Null, Output = Stream.Null, Time = machine.Time,
        });
    }

    private static IEnumerable<JsonNode> ToolCalls(FakeServer server) => server.Requests
        .Where(request => request.Method == HttpMethod.Post && request.Uri.AbsolutePath == ApiRoutes.Mcp)
        .Select(request => JsonNode.Parse(request.BodyText)!)
        .Where(message => (string?)message["method"] == "tools/call")
        .Select(message => message["params"]!);

    private static void Serve(FakeServer server, bool supported, MessageEnvelope? retryRoot = null)
    {
        server.On(HttpMethod.Get, "/api/server", _ => Json(JsonNode.Parse(supported
            ? $$"""{"product":"messagebus.ai","capabilities":["{{TaskDependencies.Capability}}"]}"""
            : """{"product":"messagebus.ai","capabilities":[]}""")!));
        using var pair = KeyPair.GenerateP256();
        PublicKeyInfo Key(KeyScope scope, string? owner) => new()
        {
            Scope = scope, Owner = owner, KeyId = "ek_" + scope, Version = 1, Algorithm = pair.PublicKey.Algorithm,
            PublicKey = pair.PublicKey.ToBase64(), Fingerprint = pair.PublicKey.Fingerprint, CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var role = Key(KeyScope.Role, "developer");
        var workspace = Key(KeyScope.Workspace, null);
        server.On(HttpMethod.Get, "/api/caller", _ => Json(JsonNode.Parse("""{"subjectId":"person_test","permissions":[]}""")!));
        server.On(HttpMethod.Get, "/api/w/ws_test/keys", _ => FakeServer.Json<IReadOnlyList<PublicKeyInfo>>([role, workspace]));
        server.On(HttpMethod.Get, "/api/w/ws_test/keys/rotation", request =>
        {
            var key = request.Uri.Query.Contains("scope=role", StringComparison.Ordinal) ? role : workspace;
            return FakeServer.Json<IReadOnlyList<KeyRotationState>>([new() { Scope = key.Scope, Owner = key.Owner, Key = key }]);
        });
        server.On(HttpMethod.Post, ApiRoutes.Mcp, request =>
        {
            var message = JsonNode.Parse(request.BodyText)!;
            if (message["id"] is not { } id) return new(HttpStatusCode.Accepted);
            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
            switch ((string?)message["method"])
            {
                case "initialize":
                    response["result"] = JsonNode.Parse("""{"capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}""");
                    response["result"]!["protocolVersion"] = message["params"]!["protocolVersion"]!.DeepClone();
                    break;
                case "tools/call" when (string?)message["params"]!["name"] == McpToolNames.Status && retryRoot is { } root:
                    var status = new StatusResult
                    {
                        Threads = [new ThreadSummary
                        {
                            ThreadId = root.ThreadId, RootMessageId = root.Id, WorkspaceId = root.WorkspaceId, ProjectId = root.ProjectId,
                            Type = root.Type, Target = root.Target, Sender = root.Sender, Status = ThreadStatus.Cancelled,
                            CreatedAt = root.Time, UpdatedAt = root.Time,
                        }],
                    };
                    response["result"] = new JsonObject { ["content"] = new JsonArray(), ["structuredContent"] = JsonNode.Parse(MessageBusJson.Serialize(status)) };
                    break;
                case "tools/call":
                    var sent = JsonNode.Parse("""{"messageId":"msg_test","threadId":"thr_test","projectId":"prj_test","status":"queued"}""")!;
                    response["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(),
                        ["structuredContent"] = (string?)message["params"]!["name"] == McpToolNames.SendMany
                            ? new JsonObject { ["results"] = new JsonArray(sent) }
                            : sent,
                    };
                    break;
                default:
                    response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
                    break;
            }
            return Json(response);
        });
    }

    private static HttpResponseMessage Json(JsonNode json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
