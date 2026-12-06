using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Projects;
using MessageBus.Mcp;
using ModelContextProtocol.Protocol;
using Xunit;

namespace MessageBus.Cli.Tests;

public sealed class JobToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] WorkflowTools =
    [
        McpToolNames.ListWorkflows, McpToolNames.StartJob, McpToolNames.JobStatus,
        McpToolNames.FindJob, McpToolNames.EnsureJob, McpToolNames.CompleteJob,
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_gates_the_six_workflow_names(bool supported)
    {
        using var machine = new TestMachine();
        SetCapability(machine, supported);
        using var http = Client(machine);
        await using var tools = Tools(machine, http);
        var listed = await tools.ListToolsAsync(null, Ct);

        Assert.All(WorkflowTools, name => Assert.Equal(supported, listed.Any(tool => tool.Name == name)));
        Assert.All(new[] { McpToolNames.FindProject, McpToolNames.EnsureProject, McpToolNames.CompleteProject }, name =>
        {
            var alias = Assert.Single(listed, tool => tool.Name == name);
            Assert.Equal(supported, alias.Description!.Contains("goes away in the next release", StringComparison.Ordinal));
        });
        if (!supported)
        {
            var call = await Call(tools, McpToolNames.StartJob, """{"workItem":"gh:owner/repo#42","workflow":"Feature"}""");
            var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<StartJobResult>(call));
            Assert.Equal(McpErrorCodes.Unsupported, error.Error.Code);
            Assert.All(machine.Server.Requests, request => Assert.Equal("/api/server", request.Uri.AbsolutePath));
        }
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Accepted)]
    [InlineData(true, HttpStatusCode.Accepted)]
    [InlineData(true, HttpStatusCode.Conflict)]
    public async Task Restart_negotiates_support_and_reports_the_step_or_conflict(bool supported, HttpStatusCode status)
    {
        using var machine = new TestMachine();
        const string route = "/api/w/ws_test/jobs/job_test/steps/build/restart";
        machine.Server.On(HttpMethod.Get, "/api/server", _ => Json(supported
            ? """{"product":"messagebus.ai","capabilities":["workflows","signedJobRestartV1"]}"""
            : """{"product":"messagebus.ai","capabilities":["workflows"]}"""));
        machine.Server.On(HttpMethod.Post, route, _ => status == HttpStatusCode.Accepted
            ? new HttpResponseMessage(status)
            : Json("""{"error":"The work item is already claimed."}""", status));
        using var http = Client(machine);
        await using var tools = Tools(machine, http);

        var listed = await tools.ListToolsAsync(null, Ct);
        Assert.Equal(supported, listed.Any(tool => tool.Name == McpToolNames.RestartJob));
        var call = await Call(tools, McpToolNames.RestartJob, """{"jobId":"job_test","stepId":"build"}""");
        if (!supported)
        {
            Assert.Equal(McpErrorCodes.Unsupported, Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<RestartJobResult>(call)).Error.Code);
            Assert.DoesNotContain(machine.Server.Requests, request => request.Method == HttpMethod.Post);
            return;
        }

        machine.Server.Single(HttpMethod.Post, route);
        if (status == HttpStatusCode.Accepted)
            Assert.Equal(new RestartJobResult { JobId = "job_test", StepId = "build" }, McpToolCatalog.ReadResult<RestartJobResult>(call));
        else
        {
            var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<RestartJobResult>(call)).Error;
            Assert.Equal(McpErrorCodes.Conflict, error.Code);
            Assert.Equal("The work item is already claimed.", error.Message);
        }
    }

    [Theory]
    [InlineData(true, "preferred")]
    [InlineData(false, "preferred")]
    [InlineData(true, "fallback")]
    [InlineData(true, "legacy")]
    public async Task Starts_a_job_by_workflow_name_and_returns_the_dashboard_link(bool ghWorks, string lookup)
    {
        using var machine = new TestMachine();
        System.Diagnostics.ProcessStartInfo? command = null;
        machine.WorkItemCommand = (start, _) =>
        {
            command = start;
            return Task.FromResult(ghWorks ? (0, """{"title":"  Add due dates  ","body":"Keep the issue context."}""") : (1, ""));
        };
        SetCapability(machine, true);
        const string workflows = """[{"id":"wf_feature","name":"Feature","description":"Implement an issue","state":"published","publishedVersion":3,"settings":{"runsOn":"workspace"}}]""";
        var allWorkflows = JsonNode.Parse(workflows)!.AsArray();
        allWorkflows.Insert(0, JsonNode.Parse("""{"id":"wf_other","name":"Feature","state":"published","publishedVersion":1,"factoryId":"fac_other"}"""));
        machine.Server
            .On(HttpMethod.Get, "/api/w/ws_test/workflows", request =>
                request.Uri.Query.Contains("workItem=", StringComparison.Ordinal)
                    ? Json(lookup == "fallback" ? "[]" : workflows)
                    : Json(lookup == "preferred" ? allWorkflows.ToJsonString() : workflows))
            .On(HttpMethod.Post, "/api/w/ws_test/jobs", _ =>
                Json("""{"id":"job_test","state":"running","workflow":{"id":"wf_feature","name":"Feature","version":3}}""", HttpStatusCode.Created));
        using var http = Client(machine);
        await using var tools = Tools(machine, http);

        var result = McpToolCatalog.ReadResult<StartJobResult>(await Call(tools, McpToolNames.StartJob,
            """{"workItem":"gh:owner/repo#42","workflow":"fEaTuRe","instructions":"Add tests.","limitUsd":5.50,"runsOn":"owner-runners"}"""));

        Assert.NotNull(command);
        Assert.Equal("gh", command.FileName);
        Assert.Equal(["issue", "view", "42", "--repo", "github.com/owner/repo", "--json", "title,body"], command.ArgumentList);
        Assert.Equal("job_test", result.JobId);
        Assert.Equal(FakeServer.Url + "/jobs/job_test", result.Url);
        Assert.Equal("running", result.State);
        Assert.Equal("wf_feature", result.Workflow!.Value.GetProperty("id").GetString());
        var request = machine.Server.Single(HttpMethod.Post, "/api/w/ws_test/jobs");
        var expected = JsonNode.Parse(
            """{"workItem":"gh:owner/repo#42","workflowId":"wf_feature","instructions":"Add tests.","limitUsd":5.50,"runsOn":"owner-runners"}""")!;
        if (ghWorks)
        {
            expected["workItemTitle"] = "Add due dates";
            expected["workItemBody"] = "Keep the issue context.";
        }
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(request.BodyText), expected));
        var lookups = machine.Server.Requests.Where(r => r.Uri.AbsolutePath == "/api/w/ws_test/workflows").ToArray();
        Assert.Equal("?workItem=gh%3Aowner%2Frepo%2342", lookups[0].Uri.Query);
        Assert.Equal(lookup == "fallback" ? 2 : 1, lookups.Length);
        Assert.Equal(lookup == "fallback" ? 4 : 3, machine.Server.Requests.Count);
    }

    [Fact]
    public async Task Start_job_preserves_the_service_conflict_message_and_field()
    {
        using var machine = new TestMachine();
        SetCapability(machine, true);
        machine.Server
            .On(HttpMethod.Get, "/api/w/ws_test/workflows", _ =>
                Json("""[{"id":"wf_feature","name":"Feature","description":"Implement an issue","state":"published","publishedVersion":1,"settings":{}}]"""))
            .On(HttpMethod.Post, "/api/w/ws_test/jobs", _ =>
                Json("""{"error":"X belongs to Y, not Z; pick one of its workflows.","field":"workflowId"}""",
                    HttpStatusCode.Conflict));
        using var http = Client(machine);
        await using var tools = Tools(machine, http);

        var call = await Call(tools, McpToolNames.StartJob, """{"workItem":"file:example.md","workflow":"wf_feature"}""");

        var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<StartJobResult>(call)).Error;
        Assert.Equal("X belongs to Y, not Z; pick one of its workflows.", error.Message);
        Assert.Equal(McpErrorCodes.Conflict, error.Code);
        Assert.Equal("workflowId", error.Field);
    }

    [Fact]
    public async Task Issue_lookup_preserves_the_starters_cancellation()
    {
        using var machine = new TestMachine();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GitHubWorkItem.ReadAsync(
            "gh:owner/repo#42", machine.Time, (_, ct) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<(int, string)>(ct);
            }, cancellation.Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    public async Task Status_projects_step_runs_and_reports_a_workspace_404(int freeSlots)
    {
        using var machine = new TestMachine();
        SetCapability(machine, true);
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/jobs/job_test", _ => Json("""
            {"id":"job_test","title":"Review calendar tasks","description":"Check recurring tasks first.",
             "plan":"- Review recurrence","planUpdatedAt":"2026-01-02T03:04:05Z",
             "state":"running","spentUsd":1.2,"limitUsd":3,"drivenBy":"session",
             "takenOver":{"who":{"id":"user_test","name":"Ada"},"at":"2026-01-02T03:04:05Z"},
             "workItem":{"key":"gh:owner/repo#42"},"path":{"schema":1,"steps":[],"arrows":[]},
             "idle":{"since":"2026-01-02T03:04:05Z","freeSlots":3,"queued":1},
             "activeStepIds":["review"],"steps":[{"stepId":"review","round":2,"state":"waiting","agent":"reviewer",
             "machineId":"mch_test","threadId":"thr_test","error":"Review failed.","costUsd":0.25,
             "waitingOn":{"kind":"agent","role":"reviewer"}}]}
            """));
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/jobs/job_test/slots", _ => Json($$"""
            {"running":1,"queued":0,"machines":1,"freeSlots":{{freeSlots}},"warnAt":"2026-11-13T09:15:00Z"}
            """));
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/jobs/job_basic", _ => Json("""
            {"id":"job_basic","state":"running","spentUsd":0,
             "steps":[{"stepId":"review","round":1,"state":"running"}]}
            """));
        using var http = Client(machine);
        await using var tools = Tools(machine, http);

        var call = await Call(tools, McpToolNames.JobStatus, """{"jobId":"job_test"}""");
        var result = McpToolCatalog.ReadResult<JobStatusResult>(call);
        Assert.Equal(freeSlots, result.Slots!.FreeSlots);
        Assert.Null(result.IdleWarning);
        machine.Time.Advance(TimeSpan.FromMinutes(15));
        var warned = await Call(tools, McpToolNames.JobStatus, """{"jobId":"job_test"}""");
        var warning = McpToolCatalog.ReadResult<JobStatusResult>(warned).IdleWarning;
        if (freeSlots > 0) Assert.Contains("1 running, 12 slots free", warning);
        else Assert.Null(warning);
        Assert.Equal("Review calendar tasks", result.Title);
        Assert.Equal("Check recurring tasks first.", result.Description);
        Assert.Equal("- Review recurrence", result.Plan);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), result.PlanUpdatedAt);
        Assert.Equal(1.2m, result.SpentUsd);
        Assert.Equal(3m, result.LimitUsd);
        Assert.Equal("review", Assert.Single(result.ActiveStepIds));
        var step = Assert.Single(result.Steps);
        Assert.Equal(2, step.Round);
        Assert.Equal("mch_test", step.MachineId);
        Assert.Equal("agent", step.WaitingOn!.Value.GetProperty("kind").GetString());
        Assert.Equal("session", result.DrivenBy);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(result.TakenOver!.Value.GetRawText()),
            JsonNode.Parse("""{"who":{"id":"user_test","name":"Ada"},"at":"2026-01-02T03:04:05Z"}""")));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(result.WorkItem!.Value.GetRawText()),
            JsonNode.Parse("""{"key":"gh:owner/repo#42"}""")));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(result.Path!.Value.GetRawText()),
            JsonNode.Parse("""{"schema":1,"steps":[],"arrows":[]}""")));
        Assert.Equal("thr_test", step.ThreadId);
        Assert.Equal("Review failed.", step.Error);
        Assert.Equal(0.25m, step.CostUsd);
        Assert.Equal(new JobIdle { Since = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), FreeSlots = 3, Queued = 1 }, result.Idle);

        var basic = await Call(tools, McpToolNames.JobStatus, """{"jobId":"job_basic"}""");
        Assert.Equal("job_basic", McpToolCatalog.ReadResult<JobStatusResult>(basic).JobId);
        var basicJson = basic.StructuredContent!.Value;
        foreach (var field in new[] { "title", "description", "drivenBy", "takenOver", "workItem", "path", "slots", "idleWarning", "idle" })
            Assert.False(basicJson.TryGetProperty(field, out _));
        var basicStep = basicJson.GetProperty("steps")[0];
        foreach (var field in new[] { "threadId", "error", "costUsd" })
            Assert.False(basicStep.TryGetProperty(field, out _));

        var missing = await Call(tools, McpToolNames.JobStatus, """{"jobId":"job_missing"}""");
        var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<JobStatusResult>(missing));
        Assert.Equal("Workflows are not switched on for this workspace.", error.Error.Message);
    }

    [Theory]
    [InlineData(McpToolNames.FindProject, McpToolNames.FindJob, """{"key":"gh:owner/repo#42"}""")]
    [InlineData(McpToolNames.EnsureProject, McpToolNames.EnsureJob, """{"key":"gh:owner/repo#42","title":"Example"}""")]
    [InlineData(McpToolNames.CompleteProject, McpToolNames.CompleteJob, """{"projectId":"prj_test","summary":"Done"}""")]
    public async Task Hands_on_names_share_the_project_handler(string projectTool, string jobTool, string args)
    {
        using var machine = new TestMachine();
        SetCapability(machine, true);
        ServeTool(machine, (name, arguments) =>
        {
            Assert.Equal(projectTool, name);
            Assert.False(arguments.AsObject().ContainsKey("plan"));
            return ProjectResult();
        });
        using var http = Client(machine);
        await using var tools = Tools(machine, http);

        var original = await Call(tools, projectTool, args);
        var alias = await Call(tools, jobTool, args);

        Assert.False(original.IsError == true, original.StructuredContent?.GetRawText());
        Assert.False(alias.IsError == true, alias.StructuredContent?.GetRawText());
        Assert.Equal("prj_test", original.StructuredContent!.Value.GetProperty("project").GetProperty("projectId").GetString());
        Assert.Equal(original.StructuredContent.Value.GetRawText(), alias.StructuredContent!.Value.GetRawText());
    }

    [Theory]
    [InlineData("- Review calendar", "- Review calendar")]
    [InlineData("", null)]
    [InlineData(null, "- Existing plan")]
    public async Task Ensure_and_find_job_round_trip_the_plan(string? plan, string? stored)
    {
        using var machine = new TestMachine();
        machine.Server.On(HttpMethod.Get, "/api/server", _ =>
            Json("""{"product":"messagebus.ai","capabilities":["workflows","jobPlanV1"]}"""));
        ServeTool(machine, (name, arguments) =>
        {
            if (name == McpToolNames.EnsureProject && plan is not null)
                Assert.Equal(plan, (string?)arguments["plan"]);
            else
                Assert.False(arguments.AsObject().ContainsKey("plan"));
            var response = ProjectResult();
            if (stored is not null)
            {
                response["project"]!["plan"] = stored;
                response["project"]!["planUpdatedAt"] = "2026-01-02T03:04:05Z";
            }
            return response;
        });
        using var http = Client(machine);
        await using var tools = Tools(machine, http);
        var args = new JsonObject { ["key"] = "gh:owner/repo#42", ["title"] = "Example", ["plan"] = plan };

        var ensured = await Call(tools, McpToolNames.EnsureJob, args.ToJsonString());
        var found = await Call(tools, McpToolNames.FindJob, """{"key":"gh:owner/repo#42"}""");

        foreach (var project in new[]
        {
            McpToolCatalog.ReadResult<EnsureProjectResult>(ensured).Project,
            McpToolCatalog.ReadResult<FindProjectResult>(found).Project!,
        })
        {
            Assert.Equal(stored, project.Plan);
            Assert.Equal(stored is null ? (DateTimeOffset?)null : new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero),
                project.PlanUpdatedAt);
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(0)]
    [InlineData(8193)]
    public async Task Ensure_job_reports_skipping_a_plan_on_an_older_service(int planLength)
    {
        using var machine = new TestMachine();
        SetCapability(machine, true);
        ServeTool(machine, (name, arguments) =>
        {
            Assert.Equal(McpToolNames.EnsureProject, name);
            Assert.False(arguments.AsObject().ContainsKey("plan"));
            return ProjectResult();
        });
        using var http = Client(machine);
        await using var tools = Tools(machine, http);
        var args = new JsonObject
        {
            ["key"] = "gh:owner/repo#42",
            ["title"] = "Example",
            ["plan"] = new string('é', planLength),
        };

        var call = await Call(tools, McpToolNames.EnsureJob, args.ToJsonString());

        var result = McpToolCatalog.ReadResult<EnsureProjectResult>(call);
        Assert.Equal("prj_test", result.Project.ProjectId);
        Assert.Equal("The job plan was not saved because the service does not support job plans.", result.Notice);
    }

    [Fact]
    public async Task Ensure_job_rejects_a_plan_over_the_utf8_byte_limit()
    {
        using var machine = new TestMachine();
        machine.Server.On(HttpMethod.Get, "/api/server", _ =>
            Json("""{"product":"messagebus.ai","capabilities":["workflows","jobPlanV1"]}"""));
        using var http = Client(machine);
        await using var tools = Tools(machine, http);
        var args = new JsonObject
        {
            ["key"] = "gh:owner/repo#42",
            ["title"] = "Example",
            ["plan"] = new string('é', 8193),
        };

        var call = await Call(tools, McpToolNames.EnsureJob, args.ToJsonString());

        var error = Assert.Throws<McpToolException>(() => McpToolCatalog.ReadResult<EnsureProjectResult>(call));
        Assert.Equal(McpErrorCodes.InvalidInput, error.Error.Code);
        Assert.Equal("plan", error.Error.Field);
        Assert.DoesNotContain(machine.Server.Requests, request => request.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, """{"running":1}""")]
    public async Task Job_status_omits_an_unavailable_slots_snapshot(HttpStatusCode status, string body)
    {
        using var machine = new TestMachine();
        SetCapability(machine, true);
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/jobs/job_test", _ =>
            Json("""{"id":"job_test","state":"running"}"""));
        machine.Server.On(HttpMethod.Get, "/api/w/ws_test/jobs/job_test/slots", _ => Json(body, status));
        using var http = Client(machine);
        await using var tools = Tools(machine, http);

        var call = await Call(tools, McpToolNames.JobStatus, """{"jobId":"job_test"}""");

        Assert.Equal("running", McpToolCatalog.ReadResult<JobStatusResult>(call).State);
        Assert.False(call.StructuredContent!.Value.TryGetProperty("slots", out _));
        Assert.False(call.StructuredContent.Value.TryGetProperty("idleWarning", out _));
    }

    internal static JsonNode ProjectResult() => JsonNode.Parse("""
        {"project":{"projectId":"prj_test","workspaceId":"ws_test",
         "key":"gh:owner/repo#42","title":"Example","startedBy":{"kind":"person","displayName":"Example"},
         "status":"completed","createdAt":"2026-01-01T00:00:00Z"}}
        """)!;

    internal static void ServeTool(TestMachine machine, Func<string, JsonNode, JsonNode> call)
    {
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
                    response["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray(),
                        ["structuredContent"] = call((string)rpc["params"]!["name"]!, rpc["params"]!["arguments"]!),
                    };
                    break;
                default:
                    throw new InvalidOperationException(request.BodyText);
            }
            return Json(response.ToJsonString());
        });
    }

    private static Task<CallToolResult> Call(LocalTools tools, string name, string args)
    {
        using var doc = JsonDocument.Parse(args);
        return tools.CallAsync("test", name, doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()), Ct);
    }

    private static void SetCapability(TestMachine machine, bool supported) =>
        machine.Server.On(HttpMethod.Get, "/api/server", _ => Json(supported
            ? """{"product":"messagebus.ai","capabilities":["workflows"]}"""
            : """{"product":"messagebus.ai","capabilities":[]}"""));

    private static HttpClient Client(TestMachine machine) =>
        new(machine.Server, disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url) };

    private static LocalTools Tools(TestMachine machine, HttpClient http) => new(new LocalServerOptions
    {
        Http = http, Links = http, WorkspaceId = "ws_test", ConfigDirectory = machine.Home,
        Input = Stream.Null, Output = Stream.Null, Time = machine.Time,
        RunWorkItemCommand = machine.WorkItemCommand,
    });

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
    };
}
