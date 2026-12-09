using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Http;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Mcp;
using Xunit;

namespace MessageBus.Cli.Tests;

/// <summary>
/// A send mbus refuses on this machine is reported to the job it was for, when the server keeps them
/// (<see cref="LocalTools.SendRefusalsCapability"/>), so the job's page says why no task arrived.
/// </summary>
public sealed class SendRefusalReportTests
{
    // dependsOn to a server that can't hold tasks is refused here, before anything is sent.
    private const string Task = """{"to":"role:developer","type":"task.implement","title":"T2 backend","projectId":"prj_test","labels":{"task":"T2"},"body":{"summary":"Build it."},"dependsOn":["T1-review"]}""";
    private const string Reports = "/api/w/ws_test/projects/prj_test/send-refusals";

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_send_refused_on_this_machine_is_reported_to_its_job_when_the_server_keeps_them(bool batch, bool kept)
    {
        using var machine = new TestMachine();
        Serve(machine.Server, kept);
        using var http = new HttpClient(machine.Server, disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url) };
        await using var tools = new LocalTools(new LocalServerOptions
        {
            Http = http, Links = machine.Server.Links, WorkspaceId = "ws_test", ConfigDirectory = machine.MbusFolder,
            Input = Stream.Null, Output = Stream.Null, Time = machine.Time,
        });

        var result = await tools.CallAsync(null, batch ? McpToolNames.SendMany : McpToolNames.Send,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(batch ? "{\"messages\":[" + Task + "]}" : Task),
            TestContext.Current.CancellationToken);

        Assert.True(result.IsError == true);
        var reports = machine.Server.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == Reports).ToArray();
        if (!kept)
        {
            Assert.Empty(reports);
            return;
        }
        var report = JsonNode.Parse(Assert.Single(reports).BodyText)!;
        Assert.Equal("role:developer", (string?)report["to"]);
        Assert.Equal("task.implement", (string?)report["type"]);
        Assert.Equal("T2 backend", (string?)report["title"]);
        Assert.Equal(McpErrorCodes.InvalidInput, (string?)report["code"]);
        Assert.Equal(TaskDependencies.Unsupported, (string?)report["message"]);
    }

    private static void Serve(FakeServer server, bool kept)
    {
        server.On(HttpMethod.Get, "/api/server", _ => Json(JsonNode.Parse(kept
            ? $$"""{"product":"messagebus.ai","capabilities":["{{LocalTools.SendRefusalsCapability}}"]}"""
            : """{"product":"messagebus.ai","capabilities":[]}""")!));
        server.On(HttpMethod.Post, Reports, _ => Json(JsonNode.Parse("""{"recorded":true}""")!));
        using var pair = KeyPair.GenerateP256();
        var workspace = new PublicKeyInfo
        {
            Scope = KeyScope.Workspace, KeyId = "ek_workspace", Version = 1, Algorithm = pair.PublicKey.Algorithm,
            PublicKey = pair.PublicKey.ToBase64(), Fingerprint = pair.PublicKey.Fingerprint, CreatedAt = DateTimeOffset.UnixEpoch,
        };
        server.On(HttpMethod.Get, "/api/caller", _ => Json(JsonNode.Parse("""{"subjectId":"person_test","permissions":[]}""")!));
        server.On(HttpMethod.Get, "/api/w/ws_test/keys", _ => FakeServer.Json<IReadOnlyList<PublicKeyInfo>>([workspace]));
        server.On(HttpMethod.Get, "/api/w/ws_test/keys/rotation", _ =>
            FakeServer.Json<IReadOnlyList<KeyRotationState>>([new() { Scope = KeyScope.Workspace, Key = workspace }]));
        server.On(HttpMethod.Post, ApiRoutes.Mcp, request =>
        {
            var message = JsonNode.Parse(request.BodyText)!;
            if (message["id"] is not { } id) return new(HttpStatusCode.Accepted);
            var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
            if ((string?)message["method"] == "initialize")
            {
                response["result"] = JsonNode.Parse("""{"capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}""");
                response["result"]!["protocolVersion"] = message["params"]!["protocolVersion"]!.DeepClone();
            }
            else
                response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" };
            return Json(response);
        });
    }

    private static HttpResponseMessage Json(JsonNode json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
