using MessageBus.Cli.Readiness;
using MessageBus.Cli.Runner;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Runner;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

/// <summary>
/// <c>mbus runner</c> as it starts (<see cref="RunnerCommand.RunAsync"/>): what it does when the machine,
/// not the task, is the problem (the original issue, the original issue), and the per-user tool folders each run gets on PATH (the original issue).
/// The fake agent stands in for Claude Code and Codex; the service records what the runner sends.
/// </summary>
public sealed class RunnerReadinessTests
{
    [Fact]
    public async Task An_unsigned_agent_is_declined_before_execution_and_a_rescan_restores_admission()
    {
        await using var h = new RunnerHarness();
        var signedIn = false;
        await using var runner = await Runner.StartAsync(h, scan: inventory => inventory with
        {
            Agents = [.. inventory.Agents.Select(a => a.Kind == AgentKind.ClaudeCode ? a with { SignedIn = signedIn } : a)],
        });
        var first = await h.Service.NextInventoryAsync();
        Assert.DoesNotContain("agent:claude-code", first.Capabilities);
        var declined = await runner.DeliverAsync(h.Task("dlv_unsigned"));
        Assert.Equal((false, DeclineReason.MachineNotReady), (declined.Accepted, declined.Reason));
        Assert.False(Directory.Exists(h.WorkTreeOf("dlv_unsigned")));
        // Admission requests a scan automatically; consume it while the credential is still missing.
        await h.Service.NextInventoryAsync();

        signedIn = true;
        await runner.RescanAsync();
        Assert.Contains("agent:claude-code", (await h.Service.NextInventoryAsync()).Capabilities);
        Assert.True((await runner.DeliverAsync(h.Task("dlv_signed_in"))).Accepted);
        Assert.Equal(SettleStatus.Succeeded, (await h.Service.SettledAsync("dlv_signed_in")).Result.Status);
    }

    [Fact]
    public async Task A_signed_out_default_does_not_block_a_signed_in_account_of_the_same_kind()
    {
        await using var h = new RunnerHarness();
        var readiness = new RunnerReadiness(TextWriter.Null, h.Time);
        readiness.Scanned(new MachineInventory
        {
            MachineId = "mch_test", HostName = "test-machine", Os = MachineOs.Linux, Architecture = CpuArchitecture.X64,
            CliVersion = "0.1.0", ScannedAt = DateTimeOffset.UnixEpoch, Capabilities = ["agent:claude-code"],
            Agents = [new DetectedAgent { Kind = AgentKind.ClaudeCode, Found = true },
                new DetectedAgent { Kind = AgentKind.ClaudeCode, Found = true, SignedIn = true, Account = "second" }],
        }, _ => null);
        Assert.NotNull(readiness.Admit(h.Task("dlv_default"), AgentKind.ClaudeCode));
        Assert.Null(readiness.Admit(h.Task("dlv_account"), AgentKind.ClaudeCode, "second"));
    }

    [Fact]
    public async Task A_run_that_cant_use_its_sign_in_is_handed_back_and_that_agent_takes_no_work_until_a_scan_finds_it_ready()
    {
        await using var h = new RunnerHarness();
        await using var runner = await Runner.StartAsync(h);
        Assert.Null((await h.Service.NextInventoryAsync()).Agents.Single(a => a.Kind == AgentKind.ClaudeCode).NotReady);

        // Claude Code answers "Not logged in" (the keychain over SSH on macOS): not the task's fault.
        Assert.True((await runner.DeliverAsync(h.Task("dlv_out", directives: d => d["mode"] = "signed-out"))).Accepted);
        var handedBack = await h.Service.SettledAsync("dlv_out");
        Assert.Equal(DeclineReason.MachineNotReady, handedBack.Declined);
        Assert.Equal(SettleStatus.Abandoned, handedBack.Result.Status);

        // The service is told at once, so it stops offering Claude Code here; Codex is still fine.
        var told = await h.Service.NextInventoryAsync();
        Assert.NotNull(told.Agents.Single(a => a.Kind == AgentKind.ClaudeCode).NotReady);
        Assert.Null(told.Agents.Single(a => a.Kind == AgentKind.Codex).NotReady);
        Assert.DoesNotContain("agent:claude-code", told.Capabilities);
        Assert.Contains("agent:codex", told.Capabilities);

        // An offer made anyway (the service's view was older) is declined without running, and the runner scans again.
        var declined = await runner.DeliverAsync(h.Task("dlv_stale"));
        Assert.Equal((false, DeclineReason.MachineNotReady), (declined.Accepted, declined.Reason));
        Assert.True((await runner.DeliverAsync(h.Task("dlv_codex", "codex"))).Accepted);
        Assert.Equal(SettleStatus.Succeeded, (await h.Service.SettledAsync("dlv_codex")).Result.Status);

        // That scan finds Claude Code ready (fixed, say, with claude setup-token), and it takes work again.
        Assert.Null((await h.Service.NextInventoryAsync()).Agents.Single(a => a.Kind == AgentKind.ClaudeCode).NotReady);
        Assert.True((await runner.DeliverAsync(h.Task("dlv_fixed"))).Accepted);
        Assert.Equal(SettleStatus.Succeeded, (await h.Service.SettledAsync("dlv_fixed")).Result.Status);
        Assert.False(File.Exists(Path.Combine(h.WorkTreeOf("dlv_stale"), "fake-agent.txt")));
    }

    [Fact]
    public async Task Copilot_default_model_refusal_hands_back_the_delivery_for_an_eligible_agent()
    {
        await using var h = new RunnerHarness();
        await using var runner = await Runner.StartAsync(h);
        await h.Service.NextInventoryAsync();
        var task = h.Task("dlv_model", "copilot", directives: d => d["mode"] = "copilot-model-unavailable");
        Assert.True((await runner.DeliverAsync(task)).Accepted);
        Assert.Equal(DeclineReason.MachineNotReady, (await h.Service.SettledAsync(task.DeliveryId)).Declined);
        var inventory = await h.Service.NextInventoryAsync();
        Assert.Contains("example-unavailable", inventory.Agents.Single(a => a.Kind == AgentKind.Copilot).NotReady);
        Assert.DoesNotContain("agent:copilot", inventory.Capabilities);
        Assert.Contains("agent:codex", inventory.Capabilities);

        var fallback = h.Task("dlv_fallback", "codex") with { Model = "example-approved" };
        Assert.True((await runner.DeliverAsync(fallback)).Accepted);
        Assert.Equal(SettleStatus.Succeeded, (await h.Service.SettledAsync(fallback.DeliveryId)).Result.Status);
        Assert.Contains("example-approved", File.ReadAllLines(Path.Combine(h.WorkTreeOf(fallback.DeliveryId), "fake-agent-args.txt")));
    }

    [Fact]
    public async Task A_model_the_agent_cannot_use_leaves_its_models_until_an_hour_passes_or_an_explicit_rescan()
    {
        await using var h = new RunnerHarness();
        await using var runner = await Runner.StartAsync(h, scan: inventory => inventory with
        {
            Agents = [.. inventory.Agents.Select(a => a.Kind == AgentKind.Copilot ? a with { Models = ["example-unavailable", "example-approved"] } : a)],
        });
        Assert.Contains("example-unavailable", Copilot(await h.Service.NextInventoryAsync()).Models);
        TaskDelivery Task(string id) => h.Task(id, "copilot", directives: d => d["mode"] = "copilot-model-unavailable") with { Model = "example-unavailable" };

        Assert.True((await runner.DeliverAsync(Task("dlv_model_1"))).Accepted);
        var settled = await h.Service.SettledAsync("dlv_model_1");
        // Not handed back as the machine's fault (the service retries the failed run); Copilot stays ready for its other models.
        Assert.Null(settled.Declined);
        Assert.NotEqual(SettleStatus.Succeeded, settled.Result.Status);
        var told = await h.Service.NextInventoryAsync();
        Assert.Equal(["example-approved"], Copilot(told).Models);
        Assert.Null(Copilot(told).NotReady);
        Assert.Contains("agent:copilot", told.Capabilities);

        // An offer made from an older view is declined, and the scan that starts keeps the model out.
        Assert.Equal((false, DeclineReason.MachineNotReady), await Decision(runner, Task("dlv_model_2")));
        Assert.Equal(["example-approved"], Copilot(await h.Service.NextInventoryAsync()).Models);

        h.Time.Advance(RunnerReadiness.ModelUnavailableFor);
        Assert.Contains("example-unavailable", Copilot(await h.Service.NextInventoryAsync()).Models);

        Assert.True((await runner.DeliverAsync(Task("dlv_model_3"))).Accepted);
        await h.Service.SettledAsync("dlv_model_3");
        Assert.DoesNotContain("example-unavailable", Copilot(await h.Service.NextInventoryAsync()).Models);
        await runner.RescanAsync();
        Assert.Contains("example-unavailable", Copilot(await h.Service.NextInventoryAsync()).Models);
    }

    [Fact]
    public async Task An_agent_that_keeps_failing_to_start_is_not_ready_until_an_explicit_rescan()
    {
        await using var h = new RunnerHarness();
        var home = Directory.CreateDirectory(Path.Combine(h.Scratch, "home")).FullName;
        await using var runner = await Runner.StartAsync(h, home);
        await h.Service.NextInventoryAsync();
        var health = new MessageBus.Cli.Configuration.ConfigStore(Path.Combine(home, ".mbus")).AgentHealth;
        var missing = Path.Combine(h.Scratch, "missing.txt");
        async Task<RunnerSettle> Run(string id, bool fail)
        {
            Assert.True((await runner.DeliverAsync(h.Task(id, directives: d => { if (fail) d["read"] = missing; }))).Accepted);
            return await h.Service.SettledAsync(id);
        }

        // A success between failed starts begins the count again, so the fourth failure is still run.
        Assert.Equal("not-started", (await Run("dlv_start_1", fail: true)).Result.FailureCategory);
        await Run("dlv_start_2", fail: true);
        Assert.Equal(SettleStatus.Succeeded, (await Run("dlv_start_ok", fail: false)).Result.Status);
        await Run("dlv_start_3", fail: true);
        await Run("dlv_start_4", fail: true);
        await Run("dlv_start_5", fail: true);

        var told = await h.Service.NextInventoryAsync();
        var claude = told.Agents.Single(a => a.Kind == AgentKind.ClaudeCode).NotReady;
        Assert.StartsWith("Claude Code failed to start 3 times in 30 minutes. Last error: ", claude);
        Assert.EndsWith(". Fix it, then run mbus connect --rescan.", claude);
        Assert.DoesNotContain("agent:claude-code", told.Capabilities);
        Assert.Contains(health.Describe(h.Time.GetUtcNow()), line => line is { What: "Claude Code", Blocks: true });

        // A rescan the runner starts itself (after this decline) keeps the mark; an explicit one clears it.
        Assert.Equal((false, DeclineReason.MachineNotReady), await Decision(runner, h.Task("dlv_start_6")));
        Assert.NotNull((await h.Service.NextInventoryAsync()).Agents.Single(a => a.Kind == AgentKind.ClaudeCode).NotReady);
        await runner.RescanAsync();
        Assert.Null((await h.Service.NextInventoryAsync()).Agents.Single(a => a.Kind == AgentKind.ClaudeCode).NotReady);
        Assert.Empty(health.Describe(h.Time.GetUtcNow()));
        Assert.Equal(SettleStatus.Succeeded, (await Run("dlv_start_7", fail: false)).Result.Status);
    }

    private static DetectedAgent Copilot(MachineInventory inventory) => inventory.Agents.Single(a => a.Kind == AgentKind.Copilot);

    private static async Task<(bool, DeclineReason?)> Decision(Runner runner, TaskDelivery delivery)
    {
        var decision = await runner.DeliverAsync(delivery);
        return (decision.Accepted, decision.Reason);
    }

    [Fact]
    public async Task Each_run_gets_the_per_user_tool_folders_that_exist_on_its_PATH()
    {
        await using var h = new RunnerHarness();
        var home = Directory.CreateDirectory(Path.Combine(h.Scratch, "home")).FullName;
        var dotnet = Directory.CreateDirectory(Path.Combine(home, ".dotnet")).FullName;
        var localBin = Directory.CreateDirectory(Path.Combine(home, ".local", "bin")).FullName;
        await using var runner = await Runner.StartAsync(h, home);

        Assert.True((await runner.DeliverAsync(h.Task("dlv_env", "codex", directives: d => d["env"] = "PATH"))).Accepted);
        await h.Service.SettledAsync("dlv_env");

        // After the runner's own PATH (so a tool already found there still wins), in this order; .dotnet/tools and the others don't exist.
        var path = File.ReadAllLines(Path.Combine(h.WorkTreeOf("dlv_env"), "env.txt")).Single()["PATH=".Length..];
        var own = Environment.GetEnvironmentVariable("PATH")!.TrimEnd(Path.PathSeparator);
        Assert.StartsWith(own, path, StringComparison.Ordinal);
        var added = path[own.Length..].Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal([dotnet, localBin], added.Where(d => d.StartsWith(home, StringComparison.Ordinal)));
    }

    [Fact]
    public void A_reason_names_this_mbus_only_in_the_runners_own_log_and_goes_to_the_service_unchanged()
    {
        // the original issue: the full path holds the user's folder names, so it stays on this machine.
        var log = new StringWriter();
        var readiness = new RunnerReadiness(log, advice: new MessageBus.Cli.Hosting.MbusOnPath("/home/jane/mbus/mbus", null) { Windows = false }.Advice);
        var inventory = new MachineInventory
        {
            MachineId = "mch_test", HostName = "test-machine", Os = MachineOs.Linux, Architecture = CpuArchitecture.X64, CliVersion = "0.1.0",
            Agents = [new DetectedAgent { Kind = AgentKind.Codex, Found = true, NotReady = "Codex isn't signed in. Fix: run codex login, then mbus connect --rescan." }],
            ScannedAt = DateTimeOffset.UnixEpoch,
        };

        var sent = readiness.Scanned(inventory, _ => null);

        Assert.Equal("Codex isn't signed in. Fix: run codex login, then mbus connect --rescan.", sent.Agents.Single().NotReady);
        Assert.Contains("then /home/jane/mbus/mbus connect --rescan.", log.ToString());
    }

    [Fact]
    public void DOTNET_ROOT_is_set_only_when_the_dotnet_a_run_finds_is_the_per_user_one()
    {
        var root = Path.Combine(Path.GetTempPath(), "mbus-toolpaths-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dotnetRoot = Directory.CreateDirectory(Path.Combine(root, "home", ".dotnet")).FullName;
            var system = Directory.CreateDirectory(Path.Combine(root, "system")).FullName;
            var exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            File.WriteAllText(Path.Combine(dotnetRoot, exe), "");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(Path.Combine(dotnetRoot, exe), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            Func<string, string?> Env(string path) => name => name switch { "PATH" => path, "PATHEXT" => ".EXE", _ => null };

            var perUser = ToolPaths.RunVariables(Path.Combine(root, "home"), Env(system));
            Assert.Equal(dotnetRoot, perUser["DOTNET_ROOT"]);
            Assert.Contains(dotnetRoot, perUser["PATH"].Split(Path.PathSeparator));

            // A dotnet already on PATH wins, so it keeps finding its own SDKs.
            File.WriteAllText(Path.Combine(system, exe), "");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(Path.Combine(system, exe), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            Assert.False(ToolPaths.RunVariables(Path.Combine(root, "home"), Env(system)).ContainsKey("DOTNET_ROOT"));
        }
        finally
        {
            RunWorkspace.TryDelete(root);
        }
    }

    /// <summary><c>mbus runner</c> started the way the command starts it, with a connection that hands the test its routes.</summary>
    private sealed class Runner : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private Task<int> _running = Task.FromResult(0);
        private RunnerRouteDispatcher _routes = null!;

        public static async Task<Runner> StartAsync(RunnerHarness h, string? home = null, Func<MachineInventory, MachineInventory>? scan = null)
        {
            var runner = new Runner();
            var transport = new HeldTransport();
            var options = new RunnerOptions
            {
                Slots = 2,
                WorkRoot = h.WorkRoot,
                KeepRunFolders = true,
                AgentCommands = new Dictionary<AgentKind, string> { [AgentKind.ClaudeCode] = RunnerHarness.FakeAgentPath, [AgentKind.Codex] = RunnerHarness.FakeAgentPath, [AgentKind.Copilot] = RunnerHarness.FakeAgentPath },
            };
            home ??= Directory.CreateDirectory(Path.Combine(h.Scratch, "home")).FullName;
            runner._running = RunnerCommand.RunAsync(new Host(h.Service, home, scan),
                options, transport, TextWriter.Null, h.Time, runner._stop.Token);
            runner._routes = await transport.Serving.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            return runner;
        }

        public async Task<DeliveryDecision> DeliverAsync(TaskDelivery delivery)
        {
            var response = await _routes.HandleAsync("POST", RunnerRoutes.Deliver, MessageBusJson.Serialize(delivery), TestContext.Current.CancellationToken);
            return MessageBusJson.Deserialize<DeliveryDecision>(response.Json!)!;
        }

        public async Task RescanAsync() => await _routes.HandleAsync("POST", RunnerRoutes.Rescan, "", TestContext.Current.CancellationToken);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _running.WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None);
            _stop.Dispose();
        }
    }

    private sealed class HeldTransport : IRunnerTransport
    {
        private readonly TaskCompletionSource<RunnerRouteDispatcher> _serving = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<RunnerRouteDispatcher> Serving => _serving.Task;

        public async Task RunAsync(RunnerRouteDispatcher dispatcher, CancellationToken cancellationToken)
        {
            _serving.TrySetResult(dispatcher);
            var stopped = new TaskCompletionSource();
            using (cancellationToken.Register(() => stopped.TrySetResult()))
            {
                await stopped.Task;
            }
        }
    }

    /// <summary>A machine whose scan finds Claude Code and Codex ready, with the real PATH.</summary>
    private sealed class Host(RecordingService service, string home, Func<MachineInventory, MachineInventory>? scan) : IRunnerHostContext
    {
        public Uri ServerUrl { get; } = new("http://127.0.0.1:9");
        public string? MachineId => "mch_test";
        public string MachineName => "test-machine";
        public string? Location => null;
        public RunnerPolicy Policy => RunnerPolicy.Workspace;
        public IReadOnlyDictionary<string, AgentKind> AgentIds { get; } = new Dictionary<string, AgentKind>();
        public string HomeDirectory => home;
        public HttpClient CreateServiceClient() => new(service, disposeHandler: false) { BaseAddress = new Uri("http://127.0.0.1:9/") };
        public IReadOnlyList<KeyValuePair<string, string>> CreateConnectHeaders(string method, string pathAndQuery) => [];
        public string? LocateCommand(string command) => CommandLocator.Find(command, Environment.GetEnvironmentVariable, []);
        public string? GetEnvironmentVariable(string name) => name == "PATH" ? Environment.GetEnvironmentVariable("PATH") : null;

        public Task<MachineInventory> BuildInventoryAsync(int slots, CancellationToken cancellationToken)
        {
            var inventory = new MachineInventory
            {
                MachineId = "mch_test", HostName = "test-machine", Os = MachineOs.Linux, Architecture = CpuArchitecture.X64, CliVersion = "0.1.0", Slots = slots,
                Capabilities = ["os:linux", "agent:claude-code", "agent:codex", "agent:copilot"],
                Agents = [new DetectedAgent { Kind = AgentKind.ClaudeCode, Found = true, SignedIn = true }, new DetectedAgent { Kind = AgentKind.Codex, Found = true, SignedIn = true }, new DetectedAgent { Kind = AgentKind.Copilot, Found = true, SignedIn = true }],
                ScannedAt = DateTimeOffset.UnixEpoch,
            };
            return Task.FromResult(scan?.Invoke(inventory) ?? inventory);
        }
    }
}
