using System.Net;
using System.Text.Json;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Runner.Actions;
using MessageBus.Cli.Runner.Sandbox;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Runner;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class OpenPullRequestActionTests
{
    private const string Token = "fake-action-token";
    private const string Pull = """{"number":42,"html_url":"https://github.com/example/repo/pull/42","node_id":"PR_example"}""";

    [Theory]
    [InlineData(null, "HOW-TESTED: ran X, passed\r\n- ran Y\r\ndotnet test: passed\r\n**Docs impact:** none (internal)",
        "Docs Impact: ignored", "ran X, passed\n- ran Y\ndotnet test: passed", "none (internal)")]
    [InlineData(null, "how-tested:\n- dotnet build MessageBus.Client.slnx: passed\n- dotnet test --solution MessageBus.Client.slnx: 2,317 passed",
        "", "- dotnet build MessageBus.Client.slnx: passed\n- dotnet test --solution MessageBus.Client.slnx: 2,317 passed", null)]
    [InlineData(null, "how-tested:\n1. dotnet build: passed\n2) dotnet test: passed\n**outcome**: ready",
        "", "1. dotnet build: passed\n2) dotnet test: passed", null)]
    [InlineData(null, "how-tested: ran build\ndocs-impact: none (internal)",
        "", "ran build", "none (internal)")]
    [InlineData(null, "## **How tested**\n\nBuild passed.\n\nPrivate paragraph.\n## Docs-impact\nNone\n## Notes\nIgnored",
        "", "Build passed.", "None")]
    [InlineData("""
        {"outputs":{"How tested":" from outputs ","docs-impact":false},"docs impact":" from data "}
        """, "**How-tested**: from details\nDocs impact: from details", "", "from outputs", "from data")]
    [InlineData("""{"how-tested":" ", "docs-impact":null}""",
        "````md\n```\nHow tested: ignored\n````\nDocs impact:   \n~~~\n## How tested\nIgnored\n~~~",
        "How tested: from summary\nDocs impact: from summary", "from summary", "from summary")]
    [InlineData(null, "## How tested\nBuild passed.\nprivate-review: internal notes", "", "Build passed.", null)]
    [InlineData(null, "## How tested\n\n```sh\ndotnet build\n\ndotnet test\n```\n\nPrivate paragraph.",
        "", "```sh\ndotnet build\n\ndotnet test\n```", null)]
    [InlineData(null, "## How tested\n\n~~~sh\ndotnet test\n~~~\nPrivate paragraph.\n## Docs impact\nNone",
        "", "~~~sh\ndotnet test\n~~~", "None")]
    [InlineData(null, "Unrelated prose mentions how-tested: ignored.", "## Docs impact\n  ", null, null)]
    public void Reads_reported_values_from_the_reply(string? data, string details, string summary,
        string? howTested, string? docsImpact)
    {
        using var document = data is null ? null : JsonDocument.Parse(data);
        var report = PullRequestReport.Read(new MessageBody { Summary = summary, Details = details, Data = document?.RootElement });

        Assert.Equal(new PullRequestReport(howTested, docsImpact), report);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, true, "Pull request is in CLEAN status.")]
    [InlineData(false, true, "Pull request is in CLEAN status.", HttpStatusCode.MethodNotAllowed)]
    [InlineData(false, true, "Pull request Protected branch rules not configured for this branch")]
    [InlineData(false, true, "Auto-merge unavailable.", HttpStatusCode.OK, 1)]
    [InlineData(false, true, "Auto-merge unavailable.", HttpStatusCode.OK, 3)]
    [InlineData(true, true, "Pull request is in CLEAN status.")]
    [InlineData(false, true, "Auto-merge refused for " + Token)]
    [InlineData(false, true, "Auto-merge\n  is disabled.\u0000")]
    [InlineData(true, false)]
    [InlineData(false, true, null, HttpStatusCode.OK, 0, true)]
    [InlineData(false, true, "Auto-merge denied for this queue.", HttpStatusCode.OK, 0, true)]
    [InlineData(false, true, "Auto-merge denied for this queue.", HttpStatusCode.OK, 0, true, true)]
    [InlineData(false, true, null, HttpStatusCode.OK, 0, false, false, HttpStatusCode.Forbidden)]
    [InlineData(false, true, "Auto-merge denied for this queue.", HttpStatusCode.OK, 0, true, true, HttpStatusCode.Forbidden)]
    [InlineData(false, true, "Merge method is not allowed for this branch.", HttpStatusCode.OK, 0, false, false, HttpStatusCode.Forbidden)]
    [InlineData(false, true, "Auto-merge denied for this queue.", HttpStatusCode.OK, 0, true, true, null, true)]
    [InlineData(false, true, "Auto-merge denied for this queue.", HttpStatusCode.OK, 0, true, true, null, true, HttpStatusCode.Conflict)]
    [InlineData(false, true, "Auto-merge denied for this queue.", HttpStatusCode.OK, 0, true, true, null, true, HttpStatusCode.Conflict, false)]
    public async Task Pushes_source_and_opens_or_reuses_pull_request(bool existing, bool autoMerge,
        string? refusal = null, HttpStatusCode squashStatus = HttpStatusCode.OK, int nullReads = 0, bool usesQueue = false,
        bool enqueueSucceeds = false, HttpStatusCode? queueFailure = null, bool failRedeliveryLookup = false,
        HttpStatusCode redeliveryEnqueueStatus = HttpStatusCode.OK, bool matchingQueuedHead = true)
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, autoMerge);
        var remote = Path.Combine(directory.Path, "remote.git");
        var api = new FakeGitHub(existing, refusal: refusal, squashStatus: squashStatus, nullReads: nullReads,
            usesQueue: usesQueue, enqueueSucceeds: enqueueSucceeds, queueFailure: queueFailure);
        using var http = new HttpClient(api);
        var credentials = new Credentials();
        var time = new RunnerTestTime(DateTimeOffset.UnixEpoch);
        var action = new OpenPullRequestAction(credentials, http, remote, time: time);

        await PreparePushAsync(context, remote);
        var input = Directory.CreateDirectory(Path.Combine(context.InputsDirectory, "implement")).FullName;
        await File.WriteAllTextAsync(Path.Combine(input, "branch.txt"), "topic/reviewed\n", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(input, "summary.txt"), "Implemented due dates for @reviewer and @org/team. Run `npm i @types/node`. Email dev@example.test.", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(input, "exhibits.json"),
            """[{"name":"preview.png","caption":"Due date editor","mediaType":"image/png","size":12}]""", TestContext.Current.CancellationToken);
        var review = Directory.CreateDirectory(Path.Combine(context.InputsDirectory, "review")).FullName;
        await File.WriteAllTextAsync(Path.Combine(review, "summary.txt"), "Tests reviewed by `@reviewer`. Stray ` before @stray and escaped \\` before @escaped. Thanks &#64;user, &#X40;hex, &CoMmAt;team and @&#64stacked.", TestContext.Current.CancellationToken);

        var ct = TestContext.Current.CancellationToken;
        var run = action.RunAsync(context, ct);
        for (var retry = 0; retry < Math.Min(nullReads, 2); retry++)
        {
            var delay = time.Delays.Reader.ReadAsync(ct).AsTask();
            Assert.Same(delay, await Task.WhenAny(run, delay));
            Assert.Equal(TimeSpan.FromSeconds(2), await delay);
            time.Advance(TimeSpan.FromSeconds(2));
        }
        var unexpectedDelay = time.Delays.Reader.WaitToReadAsync(ct).AsTask();
        Assert.Same(run, await Task.WhenAny(run, unexpectedDelay));
        var result = await run;

        var failed = refusal is not null && !enqueueSucceeds && (usesQueue || squashStatus != HttpStatusCode.OK
            || nullReads == 3 || refusal is "Auto-merge refused for " + Token or "Auto-merge\n  is disabled.\u0000" or "Merge method is not allowed for this branch.");
        Assert.Equal(failed ? SettleStatus.Failed : SettleStatus.Succeeded, result.Status);
        Assert.Equal(failed ? "failed" : "opened", result.Outcome);
        if (failed) Assert.Equal(result.Summary, result.Error);
        var reference = Assert.Single(result.Refs);
        Assert.Equal("github.pr", reference.Kind);
        Assert.Equal(42, reference.Number);
        Assert.Equal("https://github.com/example/repo/pull/42", reference.Url);
        var pushedHead = await GitAsync(remote, "rev-parse", "refs/heads/topic/reviewed");
        Assert.Equal(await GitAsync(context.WorkDirectory, "rev-parse", "refs/heads/topic/reviewed"), pushedHead);
        if (api.Methods.Contains("PUT"))
            Assert.Equal(pushedHead, api.MergeSha);
        Assert.Equal("refs/heads/topic/reviewed", await GitAsync(remote, "for-each-ref", "--format=%(refname)"));
        Assert.True(credentials.Request?.CanPush);
        Assert.Equal("https://github.com/example/repo.git", credentials.Request?.Repository.AbsoluteUri);
        if (autoMerge)
            Assert.Equal(1, api.QueueQueries);
        else
            Assert.Equal(0, api.QueueQueries);
        var githubMethods = api.Methods.Where(method => method is not ("QUEUE" or "PR_QUEUE")).ToArray();
        if (usesQueue && refusal is not null)
            Assert.Equal(pushedHead, api.EnqueuedHead);
        Assert.Equal(autoMerge ? 1 : 0, api.AutoMergeRequests);
        Assert.Equal(queueFailure is not null && refusal is not null ? 1 : 0, api.PullQueueQueries);
        if (queueFailure is not null && usesQueue)
            Assert.Equal(["GET", "GET", "POST", "QUEUE", "POST", "PR_QUEUE", "ENQUEUE"], api.Methods);
        switch (refusal)
        {
            case "Auto-merge denied for this queue.":
                Assert.Equal(["GET", "GET", "POST", "POST", "ENQUEUE"], githubMethods);
                Assert.Equal(enqueueSucceeds ? "Pull request #42 is open."
                    : "Pull request #42 is open. Auto-merge is off: GitHub refused to enqueue the pull request: Required checks are pending.",
                    result.Summary);
                break;
            case "Auto-merge unavailable." when nullReads == 3:
                Assert.Equal(["GET", "GET", "POST", "POST", "GET", "GET", "GET"], githubMethods);
                Assert.Equal("Pull request #42 is open. Auto-merge is off: Auto-merge unavailable.", result.Summary);
                break;
            case "Auto-merge unavailable.":
                Assert.Equal(["GET", "GET", "POST", "POST", "GET", "GET", "PUT"], githubMethods);
                Assert.Contains("squash merged right away", result.Summary);
                break;
            case "Pull request is in CLEAN status.":
            case "Pull request Protected branch rules not configured for this branch":
                Assert.Equal(existing ? ["GET", "POST", "PUT"] : ["GET", "GET", "POST", "POST", "PUT"], githubMethods);
                if (squashStatus == HttpStatusCode.OK)
                    Assert.Contains("squash merged right away", result.Summary);
                else
                    Assert.Equal("Pull request #42 is open. Auto-merge is off: Squash merge the pull request failed (HTTP 405).",
                        result.Summary);
                break;
            case "Auto-merge refused for " + Token:
                Assert.Equal(["GET", "GET", "POST", "POST", "GET"], githubMethods);
                Assert.Equal("Pull request #42 is open. Auto-merge is off: GitHub did not enable auto-merge.", result.Summary);
                break;
            case "Merge method is not allowed for this branch.":
                Assert.Equal(["GET", "GET", "POST", "POST", "GET"], githubMethods);
                Assert.EndsWith(refusal, result.Summary);
                break;
            case not null:
                Assert.Equal(["GET", "GET", "POST", "POST", "GET"], githubMethods);
                Assert.Equal("Pull request #42 is open. Auto-merge is off: Auto-merge is disabled.", result.Summary);
                break;
            default:
                Assert.Equal(existing ? ["GET"] : ["GET", "GET", "POST", "POST"], githubMethods);
                break;
        }
        if (usesQueue && enqueueSucceeds)
        {
            api.QueuedHead = matchingQueuedHead ? pushedHead : new string('a', pushedHead.Length);
            api.QueuedEnqueueStatus = redeliveryEnqueueStatus;
            api.Methods.Clear();
            api.FailNextPullQueueLookup = failRedeliveryLookup;

            var repeated = await action.RunAsync(context, ct);

            Assert.Equal(matchingQueuedHead ? SettleStatus.Succeeded : SettleStatus.Failed, repeated.Status);
            Assert.Equal(matchingQueuedHead ? "opened" : "failed", repeated.Outcome);
            Assert.Equal(reference, Assert.Single(repeated.Refs));
            if (!matchingQueuedHead)
                Assert.EndsWith("Enqueue the pull request failed (HTTP 409).", repeated.Summary);
            Assert.Equal(failRedeliveryLookup
                ? ["GET", "QUEUE", "PR_QUEUE", "POST", "ENQUEUE", "PR_QUEUE"]
                : ["GET", "QUEUE", "PR_QUEUE"], api.Methods);
            Assert.Equal(failRedeliveryLookup ? 2 : 1, api.AutoMergeRequests);
        }

        Assert.DoesNotContain(Token, log.ToString());
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(result));
        Assert.DoesNotContain(Token, await File.ReadAllTextAsync(Path.Combine(remote, "config"), TestContext.Current.CancellationToken));
        if (!existing)
        {
            Assert.Contains("- Reviewed work", api.Description);
            Assert.Contains("Support due dates in the editor.", api.Description);
            Assert.Contains("1 file changed", api.Description);
            Assert.DoesNotContain("## How tested", api.Description);
            Assert.DoesNotContain("No test step ran", api.Description);
            Assert.DoesNotContain('\r', api.Description);
            Assert.Contains("## Evidence", api.Description);
            Assert.Contains("- preview.png — Due date editor", api.Description);
            Assert.EndsWith("Fixes #17\n\nDocs impact: not reported", api.Description);
            Assert.DoesNotContain("[Workflow job]", api.Description);
            Assert.StartsWith("## Summary\n\nImplemented due dates for reviewer and org/team. Run `npm i types/node`. Email dev@example.test.\n\n## Step summaries\n\n### review\n\nTests reviewed by `reviewer`. Stray ` before stray and escaped \\` before escaped. Thanks user, hex, team and stacked.", api.Description);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("local", false)]
    [InlineData("remote", false)]
    [InlineData("symlink", false)]
    [InlineData("oversized", false)]
    [InlineData(null, true)]
    public async Task Description_orders_workflow_results_and_appends_base_template(string? templateSource, bool missingBase)
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        using var inputs = new StepInputsTests.InputServer();
        var context = CreateContext(harness, directory.Path, log, false) with
        {
            ServerUrl = new Uri("https://workflow.example.test/team/"),
        };
        using var workspace = RunWorkspace.Create(directory.Path, context.Delivery.DeliveryId, 1, context.WorkDirectory);
        var stepContext = context.Delivery.StepContext!;
        var design = new StepInput { FromStep = "design", What = "result", ThreadId = "thr_design" };
        var workflowInputs = new[] { design }.Concat(stepContext.Inputs).ToArray();
        context = context with
        {
            Delivery = context.Delivery with { StepContext = stepContext with { Inputs = workflowInputs } },
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };
        var remote = Path.Combine(directory.Path, "remote.git");
        await PreparePushAsync(context, remote);
        var ct = TestContext.Current.CancellationToken;
        const string privateValue = "draft confidence assessment 17";
        foreach (var step in workflowInputs)
        {
            var notes = $"Notes for {step.FromStep} from @org/team.";
            if (step.FromStep == "review") notes += "\n" + new string('x', 70000) + " beyond the description budget";
            var data = JsonSerializer.SerializeToElement(new
            {
                prNotes = notes,
                outputs = new Dictionary<string, object?> { ["private-review"] = null },
            });
            var summary = $"Summary for {step.FromStep}.";
            if (step.FromStep == "review") summary += "\n" + new string('y', 70000) + " beyond the summary budget";
            inputs.Reply(context.Delivery, step.FromStep, summary, $"private-review: {privateValue}",
                [], stored: true, data: data);
        }
        var prepared = await StepInputs.PrepareAsync(context.Delivery with
        {
            StepContext = stepContext with { Inputs = workflowInputs.Select(step => step with { What = "result" }).ToArray() },
        }, workspace, inputs.Source, _ => null, launch => launch, ct);
        context = context with { PullRequestNotes = prepared.PullRequestNotes };

        const string template = "<!-- Release checklist -->\n- [ ] Docs impact reviewed";
        if (!missingBase)
        {
            await GitAsync(context.WorkDirectory, "switch", "main");
            if (templateSource is "remote" or "oversized")
            {
                await CommitTemplateAsync(templateSource == "remote" ? template : new string('x', 65537));
                await GitAsync(context.WorkDirectory, "update-ref", "refs/remotes/origin/main", "HEAD");
            }
            else if (templateSource is null)
            {
                await GitAsync(context.WorkDirectory, "update-ref", "refs/remotes/origin/main", "HEAD");
            }
            if (templateSource == "symlink")
                await CommitTemplateAsync("other-template.md", symlink: true);
            else
                await CommitTemplateAsync(templateSource == "local" ? template : "Local template @local");
        }
        await GitAsync(context.WorkDirectory, "switch", "topic/reviewed");
        await CommitTemplateAsync("Topic template @injected");
        if (missingBase) await GitAsync(context.WorkDirectory, "branch", "-D", "main");
        var api = new FakeGitHub(false);
        using var http = new HttpClient(api);

        var result = await new OpenPullRequestAction(new Credentials(), http, remote).RunAsync(context, ct);

        Assert.True(result.Status == SettleStatus.Succeeded, result.Summary);
        Assert.StartsWith("""
            ## Summary

            Summary for implement.

            [Workflow job](https://workflow.example.test/team/jobs/job_example)

            ## Step summaries

            ### design

            Summary for design.

            ### review

            Summary for review.
            """.ReplaceLineEndings("\n"), api.Description);
        Assert.Contains("""
            …

            ## Step notes

            ### design

            Notes for design from org/team.

            ### implement

            Notes for implement from org/team.

            ### review

            Notes for review from org/team.
            """.ReplaceLineEndings("\n"), api.Description);
        Assert.Contains("…\n\n## What changed and why", api.Description);
        Assert.DoesNotContain(privateValue, api.Description);
        Assert.DoesNotContain("beyond the description budget", api.Description);
        Assert.DoesNotContain("beyond the summary budget", api.Description);
        Assert.DoesNotContain("Local template", api.Description);
        Assert.DoesNotContain("Topic template", api.Description);
        var expectedEnding = templateSource is "local" or "remote"
            ? "Docs impact: not reported\n\n" + template
            : "Docs impact: not reported";
        Assert.EndsWith(expectedEnding, api.Description);

        async Task CommitTemplateAsync(string contents, bool symlink = false)
        {
            const string path = ".github/pull_request_template.md";
            Directory.CreateDirectory(Path.Combine(context.WorkDirectory, ".github"));
            await File.WriteAllTextAsync(Path.Combine(context.WorkDirectory, path), symlink ? contents : contents + "\n", ct);
            if (symlink)
            {
                // Store a Git symlink without requiring permission to create a filesystem symlink.
                await GitAsync(context.WorkDirectory, "config", "core.symlinks", "false");
                var blob = await GitAsync(context.WorkDirectory, "hash-object", "-w", "--", path);
                await GitAsync(context.WorkDirectory, "update-index", "--add", "--cacheinfo", $"120000,{blob},{path}");
            }
            else
            {
                await GitAsync(context.WorkDirectory, "add", path);
            }
            await GitAsync(context.WorkDirectory, "-c", "user.name=Example", "-c", "user.email=dev@example.test",
                "-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
                "commit", "-m", "Update pull request template");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Credential_in_commit_body_fails_before_credentials_push_or_post(bool beyondCaptureCap)
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, false) with
        {
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };
        var remote = Path.Combine(directory.Path, "remote.git");
        var token = "ghp_" + new string('a', 36);
        await PreparePushAsync(context, remote, new string('x', beyondCaptureCap ? 34000 : 4500) + "\n" + token);
        var api = new FakeGitHub(false);
        using var http = new HttpClient(api);
        var credentials = new Credentials();

        var result = await new OpenPullRequestAction(credentials, http, remote)
            .RunAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(SettleStatus.Failed, result.Status);
        Assert.Equal("The branch's commit messages, change summary or evidence appear to contain a credential; remove it and run the step again.", result.Summary);
        Assert.Equal(result.Summary, result.Error);
        Assert.Null(credentials.Request);
        Assert.Empty(api.Methods);
        Assert.Empty(await GitAsync(remote, "for-each-ref", "--format=%(refname)"));
        Assert.DoesNotContain(token, result.Summary);
        Assert.DoesNotContain(token, log.ToString());
    }

    [Fact]
    public async Task Description_preserves_unicode_and_removes_trailers_and_notification_mentions()
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, false) with
        {
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };
        var remote = Path.Combine(directory.Path, "remote.git");
        await PreparePushAsync(context, remote,
            "Réglage 🚀 requested by @example and @example/team.\n\nCo-Authored-By: Example <dev@example.test>\nSigned-off-by: Example <dev@example.test>");
        await GitAsync(context.WorkDirectory, "config", "i18n.logOutputEncoding", "ISO-8859-1");
        var input = Directory.CreateDirectory(Path.Combine(context.InputsDirectory, "implement")).FullName;
        await File.WriteAllTextAsync(Path.Combine(input, "summary.txt"),
            "Thanks @&#117;ser, café@user, K@user, &commat;&#117;ser, and @-user. Email dev+tag@example.test. Stray @.",
            TestContext.Current.CancellationToken);
        var api = new FakeGitHub(false);
        using var http = new HttpClient(api);

        var result = await new OpenPullRequestAction(new Credentials(), http, remote)
            .RunAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(SettleStatus.Succeeded, result.Status);
        Assert.Contains("Réglage 🚀 requested by example and example/team.", api.Description);
        Assert.DoesNotContain("Co-Authored-By:", api.Description);
        Assert.DoesNotContain("Signed-off-by:", api.Description);
        Assert.Contains("Thanks &#117;ser, caféuser, Kuser, &#117;ser, and -user. Email dev+tag@example.test. Stray .", api.Description);
        Assert.DoesNotContain('\r', api.Description);
    }

    [Fact]
    public async Task Git_capture_keeps_surrogate_pairs_intact_at_the_cap()
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, false);
        await PreparePushAsync(context, Path.Combine(directory.Path, "remote.git"),
            new string('x', 32768 - "- Reviewed work\n".Length - 1) + "🚀more text");

        var changes = await RunnerGit.DescribeChangesAsync(context.WorkDirectory, "main", "topic/reviewed",
            TestContext.Current.CancellationToken);

        Assert.NotNull(changes);
        Assert.Equal(32767, changes.Value.Commits.Length);
        Assert.EndsWith("x", changes.Value.Commits);
    }

    [Fact]
    public async Task Credential_in_exhibit_text_is_checked_before_shortening()
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, false) with
        {
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };
        var remote = Path.Combine(directory.Path, "remote.git");
        await PreparePushAsync(context, remote);
        var input = Directory.CreateDirectory(Path.Combine(context.InputsDirectory, "implement")).FullName;
        await File.WriteAllTextAsync(Path.Combine(input, "exhibits.json"),
            $$"""[{"name":"preview.png","caption":"{{new string('x', 1000)}} ghp_{{new string('a', 36)}}","mediaType":"image/png","size":12}]""",
            TestContext.Current.CancellationToken);
        var api = new FakeGitHub(false);
        using var http = new HttpClient(api);
        var credentials = new Credentials();

        var result = await new OpenPullRequestAction(credentials, http, remote)
            .RunAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(SettleStatus.Failed, result.Status);
        Assert.Contains("appear to contain a credential", result.Summary!);
        Assert.Null(credentials.Request);
        Assert.Empty(api.Methods);
        Assert.Empty(await GitAsync(remote, "for-each-ref", "--format=%(refname)"));
    }

    [Theory]
    [InlineData("github.issue", "example/repo", null, "Fixes #17")]
    [InlineData("github.issue", "example/repo", null, "Fixes #17", true)]
    [InlineData("github.issue", "another/repo", null, "Fixes another/repo#17")]
    [InlineData("ado.workitem", "acme/project/repo", "https://dev.azure.com/acme/project/_workitems/edit/17",
        "Work item: https://dev.azure.com/acme/project/_workitems/edit/17")]
    [InlineData(null, null, null, null)]
    [InlineData(null, null, null, null, false, true)]
    [InlineData(null, null, null, null, true, true)]
    public async Task Description_keeps_the_work_item_and_reported_metadata(string? kind, string? repo, string? url,
        string? workItem, bool withReports = false, bool withReply = false)
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, false);
        context = context with
        {
            Delivery = context.Delivery with
            {
                RunnerAction = context.Delivery.RunnerAction! with
                {
                    OpenPullRequest = context.Delivery.RunnerAction!.OpenPullRequest! with
                    {
                        DocsImpact = withReports && !withReply ? "none (internal refactor)" : null,
                        HowTested = withReports ? "Unit tests passed." + new string('x', 1500) : null,
                    },
                },
                Envelope = context.Delivery.Envelope with
                {
                    Refs = [new Ref { Kind = "git.repository", Url = "https://github.com/example/repo" },
                        .. kind is null ? Array.Empty<Ref>() : [new Ref { Kind = kind, Repo = repo, Url = url, Number = 17 }]],
                },
            },
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };
        var remote = Path.Combine(directory.Path, "remote.git");
        await PreparePushAsync(context, remote, new string('x', 4500));
        if (withReply)
        {
            using var inputs = new StepInputsTests.InputServer();
            using var workspace = RunWorkspace.Create(directory.Path, "dlv_report", 1, context.WorkDirectory);
            var ct = TestContext.Current.CancellationToken;
            var bundlePath = Path.Combine(directory.Path, "code.bundle");
            await GitAsync(context.WorkDirectory, "bundle", "create", bundlePath, "topic/reviewed");
            var attachment = await inputs.AttachmentAsync("att_code", "code.bundle",
                await File.ReadAllBytesAsync(bundlePath, ct), AttachmentFormat.GitBundle, "topic/reviewed");
            inputs.Reply(context.Delivery, "implement", "Implemented due dates.",
                "## How tested\n\nran X, passed\n\nPrivate unlabelled paragraph.\ndocs-impact: none (internal)", [attachment]);
            inputs.Reply(context.Delivery, "review", "Reviewed the change.",
                "how-tested: review only\ndocs-impact: review only", []);
            var prepared = await StepInputs.PrepareAsync(context.Delivery, workspace, inputs.Source,
                command => command, launch => launch, TestContext.Current.CancellationToken);
            context = context with { BranchReport = prepared.BranchReport, InputBranches = prepared.InputBranches };
        }
        var api = new FakeGitHub(false);
        using var http = new HttpClient(api);

        var result = await new OpenPullRequestAction(new Credentials(), http, remote)
            .RunAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(SettleStatus.Succeeded, result.Status);
        Assert.Equal(4000, api.Description.Length);
        var docsLine = withReply ? "Docs impact: none (internal)"
            : withReports ? "Docs impact: none (internal refactor)" : "Docs impact: not reported";
        Assert.EndsWith(workItem is null ? docsLine : workItem + "\n\n" + docsLine, api.Description);
        if (withReports)
            Assert.Contains("## How tested\n\nUnit tests passed." + new string('x', 981) + "…", api.Description);
        else if (withReply)
        {
            Assert.Contains("## How tested\n\nran X, passed", api.Description);
            Assert.DoesNotContain("Private unlabelled paragraph.", api.Description);
        }
        else
            Assert.DoesNotContain("## How tested", api.Description);
        if (workItem is null)
        {
            Assert.DoesNotContain("Fixes ", api.Description);
            Assert.DoesNotContain("Work item:", api.Description);
        }
    }

    [Fact]
    public async Task Retry_reuses_merged_pull_request_for_the_source_head()
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, true) with
        {
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };
        var remote = Path.Combine(directory.Path, "remote.git");
        await PreparePushAsync(context, remote);
        // Use distinct commits to ensure the lookup resolves the named source branch.
        await GitAsync(context.WorkDirectory, "-c", "user.name=Example", "-c", "user.email=dev@example.test",
            "-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            "commit", "--allow-empty", "-m", "Unrelated work");
        var sha = await GitAsync(context.WorkDirectory, "rev-parse", "refs/heads/topic/reviewed");
        var api = new FakeGitHub(false, mergedHead: sha);
        using var http = new HttpClient(api);

        var result = await new OpenPullRequestAction(new Credentials(), http, remote)
            .RunAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(SettleStatus.Succeeded, result.Status);
        Assert.Equal("opened", result.Outcome);
        Assert.Equal("Pull request #42 was already merged.", result.Summary);
        Assert.Equal(42, Assert.Single(result.Refs).Number);
        Assert.Equal(["GET", "GET"], api.Methods);
        Assert.Equal("", await GitAsync(remote, "for-each-ref", "--format=%(refname)"));
    }

    [Theory]
    [InlineData("acme.ghe.com", "api.acme.ghe.com", "", "/graphql")]
    [InlineData("ghes.example.test", "ghes.example.test", "/api/v3", "/api/graphql")]
    public async Task Opens_the_pull_request_on_the_repositorys_GitHub_Enterprise(string host, string apiHost, string restPrefix, string graphQl)
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, autoMerge: true, gitHubHost: host) with
        {
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };
        var remote = Path.Combine(directory.Path, "remote.git");
        await PreparePushAsync(context, remote);
        var api = new FakeGitHub(false, apiHost: apiHost, restPrefix: restPrefix, graphQlPath: graphQl);
        using var http = new HttpClient(api);
        var credentials = new Credentials();

        var result = await new OpenPullRequestAction(credentials, http, remote).RunAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(SettleStatus.Succeeded, result.Status);
        Assert.Equal($"https://{host}/example/repo.git", credentials.Request?.Repository.AbsoluteUri);
        Assert.Equal(1, api.AutoMergeRequests);
        Assert.Contains("Fixes #17", api.Description);
    }

    [Fact]
    public async Task Missing_credential_names_the_repository_and_the_fix()
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, false) with
        {
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };

        var result = await new OpenPullRequestAction(new NoRepoCredentials()).RunAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(SettleStatus.Failed, result.Status);
        Assert.Contains("no GitHub token for example/repo", result.Summary);
        Assert.Contains("Repository access", result.Summary);
    }

    [Fact]
    public async Task Failure_reports_status_without_echoing_remote_response()
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, false) with
        {
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };
        using var http = new HttpClient(new FakeGitHub(false, reject: true));

        var result = await new OpenPullRequestAction(new Credentials(), http).RunAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(SettleStatus.Failed, result.Status);
        Assert.Equal("failed", result.Outcome);
        Assert.Equal("Look up the open pull request failed (HTTP 403).", result.Summary);
        Assert.DoesNotContain(Token, result.Error!);
        Assert.DoesNotContain(Token, log.ToString());
    }

    [Theory]
    [InlineData("create", "POST,PATCH", true)]
    [InlineData("patch-reject", "POST,PATCH", false)]
    [InlineData("existing", "", false)]
    [InlineData("conflict", "POST,GET", false)]
    [InlineData("reject", "", false)]
    public async Task Pushes_source_and_handles_azure_devops_pull_request(string scenario, string followup, bool bearer)
    {
        const string jwt = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJleGFtcGxlIn0.signature";
        const string azurePull = """{"pullRequestId":42,"createdBy":{"id":"example-creator"}}""";
        const string pulls = "/acme/Example%20Project/_apis/git/repositories/example-repo/pullrequests";
        const string version = "?api-version=7.1";
        const string source = "refs/heads/topic/reviewed";
        const string target = "refs/heads/main";
        const string repo = "acme/Example Project/example-repo";
        const string repositoryUrl = "https://dev.azure.com/acme/Example%20Project/_git/example-repo";
        var ct = TestContext.Current.CancellationToken;
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, autoMerge: scenario != "conflict", azureRepo: repo) with
        {
            InputBranches = new Dictionary<string, string> { ["implement"] = "topic/reviewed" },
        };
        context = context with
        {
            Delivery = context.Delivery with
            {
                Envelope = context.Delivery.Envelope with
                {
                    Refs = [.. context.Delivery.Envelope.Refs,
                        new Ref { Kind = "github.issue", Repo = "example/repo", Number = 17 }],
                },
            },
        };
        var remote = Path.Combine(directory.Path, "remote.git");
        await PreparePushAsync(context, remote, new string('x', 4000));
        var input = Directory.CreateDirectory(Path.Combine(context.InputsDirectory, "implement")).FullName;
        var summary = new string('x', 493) + " @reviewer " + new string('x', 4000);
        await File.WriteAllTextAsync(Path.Combine(input, "summary.txt"), summary, ct);
        var secret = bearer ? jwt : Token;
        var credentials = new Credentials(secret);
        var methods = new List<string>();
        using var http = new HttpClient(new FakeAzureDevOps(async (request, token) =>
        {
            methods.Add(request.Method.Method);
            Assert.Equal("api.example.test", request.RequestUri!.Host);
            Assert.Equal(bearer ? "Bearer" : "Basic", request.Headers.Authorization?.Scheme);
            Assert.Equal(bearer ? jwt : Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(":" + Token)),
                request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal(source, await GitAsync(remote, "for-each-ref", "--format=%(refname)"));
                Assert.Equal(pulls, request.RequestUri.AbsolutePath);
                Assert.Equal("?searchCriteria.sourceRefName=refs%2Fheads%2Ftopic%2Freviewed"
                    + "&searchCriteria.targetRefName=refs%2Fheads%2Fmain&searchCriteria.status=active" + "&api-version=7.1",
                    request.RequestUri.Query);
                if (scenario == "reject")
                    return new(HttpStatusCode.Forbidden) { Content = new StringContent(secret) };
                var existing = scenario == "existing"
                    ? """{"pullRequestId":42,"autoCompleteSetBy":{"id":"example-creator"}}"""
                    : methods.Count > 1 ? azurePull : "";
                return new(HttpStatusCode.OK) { Content = new StringContent($$"""{"value":[{{existing}}]}""") };
            }

            Assert.Equal(version, request.RequestUri.Query);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = json.RootElement;
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal(pulls, request.RequestUri.AbsolutePath);
                Assert.Equal(source, body.GetProperty("sourceRefName").GetString());
                Assert.Equal(target, body.GetProperty("targetRefName").GetString());
                Assert.Equal("Add due dates", body.GetProperty("title").GetString());
                var description = body.GetProperty("description").GetString()!;
                Assert.Equal(4000, description.Length);
                Assert.Contains("- Reviewed work", description);
                Assert.DoesNotContain("## How tested", description);
                Assert.DoesNotContain("No test step ran", description);
                Assert.DoesNotContain('\r', description);
                Assert.DoesNotContain("Fixes ", description);
                Assert.EndsWith("Work item: https://github.com/example/repo/issues/17\n\nDocs impact: not reported", description);
                Assert.DoesNotContain("@review", description);
                Assert.StartsWith("## Summary\n\n" + new string('x', 493) + " revie…", description);
                return scenario == "conflict" ? new(HttpStatusCode.Conflict)
                    : new(HttpStatusCode.Created) { Content = new StringContent(azurePull) };
            }

            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal(pulls + "/42", request.RequestUri.AbsolutePath);
            Assert.Equal("example-creator", body.GetProperty("autoCompleteSetBy").GetProperty("id").GetString());
            Assert.Equal("squash", body.GetProperty("completionOptions").GetProperty("mergeStrategy").GetString());
            Assert.Equal(2, body.EnumerateObject().Count());
            return scenario == "patch-reject"
                ? new(HttpStatusCode.Forbidden) { Content = new StringContent(secret) }
                : new(HttpStatusCode.OK);
        })) { BaseAddress = new Uri("https://api.example.test/") };

        var result = await new OpenPullRequestAction(credentials, pushDestination: remote, azureDevOpsHttp: http)
            .RunAsync(context, ct);

        Assert.True(credentials.Request?.CanPush);
        Assert.Equal(repositoryUrl, credentials.Request?.Repository.AbsoluteUri);
        Assert.Equal(followup.Length == 0 ? "GET" : "GET," + followup, string.Join(",", methods));
        Assert.DoesNotContain(secret, log.ToString());
        if (scenario == "reject")
        {
            Assert.Equal(SettleStatus.Failed, result.Status);
            Assert.Equal("failed", result.Outcome);
            Assert.Equal("Look up the open pull request failed (HTTP 403).", result.Summary);
            Assert.Equal(result.Summary, result.Error);
            Assert.Empty(result.Refs);
            return;
        }

        Assert.Equal(SettleStatus.Succeeded, result.Status);
        Assert.Equal("opened", result.Outcome);
        var reference = Assert.Single(result.Refs);
        Assert.Equal("ado.pr", reference.Kind);
        Assert.Equal(repo, reference.Repo);
        Assert.Equal(42, reference.Number);
        Assert.Equal(repositoryUrl + "/pullrequest/42", reference.Url);
        if (scenario == "patch-reject")
            Assert.Equal("Pull request #42 is open. Auto-complete is off: Request pull request auto-complete failed (HTTP 403).",
                result.Summary);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(result));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Prepared_repositories_get_separate_pull_requests_and_only_authorized_git_credentials(bool allowed)
    {
        await using var harness = new RunnerHarness();
        using var directory = new ScratchDirectory();
        using var log = new StringWriter();
        var context = CreateContext(harness, directory.Path, log, autoMerge: false);
        var primary = Assert.Single(context.Delivery.Envelope.Refs);
        var docs = new Ref { Kind = RefKinds.Repository, Repo = "example/docs", Url = "https://github.com/example/docs.git", Path = "guide" };
        var remote = Path.Combine(directory.Path, "remote.git");
        await PreparePushAsync(context, remote);
        var otherCheckout = Directory.CreateDirectory(Path.Combine(directory.Path, "docs")).FullName;
        await PreparePushAsync(context with { WorkDirectory = otherCheckout }, Path.Combine(directory.Path, "unused.git"));
        await GitAsync(otherCheckout, "branch", "-m", "topic/reviewed", "topic/docs");
        var sharedInputs = Directory.CreateDirectory(Path.Combine(context.InputsDirectory, "implement")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sharedInputs, "summary.txt"), "Shared workflow summary.", TestContext.Current.CancellationToken);
        context = context with
        {
            Delivery = context.Delivery with { Envelope = context.Delivery.Envelope with { Refs = allowed ? [primary, docs] : [primary] } },
            RepositoryBranches =
            [
                new(primary, new Uri("https://github.com/example/repo.git"), context.WorkDirectory, "topic/reviewed"),
                new(docs, new Uri(docs.Url!), otherCheckout, "topic/docs"),
            ],
        };
        var api = new MultiGitHub();
        using var http = new HttpClient(api);
        var credentials = new Credentials();
        var result = await new OpenPullRequestAction(credentials, http, remote).RunAsync(context, TestContext.Current.CancellationToken);
        if (!allowed)
        {
            Assert.Equal(SettleStatus.Failed, result.Status);
            Assert.Empty(credentials.Requests);
            Assert.Empty(api.PullRequests);
            Assert.Empty(await GitAsync(remote, "for-each-ref", "--format=%(refname)"));
            return;
        }

        Assert.Equal(SettleStatus.Succeeded, result.Status);
        Assert.Equal(["example/repo", "example/docs"], result.Refs.Select(reference => reference.Repo));
        Assert.Equal(["/example/repo.git", "/example/docs.git"], credentials.Requests.Select(request => request.Repository.AbsolutePath));
        Assert.Equal([("topic/reviewed", "main"), ("topic/docs", "guide")], api.PullRequests.Select(request => (request.Head, request.Base)));
        Assert.All(api.PullRequests, request => Assert.Contains("Shared workflow summary.", request.Description));
        Assert.Contains("Fixes #17", api.PullRequests[0].Description);
        Assert.Contains("Fixes example/repo#17", api.PullRequests[1].Description);
        Assert.Equal(await GitAsync(otherCheckout, "rev-parse", "refs/heads/topic/docs"),
            await GitAsync(remote, "rev-parse", "refs/heads/topic/docs"));
    }

    private sealed class MultiGitHub : HttpMessageHandler
    {
        public List<(string Head, string Base, string Description)> PullRequests { get; } = [];

        private static HttpResponseMessage Response(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get) return Response(HttpStatusCode.OK, "[]");
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.StartsWith("/repos/example/", request.RequestUri!.AbsolutePath);
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var body = json.RootElement;
            PullRequests.Add((body.GetProperty("head").GetString()!, body.GetProperty("base").GetString()!, body.GetProperty("body").GetString()!));
            var repository = request.RequestUri.AbsolutePath.Trim('/').Split('/')[2];
            return Response(HttpStatusCode.Created, JsonSerializer.Serialize(new
            {
                number = 42, html_url = $"https://github.com/example/{repository}/pull/42",
            }));
        }
    }

    private static async Task PreparePushAsync(RunnerActionContext context, string remote,
        string commitBody = "Support due dates in the editor.")
    {
        await GitAsync(context.WorkDirectory, "init");
        await GitAsync(context.WorkDirectory, "switch", "-c", "main");
        await GitAsync(context.WorkDirectory, "-c", "user.name=Example", "-c", "user.email=dev@example.test",
            "-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            "commit", "--allow-empty", "-m", "Initial work");
        await GitAsync(context.WorkDirectory, "switch", "-c", "topic/reviewed");
        await File.WriteAllTextAsync(Path.Combine(context.WorkDirectory, "due-dates.txt"), "Due dates", TestContext.Current.CancellationToken);
        await GitAsync(context.WorkDirectory, "add", "due-dates.txt");
        var messageFile = Path.Combine(context.RunDirectory, "commit-message.txt");
        await File.WriteAllTextAsync(messageFile, "Reviewed work\n\n" + commitBody, TestContext.Current.CancellationToken);
        await GitAsync(context.WorkDirectory, "-c", "user.name=Example", "-c", "user.email=dev@example.test",
            "-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            "commit", "-F", messageFile);
        await GitAsync(context.WorkDirectory, "switch", "-c", "unrelated");
        await GitAsync(context.RunDirectory, "init", "--bare", remote);
    }

    private static RunnerActionContext CreateContext(RunnerHarness harness, string root, TextWriter log, bool autoMerge,
        string? azureRepo = null, string? gitHubHost = null)
    {
        var delivery = harness.Task("dlv_open_pr");
        return new RunnerActionContext
        {
            Delivery = delivery with
            {
                Envelope = delivery.Envelope with
                {
                    Refs = [azureRepo is null ? new Ref
                        {
                            Kind = "github.issue", Repo = "example/repo", Number = 17,
                            Url = gitHubHost is null ? null : $"https://{gitHubHost}/example/repo/issues/17",
                        }
                        : new Ref { Kind = "ado.workitem", Repo = azureRepo }],
                },
                RunnerAction = new RunnerAction
                {
                    Kind = RunnerActionKinds.OpenPullRequest,
                    OpenPullRequest = new OpenPullRequestParameters { BranchFrom = "implement", Base = "main", AutoMerge = autoMerge },
                },
                StepContext = new StepContext
                {
                    JobId = "job_example", StepId = "open-pr", StepName = "Open pull request", Round = 1,
                    AllowedOutcomes = ["opened", "failed"],
                    Inputs =
                    [
                        new StepInput { FromStep = "implement", What = "branch", ThreadId = "thr_implement" },
                        new StepInput { FromStep = "review", What = "result", ThreadId = "thr_review" },
                    ],
                },
            },
            RunDirectory = root,
            WorkDirectory = Directory.CreateDirectory(Path.Combine(root, "work")).FullName,
            Log = log,
        };
    }

    private static async Task<string> GitAsync(string directory, params string[] args)
    {
        var result = await CommandRunner.RunAsync("git", RunnerGit.Arguments(["-C", directory, .. args]),
            TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.True(result.ExitCode == 0, result.Error);
        return result.Output.Trim();
    }

    private sealed class ScratchDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("mbus-open-pr-").FullName;

        public void Dispose() => MessageBus.Cli.Runner.RunWorkspace.TryDelete(Path);
    }

    private sealed class Credentials(string secret = Token) : IRepoCredentialSource
    {
        public string Description => "Test credentials";
        public RepoCredentialRequest? Request { get; private set; }
        public List<RepoCredentialRequest> Requests { get; } = [];

        public Task<RepoCredential?> IssueAsync(RepoCredentialRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            Requests.Add(request);
            return Task.FromResult<RepoCredential?>(new RepoCredential
            {
                UserName = "x-access-token", Secret = secret, ExpiresAt = DateTimeOffset.MaxValue,
            });
        }
    }

    private sealed class FakeAzureDevOps(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            respond(request, ct);
    }

    private sealed class FakeGitHub(bool existing, bool reject = false, string? refusal = null, string? mergedHead = null,
        HttpStatusCode squashStatus = HttpStatusCode.OK, int nullReads = 0, bool usesQueue = false,
        bool enqueueSucceeds = false, HttpStatusCode? queueFailure = null, string apiHost = "api.github.com", string restPrefix = "",
        string graphQlPath = "/graphql")
        : HttpMessageHandler
    {
        private const string StaleHeadSha = "0123456789abcdef0123456789abcdef01234567";
        private int _mergeabilityReads;
        private static string PullWithStaleHead => Pull[..^1] + $$$""","head":{"sha":"{{{StaleHeadSha}}}"}}""";

        public List<string> Methods { get; } = [];
        public string Description { get; private set; } = "";
        public string? MergeSha { get; private set; }
        public int QueueQueries { get; private set; }
        public int PullQueueQueries { get; private set; }
        public string? QueuedHead { get; set; }
        public HttpStatusCode QueuedEnqueueStatus { get; set; } = HttpStatusCode.OK;
        public bool FailNextPullQueueLookup { get; set; }
        public int AutoMergeRequests { get; private set; }
        public string? EnqueuedHead { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Methods.Add(request.Method.Method);
            Assert.Equal(apiHost, request.RequestUri!.Host);
            var path = request.RequestUri.AbsolutePath;
            if (path != graphQlPath)
            {
                Assert.StartsWith(restPrefix + "/repos/", path);
                path = path[restPrefix.Length..];
            }
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            if (request.Method == HttpMethod.Get)
            {
                if (path == "/repos/example/repo/pulls/42")
                {
                    Assert.NotNull(refusal);
                    Assert.Empty(request.RequestUri.Query);
                    var mergeability = nullReads == 0 ? """{"mergeable":true,"mergeable_state":"blocked"}"""
                        : ++_mergeabilityReads <= nullReads ? """{"mergeable":null}"""
                        : """{"mergeable":true,"mergeable_state":"clean"}""";
                    return Response(HttpStatusCode.OK, mergeability);
                }
                Assert.Equal("/repos/example/repo/pulls", path);
                var query = Uri.UnescapeDataString(request.RequestUri.Query);
                if (query == "?state=closed&head=example:topic/reviewed&base=main&per_page=100&page=1")
                {
                    return Response(HttpStatusCode.OK, mergedHead is null ? "[]" :
                        "[" + Pull[..^1] + $$$""","merged_at":"2026-01-01T00:00:00Z","head":{"sha":"{{{mergedHead}}}"}}]""");
                }
                Assert.Equal("?state=open&head=example:topic/reviewed", query);
                return reject ? Response(HttpStatusCode.Forbidden, Token)
                    : Response(HttpStatusCode.OK, existing || QueuedHead is not null ? "[" + PullWithStaleHead + "]" : "[]");
            }

            var content = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain(Token, content);
            using var json = JsonDocument.Parse(content);
            var body = json.RootElement;
            if (request.Method == HttpMethod.Put)
            {
                Assert.Equal("/repos/example/repo/pulls/42/merge", path);
                Assert.Equal("squash", body.GetProperty("merge_method").GetString());
                MergeSha = body.GetProperty("sha").GetString();
                return Response(squashStatus, squashStatus == HttpStatusCode.OK ? """{"merged":true}""" : Token);
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            if (path == graphQlPath)
            {
                var query = body.GetProperty("query").GetString()!;
                var variables = body.GetProperty("variables");
                if (query.Contains("mergeQueue(branch: $branch)", StringComparison.Ordinal))
                {
                    QueueQueries++;
                    Methods[^1] = "QUEUE";
                    Assert.Equal("example", variables.GetProperty("owner").GetString());
                    Assert.Equal("repo", variables.GetProperty("name").GetString());
                    Assert.Equal("main", variables.GetProperty("branch").GetString());
                    if (queueFailure is { } status)
                        return Response(status, """{"errors":[{"message":"The merge queue query is unavailable."}]}""");
                    return Response(HttpStatusCode.OK, usesQueue
                        ? """{"data":{"repository":{"mergeQueue":{"id":"MQ_example"}}}}"""
                        : """{"data":{"repository":{"mergeQueue":null}}}""");
                }
                if (query.Contains("isMergeQueueEnabled", StringComparison.Ordinal))
                {
                    PullQueueQueries++;
                    Methods[^1] = "PR_QUEUE";
                    Assert.Equal("PR_example", variables.GetProperty("id").GetString());
                    if (FailNextPullQueueLookup)
                    {
                        FailNextPullQueueLookup = false;
                        return Response(HttpStatusCode.ServiceUnavailable, """{"errors":[{"message":"Queue temporarily unavailable."}]}""");
                    }
                    return Response(HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        data = new
                        {
                            node = new
                            {
                                isMergeQueueEnabled = usesQueue,
                                mergeQueueEntry = QueuedHead is null ? null : new { headCommit = new { oid = QueuedHead } },
                            },
                        },
                    }));
                }
                Assert.Single(Methods, method => method == "QUEUE");
                var input = variables.GetProperty("input");
                Assert.Equal("PR_example", input.GetProperty("pullRequestId").GetString());
                if (query.Contains("enqueuePullRequest", StringComparison.Ordinal))
                {
                    Assert.True(usesQueue);
                    Methods[^1] = "ENQUEUE";
                    EnqueuedHead = input.GetProperty("expectedHeadOid").GetString();
                    if (QueuedHead is not null)
                        return Response(QueuedEnqueueStatus, """{"errors":[{"message":"Pull request is already queued."}]}""");
                    return Response(HttpStatusCode.OK, enqueueSucceeds
                        ? """{"data":{"enqueuePullRequest":{"mergeQueueEntry":{"id":"MQE_example"}}}}"""
                        : """{"errors":[{"message":"Required checks are pending."}]}""");
                }
                Assert.Contains("enablePullRequestAutoMerge", query);
                Assert.DoesNotContain("mergeMethod", query);
                AutoMergeRequests++;
                if (usesQueue && queueFailure is null)
                    Assert.False(input.TryGetProperty("mergeMethod", out _));
                else
                    Assert.Equal("SQUASH", input.GetProperty("mergeMethod").GetString());
                if (refusal is not null)
                    return Response(HttpStatusCode.OK, JsonSerializer.Serialize(new { errors = new[] { new { message = refusal } } }));
                return Response(HttpStatusCode.OK, """{"data":{"enablePullRequestAutoMerge":{"pullRequest":{"id":"PR_example"}}}}""");
            }

            Assert.Equal("/repos/example/repo/pulls", path);
            Assert.Equal("topic/reviewed", body.GetProperty("head").GetString());
            Assert.Equal("main", body.GetProperty("base").GetString());
            Assert.Equal("Add due dates", body.GetProperty("title").GetString());
            Description = body.GetProperty("body").GetString()!;
            return Response(HttpStatusCode.Created, PullWithStaleHead);
        }

        private static HttpResponseMessage Response(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body) };
    }
}
