using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageBus.Attachments.Client;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Roles;
using MessageBus.Contracts.Runner;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Mcp;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class StepInputsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repository_branch_result_checks_the_bundle_commit_and_imports_into_the_right_checkout(bool matching)
    {
        var git = CommandLocator.Find("git", Environment.GetEnvironmentVariable, []);
        Assert.SkipWhen(git is null, "git isn't installed.");
        await WindowsRunCapabilities.RequireGitShellAsync();
        using var inputs = new InputServer();
        await using var runner = new RunnerHarness(bundles: inputs.Source);
        using var workspace = RunWorkspace.Create(runner.WorkRoot, "dlv_code", 1);
        const string main = "https://github.com/example/app.git", docs = "https://github.com/example/docs.git";
        var appSource = await SeedAsync("app");
        var docsSource = await SeedAsync("docs");
        string[] commit = ["-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m"];
        var task = runner.Task("dlv_code", environment: new RunEnvironment { Checkout = CheckoutMode.Clone });
        var delivery = task with
        {
            Envelope = task.Envelope with { Refs = [new Ref { Kind = "git.repository", Url = main },
                new Ref { Kind = RefKinds.Repository, Repo = "example/docs", Url = docs }] },
            StepContext = Context(new Input("code", "branch")),
            RunnerAction = new RunnerAction
            {
                Kind = RunnerActionKinds.OpenPullRequest,
                OpenPullRequest = new() { Base = "main", BranchFrom = "code" },
            },
        };
        Assert.Null(await workspace.CheckOutAsync(delivery, _ => git, inputs.Source, Ct, launch =>
            TestRepositoryRemote.Map(TestRepositoryRemote.Map(launch, main, appSource), docs, docsSource)));
        var head = await Git.CommitIdAsync(workspace.WorkTree, "HEAD", Ct);
        var other = Assert.Single(workspace.OtherRepositories);
        await Git.RunAsync(docsSource, ["switch", "-c", "topic/docs"], Ct);
        await Git.RunAsync(docsSource, [.. commit, "Update docs"], Ct);
        var bundle = await GitBundles.CreateAsync(docsSource, Path.Combine(runner.Scratch, "docs.bundle"), baseCommit: "", ct: Ct);
        var attachment = await inputs.AttachmentAsync("att_docs", "docs.bundle", await File.ReadAllBytesAsync(bundle.Path, Ct),
            AttachmentFormat.GitBundle, bundle.Branch);
        inputs.Reply(delivery, "code", "Docs changes", "", [attachment], data: JsonSerializer.SerializeToElement(new
        {
            repositoryBranches = new[] { new { repository = docs, attachmentId = attachment.Id, branch = bundle.Branch,
                commit = matching ? bundle.HeadCommit : new string('0', bundle.HeadCommit.Length) } },
        }));

        if (!matching)
        {
            var error = await Assert.ThrowsAsync<UnreadableStepInputException>(() =>
                StepInputs.PrepareAsync(delivery, workspace, inputs.Source, _ => git, launch => launch, Ct));
            Assert.Contains("doesn't contain the reported branch and commit", error.InnerException!.Message);
            return;
        }

        var prepared = await StepInputs.PrepareAsync(delivery, workspace, inputs.Source, _ => git, launch => launch, Ct);
        var branch = Assert.Single(prepared.RepositoryBranches);
        Assert.Equal((docs, other.Folder, bundle.Branch), (branch.Address.AbsoluteUri, branch.Checkout, branch.Branch));
        Assert.Equal(bundle.HeadCommit, await Git.CommitIdAsync(other.Folder, "HEAD", Ct));
        Assert.Equal(head, await Git.CommitIdAsync(workspace.WorkTree, "HEAD", Ct));

        async Task<string> SeedAsync(string name)
        {
            var folder = Directory.CreateDirectory(Path.Combine(runner.Scratch, name)).FullName;
            await Git.RunAsync(folder, ["init", "--quiet", "--initial-branch=main"], Ct);
            await Git.RunAsync(folder, ["-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m", "Initial " + name], Ct);
            return folder;
        }
    }

    [Theory]
    [InlineData("claude-code", true, false)]
    [InlineData("codex", true, false)]
    [InlineData("codex", false, false)]
    [InlineData("codex", true, true)]
    public async Task Agent_return_carries_the_input_branch_into_a_fresh_clone(string agent, bool repositoryRef, bool checkoutOnly)
    {
        Assert.SkipWhen(CommandLocator.Find("git", Environment.GetEnvironmentVariable, []) is null, "git isn't installed.");
        await WindowsRunCapabilities.RequireGitShellAsync();
        using var inputs = new InputServer();
        var sandbox = new RecordingSandbox();
        RunnerHarness? runnerForReturn = null;
        string? returned = null;
        string? secondHead = null;
        await using var runner = new RunnerHarness(bundles: inputs.Source, sandbox: _ => sandbox, extensions: e => e with
        {
            ReturnCommits = async (run, delivery, branch, baseCommit, ct) =>
            {
                secondHead = await Git.CommitIdAsync(run.WorkTree, "HEAD", ct);
                returned = await RunCodeReturnTests.AssertReturnAsync(runnerForReturn!, run, delivery, branch, baseCommit);
                return returned is not null;
            },
        });
        runnerForReturn = runner;
        var producer = Directory.CreateDirectory(Path.Combine(runner.Scratch, "producer")).FullName;
        await Git.RunAsync(producer, ["init", "--quiet", "--initial-branch=main"], Ct);
        string[] commit = ["-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "-m"];
        await Git.RunAsync(producer, [.. commit, "Published base"], Ct);
        var published = await Git.CommitIdAsync(producer, "HEAD", Ct);
        var remote = Path.Combine(runner.Scratch, "origin.git");
        await Git.RunAsync(producer, ["clone", "--quiet", "--bare", producer, remote], Ct);
        const string url = "https://git.example.test/team/source.git";
        sandbox.Checkout = launch => TestRepositoryRemote.Map(launch, url, remote);

        var prerequisite = published;
        AttachmentRef? checkout = null;
        if (!repositoryRef)
        {
            await Git.RunAsync(producer, [.. commit, "Unpublished setup"], Ct);
            prerequisite = await Git.CommitIdAsync(producer, "HEAD", Ct);
            var seed = await GitBundles.CreateAsync(producer, Path.Combine(runner.Scratch, "checkout.bundle"), ct: Ct);
            checkout = await inputs.AttachmentAsync("att_checkout", "checkout.bundle", await File.ReadAllBytesAsync(seed.Path, Ct),
                AttachmentFormat.GitBundle, seed.Branch);
        }

        await Git.RunAsync(producer, ["switch", "--quiet", "-c", "feature/example"], Ct);
        await Git.RunAsync(producer, [.. commit, "Step A"], Ct);
        var first = await GitBundles.CreateAsync(producer, Path.Combine(runner.Scratch, "code.bundle"), baseCommit: prerequisite, ct: Ct);
        var input = await inputs.AttachmentAsync("att_code", "code.bundle", await File.ReadAllBytesAsync(first.Path, Ct),
            AttachmentFormat.GitBundle, first.Branch);
        if (checkoutOnly) checkout = input;
        var task = runner.Task("dlv_code", agent, environment: new RunEnvironment { Checkout = CheckoutMode.Bundle },
            attachments: checkout is null ? [] : [checkout], directives: d => d["commit"] = "Step B");
        var delivery = task with
        {
            Envelope = task.Envelope with { Refs = repositoryRef ? [new Ref { Kind = "git.repository", Url = url }] : [] },
            Links = checkout is null ? [] : [new DownloadLink
            {
                Id = checkout.Id, Url = FakeServer.Url + "/blobs/" + checkout.Id, ExpiresAt = DateTimeOffset.MaxValue,
            }],
            StepContext = Context(new Input("code", checkoutOnly ? "result" : "branch")),
        };
        inputs.Reply(delivery, "code", "Step A", "Step A completed.", checkoutOnly ? [] : [input]);

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var settle = await runner.Service.SettledAsync(delivery.DeliveryId);
        await runner.Engine.StopAsync();

        Assert.True(settle.Result.Status == SettleStatus.Succeeded, settle.Result.Error);
        Assert.NotNull(returned);
        var receiver = Path.Combine(runner.Scratch, "receiver");
        await Git.RunAsync(producer, ["clone", "--quiet", "--no-local", remote, receiver], Ct);
        await GitBundles.FetchAsync(returned, receiver, first.Branch, "returned", Ct);
        Assert.Equal(repositoryRef ? new[] { published } : [], GitBundles.ReadHeader(returned).Prerequisites);
        Assert.NotEqual(first.HeadCommit, secondHead);
        Assert.Equal(secondHead, await Git.CommitIdAsync(receiver, "returned", Ct));
        Assert.Equal(first.HeadCommit, await Git.CommitIdAsync(receiver, "returned^", Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Full_bundles_from_shallow_steps_apply_without_a_repository_connection(bool multiple)
    {
        Assert.SkipWhen(CommandLocator.Find("git", Environment.GetEnvironmentVariable, []) is null, "git is not installed.");
        var unavailable = await WindowsRunCapabilities.GitShellUnavailableAsync();
        Assert.SkipWhen(unavailable is not null, unavailable ?? "");
        using var inputs = new InputServer();
        var cloneAttempts = 0;
        var sandbox = new RecordingSandbox
        {
            Checkout = launch =>
            {
                if (!launch.Arguments.Contains("clone")) return launch;
                cloneAttempts++;
                // Fail locally, without contacting the task's unavailable repository.
                return launch with { Arguments = ["mbus-test-unavailable"] };
            },
        };
        using var log = new StringWriter();
        await using var runner = new RunnerHarness(bundles: inputs.Source, sandbox: _ => sandbox, log: log);
        var repository = Directory.CreateDirectory(Path.Combine(runner.Scratch, "source")).FullName;
        await Git.RunAsync(repository, ["init", "--quiet", "--initial-branch=main"], Ct);
        string[] commit = ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "--quiet"];
        await Git.RunAsync(repository, [.. commit, "--allow-empty", "-m", "First"], Ct);
        await Git.RunAsync(repository, [.. commit, "--allow-empty", "-m", "Second"], Ct);
        var deeperBoundary = await Git.CommitIdAsync(repository, "HEAD", Ct);
        await File.WriteAllTextAsync(Path.Combine(repository, "base.txt"), "The source snapshot", Ct);
        await Git.RunAsync(repository, ["add", "base.txt"], Ct);
        await Git.RunAsync(repository, [.. commit, "-m", "Shallow boundary"], Ct);
        var boundary = await Git.CommitIdAsync(repository, "HEAD", Ct);
        var producer = Path.Combine(runner.Scratch, "producer");
        await Git.RunAsync(repository, ["clone", "--quiet", "--depth=1", new Uri(repository).AbsoluteUri, producer], Ct);
        Assert.Equal("true", (await Git.RunAsync(producer, ["rev-parse", "--is-shallow-repository"], Ct)).Trim());
        await Git.RunAsync(producer, ["switch", "--quiet", "-c", "feature/shallow"], Ct);
        await File.WriteAllTextAsync(Path.Combine(producer, "change.txt"), "The code step's change", Ct);
        await Git.RunAsync(producer, ["add", "change.txt"], Ct);
        await Git.RunAsync(producer, [.. commit, "-m", "Code step"], Ct);
        // The no-connection return path explicitly requests a full bundle, even from a shallow checkout.
        var bundle = await GitBundles.CreateAsync(producer, Path.Combine(runner.Scratch, "code.bundle"), baseCommit: "", ct: Ct);
        Assert.Empty(GitBundles.ReadHeader(bundle.Path).Prerequisites);
        var code = await inputs.AttachmentAsync("att_code", "code.bundle", await File.ReadAllBytesAsync(bundle.Path, Ct), AttachmentFormat.GitBundle, bundle.Branch);
        GitBundle? secondBundle = null;
        AttachmentRef? secondCode = null;
        if (multiple)
        {
            var secondProducer = Path.Combine(runner.Scratch, "second-producer");
            await Git.RunAsync(repository, ["clone", "--quiet", "--depth=2", new Uri(repository).AbsoluteUri, secondProducer], Ct);
            // Branch from the deeper edge so the first producer's boundary cannot hide its missing parent.
            await Git.RunAsync(secondProducer, ["switch", "--quiet", "-c", "feature/deeper", "HEAD^"], Ct);
            await File.WriteAllTextAsync(Path.Combine(secondProducer, "second.txt"), "Another step's change", Ct);
            await Git.RunAsync(secondProducer, ["add", "second.txt"], Ct);
            await Git.RunAsync(secondProducer, [.. commit, "-m", "Another step"], Ct);
            secondBundle = await GitBundles.CreateAsync(secondProducer, Path.Combine(runner.Scratch, "second.bundle"), baseCommit: "", ct: Ct);
            secondCode = await inputs.AttachmentAsync("att_second", "second.bundle", await File.ReadAllBytesAsync(secondBundle.Path, Ct), AttachmentFormat.GitBundle, secondBundle.Branch);
        }
        var task = runner.Task("dlv_shallow", environment: new RunEnvironment { Checkout = CheckoutMode.Bundle });
        var delivery = task with
        {
            Envelope = task.Envelope with { Refs = [new Ref { Kind = "git.repository", Url = "https://git.example.test/team/unavailable.git" }] },
            StepContext = multiple ? Context(new("code", "branch"), new("second", "branch")) : Context(new Input("code", "branch")),
        };
        inputs.Reply(delivery, "code", "Code summary", "Code details", [code]);
        if (secondCode is not null) inputs.Reply(delivery, "second", "Another summary", "Another detail", [secondCode]);

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var settle = await runner.Service.SettledAsync(delivery.DeliveryId);
        await runner.Engine.StopAsync();

        Assert.True(settle.Result.Status == SettleStatus.Succeeded, settle.Result.Error);
        Assert.True(sandbox.ProcessStarted);
        Assert.Equal(1, cloneAttempts);
        var work = runner.WorkTreeOf(delivery.DeliveryId);
        Assert.Equal(bundle.Branch, sandbox.InputBranches!["code"]);
        Assert.Equal((secondBundle ?? bundle).Branch, (await Git.RunAsync(work, ["branch", "--show-current"], Ct)).Trim());
        Assert.Equal((secondBundle ?? bundle).HeadCommit, await Git.CommitIdAsync(work, "HEAD", Ct));
        Assert.Equal(bundle.HeadCommit, await Git.CommitIdAsync(work, bundle.Branch, Ct));
        Assert.Equal("The source snapshot", (await Git.RunAsync(work, ["show", bundle.Branch + ":base.txt"], Ct)).Trim());
        Assert.Equal("The code step's change", (await Git.RunAsync(work, ["show", bundle.Branch + ":change.txt"], Ct)).Trim());
        Assert.Equal("true", (await Git.RunAsync(work, ["rev-parse", "--is-shallow-repository"], Ct)).Trim());
        var shallow = await File.ReadAllTextAsync(Path.Combine(work, ".git", "shallow"), Ct);
        Assert.DoesNotContain('\r', shallow);
        // Git may rewrite the shallow file in its own order.
        Assert.Equal((multiple ? new[] { boundary, deeperBoundary } : [boundary]).Order(StringComparer.Ordinal),
            shallow.Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        if (multiple)
        {
            Assert.Equal(secondBundle!.Branch, sandbox.InputBranches["second"]);
            Assert.Equal("Another step's change", await File.ReadAllTextAsync(Path.Combine(work, "second.txt"), Ct));
        }
        Assert.Contains(boundary[..7], log.ToString());
        Assert.Contains("as a shallow copy", log.ToString());
        Assert.Equal("2", (await Git.RunAsync(work, ["rev-list", "--count", "HEAD"], Ct)).Trim());
        await Git.RunAsync(work, ["fsck", "--connectivity-only"], Ct);
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("cancel")]
    [InlineData("detection")]
    public async Task Failed_shallow_recovery_removes_its_boundary_and_keeps_the_fetch_error(string fault)
    {
        var git = CommandLocator.Find("git", Environment.GetEnvironmentVariable, []);
        Assert.SkipWhen(git is null, "git isn't installed.");
        await using var runner = new RunnerHarness();
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateDirectory(Path.Combine(runner.Scratch, Guid.NewGuid().ToString("N"))).FullName;
        var producer = Directory.CreateDirectory(Path.Combine(root, "producer")).FullName;
        await Git.RunAsync(producer, ["init", "--quiet", "--initial-branch=main"], ct);
        string[] commit = ["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "--quiet", "--allow-empty"];
        await Git.RunAsync(producer, [.. commit, "-m", "Parent"], ct);
        await Git.RunAsync(producer, [.. commit, "-m", "Boundary"], ct);
        var boundary = await Git.CommitIdAsync(producer, "HEAD", ct);
        await File.WriteAllTextAsync(Path.Combine(producer, ".git", "shallow"), boundary + "\n", ct);
        var bundle = await GitBundles.CreateAsync(producer, Path.Combine(root, "code.bundle"), baseCommit: "", ct: ct);
        using var run = RunWorkspace.Create(root, "dlv_recovery", 1);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fetches = 0;
        var log = new List<string>();
        run.GitLog = log.Add;

        var import = run.ImportStepBranchAsync(git!, runner.Task("dlv_recovery"), bundle.Path,
            GitBundles.ReadHeader(bundle.Path), bundle.Branch, launch =>
            {
                if (launch.Arguments.Contains("fetch"))
                {
                    if (++fetches == 1) return launch with { Arguments = ["mbus-test-first-fetch"] };
                    Assert.Equal(boundary + "\n", File.ReadAllText(Path.Combine(run.WorkTree, ".git", "shallow")));
                    if (fault == "cancel") cancellation.Cancel();
                    return launch with { Arguments = ["mbus-test-retry-fetch"] };
                }
                if (fault == "detection" && launch.Arguments.Contains("unbundle"))
                    return launch with { Arguments = ["mbus-test-boundary-detection"] };
                return launch;
            }, cancellation.Token);

        if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => import);
        else Assert.Contains(fault == "detection" ? "mbus-test-first-fetch" : "mbus-test-retry-fetch", await import);
        Assert.Equal(fault == "detection" ? 1 : 2, fetches);
        Assert.False(File.Exists(Path.Combine(run.WorkTree, ".git", "shallow")));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(run.WorkTree, ".git"), "shallow.*.tmp"));
        Assert.Empty(log);
    }

    [Fact]
    public async Task Encrypted_design_and_code_arrive_before_the_agent_starts()
    {
        using var inputs = new InputServer();
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(bundles: inputs.Source, sandbox: _ => sandbox);
        var repository = Directory.CreateDirectory(Path.Combine(runner.Scratch, "sender")).FullName;
        Assert.SkipWhen(CommandLocator.Find("git", Environment.GetEnvironmentVariable, []) is null, "git is not installed.");
        var unavailable = await WindowsRunCapabilities.GitShellUnavailableAsync();
        Assert.SkipWhen(unavailable is not null, unavailable ?? "");
        await Git.RunAsync(repository, ["init", "--quiet", "--initial-branch=main"], Ct);
        string[] commit = ["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", "commit", "--quiet"];
        await Git.RunAsync(repository, [.. commit, "--allow-empty", "-m", "Base"], Ct);
        var @base = await Git.CommitIdAsync(repository, "HEAD", Ct);
        var remote = Path.Combine(runner.Scratch, "origin.git");
        const string url = "https://git.example.test/team/input.git";
        sandbox.Checkout = launch => TestRepositoryRemote.Map(launch, url, remote);
        await Git.RunAsync(repository, ["clone", "--quiet", "--bare", repository, remote], Ct);
        await Git.RunAsync(repository, ["switch", "--quiet", "-c", "feature/example"], Ct);
        await File.WriteAllTextAsync(Path.Combine(repository, "README.md"), "The earlier step's code", Ct);
        await Git.RunAsync(repository, ["add", "README.md"], Ct);
        await Git.RunAsync(repository, [.. commit, "-m", "Example code"], Ct);
        var bundle = await GitBundles.CreateAsync(repository, Path.Combine(runner.Scratch, "code.bundle"), baseCommit: @base, ct: Ct);
        Assert.Contains(@base, bundle.Prerequisites);
        var code = await inputs.AttachmentAsync("att_code", "code.bundle", await File.ReadAllBytesAsync(bundle.Path, Ct), AttachmentFormat.GitBundle, bundle.Branch);
        var document = await inputs.AttachmentAsync("att_design", "design.md", "Design notes"u8.ToArray());
        var exhibits = new[] { new Ref { Kind = RefKinds.Exhibit, Exhibit = new ExhibitRef { Name = "Design", MediaType = "text/markdown", Size = 12, Caption = "Approved design" } } };
        var task = runner.Task("dlv_inputs", environment: new RunEnvironment { Checkout = CheckoutMode.Bundle });
        var delivery = task with
        {
            Envelope = task.Envelope with { Refs = [new Ref { Kind = "git.repository", Url = url, Sha = @base }] },
            StepContext = Context(new("design", "result"), new("code", "branch")),
        };
        inputs.Reply(delivery, "design", "Design summary", "Design details", [document], exhibits, stored: true);
        inputs.Reply(delivery, "code", "Code summary", "Code details", [code]);

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var settle = await runner.Service.SettledAsync(delivery.DeliveryId);
        await runner.Engine.StopAsync();

        Assert.True(settle.Result.Status == SettleStatus.Succeeded, settle.Result.Error);
        Assert.True(sandbox.ProcessStarted);
        Assert.Equal("feature/example", sandbox.InputBranches!["code"]);
        var work = runner.WorkTreeOf(delivery.DeliveryId);
        Assert.Equal("The earlier step's code", await File.ReadAllTextAsync(Path.Combine(work, "README.md"), Ct));
        Assert.Equal("Design summary", await ReadAsync("design", "summary.txt"));
        Assert.Equal("Design summary\n\nDesign details", await ReadAsync("design", "result.md"));
        Assert.Equal("Design notes", await ReadAsync("design", "design.md"));
        Assert.Equal("Code summary", await ReadAsync("code", "summary.txt"));
        Assert.Equal("feature/example", await ReadAsync("code", "branch.txt"));
        Assert.Equal("feature/example", (await Git.RunAsync(work, ["branch", "--show-current"], Ct)).Trim());
        Assert.Equal(@base, await Git.CommitIdAsync(work, "HEAD^", Ct));
        using var metadata = JsonDocument.Parse(await ReadAsync("design", "exhibits.json"));
        Assert.Equal("Approved design", metadata.RootElement[0].GetProperty("caption").GetString());
        Assert.False(File.Exists(Path.Combine(work, ".mbus", "inputs", "code", "exhibits.json")));
        Assert.Equal("", (await Git.RunAsync(work, ["ls-files", "--others", "--exclude-standard", ".mbus"], Ct)).Trim());
        var prompt = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(work)!, "prompt.md"), Ct);
        Assert.Contains(".mbus/inputs/design/", prompt);
        Assert.Contains(".mbus/inputs/code/", prompt);

        Task<string> ReadAsync(string step, string file) => File.ReadAllTextAsync(Path.Combine(work, ".mbus", "inputs", step, file), Ct);
    }

    [Theory]
    [InlineData(null, true, false, true, 1)]
    [InlineData("reviewer", true, false, true, 1)]
    [InlineData("reviewer", false, false, true, 0)]
    [InlineData("reviewer", true, true, true, 0)]
    [InlineData("reviewer", true, false, false, 0)]
    public async Task A_device_sign_in_recovers_a_workflow_key_only_when_an_admin_can_replace_it(
        string? role, bool changedDevice, bool otherHolder, bool admin, int rotations)
    {
        const string workspace = "ws_test";
        const string machine = "mch_test";
        const string subject = "person_test";
        var now = DateTimeOffset.UnixEpoch;
        using var oldDevice = KeyPair.GenerateP256();
        using var inputs = new InputServer(isolatedTrust: true, devicePem: changedDevice ? null : oldDevice.ExportPem);
        await using var runner = new RunnerHarness(bundles: inputs.Source);
        using var api = new HttpClient(inputs.Server, disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url) };
        using var otherDevice = KeyPair.GenerateP256();
        using var oldPrivateKey = KeyPair.GenerateP256();
        var oldDeviceInfo = Device("ek_old", machine, 1, oldDevice);
        var otherInfo = Device("ek_other", "mch_other", 1, otherDevice);
        var device = changedDevice ? inputs.DeviceKey with { Version = 2 } : oldDeviceInfo;
        var scope = role is null ? KeyScope.Workspace : KeyScope.Role;
        var current = new PublicKeyInfo
        {
            KeyId = "ek_v1", Scope = scope, Owner = role, Version = 1, Algorithm = oldPrivateKey.PublicKey.Algorithm,
            PublicKey = oldPrivateKey.PublicKey.ToBase64(), Fingerprint = oldPrivateKey.PublicKey.Fingerprint, CreatedAt = now,
            SigningKeyId = oldDeviceInfo.KeyId,
            Signature = KeySignatures.Sign(workspace, scope, role, oldPrivateKey.PublicKey, oldDevice),
        };
        var keyHistory = new List<PublicKeyInfo> { current, device, otherInfo };
        if (changedDevice) keyHistory.Add(oldDeviceInfo with { RetiredAt = now });
        var grants = new List<KeyGrant>
        {
            GrantCrypto.Create(workspace, current, oldPrivateKey, oldDeviceInfo, oldDeviceInfo, oldDevice, subject, now),
        };
        if (otherHolder)
            grants.Add(GrantCrypto.Create(workspace, current, oldPrivateKey, otherInfo, oldDeviceInfo, oldDevice, subject, now));
        var publishCount = 0;
        var config = inputs.Config;
        var pins = new TrustedWorkspace();
        KeyTrust.Accept(pins, current, oldDeviceInfo);
        if (!admin) KeyTrust.AcceptSigner(pins, device);
        KeyTrust.Save(config, workspace, pins, FakeServer.Url);
        inputs.Server.On(HttpMethod.Get, "/api/caller", _ => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                subjectId = subject, permissions = admin ? new[] { PermissionNames.KeysManage } : [],
            })),
        });
        inputs.Server.On(HttpMethod.Get, "/api/w/ws_test/keys", _ => FakeServer.Json<IReadOnlyList<PublicKeyInfo>>(keyHistory));
        inputs.Server.On(HttpMethod.Get, "/api/w/ws_test/keys/rotation", _ => FakeServer.Json<IReadOnlyList<KeyRotationState>>(
            [new() { Scope = scope, Owner = role, Key = current, Holders = [machine] }]));
        inputs.Server.On(HttpMethod.Get, "/api/w/ws_test/keys/grants", request => FakeServer.Json<IReadOnlyList<KeyGrant>>(
            [.. grants.Where(g => request.Uri.Query == "?machineId=" + g.MachineId)]));
        inputs.Server.On(HttpMethod.Post, "/api/w/ws_test/keys", request =>
        {
            var published = MessageBusJson.Deserialize<PublishKeyRequest>(request.BodyText)!;
            Assert.Equal(scope, published.Scope);
            Assert.Equal(role, published.Owner);
            Assert.Equal(device.KeyId, published.SigningKeyId);
            keyHistory[0] = current with { RetiredAt = now };
            current = current with
            {
                KeyId = "ek_v2", Version = 2, PublicKey = published.PublicKey,
                Fingerprint = Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(published.PublicKey))),
                SigningKeyId = published.SigningKeyId, Signature = published.Signature,
            };
            Assert.True(KeySignatures.Verify(current, workspace, device));
            keyHistory.Add(current);
            publishCount++;
            return FakeServer.Json(current);
        });
        inputs.Server.On(HttpMethod.Post, "/api/w/ws_test/keys/grants", request =>
        {
            var grant = MessageBusJson.Deserialize<KeyGrant>(request.BodyText)!;
            Assert.Equal(device.KeyId, GrantCrypto.SealedToKeyId(grant));
            grants.Add(grant);
            return new(HttpStatusCode.Created);
        });

        using var sender = new MachineKeys(api, workspace, machine, config, TextWriter.Null, runner.Time,
            changedDevice ? inputs.DevicePem : oldDevice.ExportPem);
        var target = role is null ? null : new RoleTarget { Role = role };
        var recipient = await sender.RecipientAsync(target, Ct);
        Assert.Equal(1 + rotations, recipient.Version);
        Assert.Equal(recipient.KeyId, (await sender.RecipientAsync(target, Ct)).KeyId);
        Assert.Equal(rotations, publishCount);

        var delivery = runner.Task("dlv_rekey") with { StepContext = Context(new Input("code", "result")) };
        inputs.Reply(delivery, "code", "Code summary", "Details", [], recipient: recipient);
        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var settle = await runner.Service.SettledAsync(delivery.DeliveryId);
        await runner.Engine.StopAsync();

        if (changedDevice && rotations == 0)
        {
            Assert.Equal(SettleStatus.Failed, settle.Result.Status);
            Assert.Equal("unreadable", settle.Result.FailureCategory);
            Assert.Contains("Ask a workspace admin to run mbus keys rotate <workspace|role> on their computer.", settle.Result.Error);
            if (!admin) Assert.Contains("Admin computer mch_test now shows a different key", settle.Result.Error);
        }
        else
        {
            Assert.True(settle.Result.Status == SettleStatus.Succeeded, settle.Result.Error);
            Assert.Equal("Code summary", await File.ReadAllTextAsync(
                Path.Combine(runner.WorkTreeOf(delivery.DeliveryId), ".mbus", "inputs", "code", "summary.txt"), Ct));
        }

        PublicKeyInfo Device(string id, string owner, int version, KeyPair pair) => new()
        {
            KeyId = id, Scope = KeyScope.Machine, Owner = owner, Version = version, Algorithm = pair.PublicKey.Algorithm,
            PublicKey = pair.PublicKey.ToBase64(), Fingerprint = pair.PublicKey.Fingerprint, CreatedAt = now,
        };
    }

    [Theory]
    [InlineData("body-key")]
    [InlineData("attachment-key")]
    [InlineData("missing-result")]
    [InlineData("corrupt-body")]
    [InlineData("unsafe-document")]
    [InlineData("unsupported-service")]
    public async Task An_unreadable_input_settles_failed_without_starting_the_fake_agent(string fault)
    {
        using var inputs = new InputServer();
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(bundles: inputs.Source, sandbox: _ => sandbox);
        var delivery = runner.Task("dlv_unreadable") with { StepContext = Context(new Input("design", "result")) };
        var document = await inputs.AttachmentAsync("att_design", fault == "unsafe-document" ? "../outside.md" : "design.md", "Design"u8.ToArray(), missingKey: fault == "attachment-key");
        if (fault != "missing-result")
            inputs.Reply(delivery, "design", "Design summary", "Details", [document], missingKey: fault == "body-key", corrupt: fault == "corrupt-body");
        else inputs.Server.On(HttpMethod.Get, "/api/w/ws_test/threads/thr_design/messages", _ => new(HttpStatusCode.NotFound));
        if (fault == "unsupported-service") inputs.Server.On(HttpMethod.Get, "/api/server", _ => FakeServer.Json(FakeServer.ConfiguredServerInfo));

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var settle = await runner.Service.SettledAsync(delivery.DeliveryId);
        await runner.Engine.StopAsync();

        Assert.Equal(SettleStatus.Failed, settle.Result.Status);
        Assert.Equal("unreadable", settle.Result.FailureCategory);
        Assert.Contains("design", settle.Result.Error);
        Assert.Equal(fault is "body-key" or "attachment-key", settle.Result.Error!.Contains("mbus keys rotate", StringComparison.Ordinal));
        Assert.Null(settle.Result.ExitCode);
        Assert.False(sandbox.ProcessStarted);
        Assert.False(File.Exists(Path.Combine(runner.WorkTreeOf(delivery.DeliveryId), "fake-agent.txt")));
    }

    [Fact]
    public async Task Work_item_and_unknown_inputs_do_not_fetch_threads()
    {
        using var inputs = new InputServer();
        using var log = new StringWriter();
        await using var runner = new RunnerHarness(bundles: inputs.Source, log: log);
        var delivery = runner.Task("dlv_ignored") with { StepContext = Context(new("start", "work-item"), new("future", "future-kind")) };

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        Assert.Equal(SettleStatus.Succeeded, (await runner.Service.SettledAsync(delivery.DeliveryId)).Result.Status);
        await runner.Engine.StopAsync();

        Assert.DoesNotContain(inputs.Server.Requests, r => r.Uri.AbsolutePath.Contains("/threads/"));
        Assert.Contains("Ignoring step input 'future-kind'", log.ToString());
    }

    private sealed record Input(string Step, string What);

    private static StepContext Context(params Input[] inputs) => new()
    {
        JobId = "job_example", StepId = "review", StepName = "Review", Round = 1, AllowedOutcomes = ["approved"],
        Inputs = [.. inputs.Select(i => new StepInput { FromStep = i.Step, ThreadId = "thr_" + i.Step, What = i.What })],
    };

    private sealed class RecordingSandbox : IRunSandbox
    {
        public bool ProcessStarted { get; private set; }
        public IReadOnlyDictionary<string, string>? InputBranches { get; private set; }
        public Func<ProcessLaunch, ProcessLaunch>? Checkout { get; set; }
        public ProcessLaunch Wrap(ProcessLaunch launch, RunWorkspace workspace, PermissionProfile profile) =>
            launch.TrustedCheckout && Checkout is not null ? Checkout(launch) : launch;
        public void Started(RunWorkspace workspace, int processId)
        {
            ProcessStarted = true;
            InputBranches = workspace.PreparedInputs?.InputBranches;
            Assert.True(workspace.PreparedInputs?.Files.Count > 0);
        }
    }

    internal sealed class InputServer : IDisposable
    {
        private readonly KeyPair _key = KeyPair.GenerateP256();
        private readonly KeyPair _missingKey = KeyPair.GenerateP256();
        private readonly HttpClient _api;
        private readonly MachineBundles _bundles;
        private readonly bool _isolatedTrust;
        public FakeServer Server { get; } = new();
        public IBundleSource Source { get; }
        public string Config { get; }
        public PublicKeyInfo DeviceKey => Key();
        public string DevicePem() => _key.ExportPem();

        public InputServer(bool isolatedTrust = false, Func<string?>? devicePem = null)
        {
            _isolatedTrust = isolatedTrust;
            Config = isolatedTrust ? Directory.CreateTempSubdirectory("mbus-step-keys-").FullName : Path.GetTempPath();
            Server.On(HttpMethod.Get, "/api/server", _ => FakeServer.Json(FakeServer.ConfiguredServerInfo with { Capabilities = [WorkflowCapabilities.Workflows] }));
            Server.On(HttpMethod.Get, "/api/caller", _ => new(HttpStatusCode.OK) { Content = new StringContent("{\"subjectId\":\"fixture\",\"permissions\":[]}") });
            Server.On(HttpMethod.Get, "/api/w/ws_test/keys", _ => FakeServer.Json<IReadOnlyList<PublicKeyInfo>>([Key()]));
            Server.On(HttpMethod.Get, "/api/w/ws_test/keys/grants", _ => FakeServer.Json<IReadOnlyList<KeyGrant>>([]));
            _api = new HttpClient(Server, disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url) };
            _bundles = new MachineBundles(_api, Server.Links, "ws_test", "mch_test", Config, TextWriter.Null,
                machineKeyPem: devicePem ?? DevicePem);
            Source = new MachineBundleSource(_bundles);
        }

        private PublicKeyInfo Key(bool missing = false)
        {
            var pair = missing ? _missingKey : _key;
            return new PublicKeyInfo
            {
                KeyId = missing ? "ek_missing" : "ek_machine", Scope = KeyScope.Machine, Owner = "mch_test", Version = 1,
                Algorithm = pair.PublicKey.Algorithm, PublicKey = pair.PublicKey.ToBase64(), Fingerprint = pair.PublicKey.Fingerprint, CreatedAt = DateTimeOffset.UnixEpoch,
            };
        }

        public void Reply(TaskDelivery delivery, string step, string summary, string details, IReadOnlyList<AttachmentRef> attachments,
            IReadOnlyList<Ref>? refs = null, bool stored = false, bool missingKey = false, bool corrupt = false, PublicKeyInfo? recipient = null,
            JsonElement? data = null)
        {
            var sealedBytes = BodyCrypto.Seal(new MessageBody { Summary = summary, Details = details, Data = data },
                recipient ?? Key(missingKey));
            var sealedBody = sealedBytes.ToSealedBody(stored ? "body-" + step : null);
            var reply = delivery.Envelope with
            {
                Id = "msg_" + step, ThreadId = "thr_" + step, Type = "task.implement.reply",
                Body = sealedBody.Body with { Sha256 = corrupt ? new string('0', 64) : sealedBody.Body.Sha256 },
                Encryption = sealedBody.Encryption, Attachments = attachments, Refs = refs ?? [],
            };
            Server.On(HttpMethod.Get, $"/api/w/ws_test/threads/thr_{step}/messages", _ => new(HttpStatusCode.OK)
            {
                Content = new StringContent("[" + MessageBusJson.Serialize(delivery.Envelope with { ThreadId = "thr_" + step }) + "," + MessageBusJson.Serialize(reply) + "]", Encoding.UTF8, "application/json"),
            });
            if (stored) Server.On(HttpMethod.Get, $"/api/w/ws_test/threads/thr_{step}/messages/msg_{step}/body", _ => new(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(sealedBytes.Ciphertext),
            });
        }

        public async Task<AttachmentRef> AttachmentAsync(string id, string name, byte[] bytes, AttachmentFormat format = AttachmentFormat.File, string? branch = null, bool missingKey = false)
        {
            using var plain = new MemoryStream(bytes);
            using var encrypted = new MemoryStream();
            var sealedFile = await MessageCrypto.SealAsync(plain, encrypted, Key(missingKey), Ct);
            var ciphertext = encrypted.ToArray();
            var attachment = new AttachmentRef
            {
                Id = id, Name = name, Format = format, Branch = branch, SizeBytes = ciphertext.LongLength,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(ciphertext)), Encryption = sealedFile.Encryption,
            };
            Server.On(HttpMethod.Post, $"/api/w/ws_test/attachments/{id}/download-link", _ => FakeServer.Json(new DownloadLink
            {
                Id = id, Url = FakeServer.Url + "/blobs/" + id, ExpiresAt = DateTimeOffset.MaxValue,
            }));
            Server.On(HttpMethod.Get, "/blobs/" + id, _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(ciphertext) });
            return attachment;
        }

        public void Dispose()
        {
            _bundles.Dispose();
            _api.Dispose();
            Server.Dispose();
            _key.Dispose();
            _missingKey.Dispose();
            if (_isolatedTrust)
            {
                File.Delete(Path.Combine(Config, KeyTrust.FileName));
                Directory.Delete(Config);
            }
        }
    }
}
