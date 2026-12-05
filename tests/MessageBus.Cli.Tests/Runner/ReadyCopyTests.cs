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
    public async Task Personal_runs_reuse_private_copies_only_for_the_same_sender_workspace_and_inputs()
    {
        using var first = await NewCheckout("a");
        await Prepare(first, execute: Install);
        File.WriteAllText(Package(first), "changed by first task");

        using var second = await NewCheckout("b", source: "changed source");
        await Prepare(second, execute: Install);
        Assert.Equal("install 1", File.ReadAllText(Package(second)));
        Assert.Equal("changed by first task", File.ReadAllText(Package(first)));

        using var otherSender = await NewCheckout("c");
        await Prepare(otherSender, sender: "other", execute: Install);
        Assert.Equal("install 2", File.ReadAllText(Package(otherSender)));

        using var otherWorkspace = await NewCheckout("d");
        await Prepare(otherWorkspace, workspace: "ws_other", execute: Install);
        Assert.Equal("install 3", File.ReadAllText(Package(otherWorkspace)));

        using var changed = await NewCheckout("e", lockContents: "changed lock");
        await Prepare(changed, execute: Install);
        Assert.Equal("install 4", File.ReadAllText(Package(changed)));

        using var changedConfig = await NewCheckout("f", npmrc: "install-strategy=nested");
        await Prepare(changedConfig, execute: Install);
        Assert.Equal("install 5", File.ReadAllText(Package(changedConfig)));

        Task<int> Install(ProcessLaunch launch, CancellationToken _)
        {
            Assert.False(launch.TrustedCheckout);
            Assert.Equal(["ci", "--no-audit", "--no-fund"], launch.Arguments);
            var modules = Directory.CreateDirectory(Path.Combine(launch.WorkingDirectory, "node_modules"));
            File.WriteAllText(Path.Combine(modules.FullName, "installed.txt"), $"install {++_installs}");
            return Task.FromResult(0);
        }
    }

    [Fact]
    public async Task Shared_runners_neither_prepare_nor_restore_dependencies()
    {
        using var shared = await NewCheckout("shared");
        await Prepare(shared, personalMachine: false);
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, ".ready-copies")));

        using var personal = await NewCheckout("personal");
        await Prepare(personal, execute: (launch, _) => WritePackage(launch, "prepared"));
        await Prepare(shared, personalMachine: false);
        Assert.False(File.Exists(Package(shared)));
    }

    [Fact]
    public async Task Concurrent_prepares_for_one_key_install_once()
    {
        using var first = await NewCheckout("a");
        using var second = await NewCheckout("b");
        var installing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPrepare = Prepare(first, execute: async (launch, ct) =>
        {
            installing.SetResult();
            await release.Task.WaitAsync(ct);
            return await WritePackage(launch, "prepared");
        });
        await installing.Task.WaitAsync(Ct);
        var secondPrepare = Prepare(second);
        release.SetResult();
        await Task.WhenAll(firstPrepare, secondPrepare);
        Assert.Equal("prepared", File.ReadAllText(Package(first)));
        Assert.Equal("prepared", File.ReadAllText(Package(second)));
    }

    [Fact]
    public async Task Scripts_that_generate_other_checkout_files_run_in_each_checkout()
    {
        using var first = await NewCheckout("a");
        using var second = await NewCheckout("b");
        await Prepare(first, execute: Install);
        await Prepare(second, execute: Install);
        Assert.Equal("generated", File.ReadAllText(Path.Combine(second.WorkTree, "generated.txt")));

        static Task<int> Install(ProcessLaunch launch, CancellationToken _)
        {
            File.WriteAllText(Path.Combine(launch.WorkingDirectory, "generated.txt"), "generated");
            return WritePackage(launch, "prepared");
        }
    }

    [Theory]
    [InlineData("pnpm", "pnpm-lock.yaml", "install", "--frozen-lockfile")]
    [InlineData("yarn", "yarn.lock", "install", "--immutable")]
    [InlineData("dotnet", "packages.lock.json", "restore", "--locked-mode")]
    public async Task Replays_checkout_specific_install_using_a_private_copy_of_the_package_cache(
        string manager, string lockfile, string command, string lockedOption)
    {
        using var first = await NewCheckout("a", lockName: lockfile);
        using var second = await NewCheckout("b", lockName: lockfile);
        string? firstCache = null;
        await Prepare(first, manager: manager, execute: (launch, _) =>
        {
            var cache = CachePath(launch);
            Assert.Equal(command, launch.Arguments[0]);
            Assert.Contains(lockedOption, launch.Arguments);
            Assert.True(Path.GetRelativePath(first.Root, cache).StartsWith("cache", StringComparison.Ordinal));
            Directory.CreateDirectory(cache);
            File.WriteAllText(Path.Combine(cache, "package"), "cached");
            firstCache = cache;
            return Task.FromResult(0);
        });
        await Prepare(second, manager: manager, execute: (launch, _) =>
        {
            var cache = CachePath(launch);
            Assert.NotEqual(firstCache, cache);
            Assert.Equal("cached", File.ReadAllText(Path.Combine(cache, "package")));
            File.WriteAllText(Path.Combine(cache, "package"), "changed");
            return Task.FromResult(0);
        });

        Assert.Equal("cached", File.ReadAllText(Path.Combine(firstCache!, "package")));
        if (manager == "dotnet")
        {
            Assert.Equal(firstCache, first.ReadyNuGetPackages);
            Assert.NotEqual(firstCache, second.ReadyNuGetPackages);
        }

        string CachePath(ProcessLaunch launch) => manager switch
        {
            "pnpm" => launch.Arguments[^1],
            "yarn" => launch.Environment["YARN_CACHE_FOLDER"]!,
            _ => launch.Environment["NUGET_PACKAGES"]!,
        };
    }

    private int _installs;

    private static string Package(RunWorkspace run) => Path.Combine(run.WorkTree, "node_modules", "installed.txt");

    private static Task<int> WritePackage(ProcessLaunch launch, string content)
    {
        var modules = Directory.CreateDirectory(Path.Combine(launch.WorkingDirectory, "node_modules"));
        File.WriteAllText(Path.Combine(modules.FullName, "installed.txt"), content);
        return Task.FromResult(0);
    }

    private static string? GitExecutable => CommandLocator.Find("git", Environment.GetEnvironmentVariable, []);

    private async Task<RunWorkspace> NewCheckout(string id, string source = "source", string lockContents = "{}",
        string? npmrc = null, string lockName = "package-lock.json")
    {
        Assert.SkipWhen(GitExecutable is null, "git isn't installed.");
        var run = RunWorkspace.Create(_root.FullName, id, 1);
        run.EnsureWorkTree();
        await Git.RunAsync(run.WorkTree, ["init", "--quiet"], Ct);
        File.WriteAllText(Path.Combine(run.WorkTree, "package.json"), """{"scripts":{"prepare":"generate"}}""");
        File.WriteAllText(Path.Combine(run.WorkTree, lockName), lockName == "yarn.lock" ? "__metadata:" : lockContents);
        if (lockName == "packages.lock.json")
            File.WriteAllText(Path.Combine(run.WorkTree, "App.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
        File.WriteAllText(Path.Combine(run.WorkTree, "source.txt"), source);
        if (npmrc is not null) File.WriteAllText(Path.Combine(run.WorkTree, ".npmrc"), npmrc);
        await Git.RunAsync(run.WorkTree, ["add", "."], Ct);
        await Git.RunAsync(run.WorkTree, ["-c", "user.name=Example", "-c", "user.email=example@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "Initial checkout"], Ct);
        return run;
    }

    private Task Prepare(RunWorkspace run, bool personalMachine = true, string sender = "sender", string workspace = "ws_test",
        Func<ProcessLaunch, CancellationToken, Task<int>>? execute = null, string manager = "npm") =>
        run.PrepareDependenciesAsync(Delivery(Path.GetFileName(run.Root), sender, workspace), personalMachine,
            PermissionProfiles.Defaults(PermissionProfiles.Worker), _time,
            name => name == "git" || name == manager ? GitExecutable : null, launch => launch,
            execute ?? ((_, _) => throw new InvalidOperationException("Unexpected install.")), Ct);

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

        store.Save(first, [artifact], Ct);
        _time.Advance(TimeSpan.FromHours(1));
        store.Save(second, [artifact], Ct);
        _time.Advance(TimeSpan.FromHours(1));
        store.Save(third, [artifact], Ct);

        Assert.False(store.Restore(first, [destination], Ct));
        Assert.True(store.Restore(second, [destination], Ct));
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
        store.Save(key, [artifact], Ct);

        var destination = Directory.CreateDirectory(Path.Combine(_root.FullName, "destination"));
        destination.CreateSubdirectory("local-package");
        var copied = Path.Combine(destination.FullName, "node_modules");
        Assert.True(store.Restore(key, [artifact with { Path = copied, Boundary = destination.FullName }], Ct));
        Assert.Equal("../local-package", new DirectoryInfo(Path.Combine(copied, "local")).LinkTarget);

        File.CreateSymbolicLink(Path.Combine(modules.FullName, "external"), "../../outside");
        var unsafeKey = ReadyDependencies.Hash("other repository");
        Assert.Throws<IOException>(() => store.Save(unsafeKey, [artifact], Ct));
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
        store.Save(key, [artifact], Ct);
        File.WriteAllText(Path.Combine(_root.FullName, ".ready-copies", key, artifact.Name, "package.txt"), "modified");

        var destination = Path.Combine(_root.FullName, "destination");
        Assert.False(store.Restore(key, [artifact with { Path = destination }], Ct));
        Assert.False(Directory.Exists(destination));
    }

    private TaskDelivery Delivery(string id, string sender, string workspace) => new()
    {
        DeliveryId = id, Attempt = 1, LeaseExpiresAt = _time.GetUtcNow().AddMinutes(30),
        AgentId = "test-agent", HeartbeatSeconds = 30, RunEnvironment = new RunEnvironment { Checkout = CheckoutMode.Clone },
        Envelope = new MessageEnvelope
        {
            Id = "msg_" + id, Type = "task.implement", Source = "person://ws_test/" + sender, Time = _time.GetUtcNow(),
            WorkspaceId = workspace, Target = new RoleTarget { Role = "developer" }, ThreadId = "thr_" + id,
            Sender = new SenderIdentity { Kind = SenderKind.Person, SubjectId = sender },
            Body = new BodyRef { SizeBytes = 1, Sha256 = "00" },
            Refs = [new Ref { Kind = RefKinds.Repository, Url = "https://example.invalid/example/repo.git" }],
        },
    };

    public void Dispose() => RunWorkspace.TryDelete(_root.FullName);
}
