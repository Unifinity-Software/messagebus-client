using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Runner.Actions;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Http;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Roles;
using MessageBus.Contracts.Runner;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Mcp;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class ExhibitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Route = "/api/w/ws_test/jobs/job_test/steps/design/exhibits";
#pragma warning disable CS0618 // The obsolete lock flag is still honoured against a service without job artifacts.
    private static StepContext Step(bool locked = false) => new()
    {
        JobId = "job_test", StepId = "design", StepName = "Design", Round = 2,
        Inputs = [], AllowedOutcomes = ["done"], KeepExhibitsLocked = locked,
    };
#pragma warning restore CS0618

    [Theory]
    [InlineData(0, true)]
    [InlineData(7, true)]
    [InlineData(0, false)]
    public async Task Command_picks_up_exhibits_only_for_workflow_steps_and_keeps_its_outcome_when_a_file_is_refused(int exit, bool workflow)
    {
        using var h = new ApprovalImpactTests.Harness();
        Support(h.Machine.Server);
        const string refusal = "This step allows exhibits up to 12 bytes.";
        h.Machine.Server.On(HttpMethod.Post, Route, request =>
        {
            using var metadata = Metadata(request);
            return metadata.RootElement.GetProperty("name").GetString() == "a-refused.txt"
                ? new(HttpStatusCode.RequestEntityTooLarge) { Content = new StringContent(refusal) }
                : new(HttpStatusCode.Created) { Content = new StringContent("""{"id":"ex_test"}""") };
        });
        var tools = new PipeRunTools((_, _, _) => throw new InvalidOperationException("Commands do not start agent tools."),
            TextWriter.Null, (run, delivery) => Exhibits.Create(h.Options with { TempDirectory = run.Root }, delivery.StepContext, run.WorkTree));
        await using var runner = new RunnerHarness(sandbox: _ => new CommandSandbox(), extensions: extensions => extensions with { Tools = tools });
        var command = workflow
            ? OperatingSystem.IsWindows()
                ? $"(echo Refused document)>\"%MBUS_EXHIBITS_DIR%\\a-refused.txt\" & (echo Accepted document)>\"%MBUS_EXHIBITS_DIR%\\z-report.txt\" & exit /b {exit}"
                : $"printf 'Refused document' > \"$MBUS_EXHIBITS_DIR/a-refused.txt\"; printf 'Accepted document' > \"$MBUS_EXHIBITS_DIR/z-report.txt\"; exit {exit}"
            : "echo no exhibits";
        var task = runner.Task("dlv_command_exhibits", agent: "missing-agent") with
        {
            StepContext = workflow ? Step() : null,
            RunnerAction = new RunnerAction { Kind = RunnerActionKinds.RunCommand,
                RunCommand = new RunCommandParameters { Command = command } },
        };

        var decision = await runner.DeliverAsync(task);
        Assert.True(decision.Accepted, decision.Detail);
        var result = (await runner.Service.SettledAsync(task.DeliveryId)).Result;
        Assert.Equal(SettleStatus.Succeeded, result.Status);
        Assert.Equal(exit == 0 ? "passed" : "failed", result.Outcome);
        Assert.Equal(exit, result.ExitCode);
        Assert.Equal(workflow, Directory.Exists(Path.Combine(runner.WorkTreeOf(task.DeliveryId), ".mbus", "exhibits")));
        if (workflow)
        {
            var reference = Assert.Single(result.Refs);
            Assert.Equal(RefKinds.Exhibit, reference.Kind);
            Assert.Equal("ex_test", reference.Id);
            Assert.Equal("z-report.txt", reference.Exhibit!.Name);
            Assert.Equal("z-report.txt", reference.Exhibit.Caption);
            Assert.Contains("a-refused.txt: " + refusal, result.Summary);
            var uploads = h.Machine.Server.Requests.Where(request => request.Uri.AbsolutePath == Route).ToArray();
            Assert.Equal(2, uploads.Length);
            Assert.Equal("MbusKey test", uploads[1].Header("Authorization"));
            Assert.Equal("Accepted document", Encoding.UTF8.GetString(Content(uploads[1])).Trim());
        }
        else
        {
            Assert.Empty(result.Refs);
            Assert.Empty(h.Machine.Server.Requests);
        }
    }

    [Fact]
    public async Task Tool_uploads_captioned_file_and_carries_ref_across_connections_into_settle()
    {
        using var h = new ApprovalImpactTests.Harness();
        await using var runner = new RunnerHarness();
        using var run = RunWorkspace.Create(h.Machine.Home, "dlv_exhibit", 1);
        Directory.CreateDirectory(run.WorkTree);
        Support(h.Machine.Server);
        var delivery = runner.Task("dlv_exhibit") with { StepContext = Step() };
        var options = h.Options with
        {
            Delivery = delivery, SettleFile = run.SettleFile, WorkingDirectory = run.WorkTree,
            Scope = RunToolScope.For(delivery, run.Root), TempDirectory = run.Root,
        };
        var tools = new PipeRunTools(async (request, stream, ct) =>
            await LocalServer.RunAsync(request.WithExhibits(options with { Input = stream, Output = stream }), ct), TextWriter.Null);
        await using var session = await tools.StartAsync(new RunToolsRequest(run, delivery, new PermissionProfile { Name = "worker" }, p => p), Ct);
        await File.WriteAllTextAsync(Path.Combine(run.WorkTree, "plan.md"), "Proposed implementation", Ct);
        var result = await PipeRunTools.CallAsync(session.Variables[RunToolsVariables.File], "add_exhibit",
            new JsonObject { ["path"] = "plan.md", ["caption"] = "Implementation plan", ["kind"] = "plan" }, Ct);
        Assert.True(result.Succeeded, result.Error?.Message);
        var uploaded = h.Machine.Server.Single(HttpMethod.Post, Route);
        using var metadata = Metadata(uploaded);
        Assert.Equal("Implementation plan", metadata.RootElement.GetProperty("caption").GetString());
        Assert.Equal("plan", metadata.RootElement.GetProperty("kind").GetString());
        Assert.Equal(2, metadata.RootElement.GetProperty("round").GetInt32());
        Assert.False(metadata.RootElement.GetProperty("locked").GetBoolean());
        Assert.False(metadata.RootElement.TryGetProperty("result", out _));
        Assert.Equal("Proposed implementation", Encoding.UTF8.GetString(Content(uploaded)));
        Assert.Equal("MbusKey test", uploaded.Header("Authorization"));

        var settled = await PipeRunTools.CallAsync(session.Variables[RunToolsVariables.File], McpToolNames.Settle,
            new JsonObject { ["threadId"] = delivery.Envelope.ThreadId, ["outcome"] = "done", ["result"] = new JsonObject
            {
                ["status"] = "succeeded", ["refs"] = JsonNode.Parse("""
                    [{"kind":"exhibit","id":"ex_test","exhibit":{"name":"wrong.txt","mediaType":"text/plain","size":1,"result":true}},
                     {"kind":"exhibit","id":"ex_forged","exhibit":{"name":"other.txt","mediaType":"text/plain","size":1,"result":true}}]
                    """),
            } }, Ct);
        Assert.True(settled.Succeeded, settled.Error?.Message);
        var recorded = MessageBusJson.Deserialize<SettleInput>(await File.ReadAllTextAsync(run.SettleFile, Ct))!;
        Assert.Equal(2, recorded.Result.Refs.Count);
        var reference = Assert.Single(recorded.Result.Refs, r => r.Id == "ex_test");
        Assert.Equal(RefKinds.Exhibit, reference.Kind);
        Assert.Equal("ex_test", reference.Id);
        Assert.Equal(new ExhibitRef { Name = "plan.md", MediaType = "text/markdown", Size = 23, Caption = "Implementation plan" }, reference.Exhibit);
        var other = Assert.Single(recorded.Result.Refs, r => r.Id == "ex_forged");
        Assert.Null(other.Exhibit!.Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_result_reuses_only_marked_uploads_when_the_service_opts_in(bool supported)
    {
        using var machine = new TestMachine();
        using var http = new HttpClient(machine.Server, false) { BaseAddress = new Uri(FakeServer.Url + "/") };
        machine.Server.On(HttpMethod.Get, "/api/server", _ => FakeServer.Json(new ServerCapabilitiesResponse
        {
            Product = "messagebus.ai",
            Capabilities = supported
                ? [WorkflowCapabilities.Workflows, WorkflowCapabilities.RunnerResultExhibits]
                : [WorkflowCapabilities.Workflows],
        }));
        var nextId = 0;
        machine.Server.On(HttpMethod.Post, Route, _ => new(HttpStatusCode.Created)
        {
            Content = new StringContent($$"""{"id":"ex_{{Interlocked.Increment(ref nextId)}}"}"""),
        });
        var exhibits = new Exhibits(http, "ws_test", Step(), machine.Home, _ => throw new InvalidOperationException(), machine.Home);
        const string markdown = "# Design";
        var agent = await exhibits.UploadTextAsync(markdown, "Design.md", ct: Ct);
        var result = await exhibits.UploadResultAsync(markdown, Ct);
        Assert.Same(result, await exhibits.UploadResultAsync(markdown + "\r\n  ", Ct));

        var uploads = machine.Server.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == Route).ToArray();
        Assert.Equal(supported ? 2 : 1, uploads.Length);
        Assert.Equal(supported ? "ex_2" : agent.Id, result.Id);
        Assert.Null(agent.Exhibit!.Result);
        Assert.Equal(supported ? true : (bool?)null, result.Exhibit!.Result);
        using var agentMetadata = Metadata(uploads[0]);
        Assert.False(agentMetadata.RootElement.TryGetProperty("result", out _));
        using var resultMetadata = Metadata(uploads[^1]);
        Assert.Equal(supported, resultMetadata.RootElement.TryGetProperty("result", out var marker));
        if (supported) Assert.True(marker.GetBoolean());
    }

    [Fact]
    public void Runner_composition_clears_agent_result_marks_from_recorded_settlements()
    {
        var reference = new Ref
        {
            Kind = RefKinds.Exhibit, Id = "ex_forged",
            Exhibit = new ExhibitRef { Name = "Design.md", MediaType = "text/markdown", Size = 1, Result = true },
        };
        var input = new SettleInput
        {
            ThreadId = "thr_test", Result = new SettleResult { Status = SettleStatus.Succeeded, Refs = [reference] },
        };
        var result = AgentRun.Compose(StopReason.None, null, null, 0, null, input, [], TimeSpan.Zero);
        Assert.Equal(reference with { Exhibit = reference.Exhibit with { Result = null } }, Assert.Single(result.Refs));
    }

    [Fact]
    public async Task Locked_folder_pickup_sends_self_describing_ciphertext_that_opens_with_workspace_key()
    {
        using var machine = new TestMachine();
        using var http = new HttpClient(machine.Server, false) { BaseAddress = new Uri(FakeServer.Url + "/") };
        using var key = KeyPair.GenerateP256();
        var info = new PublicKeyInfo { KeyId = "ek_workspace", Scope = KeyScope.Workspace, Owner = "-", Version = 1,
            Algorithm = key.Algorithm, PublicKey = key.PublicKey.ToBase64(), Fingerprint = key.PublicKey.Fingerprint, CreatedAt = DateTimeOffset.UnixEpoch };
        using var ring = new KeyRing().Add(info.KeyId, key);
        Support(machine.Server);
        var exhibits = new Exhibits(http, "ws_test", Step(true), machine.Home, _ => Task.FromResult(info), machine.Home);
        var folder = Directory.CreateDirectory(Path.Combine(machine.Home, ".mbus", "exhibits")).FullName;
        var original = Encoding.UTF8.GetBytes("A private workflow diagram");
        await File.WriteAllBytesAsync(Path.Combine(folder, "diagram.svg"), original, Ct);
        var reference = Assert.Single(await exhibits.UploadFolderAsync(folder, Ct));
        Assert.Equal("diagram.svg", reference.Exhibit!.Caption);
        var uploaded = machine.Server.Single(HttpMethod.Post, Route);
        using var metadata = Metadata(uploaded);
        Assert.True(metadata.RootElement.GetProperty("locked").GetBoolean());
        Assert.Equal(original.Length, metadata.RootElement.GetProperty("size").GetInt64());
        Assert.DoesNotContain("A private workflow diagram", uploaded.BodyText);
        Assert.Equal(original, await OpenContentAsync(uploaded, info.KeyId, ring, Ct));
        Assert.Empty(Directory.EnumerateFiles(machine.Home, "exhibit-*"));
    }

    [Fact]
    public async Task Obsolete_lock_flag_uploads_plain_job_data_on_a_service_with_job_artifacts()
    {
        using var machine = new TestMachine();
        using var http = new HttpClient(machine.Server, false) { BaseAddress = new Uri(FakeServer.Url + "/") };
        machine.Server.On(HttpMethod.Get, "/api/server", _ => FakeServer.Json(new ServerCapabilitiesResponse
        { Product = "messagebus.ai", Capabilities = [WorkflowCapabilities.Workflows, WorkflowCapabilities.JobArtifacts] }));
        machine.Server.On(HttpMethod.Post, Route, _ => new(HttpStatusCode.Created) { Content = new StringContent("""{"id":"ex_test"}""") });
        var exhibits = new Exhibits(http, "ws_test", Step(true), machine.Home,
            _ => throw new InvalidOperationException("Job data is never sealed to the workspace key."), machine.Home);
        var folder = Directory.CreateDirectory(Path.Combine(machine.Home, ".mbus", "exhibits")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "recording.txt"), "Job data", Ct);
        Assert.Single(await exhibits.UploadFolderAsync(folder, Ct));
        var uploaded = machine.Server.Single(HttpMethod.Post, Route);
        using var metadata = Metadata(uploaded);
        Assert.False(metadata.RootElement.GetProperty("locked").GetBoolean());
        Assert.Equal("Job data", Encoding.UTF8.GetString(Content(uploaded)));
    }

    internal static async Task<byte[]> OpenContentAsync(RecordedRequest request, string keyId, KeyRing ring, CancellationToken ct)
    {
        using var input = new MemoryStream(Content(request));
        Assert.Equal("mbus-sealed-exhibit/1", Encoding.ASCII.GetString((await PipeRunTools.ReadLineAsync(input, 100, ct))!));
        var encryption = MessageBusJson.Deserialize<EncryptionInfo>(Encoding.UTF8.GetString((await PipeRunTools.ReadLineAsync(input, 16384, ct))!))!;
        Assert.Equal(keyId, encryption.KeyId);
        using var opened = new MemoryStream();
        await MessageCrypto.OpenAsync(input, opened, encryption, ring, ct);
        return opened.ToArray();
    }

    [Theory]
    [InlineData("report.txt", false)]
    [InlineData("report.json", true)]
    [InlineData("report.svg", false)]
    [InlineData("report.unknown", true)]
    public async Task Secret_in_text_is_refused_before_any_upload(string name, bool locked)
    {
        using var machine = new TestMachine();
        using var http = new HttpClient(machine.Server, false) { BaseAddress = new Uri(FakeServer.Url + "/") };
        var exhibits = new Exhibits(http, "ws_test", Step(locked), machine.Home,
            _ => throw new InvalidOperationException("Must scan before resolving keys"), machine.Home);
        await File.WriteAllTextAsync(Path.Combine(machine.Home, name), "Credential: ghp_" + new string('A', 36), Ct);
        var error = await Assert.ThrowsAsync<McpToolException>(() => exhibits.UploadAsync(name, ct: Ct));
        Assert.Equal(McpErrorCodes.InvalidInput, error.Error.Code);
        Assert.Contains("github-token", error.Message);
        Assert.Empty(machine.Server.Requests);
        Assert.Empty(exhibits.References);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Service_size_refusal_is_preserved_without_a_client_limit(bool json)
    {
        using var machine = new TestMachine();
        using var http = new HttpClient(machine.Server, false) { BaseAddress = new Uri(FakeServer.Url + "/") };
        Support(machine.Server);
        const string message = "This step allows exhibits up to 12 bytes.";
        machine.Server.On(HttpMethod.Post, Route, _ => new(HttpStatusCode.RequestEntityTooLarge)
        { Content = new StringContent(json ? "{\"message\":\"" + message + "\"}" : message) });
        var exhibits = new Exhibits(http, "ws_test", Step(), machine.Home, _ => throw new InvalidOperationException(), machine.Home);
        await File.WriteAllTextAsync(Path.Combine(machine.Home, "report.txt"), "A document longer than 12 bytes.", Ct);
        var error = await Assert.ThrowsAsync<McpToolException>(() => exhibits.UploadAsync("report.txt", ct: Ct));
        Assert.Equal(message, error.Error.Message);
        Assert.Equal(McpErrorCodes.TooLarge, error.Error.Code);
        machine.Server.Single(HttpMethod.Post, Route);
        Assert.Empty(exhibits.References);
    }

    [Fact]
    public async Task Tool_requires_workflow_context_and_paths_inside_the_working_folder()
    {
        using var h = new ApprovalImpactTests.Harness();
        await using var runner = new RunnerHarness();
        using var run = RunWorkspace.Create(h.Machine.Home, "dlv_exhibit", 1);
        Directory.CreateDirectory(run.WorkTree);
        var delivery = runner.Task("dlv_exhibit");
        var request = new RunToolsRequest(run, delivery, new PermissionProfile { Name = "worker" }, p => p);
        var options = request.WithExhibits(h.Options with { TempDirectory = run.Root });
        Assert.Null(options.AdditionalRunTool);
        await using var tools = new LocalTools(options);
        var result = await ApprovalImpactTests.CallAsync(tools, "add_exhibit", """{"path":"report.txt"}""");
        Assert.True(result.IsError);
        Assert.Contains("Exhibits belong to workflow steps.", result.StructuredContent.ToString());
        var exhibits = new Exhibits(h.Http, "ws_test", Step(), run.WorkTree, _ => throw new InvalidOperationException(), run.Root);
        await File.WriteAllTextAsync(Path.Combine(run.Root, "outside.txt"), "Outside work folder", Ct);
        await Assert.ThrowsAsync<McpToolException>(() => exhibits.UploadAsync("../outside.txt", ct: Ct));
        Assert.Empty(h.Machine.Server.Requests);
    }

    [Theory]
    [InlineData("design.md", "text/markdown")]
    [InlineData("notes.log", "text/plain")]
    public async Task Tool_uploads_text_given_as_content_under_its_name_without_a_file(string name, string mediaType)
    {
        using var h = new ApprovalImpactTests.Harness();
        await using var runner = new RunnerHarness();
        using var run = RunWorkspace.Create(h.Machine.Home, "dlv_exhibit", 1);
        Directory.CreateDirectory(run.WorkTree);
        Support(h.Machine.Server);
        await using var tools = StepTools(h, runner, run);
        const string text = "# Design\n\nQueue the uploads: naïve retries lose order.";

        var result = await ApprovalImpactTests.CallAsync(tools, "add_exhibit",
            new JsonObject { ["content"] = text, ["name"] = name, ["caption"] = "Upload design" }.ToJsonString());

        Assert.True(result.IsError != true, result.StructuredContent.ToString());
        var uploaded = h.Machine.Server.Single(HttpMethod.Post, Route);
        using var metadata = Metadata(uploaded);
        Assert.Equal(name, metadata.RootElement.GetProperty("name").GetString());
        Assert.Equal(mediaType, metadata.RootElement.GetProperty("mediaType").GetString());
        Assert.Equal("document", metadata.RootElement.GetProperty("kind").GetString());
        Assert.Equal("Upload design", metadata.RootElement.GetProperty("caption").GetString());
        Assert.Equal(Encoding.UTF8.GetByteCount(text), metadata.RootElement.GetProperty("size").GetInt64());
        Assert.Equal(text, Encoding.UTF8.GetString(Content(uploaded)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(run.WorkTree));
    }

    [Theory]
    [InlineData("""{"path":"plan.md","content":"Text","name":"design.md"}""", "content")]
    [InlineData("""{"content":"Text"}""", "name")]
    [InlineData("""{"path":null,"content":"Text","name":"design.md"}""", "path")]
    [InlineData("""{"content":null,"name":"design.md"}""", "content")]
    [InlineData("""{"content":"Text","name":null}""", "name")]
    [InlineData("""{"path":"plan.md","name":"design.md"}""", "name")]
    [InlineData("""{"content":"Text","name":"../design.md"}""", "name")]
    [InlineData("""{"content":"Text","name":"design.png"}""", "name")]
    [InlineData("""{"content":"Credential: {secret}","name":"design.md"}""", "content")]
    [InlineData("""{"path":"missing.md","kind":"poster"}""", "kind")]
    public async Task Tool_refuses_arguments_it_cannot_take_before_any_upload(string arguments, string field)
    {
        using var h = new ApprovalImpactTests.Harness();
        await using var runner = new RunnerHarness();
        using var run = RunWorkspace.Create(h.Machine.Home, "dlv_exhibit", 1);
        Directory.CreateDirectory(run.WorkTree);
        Support(h.Machine.Server);
        await File.WriteAllTextAsync(Path.Combine(run.WorkTree, "plan.md"), "Proposed implementation", Ct);
        await using var tools = StepTools(h, runner, run);

        var result = await ApprovalImpactTests.CallAsync(tools, "add_exhibit",
            arguments.Replace("{secret}", "ghp_" + new string('A', 36), StringComparison.Ordinal));

        Assert.True(result.IsError);
        var error = result.StructuredContent!.Value.Deserialize<McpError>(MessageBusJson.Options)!;
        Assert.Equal(McpErrorCodes.InvalidInput, error.Code);
        Assert.Equal(field, error.Field);
        Assert.Empty(h.Machine.Server.Requests);
    }

    private static LocalTools StepTools(ApprovalImpactTests.Harness h, RunnerHarness runner, RunWorkspace run)
    {
        var delivery = runner.Task("dlv_exhibit") with { StepContext = Step() };
        var request = new RunToolsRequest(run, delivery, new PermissionProfile { Name = "worker" }, p => p);
        return new LocalTools(request.WithExhibits(h.Options with { TempDirectory = run.Root }));
    }

    [Theory]
    [InlineData(null, "nothing-to-record")]
    [InlineData(0, "recorded")]
    [InlineData(1, "tests-failed")]
    public async Task Walkthrough_uploads_named_recordings_for_both_test_outcomes(int? exit, string outcome)
    {
        using var h = new ApprovalImpactTests.Harness();
        await using var runner = new RunnerHarness();
        Support(h.Machine.Server);
        var work = runner.Scratch;
        if (exit is not null)
        {
            await File.WriteAllTextAsync(Path.Combine(work, "playwright.config.ts"),
                "export default { testDir: './tests' };", Ct);
            Directory.CreateDirectory(Path.Combine(work, "tests"));
            await File.WriteAllTextAsync(Path.Combine(work, "tests", "walkthrough.spec.ts"), """
                import { test } from '@playwright/test';
                test('shows the list', async ({ page }, testInfo) => {
                    const body = await page.screenshot();
                    await testInfo.attach('Tasks in priority order', { body, contentType: 'image/png' });
                    await page.screenshot({ path: testInfo.outputPath('list.png') });
                });
                """, Ct);
        }

        var step = Step();
        var result = await new RecordWalkthroughAction(_ => "node").RunAsync(new RunnerActionContext
        {
            Delivery = runner.Task("dlv_walkthrough") with { StepContext = step },
            WorkDirectory = work,
            RunDirectory = runner.Scratch,
            Log = TextWriter.Null,
            Exhibits = new Exhibits(h.Http, "ws_test", step, work, _ => throw new InvalidOperationException(), work),
            RunProcessAsync = async (launch, ct) =>
            {
                Assert.NotNull(exit);
                Assert.Equal(work, launch.WorkingDirectory);
                var config = await File.ReadAllTextAsync(launch.Arguments[launch.Arguments.ToList().IndexOf("--config") + 1], ct);
                Assert.Contains("import original from './playwright.config.ts'", config);
                Assert.Contains("video: 'on', screenshot: 'on', trace: 'on'", config);
                var output = launch.Arguments[launch.Arguments.ToList().IndexOf("--output") + 1];
                Directory.CreateDirectory(output);
                foreach (var name in new[] { "list.png", "video.webm", "trace.zip", "notes.txt" })
                    await File.WriteAllBytesAsync(Path.Combine(output, name), [0, 1, 2], ct);

                var report = $$$"""
                    {"suites":[{"suites":[{"specs":[{"tests":[{"results":[{"attachments":[
                        {"name":"Tasks in priority order","contentType":"image/png","body":"AAEC"},
                        {"name":"trace","contentType":"application/zip","path":{{{JsonSerializer.Serialize(Path.Combine(output, "trace.zip"))}}}},
                        {"name":"video","contentType":"video/webm","path":{{{JsonSerializer.Serialize(Path.Combine(output, "video.webm"))}}}}
                    ]}]}]}]}]}]}
                    """;
                await File.WriteAllTextAsync(launch.Environment["PLAYWRIGHT_JSON_OUTPUT_FILE"]!, report, ct);
                return (exit.Value, []);
            },
        }, Ct);

        Assert.Equal(SettleStatus.Succeeded, result.Status);
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(exit, result.ExitCode);
        var uploads = h.Machine.Server.Requests.Where(request => request.Uri.AbsolutePath == Route).ToArray();
        if (exit is null)
        {
            Assert.Empty(uploads);
            Assert.Empty(result.Refs);
            return;
        }

        Assert.Equal(4, result.Refs.Count);
        Assert.Equal(4, uploads.Length);
        AssertUpload(uploads[0], "screenshot", "Tasks in priority order");
        AssertUpload(uploads[1], "trace", "trace");
        AssertUpload(uploads[2], "video", "video");
        AssertUpload(uploads[3], "screenshot", "list.png");
        Assert.Empty(Directory.EnumerateFiles(work, ".mbus-walkthrough-*"));
    }

    [Fact]
    public async Task Walkthrough_explains_when_the_required_browser_is_missing()
    {
        using var h = new ApprovalImpactTests.Harness();
        await using var runner = new RunnerHarness();
        var work = runner.Scratch;
        await File.WriteAllTextAsync(Path.Combine(work, "playwright.config.cjs"), "module.exports = {};", Ct);
        var step = Step();
        var result = await new RecordWalkthroughAction(_ => "node").RunAsync(new RunnerActionContext
        {
            Delivery = runner.Task("dlv_walkthrough") with { StepContext = step },
            WorkDirectory = work,
            RunDirectory = runner.Scratch,
            Log = TextWriter.Null,
            Exhibits = new Exhibits(h.Http, "ws_test", step, work, _ => throw new InvalidOperationException(), work),
            RunProcessAsync = async (launch, ct) =>
            {
                await File.WriteAllTextAsync(launch.Environment["PLAYWRIGHT_JSON_OUTPUT_FILE"]!, """
                    {"errors":[{"message":"browserType.launch: Executable doesn't exist at chromium"}]}
                    """, ct);
                return (1, []);
            },
        }, Ct);

        Assert.Equal(SettleStatus.Failed, result.Status);
        Assert.Contains("browser required by this Playwright project is not installed", result.Error);
    }

    private static void AssertUpload(RecordedRequest request, string kind, string caption)
    {
        using var metadata = Metadata(request);
        Assert.Equal(kind, metadata.RootElement.GetProperty("kind").GetString());
        Assert.Equal(caption, metadata.RootElement.GetProperty("caption").GetString());
    }

    private static void Support(FakeServer server)
    {
        server.On(HttpMethod.Get, "/api/server", _ => FakeServer.Json(new ServerCapabilitiesResponse
        { Product = "messagebus.ai", Capabilities = [WorkflowCapabilities.Workflows] }));
        server.On(HttpMethod.Post, Route, _ => new(HttpStatusCode.Created) { Content = new StringContent("""{"id":"ex_test"}""") });
    }

    private sealed class CommandSandbox : IRunSandbox
    {
        public ProcessLaunch Wrap(ProcessLaunch launch, RunWorkspace workspace, PermissionProfile profile) => launch;
    }

    internal static JsonDocument Metadata(RecordedRequest request)
    {
        var text = request.BodyText;
        var start = text.IndexOf('{');
        return JsonDocument.Parse(text[start..text.IndexOf("\r\n", start, StringComparison.Ordinal)]);
    }

    internal static byte[] Content(RecordedRequest request)
    {
        var text = Encoding.Latin1.GetString(request.Body);
        var part = text.IndexOf("name=content", StringComparison.Ordinal);
        if (part < 0) part = text.IndexOf("name=\"content\"", StringComparison.Ordinal);
        Assert.True(part >= 0, text);
        var start = text.IndexOf("\r\n\r\n", part, StringComparison.Ordinal) + 4;
        var end = text.LastIndexOf("\r\n--", StringComparison.Ordinal);
        return request.Body[start..end];
    }
}
