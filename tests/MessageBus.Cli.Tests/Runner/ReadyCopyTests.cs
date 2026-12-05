using MessageBus.Attachments.Client;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Runner.Sandbox;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Roles;
using MessageBus.Contracts.Runner;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class ReadyCopyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("mbus-ready-copy-");
    private readonly FakeTimeProvider _time = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reuses_only_isolated_script_free_installs_for_matching_checkouts()
    {
        var git = CommandLocator.Find("git", Environment.GetEnvironmentVariable, []);
        Assert.SkipWhen(git is null, "git isn't installed.");
        var installs = 0;
        var integrity = Convert.ToBase64String(new byte[64]);
        var lockfile = $$$$"""
            {"lockfileVersion":3,"packages":{"":{},"node_modules/example":{
              "resolved":"https://registry.npmjs.org/example/-/example-1.0.0.tgz","integrity":"sha512-{{{{integrity}}}}"
            }}}
            """;
        var scriptedLock = lockfile.Replace("\"resolved\"", "\"hasInstallScript\":true,\"resolved\"", StringComparison.Ordinal);
        var sandbox = new LinuxSandbox("bwrap", "/", MacSandbox.RealPath(_root.FullName), [], []);

        using var first = await Prepare("a", "first", lockfile);
        Assert.Equal("install 1", File.ReadAllText(Package(first)));
        File.WriteAllText(Package(first), "changed by first task");

        using var second = await Prepare("b", "first", lockfile);
        Assert.Equal("install 1", File.ReadAllText(Package(second)));
        Assert.Equal("changed by first task", File.ReadAllText(Package(first)));
        Assert.Equal(1, installs);

        using var changed = await Prepare("c", "changed source", lockfile);
        Assert.Equal("install 2", File.ReadAllText(Package(changed)));

        using var basic = await Prepare("d", "first", lockfile, isolated: false);
        using var scripts = await Prepare("e", "first", scriptedLock);
        using var rootScripts = await Prepare("f", "first", lockfile, manifest: """{"scripts":{"prepare":"generate"}}""");
        using var native = await Prepare("g", "native", lockfile, nativePackage: true);
        Assert.False(File.Exists(Package(basic)));
        Assert.False(File.Exists(Package(scripts)));
        Assert.False(File.Exists(Package(rootScripts)));
        Assert.False(File.Exists(Package(native)));
        Assert.Equal(3, installs);

        static string Package(RunWorkspace run) => Path.Combine(run.WorkTree, "node_modules", "installed.txt");

        async Task<RunWorkspace> Prepare(string id, string source, string lockContents, bool isolated = true,
            string manifest = "{}", bool nativePackage = false)
        {
            var run = RunWorkspace.Create(_root.FullName, id, 1);
            run.EnsureWorkTree();
            await Git.RunAsync(run.WorkTree, ["init", "--quiet"], Ct);
            File.WriteAllText(Path.Combine(run.WorkTree, "package.json"), manifest);
            File.WriteAllText(Path.Combine(run.WorkTree, "package-lock.json"), lockContents);
            File.WriteAllText(Path.Combine(run.WorkTree, "source.txt"), source);
            await Git.RunAsync(run.WorkTree, ["add", "."], Ct);
            await Git.RunAsync(run.WorkTree, ["-c", "user.name=Example", "-c", "user.email=example@example.invalid",
                "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "Initial checkout"], Ct);
            await run.PrepareDependenciesAsync(Delivery(id, "sender"), PermissionProfiles.Defaults(PermissionProfiles.Worker), _time,
                name => name is "git" or "npm" ? git : null, launch =>
                    isolated && launch.Arguments.Contains("--ignore-scripts")
                        ? sandbox.Wrap(launch, run.Root)
                        : launch,
                (launch, _) =>
                {
                    Assert.False(launch.TrustedCheckout);
                    Assert.Equal(run.WorkTree, launch.WorkingDirectory);
                    Assert.Equal("ci", launch.Arguments[0]);
                    Assert.Contains("--ignore-scripts", launch.Arguments);
                    Directory.CreateDirectory(Path.Combine(run.WorkTree, "node_modules"));
                    File.WriteAllText(Package(run), $"install {++installs}");
                    if (nativePackage)
                        File.WriteAllText(Path.Combine(run.WorkTree, "node_modules", "binding.gyp"), "{}");
                    return Task.FromResult(0);
                }, Ct);
            return run;
        }
    }

    [Fact]
    public void Evicts_the_least_recently_used_snapshot_and_sweeps_expired_entries()
    {
        var store = new ReadyCopyStore(_root.FullName, _time, capacity: 34 * 1024);
        var source = Directory.CreateDirectory(Path.Combine(_root.FullName, "source"));
        File.WriteAllText(Path.Combine(source.FullName, "package.txt"), "downloaded");
        var artifact = new ReadyCopyStore.Artifact(source.FullName, _root.FullName, "packages");
        var destination = artifact with { Path = Path.Combine(_root.FullName, "destination") };
        var first = ReadyDependencies.Hash("first");
        var second = ReadyDependencies.Hash("second");
        var third = ReadyDependencies.Hash("third");

        store.Save(first, "lock", [artifact], Ct);
        _time.Advance(TimeSpan.FromHours(1));
        store.Save(second, "lock", [artifact], Ct);
        _time.Advance(TimeSpan.FromHours(1));
        store.Save(third, "lock", [artifact], Ct);

        Assert.False(store.Restore(first, "lock", [destination], Ct));
        Assert.True(store.Restore(second, "lock", [destination], Ct));
        _time.Advance(TimeSpan.FromDays(15));
        RunWorkspace.Sweep(_root.FullName, _time.GetUtcNow());
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_root.FullName, ".ready-copies")));
    }

    [Fact]
    public void Copies_relative_workspace_links_without_following_links_outside_the_checkout()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symlinks can require Developer Mode on Windows.");
        var source = Directory.CreateDirectory(Path.Combine(_root.FullName, "source"));
        var modules = source.CreateSubdirectory("node_modules");
        source.CreateSubdirectory("local-package");
        Directory.CreateSymbolicLink(Path.Combine(modules.FullName, "local"), "../local-package");
        var store = new ReadyCopyStore(_root.FullName, _time);
        var artifact = new ReadyCopyStore.Artifact(modules.FullName, source.FullName, "node/node_modules");
        var key = ReadyDependencies.Hash("repository");
        store.Save(key, "lock", [artifact], Ct);

        var destination = Directory.CreateDirectory(Path.Combine(_root.FullName, "destination"));
        destination.CreateSubdirectory("local-package");
        var copied = Path.Combine(destination.FullName, "node_modules");
        Assert.True(store.Restore(key, "lock", [artifact with { Path = copied, Boundary = destination.FullName }], Ct));
        Assert.Equal("../local-package", new DirectoryInfo(Path.Combine(copied, "local")).LinkTarget);

        File.CreateSymbolicLink(Path.Combine(modules.FullName, "external"), "../../outside");
        var unsafeKey = ReadyDependencies.Hash("other repository");
        Assert.Throws<IOException>(() => store.Save(unsafeKey, "lock", [artifact], Ct));
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, ".ready-copies", unsafeKey)));
    }

    [Fact]
    public void Discards_a_modified_snapshot_before_reusing_it()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root.FullName, "source"));
        File.WriteAllText(Path.Combine(source.FullName, "package.txt"), "original");
        var store = new ReadyCopyStore(_root.FullName, _time);
        var artifact = new ReadyCopyStore.Artifact(source.FullName, _root.FullName, "node_modules");
        var key = ReadyDependencies.Hash("repository");
        store.Save(key, "lock", [artifact], Ct);
        File.WriteAllText(Path.Combine(_root.FullName, ".ready-copies", key, artifact.Name, "package.txt"), "modified");

        var destination = Path.Combine(_root.FullName, "destination");
        Assert.False(store.Restore(key, "lock", [artifact with { Path = destination }], Ct));
        Assert.False(Directory.Exists(destination));
    }

    private TaskDelivery Delivery(string id, string sender) => new()
    {
        DeliveryId = id, Attempt = 1, LeaseExpiresAt = _time.GetUtcNow().AddMinutes(30),
        AgentId = "test-agent", HeartbeatSeconds = 30, RunEnvironment = new RunEnvironment { Checkout = CheckoutMode.Clone },
        Envelope = new MessageEnvelope
        {
            Id = "msg_" + id, Type = "task.implement", Source = "person://ws_test/" + sender, Time = _time.GetUtcNow(),
            WorkspaceId = "ws_test", Target = new RoleTarget { Role = "developer" }, ThreadId = "thr_" + id,
            Sender = new SenderIdentity { Kind = SenderKind.Person, SubjectId = sender },
            Body = new BodyRef { SizeBytes = 1, Sha256 = "00" },
            Refs = [new Ref { Kind = RefKinds.Repository, Url = "https://example.invalid/example/repo.git" }],
        },
    };

    public void Dispose() => RunWorkspace.TryDelete(_root.FullName);
}
