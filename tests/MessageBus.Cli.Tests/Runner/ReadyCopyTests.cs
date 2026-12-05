using System.CommandLine;
using MessageBus.Cli.Commands;
using MessageBus.Cli.Configuration;
using MessageBus.Cli.Tests.Infrastructure;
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

    [Theory]
    [InlineData("npm", "package-lock.json")]
    [InlineData("yarn", "yarn.lock")]
    public async Task Personal_runs_replay_installs_with_downloads_scoped_to_sender_workspace_and_inputs(
        string manager, string lockName)
    {
        using var first = await NewCheckout("a", lockName: lockName);
        await Prepare(first, manager: manager, execute: Install(expectHit: false));
        File.WriteAllText(Package(first), "changed by first task");

        using var second = await NewCheckout("b", source: "changed source", lockName: lockName);
        await Prepare(second, manager: manager, execute: Install(expectHit: true));
        Assert.Equal("changed source", File.ReadAllText(Package(second)));
        Assert.Equal("changed by first task", File.ReadAllText(Package(first)));

        using var otherSender = await NewCheckout("c", lockName: lockName);
        await Prepare(otherSender, sender: "other", manager: manager, execute: Install(expectHit: false));

        using var otherWorkspace = await NewCheckout("d", lockName: lockName);
        await Prepare(otherWorkspace, workspace: "ws_other", manager: manager, execute: Install(expectHit: false));

        using var changed = await NewCheckout("e", lockContents: "changed lock", lockName: lockName);
        await Prepare(changed, manager: manager, execute: Install(expectHit: false));

        using var changedConfig = await NewCheckout("f", npmrc: "install-strategy=nested", lockName: lockName);
        await Prepare(changedConfig, manager: manager, execute: Install(expectHit: false));

        Func<ProcessLaunch, CancellationToken, Task<int>> Install(bool expectHit) => (launch, _) =>
        {
            Assert.False(launch.TrustedCheckout);
            Assert.Equal(manager == "npm" ? "ci" : "install", launch.Arguments[0]);
            Assert.Contains("--prefer-offline", launch.Arguments);
            if (manager == "yarn") Assert.Contains("--frozen-lockfile", launch.Arguments);
            var cache = launch.Environment[manager == "npm" ? "npm_config_cache" : "YARN_CACHE_FOLDER"]!;
            var downloaded = Path.Combine(cache, "downloaded");
            Assert.Equal(expectHit, File.Exists(downloaded));
            Assert.False(File.Exists(Path.Combine(launch.WorkingDirectory, "node_modules", "installed.txt")));
            Directory.CreateDirectory(cache);
            File.WriteAllText(downloaded, "package");
            return WritePackage(launch, File.ReadAllText(Path.Combine(launch.WorkingDirectory, "source.txt")));
        };
    }

    [Fact]
    public async Task Enrollment_with_unknown_machine_kind_neither_prepares_nor_restores_dependencies()
    {
        using var machine = new TestMachine();
        var store = new ConfigStore(machine.MbusFolder, "file");
        store.Save(new CliConfig { Server = "https://runner.example.test", MachineId = "mch_example", WorkspaceId = "ws_example" });
        var common = new CommonOptions();
        var root = new RootCommand();
        root.Options.Add(common.Server);
        IRunnerHostContext host = new CliRunnerHostContext(
            CommandContext.Load(machine.CreateHost(), root.Parse([]), common));
        Assert.NotNull(host.AgentKeys);
        Assert.Null(host.AgentKeys.Current);
        Assert.False(host.IsPersonalMachine);

        using var unclassified = await NewCheckout("unclassified");
        await Prepare(unclassified, personalMachine: host.IsPersonalMachine);
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, ".ready-copies")));
    }

    [Fact]
    public async Task System_senders_cannot_prepare_dependencies_on_personal_runners()
    {
        using var run = await NewCheckout("system");
        await Prepare(run, senderKind: SenderKind.System);
        Assert.False(Directory.Exists(Path.Combine(_root.FullName, ".ready-copies")));
    }

    [Fact]
    public async Task Concurrent_prepares_for_one_key_share_downloads_and_replay_install()
    {
        using var first = await NewCheckout("a");
        using var second = await NewCheckout("b");
        var installing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPrepare = Prepare(first, execute: async (launch, ct) =>
        {
            installing.SetResult();
            await release.Task.WaitAsync(ct);
            var cache = Directory.CreateDirectory(launch.Environment["npm_config_cache"]!);
            File.WriteAllText(Path.Combine(cache.FullName, "downloaded"), "package");
            return await WritePackage(launch, "first install");
        });
        await installing.Task.WaitAsync(Ct);
        var secondPrepare = Prepare(second, execute: (launch, _) =>
        {
            Assert.Equal("package", File.ReadAllText(Path.Combine(launch.Environment["npm_config_cache"]!, "downloaded")));
            return WritePackage(launch, "second install");
        });
        release.SetResult();
        await Task.WhenAll(firstPrepare, secondPrepare);
        Assert.Equal("first install", File.ReadAllText(Package(first)));
        Assert.Equal("second install", File.ReadAllText(Package(second)));
    }

    [Theory]
    [InlineData("pnpm", "pnpm-lock.yaml", "install", "--frozen-lockfile")]
    [InlineData("yarn", "yarn.lock", "install", "--immutable")]
    [InlineData("dotnet", "packages.lock.json", "restore", "--locked-mode")]
    public async Task Replays_checkout_specific_install_using_a_private_copy_of_the_package_cache(
        string manager, string lockfile, string command, string lockedOption)
    {
        using var first = await NewCheckout("a", lockName: lockfile, lockContents: "__metadata:");
        using var second = await NewCheckout("b", lockName: lockfile, lockContents: "__metadata:");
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
        File.WriteAllText(Path.Combine(run.WorkTree, lockName), lockContents);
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
        Func<ProcessLaunch, CancellationToken, Task<int>>? execute = null, string manager = "npm", SenderKind senderKind = SenderKind.Person) =>
        run.PrepareDependenciesAsync(Delivery(Path.GetFileName(run.Root), sender, workspace, senderKind), personalMachine,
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
        store.Save(unsafeKey, [artifact], Ct);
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

    private TaskDelivery Delivery(string id, string sender, string workspace, SenderKind senderKind) => new()
    {
        DeliveryId = id, Attempt = 1, LeaseExpiresAt = _time.GetUtcNow().AddMinutes(30),
        AgentId = "test-agent", HeartbeatSeconds = 30, RunEnvironment = new RunEnvironment { Checkout = CheckoutMode.Clone },
        Envelope = new MessageEnvelope
        {
            Id = "msg_" + id, Type = "task.implement", Source = "person://ws_test/" + sender, Time = _time.GetUtcNow(),
            WorkspaceId = workspace, Target = new RoleTarget { Role = "developer" }, ThreadId = "thr_" + id,
            Sender = new SenderIdentity { Kind = senderKind, SubjectId = sender },
            Body = new BodyRef { SizeBytes = 1, Sha256 = "00" },
            Refs = [new Ref { Kind = RefKinds.Repository, Url = "https://example.invalid/example/repo.git" }],
        },
    };

    public void Dispose() => RunWorkspace.TryDelete(_root.FullName);
}
