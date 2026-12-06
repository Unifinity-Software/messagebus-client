using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MessageBus.Cli.Configuration;
using MessageBus.Cli.Scripts;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Tests.Shared;
using Xunit;

namespace MessageBus.Cli.Tests;

public sealed class JobWorkflowCommandTests
{
    private const string Root = "/api/w/ws_test/";
    private const string Workflows = """
        [{"id":"wf_feature","name":"Feature","description":"Build a feature","state":"published","publishedVersion":3},
         {"id":"wf_draft","name":"Draft","state":"draft"}]
        """;

    [Theory]
    [InlineData("job", true)]
    [InlineData("job", false)]
    [InlineData("workflow", true)]
    [InlineData("workflow", false)]
    [InlineData("factory", true)]
    [InlineData("factory", false)]
    public async Task Discovery_failure_is_a_short_unavailable_error(string family, bool json)
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, "/api/server", _ => new(HttpStatusCode.BadGateway));

        var run = await machine.RunAsync([family, .. (family == "factory" ? new[] { "list" } : ["show", "test_id"]), .. (json ? new[] { "--json" } : [])]);

        const string message = "The server couldn't be reached (502). Try again in a moment.";
        Assert.Equal(ScriptExitCodes.Unavailable, run.ExitCode);
        Assert.Equal(message + Environment.NewLine, run.Error);
        if (json)
        {
            var error = JsonNode.Parse(run.Output)!["error"]!;
            Assert.Equal(McpErrorCodes.Unavailable, (string?)error["code"]);
            Assert.Equal(message, (string?)error["message"]);
        }
        else Assert.Empty(run.Output);
        var discovery = Assert.Single(machine.Server.Requests);
        Assert.Equal("/api/server", discovery.Uri.AbsolutePath);
        Assert.Null(discovery.Header("Authorization"));
    }

    [Theory]
    [InlineData("network", "The server couldn't be reached. Try again in a moment.")]
    [InlineData("refused", "Anonymous discovery refused (403); credentials were not sent.")]
    [InlineData("malformed", "Malformed server discovery; credential use refused.")]
    public async Task Discovery_transport_errors_and_binding_refusals_do_not_escape(string failure, string message)
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, "/api/server", _ => failure switch
        {
            "network" => throw new HttpRequestException("Connection refused"),
            "refused" => new(HttpStatusCode.Forbidden),
            _ => Json("not JSON"),
        });

        var run = await machine.RunAsync("job", "show", "job_test", "--json");

        Assert.Equal(ScriptExitCodes.Unavailable, run.ExitCode);
        Assert.Equal(message + Environment.NewLine, run.Error);
        var error = JsonNode.Parse(run.Output)!["error"]!;
        Assert.Equal(McpErrorCodes.Unavailable, (string?)error["code"]);
        Assert.Equal(message, (string?)error["message"]);
        Assert.All(machine.Server.Requests, r => Assert.Equal("/api/server", r.Uri.AbsolutePath));
    }

    [Theory]
    [InlineData("preferred", false)]
    [InlineData("preferred", true)]
    [InlineData("fallback", false)]
    [InlineData("legacy", false)]
    public async Task Start_resolves_a_published_workflow_sends_overrides_and_returns_the_link_without_following(string lookup, bool factory)
    {
        using var machine = Machine();
        var allWorkflows = JsonNode.Parse(Workflows)!.AsArray();
        allWorkflows.Insert(0, JsonNode.Parse("""{"id":"wf_other","name":"Feature","state":"published","publishedVersion":1,"factoryId":"fac_other"}"""));
        machine.Server.On(HttpMethod.Get, Root + "workflows", request =>
            request.Uri.Query.Contains("workItem=", StringComparison.Ordinal)
                ? Json(lookup == "fallback" ? "[]" : Workflows)
                : Json(lookup == "preferred" ? allWorkflows.ToJsonString() : Workflows))
            .On(HttpMethod.Get, Root + "factories", _ => Json("""[{"id":"fac_platform","name":"Platform"}]"""))
            .On(HttpMethod.Post, Root + "jobs", _ => Json("""{"id":"job_test","state":"running"}"""));

        var run = await machine.RunAsync(["job", "start", "gh:acme/app#42", "--workflow", "fEaTuRe", "--instructions", "Keep it small",
            "--limit", "12.50", "--runs-on", "owner-runners", .. (factory ? new[] { "--factory", "Platform" } : [])]);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(FakeServer.Url + "/jobs/job_test", run.Output.Trim());
        var request = machine.Server.Single(HttpMethod.Post, Root + "jobs");
        var body = JsonNode.Parse(request.BodyText)!;
        Assert.Equal("wf_feature", (string?)body["workflowId"]);
        Assert.Equal("gh:acme/app#42", (string?)body["workItem"]);
        Assert.Equal("Keep it small", (string?)body["instructions"]);
        Assert.Equal(12.5m, body["limitUsd"]!.GetValue<decimal>());
        Assert.Equal("owner-runners", (string?)body["runsOn"]);
        Assert.Equal("MbusKey mbk_test", request.Header("Authorization"));
        var lookups = machine.Server.Requests.Where(r => r.Uri.AbsolutePath == Root + "workflows").ToArray();
        Assert.Equal((factory ? "?factory=fac_platform&" : "?") + "workItem=gh%3Aacme%2Fapp%2342", lookups[0].Uri.Query);
        Assert.Equal(lookup == "fallback" ? 2 : 1, lookups.Length);
        Assert.DoesNotContain(machine.Server.Requests, r => r.Uri.AbsolutePath.StartsWith(Root + "jobs/", StringComparison.Ordinal));

        foreach (var name in new[] { "Draft", "Missing" })
        {
            var refused = await machine.RunAsync("job", "start", "gh:acme/app#42", "--workflow", name);
            Assert.NotEqual(0, refused.ExitCode);
            Assert.Contains("Feature, Draft", refused.Error);
        }
        Assert.Single(machine.Server.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == Root + "jobs");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_sends_trimmed_job_metadata_at_the_service_limits(bool blankDescription)
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Post, Root + "jobs", _ => Json("""{"id":"job_test","state":"running"}"""));
        var name = new string('n', 200);
        var description = new string('d', 2_000);

        var run = await machine.RunAsync("job", "start", "ado:org/project#42", "--workflow", "Feature",
            "--name", $"  {name}  ", "--description", blankDescription ? "   " : $"  {description}  ");

        Assert.True(run.ExitCode == 0, run.Error);
        var body = JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "jobs").BodyText)!.AsObject();
        Assert.Equal(name, (string?)body["name"]);
        if (blankDescription)
            Assert.False(body.ContainsKey("description"));
        else
            Assert.Equal(description, (string?)body["description"]);
    }

    [Theory]
    [InlineData("--name", 0)]
    [InlineData("--name", 201)]
    [InlineData("--description", 2_001)]
    public async Task Start_rejects_invalid_job_metadata_before_resolving_the_workflow(string option, int length)
    {
        using var machine = Machine();
        var run = await machine.RunAsync("job", "start", "ado:org/project#42", "--workflow", "Feature",
            option, length == 0 ? "   " : new string('x', length));

        Assert.Equal(ScriptExitCodes.InvalidInput, run.ExitCode);
        Assert.Contains(option, run.Error);
        Assert.DoesNotContain(machine.Server.Requests, request => request.Uri.AbsolutePath.StartsWith(Root, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Start_sends_the_locally_read_issue_within_service_limits(bool splitSurrogate)
    {
        using var machine = Machine();
        System.Diagnostics.ProcessStartInfo? command = null;
        machine.WorkItemCommand = (start, _) =>
        {
            command = start;
            return Task.FromResult((0, new JsonObject
            {
                ["title"] = "  " + (splitSurrogate ? new string('t', 199) + "\U0001F600" : new string('t', 201)) + "  ",
                ["body"] = new string('b', 30_001),
            }.ToJsonString()));
        };
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Post, Root + "jobs", _ => Json("""{"id":"job_test","state":"running"}"""));

        var run = await machine.RunAsync("job", "start", "gh:acme/app#42", "--workflow", "Feature");

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Error);
        Assert.NotNull(command);
        Assert.Equal("gh", command.FileName);
        Assert.Equal(["issue", "view", "42", "--repo", "github.com/acme/app", "--json", "title,body"], command.ArgumentList);
        Assert.Equal("1", command.Environment["GH_PROMPT_DISABLED"]);
        Assert.False(command.UseShellExecute);
        Assert.True(command.CreateNoWindow);
        Assert.True(command.RedirectStandardInput && command.RedirectStandardOutput && command.RedirectStandardError);
        Assert.Equal(Encoding.UTF8, command.StandardOutputEncoding);
        Assert.Equal(Encoding.UTF8, command.StandardErrorEncoding);
        var body = JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "jobs").BodyText)!;
        Assert.Equal(new string('t', splitSurrogate ? 199 : 200), (string?)body["workItemTitle"]);
        Assert.Equal(new string('b', 30_000), (string?)body["workItemBody"]);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("missing")]
    [InlineData("timeout")]
    [InlineData("malformed")]
    [InlineData("wrong-shape")]
    [InlineData("ado")]
    [InlineData("trailing-newline")]
    [InlineData("unexpected-error")]
    public async Task Start_without_local_issue_context_still_starts_quietly(string reason)
    {
        using var machine = Machine();
        var calls = 0;
        machine.WorkItemCommand = async (_, ct) =>
        {
            calls++;
            if (reason == "missing") throw new System.ComponentModel.Win32Exception();
            if (reason == "unexpected-error") throw new AggregateException(new IOException("Lookup failed."));
            if (reason == "timeout")
            {
                var pending = new TaskCompletionSource<(int, string)>();
                using var registration = ct.Register(() => pending.TrySetCanceled(ct));
                machine.Time.Advance(TimeSpan.FromSeconds(5));
                return await pending.Task;
            }
            return reason switch
            {
                "malformed" => (0, "not JSON"),
                "wrong-shape" => (0, """{"title":12,"body":null}"""),
                _ => (1, "not signed in"),
            };
        };
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Post, Root + "jobs", _ => Json("""{"id":"job_test","state":"running"}"""));

        var workItem = reason switch
        {
            "ado" => "ado:org/project#42",
            "trailing-newline" => "gh:acme/app#42\n",
            _ => "gh:acme/app#42",
        };
        var run = await machine.RunAsync("job", "start", workItem, "--workflow", "Feature");

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Error);
        Assert.Equal(reason is "ado" or "trailing-newline" ? 0 : 1, calls);
        var body = JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "jobs").BodyText)!.AsObject();
        Assert.False(body.ContainsKey("workItemTitle"));
        Assert.False(body.ContainsKey("workItemBody"));
        Assert.False(body.ContainsKey("name"));
        Assert.False(body.ContainsKey("description"));
    }

    [Theory]
    [InlineData("show")]
    [InlineData("status")]
    public async Task Show_prints_job_metadata_and_step_details(string command)
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "jobs/job_test", _ => Json("""
            {"id":"job_test","title":"Add due dates","description":"Start with calendar tasks.",
             "plan":"- Review recurrence\n- Update due dates",
             "workItem":{"key":"gh:acme/app#42"},"state":"running",
             "workflow":{"id":"wf_feature","name":"Feature","version":3},"spentUsd":2.5,"limitUsd":12,
             "path":{"steps":[{"id":"review","name":"Code review"},{"id":"merge","name":"Wait for merge"}]},
             "steps":[{"stepId":"review","round":2,"state":"passed","outcome":"changes-needed","agent":"agt_review","machineId":"mch_test",
               "startedAt":"2026-11-13T08:59:00Z","endedAt":"2026-11-13T08:59:30Z"},
               {"stepId":"merge","round":1,"state":"waiting","waitingOn":{"kind":"checks","pullRequest":57,"done":2,"total":4}}]}
            """));

        machine.Server.On(HttpMethod.Get, Root + "jobs/job_test/slots", _ => Json("""
            {"running":2,"queued":0,"machines":1,"freeSlots":12}
            """));

        var run = await machine.RunAsync("job", command, "job_test");

        Assert.Equal(0, run.ExitCode);
        foreach (var text in new[] { "Add due dates", "Description: Start with calendar tasks.", "gh:acme/app#42",
                     "Feature, version 3", "2.5 / 12", "Code review", "round 2", "passed",
                     "changes needed", "agt_review on mch_test", "30s", "Wait for merge", "PR #57: 2/4 done",
                     "2 running on 1 machine, 0 queued, 12 slots free",
                     $"Coordinator plan{Environment.NewLine}  - Review recurrence{Environment.NewLine}  - Update due dates" })
            Assert.Contains(text, run.Output);
    }

    [Fact]
    public async Task Show_escapes_plan_controls_in_text_and_preserves_the_plan_in_json()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "jobs/job_test", _ => Json("""
            {"id":"job_test","title":"Example","state":"running","plan":"- First\u001b[2J\r\n- Second\b\u009b"}
            """));

        var text = await machine.RunAsync("job", "show", "job_test");
        var json = await machine.RunAsync("job", "show", "job_test", "--json");

        Assert.Equal(0, text.ExitCode);
        Assert.Contains(@"  - First\u001b[2J" + Environment.NewLine + @"  - Second\u0008\u009b", text.Output);
        Assert.Equal(0, json.ExitCode);
        Assert.Equal("- First\u001b[2J\r\n- Second\b\u009b", (string?)JsonNode.Parse(json.Output)?["plan"]);
    }

    [Theory]
    [InlineData(false, true, HttpStatusCode.OK)]
    [InlineData(true, true, HttpStatusCode.OK)]
    [InlineData(true, false, HttpStatusCode.OK)]
    [InlineData(true, true, HttpStatusCode.InternalServerError)]
    public async Task Status_reports_capacity_for_a_known_project(bool json, bool explicitProject, HttpStatusCode slotsStatus)
    {
        using var machine = Machine();
        const string projectId = "prj_01jcz7m2v1g3x4y5z6a7b8c9dm";
        JobToolsTests.ServeTool(machine, (name, arguments) =>
        {
            Assert.Equal(McpToolNames.Status, name);
            Assert.Equal(explicitProject ? projectId : null, (string?)arguments["projectId"]);
            var result = JobToolsTests.ProjectResult();
            result["project"]!["projectId"] = projectId;
            return result;
        });
        machine.Server.On(HttpMethod.Get, Root + $"jobs/{projectId}/slots", _ => Json("""
            {"running":1,"queued":0,"machines":1,"freeSlots":12,"warnAt":"2026-11-13T09:00:00Z"}
            """, slotsStatus));

        string[] args = explicitProject ? ["status", "--project", projectId] : ["status"];
        var run = await machine.RunAsync(json ? [.. args, "--json"] : args);

        Assert.True(run.ExitCode == 0, run.Error);
        if (json)
        {
            var result = JsonNode.Parse(run.Output)!;
            Assert.Equal(projectId, (string?)result["project"]?["projectId"]);
            if (slotsStatus == HttpStatusCode.OK)
            {
                Assert.Equal(12, (int?)result["slots"]?["freeSlots"]);
                Assert.Contains("12 slots free", (string?)result["idleWarning"]);
            }
            else
            {
                Assert.False(result.AsObject().ContainsKey("slots"));
                Assert.False(result.AsObject().ContainsKey("idleWarning"));
            }
        }
        else
        {
            Assert.Contains("1 running on 1 machine, 0 queued, 12 slots free", run.Output);
            Assert.Contains("Idle runner capacity", run.Output);
        }
    }

    [Fact]
    public async Task List_prints_job_descriptions_below_their_rows_when_present()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "jobs", _ => Json("""
            [{"id":"job_first","title":"Calendar tasks","state":"running","description":"First line\nSecond line",
              "workflow":{"name":"Feature"}},
             {"id":"job_second","title":"Search tasks","state":"running","workflow":{"name":"Feature"}}]
            """));

        var run = await machine.RunAsync("job", "list");

        Assert.True(run.ExitCode == 0, run.Error);
        Assert.Equal(new[] { "job_first  running  Calendar tasks  Feature", "  First line", "  Second line",
            "job_second  running  Search tasks  Feature", "" }, run.Output.Split(Environment.NewLine));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_workflow_command_refuses_when_capability_is_absent_or_workspace_route_returns_404(bool advertised)
    {
        using var machine = Machine(advertised);
        string[][] commands =
        [
            ["job", "start", "gh:acme/app#42", "--workflow", "Feature"], ["job", "list"], ["job", "show", "job_test"],
            ["job", "stop", "job_test"], ["job", "retry", "job_test", "--step", "code"], ["job", "open", "job_test"],
            ["workflow", "list"], ["workflow", "show", "Feature"], ["workflow", "check", machine.WriteHomeFile("path.json", "{}")],
        ];
        foreach (var args in commands)
        {
            var run = await machine.RunAsync(args);
            Assert.NotEqual(0, run.ExitCode);
            Assert.Equal("Workflows are not switched on for this workspace.", run.Error.Trim());
            Assert.Empty(run.Output);
        }
        if (!advertised) Assert.DoesNotContain(machine.Server.Requests, r => r.Uri.AbsolutePath.StartsWith(Root, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Hands_on_job_and_project_alias_share_the_handler_and_warn_once_only_on_stderr()
    {
        using var machine = Machine(false);
        machine.Server.On(HttpMethod.Post, "/mcp", request =>
        {
            var message = JsonNode.Parse(request.BodyText)!;
            if (message["id"] is not { } id) return new(HttpStatusCode.Accepted);
            if (message["method"]!.ToString() is not ("initialize" or "tools/call"))
                return Json(new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" },
                }.ToJsonString());
            var result = message["method"]!.ToString() == "initialize"
                ? JsonNode.Parse("""{"capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}""")!
                : new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "{\"project\":null}" }) };
            if (message["method"]!.ToString() == "initialize") result["protocolVersion"] = message["params"]!["protocolVersion"]!.DeepClone();
            else Assert.Equal(McpToolNames.FindProject, (string?)message["params"]!["name"]);
            return Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString());
        });

        var job = await machine.RunAsync("job", "find", "file:plan.md", "--json");
        var first = await machine.RunAsync("project", "find", "file:plan.md", "--json");
        var second = await machine.RunAsync("project", "find", "file:plan.md", "--json");

        Assert.True(job.ExitCode == 0, job.Error);
        Assert.True(first.ExitCode == 0, first.Error);
        Assert.True(second.ExitCode == 0, second.Error);
        Assert.Empty(job.Error);
        Assert.Contains("`mbus project` is now `mbus job`", first.Error);
        Assert.Empty(second.Error);
        Assert.Equal(job.Output, first.Output);
        Assert.Equal(job.Output, second.Output);
        Assert.Null(JsonNode.Parse(first.Output)!["project"]);
    }

    [Fact]
    public async Task List_filters_and_step_controls_use_the_agreed_routes_and_json_output()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Get, "/api/caller", _ => Json("""{"subjectId":"test:starter"}"""))
            .On(HttpMethod.Get, Root + "jobs", _ => Json("[]"))
            .On(HttpMethod.Get, Root + "jobs/job_test", _ => Json("""{"state":"running"}"""))
            .On(HttpMethod.Post, Root + "jobs/job_test/stop", _ => new(HttpStatusCode.NoContent))
            .On(HttpMethod.Post, Root + "jobs/job_test/steps/code/retry", _ => new(HttpStatusCode.NoContent));

        var list = await machine.RunAsync("job", "list", "--state", "running", "--workflow", "Feature", "--mine", "--json");
        Assert.Equal(0, list.ExitCode);
        Assert.Empty(JsonNode.Parse(list.Output)!.AsArray());
        var query = machine.Server.Single(HttpMethod.Get, Root + "jobs").Uri.Query;
        Assert.Contains("state=running", query);
        Assert.Contains("workflowId=wf_feature", query);
        Assert.Contains("startedBy=test%3Astarter", query);
        foreach (var args in new[] { new[] { "job", "stop", "job_test", "--json" }, ["job", "retry", "job_test", "--step", "code", "--json"] })
        {
            var run = await machine.RunAsync(args);
            Assert.Equal(0, run.ExitCode);
            Assert.Empty(JsonNode.Parse(run.Output)!.AsObject());
        }
        machine.Server.Single(HttpMethod.Post, Root + "jobs/job_test/stop");
        machine.Server.Single(HttpMethod.Post, Root + "jobs/job_test/steps/code/retry");
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, 0)]
    [InlineData(HttpStatusCode.Conflict, ScriptExitCodes.Conflict)]
    public async Task Restart_posts_the_selected_step_and_preserves_conflict_details(HttpStatusCode status, int exitCode)
    {
        using var machine = Machine();
        const string route = Root + "jobs/job_test/steps/build/restart";
        machine.Server.On(HttpMethod.Get, "/api/server", _ => FakeServer.Json(FakeServer.ConfiguredServerInfo with
            { Capabilities = ["workflows", "signedJobRestartV1"] }));
        machine.Server.On(HttpMethod.Post, route, _ => status == HttpStatusCode.Accepted
            ? new HttpResponseMessage(status)
            : new HttpResponseMessage(status) { Content = new StringContent("""{"error":"The work item is already claimed."}""") });

        var run = await machine.RunAsync("job", "restart", "job_test", "--step", "build", "--json");

        Assert.Equal(exitCode, run.ExitCode);
        machine.Server.Single(HttpMethod.Post, route);
        if (status == HttpStatusCode.Accepted)
            Assert.Equal("build", (string?)JsonNode.Parse(run.Output)?["stepId"]);
        else
            Assert.Contains("The work item is already claimed.", run.Error);
    }

    [Fact]
    public async Task Retry_without_a_step_retries_the_current_failed_step()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "jobs/job_test", _ => Json("""
            {"state":"failed","steps":[
              {"stepId":"review","round":2,"state":"passed"},
              {"stepId":"code","round":1,"state":"failed"},
              {"stepId":"review","round":1,"state":"failed"}]}
            """))
            .On(HttpMethod.Post, Root + "jobs/job_test/steps/code/retry", _ => new(HttpStatusCode.NoContent));

        var run = await machine.RunAsync("job", "retry", "job_test");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Step retry requested.", run.Output);
        machine.Server.Single(HttpMethod.Post, Root + "jobs/job_test/steps/code/retry");
    }

    [Theory]
    [InlineData("succeeded", false)]
    [InlineData("cancelled", true)]
    public async Task Retry_of_a_finished_job_prints_the_restart_command(string state, bool specifyStep)
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "jobs/job_test", _ => Json($$$"""
            {"state":"{{{state}}}","workItem":{"key":"gh:acme/app#42"},"workflow":{"id":"wf_fix","name":"Bug fix"}}
            """));

        var run = await machine.RunAsync(specifyStep
            ? ["job", "retry", "job_test", "--step", "code"]
            : ["job", "retry", "job_test"]);

        Assert.Equal(ScriptExitCodes.Conflict, run.ExitCode);
        Assert.Contains($"This job {state} and cannot be retried.", run.Error);
        Assert.Contains("mbus job start gh:acme/app#42 --workflow \"Bug fix\"", run.Error);
        Assert.DoesNotContain(machine.Server.Requests, request => request.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Factory_list_and_the_factory_filter_resolve_names_to_ids()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "factories", _ => Json("""
                [{"id":"fac_default","name":"Main","isDefault":true,"repositories":[],"role":"factory-admin"},
                 {"id":"fac_shop","name":"Shop","isDefault":false,"repositories":[{"platform":"github","repository":"acme/shop","kind":"app"}],"role":"viewer"}]
                """))
            .On(HttpMethod.Get, Root + "jobs", _ => Json("[]"));

        var list = await machine.RunAsync("factory", "list");
        Assert.True(list.ExitCode == 0, list.Error);
        Assert.Contains("Shop (fac_shop)  viewer", list.Output);
        Assert.Contains("  acme/shop  github  app", list.Output);

        var jobs = await machine.RunAsync("job", "list", "--factory", "shop", "--json");
        Assert.True(jobs.ExitCode == 0, jobs.Error);
        Assert.Contains("factory=fac_shop", machine.Server.Single(HttpMethod.Get, Root + "jobs").Uri.Query);

        var unknown = await machine.RunAsync("job", "list", "--factory", "Warehouse");
        Assert.Equal(ScriptExitCodes.InvalidInput, unknown.ExitCode);
        Assert.Contains("Main, Shop", unknown.Error);
    }

    [Fact]
    public async Task Factory_list_says_when_the_server_has_no_factories()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "factories", _ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var run = await machine.RunAsync("factory", "list");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("This server has no factories yet.", run.Error);
    }

    [Fact]
    public async Task Job_ensure_sends_the_factory_and_shows_the_choices_when_the_server_asks()
    {
        using var machine = Machine(false);
        JsonNode? arguments = null;
        machine.Server.On(HttpMethod.Post, "/mcp", request =>
        {
            var message = JsonNode.Parse(request.BodyText)!;
            if (message["id"] is not { } id) return new(HttpStatusCode.Accepted);
            if (message["method"]!.ToString() is not ("initialize" or "tools/call"))
                return Json(new JsonObject
                {
                    ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" },
                }.ToJsonString());
            JsonNode result;
            if (message["method"]!.ToString() == "initialize")
            {
                result = JsonNode.Parse("""{"capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}""")!;
                result["protocolVersion"] = message["params"]!["protocolVersion"]!.DeepClone();
            }
            else
            {
                arguments = message["params"]!["arguments"]!.DeepClone();
                const string choose = """{"code":"invalid-input","message":"Choose a factory.","field":"factory","factories":[{"id":"fac_a","name":"Shop"},{"id":"fac_b","name":"Warehouse"}]}""";
                result = new JsonObject { ["isError"] = true, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = choose }) };
            }
            return Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result }.ToJsonString());
        });

        var run = await machine.RunAsync("job", "ensure", "gh:acme/shop#7", "--title", "Checkout", "--factory", "Shop");

        Assert.Equal(ScriptExitCodes.InvalidInput, run.ExitCode);
        Assert.Equal("Shop", (string?)arguments!["factory"]);
        Assert.Contains("Choose one with --factory: Shop, Warehouse.", run.Error);
    }

    [Fact]
    public async Task Workflow_show_resolves_the_name_and_prints_settings_and_the_published_steps_and_arrows()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Get, Root + "workflows/wf_feature", _ => Json("""
                {"id":"wf_feature","name":"Feature","description":"Build a feature","state":"published","publishedVersion":3,
                 "settings":{"startsWhen":{"kind":"github-label","label":"mbus:feature","repositories":["acme/app"]},
                   "runsOn":"owner-runners","spendingLimitUsd":25,"loopLimit":3,"whoCanStart":"admins","asks":"role-owners","keepExhibitsLocked":true},
                 "published":{"schema":1,"steps":[{"id":"code","name":"Build","type":"agent"},{"id":"end","name":"Done","type":"end"}],
                   "arrows":[{"from":"code","on":"passed","to":"end"}]}}
                """));

        var run = await machine.RunAsync("workflow", "show", "FEATURE");

        Assert.True(run.ExitCode == 0, run.Error);
        foreach (var text in new[] { "published version 3", "mbus:feature", "acme/app", "starter's runners", "25 USD", "Loop limit: 3",
                     "Only admins", "role owners", "Exhibits stay locked", "code: Build (agent)", "code --passed--> end" })
            Assert.Contains(text, run.Output);
        var list = await machine.RunAsync("workflow", "list", "--json");
        Assert.Equal(0, list.ExitCode);
        Assert.Equal(2, JsonNode.Parse(list.Output)!.AsArray().Count);
    }

    [Fact]
    public async Task Workflow_create_resolves_template_and_factory_names_and_publishes_the_draft()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "workflow-templates", _ => Json("""[{"id":"tpl_bug","name":"Bug fix"}]"""))
            .On(HttpMethod.Get, Root + "factories", _ => Json("""[{"id":"fac_shop","name":"Shop"}]"""))
            .On(HttpMethod.Post, Root + "workflows", _ => Json("""{"id":"wf_draft","name":"Bug fix 2","state":"draft"}"""))
            .On(HttpMethod.Get, Root + "workflows", _ => Json("""[{"id":"wf_draft","name":"Bug fix 2","state":"draft"}]"""))
            .On(HttpMethod.Post, Root + "workflows/wf_draft/publish", _ => Json("""{"id":"wf_draft","state":"published","publishedVersion":1}"""));

        var created = await machine.RunAsync("workflow", "create", "Bug fix 2", "--template", "bUg FiX", "--factory", "shop");

        Assert.True(created.ExitCode == 0, created.Error);
        Assert.Contains($"Created draft Bug fix 2: {FakeServer.Url}/workflows/wf_draft/edit", created.Output);
        var body = JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "workflows").BodyText)!;
        Assert.Equal("Bug fix 2", (string?)body["name"]);
        Assert.Equal("tpl_bug", (string?)body["templateId"]);
        Assert.Equal("fac_shop", (string?)body["factoryId"]);

        var published = await machine.RunAsync("workflow", "publish", "BUG FIX 2");

        Assert.True(published.ExitCode == 0, published.Error);
        Assert.Equal($"Published Bug fix 2: {FakeServer.Url}/workflows/wf_draft", published.Output.Trim());
        Assert.Empty(machine.Server.Single(HttpMethod.Post, Root + "workflows/wf_draft/publish").Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tpl_bug")]
    public async Task Workflow_create_accepts_a_template_id_or_no_template_and_returns_json(string? template)
    {
        using var machine = Machine();
        const string response = """{"id":"wf_new","name":"New","state":"draft"}""";
        machine.Server.On(HttpMethod.Get, Root + "workflow-templates", _ => Json("""[{"id":"tpl_bug","name":"Bug fix"}]"""))
            .On(HttpMethod.Post, Root + "workflows", _ => Json(response));
        var args = new List<string> { "workflow", "create", "New", "--json" };
        if (template is not null) args.AddRange(["--template", template]);

        var run = await machine.RunAsync(args.ToArray());

        Assert.True(run.ExitCode == 0, run.Error);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(response), JsonNode.Parse(run.Output)));
        var body = JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "workflows").BodyText)!.AsObject();
        Assert.Equal("New", (string?)body["name"]);
        Assert.False(body.ContainsKey("factoryId"));
        Assert.Equal(template is not null, body.ContainsKey("templateId"));
        if (template is not null) Assert.Equal(template, (string?)body["templateId"]);
        else Assert.DoesNotContain(machine.Server.Requests, r => r.Uri.AbsolutePath == Root + "workflow-templates");
    }

    [Fact]
    public async Task Workflow_create_reports_available_templates_without_creating_an_unintended_blank_workflow()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "workflow-templates", _ => Json("""[{"id":"tpl_bug","name":"Bug fix"}]"""));

        var run = await machine.RunAsync("workflow", "create", "New", "--template", "Missing");

        Assert.Equal(ScriptExitCodes.InvalidInput, run.ExitCode);
        Assert.Contains("Available templates: Bug fix.", run.Error);
        Assert.DoesNotContain(machine.Server.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Workflow_publish_resolves_an_id_and_returns_the_server_json()
    {
        using var machine = Machine();
        const string response = """{"id":"wf_draft","state":"published","publishedVersion":1}""";
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Post, Root + "workflows/wf_draft/publish", _ => Json(response));

        var run = await machine.RunAsync("workflow", "publish", "wf_draft", "--json");

        Assert.True(run.ExitCode == 0, run.Error);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(response), JsonNode.Parse(run.Output)));
    }

    [Theory]
    [InlineData("create", HttpStatusCode.Conflict, "{\"error\":\"A workflow with this name already exists.\"}", ScriptExitCodes.Conflict, "A workflow with this name already exists.")]
    [InlineData("create", HttpStatusCode.Conflict, "", ScriptExitCodes.Conflict, "A workflow with this name already exists.")]
    [InlineData("create", HttpStatusCode.Forbidden, "{\"error\":\"You need workflow editor permission in this factory.\"}", ScriptExitCodes.Forbidden, "workflow editor permission")]
    [InlineData("publish", HttpStatusCode.Forbidden, "{\"error\":{\"message\":\"Shared runners cannot publish workflows.\"}}", ScriptExitCodes.Forbidden, "Shared runners cannot publish")]
    [InlineData("publish", HttpStatusCode.BadRequest, "{\"problems\":[{\"message\":\"Add an end step.\"}]}", ScriptExitCodes.InvalidInput, "error: path: Add an end step.")]
    [InlineData("publish", HttpStatusCode.Conflict, "{\"error\":\"Fix the draft.\",\"problems\":[{\"severity\":\"warning\",\"message\":\"Review the role.\"},{\"stepId\":\"code\",\"message\":\"Add an outcome.\"}]}", ScriptExitCodes.Conflict, "Fix the draft.\nerror: code: Add an outcome.\nwarning: path: Review the role.")]
    [InlineData("create", HttpStatusCode.Forbidden, "", ScriptExitCodes.Forbidden, "This server doesn't let a machine create or publish workflows yet; use the dashboard.")]
    [InlineData("publish", HttpStatusCode.Forbidden, "", ScriptExitCodes.Forbidden, "This server doesn't let a machine create or publish workflows yet; use the dashboard.")]
    public async Task Workflow_writes_report_conflicts_permissions_and_publish_problems(string command, HttpStatusCode status, string response, int exitCode, string message)
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Post, Root + (command == "create" ? "workflows" : "workflows/wf_draft/publish"), _ => new(status)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json"),
            });

        var run = await machine.RunAsync("workflow", command, "Draft", "--json");

        Assert.Equal(exitCode, run.ExitCode);
        Assert.Contains(message, run.Error.Replace("\r\n", "\n", StringComparison.Ordinal));
        Assert.Equal(run.Error.Trim(), (string?)JsonNode.Parse(run.Output)!["error"]!["message"]);
    }

    [Fact]
    public async Task Workflow_check_posts_the_path_and_sorts_errors_before_warnings_with_missing_severity_as_error()
    {
        using var machine = Machine();
        var file = machine.WriteHomeFile("path.yaml", "{\"schema\":1,\"steps\":[],\"arrows\":[]}");
        machine.Server.On(HttpMethod.Post, Root + "workflows/check", _ => Json("""
            {"ok":false,"problems":[{"kind":"unknown-role","message":"Review the role.","stepId":"code","severity":"warning"},
             {"kind":"no-end","message":"Add an end step."}]}
            """));
        var run = await machine.RunAsync("workflow", "check", file);
        Assert.NotEqual(0, run.ExitCode);
        Assert.StartsWith("error: path: Add an end step.", run.Output);
        Assert.Contains("warning: code: Review the role.", run.Output);
        Assert.Equal(1, JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "workflows/check").BodyText)!["schema"]!.GetValue<int>());

        machine.Server.On(HttpMethod.Post, Root + "workflows/check", _ => Json("""{"ok":true,"problems":[{"severity":"warning","message":"Review."}]}"""));
        Assert.Equal(0, (await machine.RunAsync("workflow", "check", file, "--json")).ExitCode);
    }

    [Theory]
    [InlineData("messagebusWorkflow: 1\r\nname: Fonctionnalité\r\n", false)]
    [InlineData("messagebusWorkflow: 1\nname: Broken\n", true)]
    [InlineData("# Feature\n\n## Required steps\n", true)]
    public async Task Workflow_check_sends_file_text_without_saving_and_reports_problems(string content, bool broken)
    {
        using var machine = Machine();
        // The extension is deliberately unrelated: detection uses content, including JSON in the existing test.
        var file = machine.WriteHomeFile("workflow.json", content);
        var response = broken ? """{"problems":[{"message":"Add an end step."}]}"""
            : """{"problems":[]}""";
        machine.Server.On(HttpMethod.Post, Root + "workflows/check", _ => Json(response));

        var run = await machine.RunAsync("workflow", "check", file);

        Assert.Equal(broken ? ScriptExitCodes.InvalidInput : 0, run.ExitCode);
        Assert.Contains(broken ? "error: path: Add an end step." : "The workflow path has no problems.", run.Output);
        var body = JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "workflows/check").BodyText)!.AsObject();
        Assert.Single(body);
        Assert.Equal(content, (string?)body["content"]);
        Assert.DoesNotContain(machine.Server.Requests, r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath != Root + "workflows/check");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"Supply a path with steps and arrows.\"}", "This server can only check JSON workflow paths; update the server or check a JSON path file.")]
    [InlineData(HttpStatusCode.NotFound, "", "This server can only check JSON workflow paths; update the server or check a JSON path file.")]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"Line 2: name is missing.\"}", "Line 2: name is missing.")]
    public async Task Workflow_check_explains_an_older_server_and_reports_file_errors(HttpStatusCode status, string response, string message)
    {
        using var machine = Machine();
        var file = machine.WriteHomeFile("workflow.yaml", "messagebusWorkflow: 1\n");
        machine.Server.On(HttpMethod.Post, Root + "workflows/check", _ => new(status)
        {
            Content = new StringContent(response, Encoding.UTF8, "application/json"),
        });

        var run = await machine.RunAsync("workflow", "check", file);

        Assert.Equal(ScriptExitCodes.InvalidInput, run.ExitCode);
        Assert.Equal(message, run.Error.Trim());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("draft", true)]
    [InlineData("3", true)]
    public async Task Workflow_export_writes_the_server_yaml_exactly(string? version, bool toFile)
    {
        using var machine = Machine();
        const string yaml = "messagebusWorkflow: 1\r\nname: Fonctionnalité";
        const string route = Root + "workflows/wf_feature/export";
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Get, route, _ => new(HttpStatusCode.OK)
            {
                Content = new StringContent(yaml, Encoding.UTF8, "application/yaml"),
            });
        var file = Path.Combine(machine.Home, "feature.workflow.yaml");
        var args = new List<string> { "workflow", "export", "fEaTuRe" };
        if (version is not null) args.AddRange(["--version", version]);
        if (toFile) args.AddRange(["--output", file]);

        var run = await machine.RunAsync(args.ToArray());

        Assert.True(run.ExitCode == 0, run.Error);
        Assert.Equal(version is null ? "" : $"?version={version}", machine.Server.Single(HttpMethod.Get, route).Uri.Query);
        if (toFile)
        {
            Assert.Equal(file, run.Output.Trim());
            Assert.Equal(Encoding.UTF8.GetBytes(yaml), await File.ReadAllBytesAsync(file, TestContext.Current.CancellationToken));
        }
        else
        {
            Assert.Equal(yaml, run.Output);
        }
    }

    [Fact]
    public async Task Workflow_import_sends_markdown_to_the_resolved_workflow_and_reports_a_saved_draft_with_problems()
    {
        using var machine = Machine();
        const string content = "# Fonctionnalité\r\n\r\n## Required steps\r\n";
        const string response = """
            {"workflow":{"id":"wf_draft","name":"Draft"},"problems":[
             {"severity":"warning","stepId":"build","message":"Review the role."},{"message":"Add an end step."}]}
            """;
        var file = machine.WriteHomeFile("workflow.md", content);
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Post, Root + "workflows/import", _ => Json(response));

        var run = await machine.RunAsync("workflow", "import", file, "--into", "dRaFt");

        Assert.True(run.ExitCode == 0, run.Error);
        Assert.StartsWith($"Saved draft Draft: {FakeServer.Url}/workflows/wf_draft/edit{Environment.NewLine}", run.Output);
        Assert.Contains($"error: path: Add an end step.{Environment.NewLine}warning: build: Review the role.", run.Output);
        var body = JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "workflows/import").BodyText)!.AsObject();
        Assert.Equal(content, (string?)body["content"]);
        Assert.Equal("wf_draft", (string?)body["workflowId"]);
        Assert.False(body.ContainsKey("name"));
        Assert.False(body.ContainsKey("factoryId"));
    }

    [Theory]
    [InlineData("sHoP")]
    [InlineData("fac_shop")]
    public async Task Workflow_import_resolves_the_factory_for_a_new_draft(string factory)
    {
        using var machine = Machine();
        const string content = "messagebusWorkflow: 1\n";
        var file = machine.WriteHomeFile("workflow.yaml", content);
        machine.Server.On(HttpMethod.Get, Root + "factories", _ => Json("""[{"id":"fac_shop","name":"Shop"}]"""))
            .On(HttpMethod.Post, Root + "workflows/import", _ => Json("""{"workflow":{"id":"wf_new","name":"New workflow"},"problems":[]}"""));

        var run = await machine.RunAsync("workflow", "import", file, "--factory", factory, "--name", "New workflow");

        Assert.True(run.ExitCode == 0, run.Error);
        machine.Server.Single(HttpMethod.Get, Root + "factories");
        var body = JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "workflows/import").BodyText)!.AsObject();
        Assert.Equal(content, (string?)body["content"]);
        Assert.Equal("New workflow", (string?)body["name"]);
        Assert.Equal("fac_shop", (string?)body["factoryId"]);
        Assert.False(body.ContainsKey("workflowId"));
    }

    [Fact]
    public async Task Workflow_import_rejects_factory_with_into_before_contacting_the_server()
    {
        using var machine = Machine();

        var run = await machine.RunAsync("workflow", "import", "workflow.yaml", "--factory", "Shop", "--into", "Draft");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("--factory cannot be combined with --into.", run.Error);
        Assert.Empty(machine.Server.Requests);
    }

    [Fact]
    public async Task Workflow_import_reports_the_servers_file_error()
    {
        using var machine = Machine();
        var file = machine.WriteHomeFile("workflow.yaml", "messagebusWorkflow: 2\n");
        machine.Server.On(HttpMethod.Post, Root + "workflows/import", _ => new(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"This file is from a newer version of messagebus.ai."}""",
                Encoding.UTF8, "application/json"),
        });

        var run = await machine.RunAsync("workflow", "import", file);

        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal("This file is from a newer version of messagebus.ai.", run.Error.Trim());
        Assert.Empty(run.Output);
    }

    [Theory]
    [InlineData(32768, true)]
    [InlineData(32769, false)]
    public async Task Workflow_import_enforces_the_byte_limit_and_returns_the_response_in_json_mode(int length, bool fits)
    {
        using var machine = Machine();
        const string response = """{"workflow":{"id":"wf_new","name":"New workflow"},"problems":[]}""";
        var content = new string('é', length);
        var file = machine.WriteHomeFile("workflow.yaml", content);
        machine.Server.On(HttpMethod.Post, Root + "workflows/import", _ => Json(response));

        var run = await machine.RunAsync("workflow", "import", file, "--name", "New workflow", "--json");

        if (fits)
        {
            Assert.True(run.ExitCode == 0, run.Error);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(response), JsonNode.Parse(run.Output)));
            var body = JsonNode.Parse(machine.Server.Single(HttpMethod.Post, Root + "workflows/import").BodyText)!.AsObject();
            Assert.Equal(content, (string?)body["content"]);
            Assert.Equal("New workflow", (string?)body["name"]);
            Assert.False(body.ContainsKey("workflowId"));
            Assert.False(body.ContainsKey("factoryId"));
            Assert.DoesNotContain(machine.Server.Requests, r => r.Uri.AbsolutePath == Root + "factories");
        }
        else
        {
            Assert.NotEqual(0, run.ExitCode);
            Assert.Contains("64 KiB", run.Error);
            Assert.DoesNotContain(machine.Server.Requests, r => r.Method == HttpMethod.Post);
        }
    }

    [Fact]
    public async Task Workflow_export_reports_the_servers_not_found_message()
    {
        using var machine = Machine();
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Get, Root + "workflows/wf_feature/export", _ => new(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"error":"Workflow or version not found."}""", Encoding.UTF8, "application/json"),
            });

        var run = await machine.RunAsync("workflow", "export", "Feature", "--version", "draft");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal("Workflow or version not found.", run.Error.Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Workflow_file_commands_distinguish_an_absent_capability_from_missing_file_routes(bool advertised)
    {
        using var machine = Machine(advertised);
        machine.Server.On(HttpMethod.Get, Root + "workflows", _ => Json(Workflows))
            .On(HttpMethod.Get, Root + "workflows/wf_feature/export", _ => new(HttpStatusCode.NotFound))
            .On(HttpMethod.Post, Root + "workflows/import", _ => new(HttpStatusCode.NotFound));
        var file = machine.WriteHomeFile("workflow.yaml", "messagebusWorkflow: 1\n");

        foreach (var args in new[] { new[] { "workflow", "export", "Feature" }, ["workflow", "import", file] })
        {
            var run = await machine.RunAsync(args);
            Assert.NotEqual(0, run.ExitCode);
            Assert.Empty(run.Output);
            Assert.Equal(advertised ? "This server can't export or import workflow files yet."
                : "Workflows are not switched on for this workspace.", run.Error.Trim());
        }
        if (advertised)
        {
            machine.Server.Single(HttpMethod.Get, Root + "workflows/wf_feature/export");
            machine.Server.Single(HttpMethod.Post, Root + "workflows/import");
        }
        else
        {
            Assert.DoesNotContain(machine.Server.Requests, r => r.Uri.AbsolutePath.StartsWith(Root, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("unsupported")]
    [InlineData("tampered")]
    [InlineData("unsafe-name")]
    public async Task Open_decrypts_workspace_exhibits_and_never_saves_partial_or_unsupported_content(string format)
    {
        Assert.SkipWhen(InsideRun.Now, InsideRun.MachineKeyReason);
        using var machine = Machine();
        using var device = KeyPair.GenerateP256();
        using var workspace = KeyPair.GenerateP256();
        var store = new ConfigStore(machine.MbusFolder, "file");
        store.Save(store.Load() with { MachineId = "mch_test", KeyStore = "file" });
        store.SaveKeyPem(device.ExportPem());
        var deviceInfo = Info(device, "ek_device", KeyScope.Machine, "mch_test");
        var workspaceInfo = Info(workspace, "ek_workspace", KeyScope.Workspace, null);
        var grant = GrantCrypto.Create("ws_test", workspaceInfo, workspace, deviceInfo, deviceInfo, device, "test:starter", machine.Time.GetUtcNow());
        await using var cipher = new MemoryStream();
        var sealedResult = await MessageCrypto.SealAsync(new MemoryStream(Encoding.UTF8.GetBytes("a local document")), cipher, workspaceInfo, TestContext.Current.CancellationToken);
        var payload = Encoding.UTF8.GetBytes((format == "unsupported" ? "other/1\n" : "mbus-sealed-exhibit/1\n") +
            MessageBusJson.Serialize(sealedResult.Encryption) + "\n").Concat(cipher.ToArray()).ToArray();
        if (format == "tampered") payload[^1] ^= 1;
        machine.Server.On(HttpMethod.Get, "/api/caller", _ => Json("""{"subjectId":"test:starter","permissions":[]}"""))
            .On(HttpMethod.Get, Root + "keys", _ => FakeServer.Json<IReadOnlyList<PublicKeyInfo>>([deviceInfo, workspaceInfo]))
            .On(HttpMethod.Get, Root + "keys/grants", _ => FakeServer.Json<IReadOnlyList<KeyGrant>>([grant]))
            .On(HttpMethod.Get, Root + "jobs/job_test/exhibits", _ => Json(new JsonArray(
                new JsonObject { ["id"] = "ex_locked", ["name"] = format == "unsafe-name" ? "../outside.txt" : "notes.txt", ["locked"] = true },
                new JsonObject { ["id"] = "ex_open", ["name"] = "diagram.svg", ["locked"] = false }).ToJsonString()))
            .On(HttpMethod.Get, Root + "jobs/job_test/exhibits/ex_locked", _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        var folder = Path.Combine(machine.Home, "exhibits");

        var run = await machine.RunAsync("job", "open", "job_test", "--out", folder, "--json");

        if (format == "valid")
        {
            Assert.True(run.ExitCode == 0, run.Error);
            Assert.Equal("a local document", await File.ReadAllTextAsync(Path.Combine(folder, "ex_locked-notes.txt"), TestContext.Current.CancellationToken));
            var results = JsonNode.Parse(run.Output)!.AsArray();
            Assert.Equal(FakeServer.Url + "/jobs/job_test", (string?)results[1]!["url"]);
            Assert.Single(Directory.GetFiles(folder));
            var repeated = await machine.RunAsync("job", "open", "job_test", "--out", folder);
            Assert.NotEqual(0, repeated.ExitCode);
            Assert.Equal("a local document", await File.ReadAllTextAsync(Path.Combine(folder, "ex_locked-notes.txt"), TestContext.Current.CancellationToken));
            Assert.Single(Directory.GetFiles(folder));
        }
        else
        {
            Assert.NotEqual(0, run.ExitCode);
            Assert.Empty(Directory.GetFiles(folder));
            if (format == "unsupported") Assert.Contains("Unsupported locked exhibit format", run.Error);
            if (format == "unsafe-name") Assert.Contains("unsafe exhibit file name", run.Error);
        }
        Assert.DoesNotContain(machine.Server.Requests, r => r.Uri.AbsolutePath.EndsWith("/ex_open", StringComparison.Ordinal));
    }

    private static PublicKeyInfo Info(KeyPair key, string id, KeyScope scope, string? owner) => new()
    {
        KeyId = id, Scope = scope, Owner = owner, Version = 1, Algorithm = key.Algorithm, PublicKey = key.PublicKey.ToBase64(),
        Fingerprint = key.PublicKey.Fingerprint, CreatedAt = DateTimeOffset.Parse("2026-11-13T09:00:00Z"),
    };

    private static TestMachine Machine(bool workflows = true)
    {
        var machine = new TestMachine();
        new ConfigStore(machine.MbusFolder, "file").Save(new CliConfig { Server = FakeServer.Url, WorkspaceId = "ws_test", KeyStore = "file" });
        machine.Env["MBUS_API_KEY"] = "mbk_test";
        machine.Server.On(HttpMethod.Get, "/api/server", _ => FakeServer.Json(FakeServer.ConfiguredServerInfo with { Capabilities = workflows ? ["workflows"] : [] }));
        return machine;
    }

    private static HttpResponseMessage Json(string text, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
}
