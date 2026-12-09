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

    [Fact]
    public async Task Failed_starts_count_once_per_delivery_per_account_and_not_when_the_account_hit_its_usage_limit()
    {
        await using var h = new RunnerHarness();
        var ct = TestContext.Current.CancellationToken;
        var readiness = new RunnerReadiness(TextWriter.Null, h.Time);
        readiness.Scanned(Machine(Agent(AgentKind.ClaudeCode), Agent(AgentKind.ClaudeCode, "second")), _ => null);
        var service = new SettleService();
        var watched = readiness.Watch(service);
        async Task FailedStart(string id, string? account = null, int failedSends = 0)
        {
            Assert.Null(readiness.Admit(h.Task(id), AgentKind.ClaudeCode, account));
            service.FailSettles = failedSends;
            for (var sent = false; !sent;)
            {
                try { await watched.SettleAsync(Crash(id), ct); sent = true; }
                catch (HttpRequestException) { }
            }
        }

        // A usage limit the run reported is the account's capacity, not a broken agent.
        Assert.Null(readiness.Admit(h.Task("dlv_limit"), AgentKind.ClaudeCode, null));
        await watched.CapacityAsync(new AgentCapacityReport { AgentKind = "claude-code", LimitHit = new CapacityLimitHit { At = h.Time.GetUtcNow() } }, ct);
        await watched.SettleAsync(Crash("dlv_limit"), ct);
        h.Time.Advance(TimeSpan.FromMinutes(2));

        await FailedStart("dlv_retried", failedSends: 2); // reviewed three times, counted once
        await FailedStart("dlv_other_account", "second");
        await FailedStart("dlv_second");
        Assert.Empty(service.Inventories);

        await FailedStart("dlv_third");
        var told = Assert.Single(service.Inventories);
        Assert.StartsWith("Claude Code failed to start 3 times", told.Agents.Single(a => a.Account is null).NotReady);
        Assert.Null(told.Agents.Single(a => a.Account == "second").NotReady);
        Assert.Contains("agent:claude-code", told.Capabilities);
        Assert.NotNull(readiness.Admit(h.Task("dlv_own"), AgentKind.ClaudeCode, null));
        Assert.Null(readiness.Admit(h.Task("dlv_account"), AgentKind.ClaudeCode, "second"));
    }

    [Fact]
    public async Task A_model_a_task_named_that_keeps_failing_to_start_is_left_out_while_the_agent_stays_ready()
    {
        await using var h = new RunnerHarness();
        var ct = TestContext.Current.CancellationToken;
        var readiness = new RunnerReadiness(TextWriter.Null, h.Time);
        readiness.Scanned(Machine(Agent(AgentKind.Codex) with { DefaultModel = "example-default", Models = ["example-default", "example-other"] }), _ => null);
        var service = new SettleService();
        var watched = readiness.Watch(service);
        TaskDelivery Task(string id, string? model) => h.Task(id, "codex") with { Model = model };

        foreach (var id in new[] { "dlv_1", "dlv_2", "dlv_3" })
        {
            Assert.Null(readiness.Admit(Task(id, "example-other"), AgentKind.Codex));
            await watched.SettleAsync(Crash(id), ct);
        }

        var codex = Assert.Single(service.Inventories).Agents.Single();
        Assert.Equal(["example-default"], codex.Models);
        Assert.Null(codex.NotReady);
        Assert.NotNull(readiness.Admit(Task("dlv_other", "example-other"), AgentKind.Codex));
        Assert.Null(readiness.Admit(Task("dlv_default", null), AgentKind.Codex));
    }

    [Fact]
    public async Task A_default_model_the_agent_cannot_use_also_declines_tasks_that_name_no_model_until_its_mark_runs_out()
    {
        await using var h = new RunnerHarness();
        var ct = TestContext.Current.CancellationToken;
        var readiness = new RunnerReadiness(TextWriter.Null, h.Time);
        var rescanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        readiness.RescanWith(_ => { rescanned.TrySetResult(); return System.Threading.Tasks.Task.CompletedTask; });
        readiness.Scanned(Machine(Agent(AgentKind.Copilot) with { DefaultModel = "example-unavailable", Models = ["example-unavailable", "example-approved"] }), _ => null);
        var service = new SettleService();
        var watched = readiness.Watch(service);
        TaskDelivery Task(string id, string? model) => h.Task(id, "copilot") with { Model = model };

        // Copilot crashed (Abandoned) saying the model the task named isn't available.
        Assert.Null(readiness.Admit(Task("dlv_named", "example-unavailable"), AgentKind.Copilot));
        await watched.SettleAsync(Crash("dlv_named", "The agent stopped unexpectedly and exited with code 1. Execution failed: Model \"example-unavailable\" is not available."), ct);
        var copilot = Assert.Single(service.Inventories).Agents.Single();
        Assert.Equal(["example-approved"], copilot.Models);
        Assert.Equal((null, null), (copilot.DefaultModel, copilot.NotReady));

        // A task that names no model would run that default, fail and hand the agent back again and again.
        Assert.Contains("default model", readiness.Admit(Task("dlv_none", null), AgentKind.Copilot));
        Assert.Null(readiness.Admit(Task("dlv_approved", "example-approved"), AgentKind.Copilot));

        // When the mark runs out the runner scans again, so the service hears the model is back.
        h.Time.Advance(RunnerReadiness.ModelUnavailableFor);
        await rescanned.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
        Assert.Null(readiness.Admit(Task("dlv_later", null), AgentKind.Copilot));
    }

    [Fact]
    public async Task Marks_are_read_again_before_a_save_and_kept_in_memory_when_the_file_cannot_be_written()
    {
        await using var h = new RunnerHarness();
        var ct = TestContext.Current.CancellationToken;
        async Task<RunnerReadiness> Refuse(AgentHealthStore store, params string[] models)
        {
            var readiness = new RunnerReadiness(TextWriter.Null, h.Time, health: store);
            readiness.Scanned(Machine(Agent(AgentKind.Copilot) with { Models = models }), _ => null);
            var watched = readiness.Watch(new SettleService());
            foreach (var model in models)
            {
                if (model == "example-b") store.Clear(); // mbus connect --rescan in another process, between two marks
                var id = "dlv_" + model;
                Assert.Null(readiness.Admit(h.Task(id, "copilot") with { Model = model }, AgentKind.Copilot));
                await watched.SettleAsync(Crash(id, $"Execution failed: Model \"{model}\" is not available."), ct);
            }
            return readiness;
        }

        var shared = new AgentHealthStore(Directory.CreateDirectory(Path.Combine(h.Scratch, "health")).FullName, File.WriteAllText);
        await Refuse(shared, "example-a", "example-b");
        Assert.Equal(["example-b"], shared.Load()!.Models.Select(m => m.Model));

        var unwritable = new AgentHealthStore(Path.Combine(h.Scratch, "unwritable"), (_, _) => throw new IOException("The disk is full."));
        var readiness = await Refuse(unwritable, "example-a");
        Assert.NotNull(readiness.Admit(h.Task("dlv_again", "copilot") with { Model = "example-a" }, AgentKind.Copilot));
    }

    /// <summary>A quick exit with no answer and no tokens, as AgentRun settles it.</summary>
    private static RunnerSettle Crash(string id, string error = "The agent stopped unexpectedly and exited with code 1.") => new()
    {
        DeliveryId = id,
        Result = new SettleResult { Status = SettleStatus.Abandoned, FailureCategory = "not-started", ExitCode = 1, Error = error },
    };

    private static DetectedAgent Agent(AgentKind kind, string? account = null) => new() { Kind = kind, Found = true, SignedIn = true, Account = account };

    private static MachineInventory Machine(params DetectedAgent[] agents) => new()
    {
        MachineId = "mch_test", HostName = "test-machine", Os = MachineOs.Linux, Architecture = CpuArchitecture.X64, CliVersion = "0.1.0",
        ScannedAt = DateTimeOffset.UnixEpoch, Agents = agents,
        Capabilities = [.. agents.Select(a => CapabilityNames.Format(CapabilityNames.AgentPrefix, MessageBus.Cli.Runner.Agents.AgentKinds.Name(a.Kind))).Distinct()],
    };

    /// <summary>The service as RunnerReadiness.Watch sees it: records what is sent; the next few settles can fail.</summary>
    private sealed class SettleService : IRunnerServiceClient
    {
        public int FailSettles { get; set; }
        public List<MachineInventory> Inventories { get; } = [];
        public Task<HeartbeatAck> HeartbeatAsync(RunnerHeartbeat heartbeat, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ProgressAsync(RunnerProgress progress, CancellationToken cancellationToken) => System.Threading.Tasks.Task.CompletedTask;
        public Task UpdateProgressAsync(MessageBus.Contracts.Releases.RunnerUpdateProgress progress, CancellationToken cancellationToken) => System.Threading.Tasks.Task.CompletedTask;

        public Task SettleAsync(RunnerSettle settle, CancellationToken cancellationToken) =>
            FailSettles-- > 0 ? throw new HttpRequestException("The service is unreachable.") : System.Threading.Tasks.Task.CompletedTask;

        public Task<IReadOnlyList<AgentInfo>> InventoryAsync(MachineInventory inventory, CancellationToken cancellationToken)
        {
            Inventories.Add(inventory);
            return System.Threading.Tasks.Task.FromResult<IReadOnlyList<AgentInfo>>([]);
        }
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
