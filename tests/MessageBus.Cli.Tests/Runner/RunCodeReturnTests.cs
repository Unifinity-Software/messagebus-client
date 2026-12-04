using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Attachments.Client;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Attachments;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Runner;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Mcp;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class RunCodeReturnTests
{
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Theory]
    [InlineData(false, false, false, false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, false, false, true, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, true, true, true)]
    public async Task Actual_return_uses_local_keys_and_fresh_negotiated_delivery_attempt(bool roleReply, bool rotationNeeded, bool checkedReturn, bool supportsAttempt = false, bool staleAttempt = false, bool fullBundle = false)
    {
        Assert.SkipWhen(checkedReturn && !OperatingSystem.IsLinux(), "Checked return uses the Linux-only verification toolchain.");
        Assert.SkipWhen(CommandLocator.Find("git", Environment.GetEnvironmentVariable, []) is null, "git isn't installed.");
        await using var h = new RunnerHarness();
        using var run = RunWorkspace.Create(h.WorkRoot, "dlv_code", 1);
        Directory.CreateDirectory(run.WorkTree);
        await Git.RunAsync(run.WorkTree, ["init", "--quiet", "--initial-branch=main"]);
        File.WriteAllText(Path.Combine(run.WorkTree, "change.txt"), "change");
        await Git.RunAsync(run.WorkTree, ["add", "."]);
        await Git.RunAsync(run.WorkTree, ["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "Change"]);
        var task = h.Task("dlv_code");
        task = task with { Attempt = 3, Envelope = task.Envelope with
        {
            ReplyTo = roleReply ? new RoleTarget { Role = "reviewer" } : null,
            Sender = new SenderIdentity { Kind = SenderKind.Person, SubjectId = "person_test" },
        } };
        string? baseCommit = null;
        if (checkedReturn || fullBundle)
        {
            baseCommit = await Git.CommitIdAsync(run.WorkTree, "HEAD");
            File.AppendAllText(Path.Combine(run.WorkTree, "change.txt"), " checked");
            await Git.RunAsync(run.WorkTree, ["add", "."]);
            await Git.RunAsync(run.WorkTree, ["-c", "user.name=Test", "-c", "user.email=test@example.com",
                "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "Checked change"]);
            if (checkedReturn)
                run.VerifiedReturnRevision = await Git.CommitIdAsync(run.WorkTree, "HEAD");
            if (fullBundle)
                run.FullBundleFriction = new FrictionNote { Kind = "missing-context", Note = "The repository could not be reached." };
        }
        await AssertReturnAsync(h, run, task, "main", baseCommit, roleReply, rotationNeeded, supportsAttempt, staleAttempt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chained_step_return_imports_both_steps_into_a_fresh_checkout(bool importStepInput)
    {
        var git = CommandLocator.Find("git", Environment.GetEnvironmentVariable, []);
        Assert.SkipWhen(git is null, "git isn't installed.");
        var ct = TestContext.Current.CancellationToken;
        await using var h = new RunnerHarness();
        using var first = RunWorkspace.Create(h.WorkRoot, "dlv_first", 1);
        using var second = RunWorkspace.Create(h.WorkRoot, "dlv_second", 1);
        using var third = RunWorkspace.Create(h.WorkRoot, "dlv_third", 1);
        var task = h.Task("dlv_code");
        task = task with
        {
            Envelope = task.Envelope with
            {
                Refs = [new Ref { Kind = "git.repository", Url = "https://git.example.test/team/source.git" }],
            },
            StepContext = new StepContext
            {
                JobId = "job_example", StepId = "code", StepName = "Code", Round = 1,
                AllowedOutcomes = [], Inputs = [],
            },
        };

        var repository = Directory.CreateDirectory(Path.Combine(h.Scratch, "repository")).FullName;
        await Git.RunAsync(repository, ["init", "--quiet", "--initial-branch=main"], ct);
        var checkout = await CommitAsync(repository, "Checkout");
        foreach (var run in new[] { first, second, third })
        {
            await Git.RunAsync(repository, ["clone", "--quiet", "--no-local", "--", repository, run.WorkTree], ct);
            await Git.RunAsync(run.WorkTree, ["remote", "set-url", "origin", task.Envelope.Refs[0].Url!], ct);
        }

        await first.CaptureWorkflowReturnExclusionsAsync(git, task, launch => launch, ct);
        var firstHead = await CommitAsync(first.WorkTree, "First step");
        var firstBundle = await AssertReturnAsync(h, first, task, "main", checkout);
        var firstHeader = GitBundles.ReadHeader(firstBundle!);
        Assert.Equal(checkout, Assert.Single(firstHeader.Prerequisites));
        if (importStepInput)
        {
            Assert.Null(await second.ImportStepBranchAsync(git!, task, firstBundle!, firstHeader, "main", launch => launch, ct));
        }
        else
        {
            // The local copy already has the first step's head, as when checkout selects a
            // commit available in the runner's mirror. No step bundle is imported.
            await Git.RunAsync(second.WorkTree, ["fetch", "--quiet", "--", first.WorkTree, "refs/heads/main"], ct);
            await Git.RunAsync(second.WorkTree, ["checkout", "--quiet", "-B", "main", "FETCH_HEAD"], ct);
        }
        Assert.Equal(firstHead, await Git.CommitIdAsync(second.WorkTree, "HEAD", ct));

        await second.CaptureWorkflowReturnExclusionsAsync(git, task, launch => launch, ct);
        // Agent changes to remote-tracking refs must not make unpublished commits prerequisites.
        await Git.RunAsync(second.WorkTree, ["update-ref", "refs/remotes/origin/main", firstHead], ct);
        var secondHead = await CommitAsync(second.WorkTree, "Second step");
        // Model an older settle tool that sent a thin bundle requiring the unpublished first step.
        string? agentBundle = null;
        if (importStepInput)
        {
            agentBundle = Path.Combine(second.Root, "agent.bundle");
            await GitBundles.CreateAsync(second.WorkTree, agentBundle, "main", firstHead, ct);
            Assert.Equal(firstHead, Assert.Single(GitBundles.ReadHeader(agentBundle).Prerequisites));
        }
        var secondBundle = await AssertReturnAsync(h, second, task, "main", firstHead, agentBundle: agentBundle);
        var secondHeader = GitBundles.ReadHeader(secondBundle!);
        Assert.Equal(checkout, Assert.Single(secondHeader.Prerequisites));
        Assert.Null(await third.ImportStepBranchAsync(git!, task, secondBundle!, secondHeader, "main", launch => launch, ct));
        Assert.Equal(secondHead, await Git.CommitIdAsync(third.WorkTree, "HEAD", ct));
        Assert.Equal(firstHead, await Git.CommitIdAsync(third.WorkTree, "HEAD^", ct));

        async Task<string> CommitAsync(string directory, string subject)
        {
            await Git.RunAsync(directory, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", subject], ct);
            return await Git.CommitIdAsync(directory, "HEAD", ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Secondary_only_return_names_its_repository_and_the_exact_uploaded_commit(bool inherited)
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.SkipWhen(CommandLocator.Find("git", Environment.GetEnvironmentVariable, []) is null, "git isn't installed.");
        await using var h = new RunnerHarness();
        using var run = RunWorkspace.Create(h.WorkRoot, "dlv_code", 1);
        Directory.CreateDirectory(run.WorkTree);
        var checkout = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(run.WorkTree)!, "docs")).FullName;
        await Git.RunAsync(checkout, ["init", "--quiet", "--initial-branch=docs-update"], ct);
        await Git.RunAsync(checkout, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", "Docs change"], ct);
        var commit = await Git.CommitIdAsync(checkout, "HEAD", ct);
        const string repository = "https://git.example.test/team/docs.git";
        var branch = new SecondaryReturnBranch(checkout, repository, "docs-update", commit);
        const string primary = "https://git.example.test/team/source.git";
        if (inherited)
        {
            await Git.RunAsync(run.WorkTree, ["init", "--quiet", "--initial-branch=code-update"], ct);
            await Git.RunAsync(run.WorkTree, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", "Inherited code"], ct);
            run.InheritedPrimaryBranch = "code-update";
        }
        var task = h.Task("dlv_code");
        task = task with
        {
            Envelope = task.Envelope with
            {
                Refs = [new Ref { Kind = "git.repo", Repo = "team/source", Url = primary },
                    new Ref { Kind = RefKinds.Repository, Repo = "team/docs", Url = repository }],
            },
            StepContext = new StepContext
            {
                JobId = "job_example", StepId = "docs", StepName = "Docs", Round = 1, AllowedOutcomes = [], Inputs = [],
            },
        };
        run.SecondaryReturnBranches = [branch];
        run.ReturnPrimaryBranch = false;
        await AssertReturnAsync(h, run, task, "", null, expectedSecondary: branch);
        Assert.True(run.ReturnedSecondaryBranches);
    }

    internal static async Task<string?> AssertReturnAsync(RunnerHarness h, RunWorkspace run,
        MessageBus.Contracts.Runner.TaskDelivery task, string branch, string? baseCommit,
        bool roleReply = false, bool rotationNeeded = false, bool supportsAttempt = true, bool staleAttempt = false, string? agentBundle = null, SecondaryReturnBranch? expectedSecondary = null)
    {
        using var pair = KeyPair.GenerateP256();
        var key = new PublicKeyInfo
        {
            KeyId = roleReply ? "ek_reviewer" : "ek_workspace", Scope = roleReply ? KeyScope.Role : KeyScope.Workspace, Owner = roleReply ? "reviewer" : null, Version = 1,
            Algorithm = pair.PublicKey.Algorithm, PublicKey = pair.PublicKey.ToBase64(),
            Fingerprint = pair.PublicKey.Fingerprint, CreatedAt = h.Time.GetUtcNow(),
        };
        using var server = new FakeServer();
        using var http = new HttpClient(server) { BaseAddress = new Uri(FakeServer.Url) };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Test");
        var advertisedAttempt = !supportsAttempt;
        server.On(HttpMethod.Get, "/api/server", r =>
        {
            Assert.Equal("Test", r.Header("Authorization"));
            Assert.Contains("no-cache", r.Header("Cache-Control"));
            var capabilities = new List<string>();
            if (advertisedAttempt) capabilities.Add("settleAttemptV1");
            if (expectedSecondary is not null) capabilities.Add("workflowRepositoryBranchesV1");
            return Json(JsonSerializer.Serialize(new { product = "messagebus.ai", capabilities }));
        });
        using var ring = new KeyRing().Add(key.KeyId, KeyPair.FromPkcs8(pair.ExportPkcs8()));
        Task<bool> WithKeysAsync(Func<IKeyRing, Task<bool>> open, CancellationToken _) => open(ring);
        var threadMessages = "[]";
        server.On(HttpMethod.Get, "/api/w/ws_test/threads/thr_dlv_code/messages", _ => Json(threadMessages));
        MessageEnvelope Reply(AttachmentRef attachment) => task.Envelope with
        {
            Id = "msg_return", Type = task.Envelope.Type + ".reply", ParentId = task.Envelope.Id,
            Sender = new SenderIdentity { Kind = SenderKind.Agent, AgentId = task.AgentId },
            Refs = [], Attachments = [attachment],
        };
        void SetReply(AttachmentRef attachment, byte[] bytes)
        {
            threadMessages = "[" + MessageBusJson.Serialize(Reply(attachment)) + "]";
            server.On(HttpMethod.Post, $"/api/w/ws_test/attachments/{attachment.Id}/download-link", _ =>
                FakeServer.Json(new DownloadLink { Id = attachment.Id, Url = FakeServer.Url + "/download", ExpiresAt = h.Time.GetUtcNow().AddHours(1) }));
            server.On(HttpMethod.Get, "/download", _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
        if (agentBundle is not null)
        {
            var bytes = File.ReadAllBytes(agentBundle);
            SetReply(new AttachmentRef
            {
                Id = "att_agent", Format = AttachmentFormat.GitBundle, Branch = branch, Name = "agent.bundle",
                SizeBytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            }, bytes);
        }
        server.On(HttpMethod.Get, "/api/w/ws_test/keys", _ => FakeServer.Json<IReadOnlyList<PublicKeyInfo>>([key]));
        var uploadLinks = 0;
        server.On(HttpMethod.Post, "/api/w/ws_test/attachments/upload-link", _ => FakeServer.Json(new UploadLink
        {
            AttachmentId = ++uploadLinks == 1 ? "att_return" : "att_secondary", Url = FakeServer.Url + "/upload",
            MaxBytes = long.MaxValue, ExpiresAt = h.Time.GetUtcNow().AddHours(1),
        }));
        server.On(HttpMethod.Get, "/api/caller", _ => Json("""{"subjectId":"person_test","permissions":[]}"""));
        server.On(HttpMethod.Get, "/api/w/ws_test/keys/rotation", _ => FakeServer.Json<IReadOnlyList<KeyRotationState>>([new() { Scope = key.Scope, Owner = key.Owner, Key = key, RotationNeeded = rotationNeeded }]));
        using var keys = new MachineKeys(http, "ws_test", null, run.Root, TextWriter.Null, h.Time);
        byte[]? uploaded = null;
        server.On(HttpMethod.Put, "/upload", r =>
        {
            Assert.Null(r.Header("Authorization"));
            Assert.DoesNotContain(r.Headers.Keys, name => name.StartsWith("X-Mbus-", StringComparison.OrdinalIgnoreCase));
            uploaded = r.Body;
            return new HttpResponseMessage(HttpStatusCode.Created);
        });
        SettleInput? sent = null;
        var settleCalls = 0;
        var acceptedCalls = 0;
        server.On(HttpMethod.Post, "/mcp", r =>
        {
            Assert.Equal("Test", r.Header("Authorization"));
            var request = JsonNode.Parse(r.BodyText)!;
            if (request["id"] is null) return new HttpResponseMessage(HttpStatusCode.Accepted);
            JsonNode result;
            if ((string?)request["method"] == "initialize")
            {
                result = JsonNode.Parse("""{"protocolVersion":"2025-11-25","serverInfo":{"name":"test","version":"1"},"capabilities":{"tools":{}}}""")!;
            }
            else if ((string?)request["method"] == "tools/call")
            {
                Assert.Equal("settle", (string?)request["params"]?["name"]);
                settleCalls++;
                var arguments = request["params"]!["arguments"]!;
                Assert.Equal(supportsAttempt, arguments.AsObject().ContainsKey("attempt"));
                sent = MessageBusJson.Deserialize<SettleInput>(arguments.ToJsonString());
                Assert.Equal(supportsAttempt ? task.Attempt : (int?)null, sent!.Attempt);
                if (staleAttempt && sent.Attempt != task.Attempt + 1)
                {
                    return Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(),
                        ["result"] = JsonNode.Parse("""{"isError":true,"structuredContent":{"code":"conflict","message":"stale delivery attempt","retryable":false},"content":[{"type":"text","text":"stale delivery attempt"}]}""") }.ToJsonString());
                }
                acceptedCalls++;
                result = JsonNode.Parse("""{"content":[{"type":"text","text":"{\"status\":\"working\",\"replyMessageId\":\"msg_return\"}"}]}""")!;
            }
            else
            {
                return Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } }.ToJsonString());
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = result }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
        });

        if (rotationNeeded)
        {
            await Assert.ThrowsAsync<McpToolException>(() => RunCodeReturn.ReturnAsync(http, server.Links, "ws_test", run, task, branch, baseCommit, TestContext.Current.CancellationToken, keys.RecipientAsync, WithKeysAsync));
            Assert.DoesNotContain(server.Requests, r => r.Method == HttpMethod.Put);
            Assert.True(Directory.Exists(run.WorkTree));
            return null;
        }

        // A previous discovery must never pin this operation to stale target capabilities.
        Assert.Equal(!supportsAttempt, await TargetCapabilities.SupportsAsync(http, "settleAttemptV1", TestContext.Current.CancellationToken));
        advertisedAttempt = supportsAttempt;

        if (staleAttempt)
        {
            var verified = run.VerifiedReturnRevision;
            var error = await Assert.ThrowsAsync<McpToolException>(() => RunCodeReturn.ReturnAsync(http, server.Links, "ws_test", run, task, branch, baseCommit,
                TestContext.Current.CancellationToken, keys.RecipientAsync, WithKeysAsync));
            Assert.Equal(McpErrorCodes.Conflict, error.Error.Code);
            Assert.NotNull(uploaded);
            Assert.Equal(1, settleCalls);
            Assert.Equal(0, acceptedCalls);
            Assert.Equal(verified, run.VerifiedReturnRevision);
            Assert.True(Directory.Exists(run.WorkTree));
            return null;
        }

        Assert.True(await RunCodeReturn.ReturnAsync(http, server.Links, "ws_test", run, task, branch, baseCommit, TestContext.Current.CancellationToken, keys.RecipientAsync, WithKeysAsync));
        Assert.Equal(expectedSecondary is null ? 2 : 3, server.Requests.Count(r => r.Uri.AbsolutePath == "/api/server"));
        Assert.NotNull(uploaded);
        Assert.NotNull(sent);
        Assert.True(sent.ReplyOnly);
        Assert.Equal(task.DeliveryId, sent.DeliveryId);
        var attachment = expectedSecondary is null ? Assert.Single(sent.Attachments) : sent.Attachments.Last();
        Assert.Equal(expectedSecondary?.Branch ?? branch, attachment.Branch);
        Assert.Equal(key.KeyId, sent.SealedReply?.Encryption.KeyId);
        Assert.All(sent.Attachments, item => Assert.Equal(key.KeyId, item.Encryption?.KeyId));
        Assert.True(Directory.Exists(run.WorkTree));
        using var cipher = new MemoryStream(uploaded);
        using var plaintext = new MemoryStream();
        await MessageCrypto.OpenAsync(cipher, plaintext, attachment.Encryption!, ring, TestContext.Current.CancellationToken);
        var bundle = Path.Combine(run.Root, "returned.bundle");
        File.WriteAllBytes(bundle, plaintext.ToArray());

        if (expectedSecondary is { } side)
        {
            var data = BodyCrypto.Open(sent.SealedReply!, ring).Data!.Value;
            var branches = data.GetProperty("repositoryBranches").EnumerateArray().ToArray();
            Assert.Equal(run.InheritedPrimaryBranch is null ? 1 : 2, branches.Length);
            Assert.Equal(branches.Length, sent.Attachments.Count);
            var reported = branches[^1];
            Assert.Equal(side.Repository, reported.GetProperty("repository").GetString());
            Assert.Equal(attachment.Id, reported.GetProperty("attachmentId").GetString());
            Assert.Equal(side.Branch, reported.GetProperty("branch").GetString());
            Assert.Equal(side.Commit, reported.GetProperty("commit").GetString());
            Assert.Equal(side.Commit, GitBundles.ReadHeader(bundle).Refs["refs/heads/" + side.Branch]);
            if (run.InheritedPrimaryBranch is { } inherited)
            {
                Assert.Equal(inherited, branches[0].GetProperty("branch").GetString());
                Assert.Equal(sent.Attachments[0].Id, branches[0].GetProperty("attachmentId").GetString());
                Assert.Equal(await Git.CommitIdAsync(run.WorkTree, "HEAD"), branches[0].GetProperty("commit").GetString());
            }
            else Assert.Empty(sent.Result.Refs);
            return bundle;
        }

        if (run.FullBundleFriction is { } note)
        {
            Assert.NotNull(baseCommit);
            Assert.Null(attachment.BaseCommit);
            Assert.Empty(GitBundles.ReadHeader(bundle).Prerequisites);
            Assert.Equal(note, Assert.Single(BodyCrypto.Open(sent.SealedReply!, ring).Friction));
            Assert.Equal(note.Kind, Assert.Single(sent.Result.FrictionKinds));
        }

        if (run.VerifiedReturnRevision is { } expected)
        {
            Assert.Equal(expected, Assert.Single(sent.Result.Refs).Sha);
            var heads = await Git.RunAsync(run.WorkTree, ["bundle", "list-heads", bundle]);
            Assert.Equal(expected + " refs/heads/" + branch, heads.Trim());
            // A moved branch must fail before a second upload or reply.
            await Git.RunAsync(run.WorkTree, ["update-ref", "refs/heads/" + branch, baseCommit!]);
            Assert.False(await RunCodeReturn.ReturnAsync(http, server.Links, "ws_test", run, task, branch, baseCommit,
                TestContext.Current.CancellationToken, keys.RecipientAsync, WithKeysAsync));
            Assert.Single(server.Requests, r => r.Method == HttpMethod.Put);
            return bundle;
        }

        // Match the fake agent's settle: a bundle attachment, without a commit ref.
        if (agentBundle is not null)
            Assert.Contains(server.Requests, r => r.Uri.AbsolutePath == "/download");
        SetReply(attachment, uploaded);
        Assert.True(await RunCodeReturn.ReturnAsync(http, server.Links, "ws_test", run, task, branch, baseCommit, TestContext.Current.CancellationToken, keys.RecipientAsync, WithKeysAsync));
        Assert.Single(server.Requests, r => r.Method == HttpMethod.Put);
        return bundle;
    }
}
