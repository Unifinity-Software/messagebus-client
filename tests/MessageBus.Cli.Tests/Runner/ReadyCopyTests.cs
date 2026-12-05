using MessageBus.Attachments.Client;
using MessageBus.Cli.Runner;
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
    public async Task Reuses_dependencies_across_fresh_checkouts_until_the_lockfile_changes()
    {
        var git = CommandLocator.Find("git", Environment.GetEnvironmentVariable, []);
        Assert.SkipWhen(git is null, "git isn't installed.");
        var installs = 0;
        using var first = await Prepare("a", "lock-one", "first", "sender", git!);
        File.WriteAllText(Package(first), "changed by first task");

        using var second = await Prepare("b", "lock-one", "new source", "sender", git!);
        Assert.Equal("new source", File.ReadAllText(Path.Combine(second.WorkTree, "source.txt")));
        Assert.Equal("install 1", File.ReadAllText(Package(second)));
        Assert.Equal("changed by first task", File.ReadAllText(Package(first)));
        Assert.Equal(1, installs);

        using var changed = await Prepare("c", "lock-two", "new source", "sender", git!);
        Assert.Equal("install 2", File.ReadAllText(Package(changed)));

        using var otherSender = await Prepare("d", "lock-two", "new source", "other-sender", git!);
        Assert.Equal("install 3", File.ReadAllText(Package(otherSender)));

        static string Package(RunWorkspace run) => Path.Combine(run.WorkTree, "node_modules", "installed.txt");

        async Task<RunWorkspace> Prepare(string id, string lockfile, string source, string sender, string gitPath)
        {
            var run = RunWorkspace.Create(_root.FullName, id, 1);
            run.EnsureWorkTree();
            await Git.RunAsync(run.WorkTree, ["init", "--quiet"], Ct);
            File.WriteAllText(Path.Combine(run.WorkTree, "package.json"), "{}");
            File.WriteAllText(Path.Combine(run.WorkTree, "package-lock.json"), lockfile);
            File.WriteAllText(Path.Combine(run.WorkTree, "source.txt"), source);
            await Git.RunAsync(run.WorkTree, ["add", "."], Ct);
            var delivery = Delivery(id, sender);
            await run.PrepareDependenciesAsync(delivery, PermissionProfiles.Defaults(PermissionProfiles.Worker), _time,
                name => name == "git" ? gitPath : name == "npm" ? gitPath : null, launch => launch, (launch, _) =>
                {
                    Assert.False(launch.TrustedCheckout);
                    Assert.Equal(run.WorkTree, launch.WorkingDirectory);
                    Assert.Equal("ci", launch.Arguments[0]);
                    Assert.Contains("--ignore-scripts", launch.Arguments);
                    Directory.CreateDirectory(Path.Combine(run.WorkTree, "node_modules"));
                    File.WriteAllText(Package(run), $"install {++installs}");
                    return Task.FromResult(0);
                }, Ct);
            return run;
        }
    }

    [Theory]
    [InlineData("dotnet", "packages.lock.json", "example.csproj", "{}")]
    [InlineData("yarn", "yarn.lock", "package.json", "__metadata:\n  version: 8")]
    public async Task Uses_copied_packages_to_regenerate_run_specific_assets(string manager, string lockfile, string manifest, string contents)
    {
        string? priorPackages = null;
        var restores = 0;
        using var first = await Prepare("a");
        using var second = await Prepare("b");
        Assert.Equal(2, restores);

        async Task<RunWorkspace> Prepare(string id)
        {
            var run = RunWorkspace.Create(_root.FullName, id, 1);
            run.EnsureWorkTree();
            File.WriteAllText(Path.Combine(run.WorkTree, lockfile), contents);
            var store = new ReadyCopyStore(_root.FullName, _time);
            var dependencies = new ReadyDependencies(run, store, _ => Environment.ProcessPath!, (launch, _) =>
            {
                Assert.Contains(manager == "dotnet" ? "--locked-mode" : "--immutable", launch.Arguments);
                var packages = manager == "dotnet" ? launch.Arguments[launch.Arguments.ToList().IndexOf("--packages") + 1]
                    : Assert.IsType<string>(launch.Environment["YARN_CACHE_FOLDER"]);
                Assert.NotEqual(priorPackages, packages);
                priorPackages = packages;
                var file = Path.Combine(packages, "package.txt");
                if (++restores == 1)
                {
                    Directory.CreateDirectory(packages);
                    File.WriteAllText(file, "downloaded");
                }
                else
                {
                    Assert.Equal("downloaded", File.ReadAllText(file));
                }
                return Task.FromResult(0);
            }, null);
            await dependencies.PrepareAsync("repository", run.WorkTree, primary: true,
                string.Join('\0', $"100644 a 0\t{lockfile}", $"100644 b 0\t{manifest}"), Ct);
            if (manager == "dotnet") Assert.Equal(priorPackages, run.ReadyNuGetPackages);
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
