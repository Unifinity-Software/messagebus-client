using MessageBus.Cli.Runner;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Roles;
using MessageBus.Contracts.Runner;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class RunnerActionTests
{
    [Fact]
    public async Task An_action_the_runner_has_no_handler_for_is_accepted_and_settled_without_starting_an_agent()
    {
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(sandbox: _ => sandbox);
        runner.Service.OnRunApproval = _ => new RunApprovalState { ApprovalId = "apr_test", Status = RunApprovalStatus.Declined };
        var delivery = runner.Task("dlv_unknown_action") with
        {
            // No runner handles roll-back yet, so it stands for any action this runner does not know.
            RunnerAction = new RunnerAction { Kind = RunnerActionKinds.RollBack },
            RequireRunApproval = true,
        };

        var decision = await runner.DeliverAsync(delivery);

        Assert.True(decision.Accepted);
        Assert.Null(decision.Reason);
        var settle = await runner.Service.SettledAsync(delivery.DeliveryId);
        Assert.Null(settle.Declined);
        Assert.Equal(SettleStatus.Failed, settle.Result.Status);
        Assert.Equal("refused", settle.Result.FailureCategory);
        Assert.Contains(RunnerActionKinds.RollBack, settle.Result.Error);
        Assert.False(sandbox.ProcessStarted);
        Assert.False(Directory.Exists(runner.WorkTreeOf(delivery.DeliveryId)));
    }

    [Theory]
    [InlineData(0, "passed")]
    [InlineData(7, "failed")]
    public async Task A_published_command_runs_in_the_checkout_and_settles_with_its_exit_code_and_output(int exit, string outcome)
    {
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(sandbox: _ => sandbox);
        var command = OperatingSystem.IsWindows()
            ? $"type marker.txt & exit /b {exit}"
            : $"cat marker.txt; exit {exit}";
        var delivery = CommandTask(runner, command, folder: "check");

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var settle = await runner.Service.SettledAsync(delivery.DeliveryId);
        Assert.Equal(SettleStatus.Succeeded, settle.Result.Status);
        Assert.Equal(outcome, settle.Result.Outcome);
        Assert.Equal(exit, settle.Result.ExitCode);
        Assert.Equal("from the checkout", settle.Result.Summary);
        Assert.True(sandbox.ProcessStarted);
    }

    [Fact]
    public async Task Command_variables_reach_the_command_process()
    {
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(sandbox: _ => sandbox);
        var command = OperatingSystem.IsWindows() ? "echo %APP_TEST_MODE%" : "printf '%s\\n' \"$APP_TEST_MODE\"";
        var previous = Environment.GetEnvironmentVariable("APP_TEST_MODE");
        var delivery = CommandTask(runner, command, variables: new Dictionary<string, string> { ["APP_TEST_MODE"] = "integration" });

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var result = (await runner.Service.SettledAsync(delivery.DeliveryId)).Result;
        Assert.Equal("passed", result.Outcome);
        Assert.Equal("integration", result.Summary);
        Assert.Equal(previous, Environment.GetEnvironmentVariable("APP_TEST_MODE"));
        if (!OperatingSystem.IsWindows())
            Assert.False(sandbox.LastLaunch!.Environment.ContainsKey("APP_TEST_MODE"));
    }

    [Theory]
    [InlineData("path")]
    [InlineData("MBUS_HOME")]
    [InlineData("LD_PRELOAD")]
    [InlineData("BASH_ENV")]
    [InlineData("HAS=EQUALS")]
    public async Task A_reserved_or_invalid_variable_is_refused_before_launch(string name)
    {
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(sandbox: _ => sandbox);
        var delivery = CommandTask(runner, "echo unexpected", variables: new Dictionary<string, string> { [name] = "fake-value" });

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var result = (await runner.Service.SettledAsync(delivery.DeliveryId)).Result;
        Assert.Equal("failed", result.Outcome);
        Assert.Contains("command variable", result.Summary);
        Assert.False(sandbox.ProcessStarted);
    }

    [Fact]
    public async Task A_bound_secret_reaches_only_the_command_and_is_redacted_in_the_result()
    {
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(sandbox: _ => sandbox, agentsInstalled: true,
            runnerSecrets: () => new Dictionary<string, string> { ["APP_TEST_PASSWORD"] = "fake-command-secret" });
        var command = OperatingSystem.IsWindows()
            ? "echo got-%ACTION_PASSWORD%"
            : "printf 'got-%s\\n' \"$ACTION_PASSWORD\"";
        var delivery = CommandTask(runner, command, secrets: [new() { Name = "APP_TEST_PASSWORD", As = "ACTION_PASSWORD" }]);

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var result = (await runner.Service.SettledAsync(delivery.DeliveryId)).Result;
        Assert.Equal("passed", result.Outcome);
        Assert.Equal("got-***", result.Summary);

        var agent = runner.Task("dlv_without_secret");
        Assert.True((await runner.DeliverAsync(agent)).Accepted);
        await runner.Service.SettledAsync(agent.DeliveryId);
        Assert.NotNull(sandbox.LastLaunch);
        Assert.False(sandbox.LastLaunch.Environment.ContainsKey("ACTION_PASSWORD"));
        Assert.False(sandbox.LastLaunch.Environment.ContainsKey("APP_TEST_PASSWORD"));
    }

    [Fact]
    public async Task A_missing_secret_refuses_the_command_before_launch()
    {
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(sandbox: _ => sandbox);
        var delivery = CommandTask(runner, "echo unexpected", secrets: [new() { Name = "APP_TEST_PASSWORD" }]);

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var result = (await runner.Service.SettledAsync(delivery.DeliveryId)).Result;
        Assert.Equal("failed", result.Outcome);
        Assert.Equal("This runner has no secret APP_TEST_PASSWORD. Add it with mbus runner secret set APP_TEST_PASSWORD.", result.Summary);
        Assert.False(sandbox.ProcessStarted);
    }

    [Fact]
    public async Task The_time_limit_stops_the_running_command()
    {
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(sandbox: _ => sandbox);
        var command = OperatingSystem.IsWindows()
            ? "ping -t 127.0.0.1"
            : "sleep 600 & wait";
        var delivery = CommandTask(runner, command, timeLimitMinutes: 1);

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        await sandbox.StartedSignal.Task.WaitAsync(TestContext.Current.CancellationToken);
        runner.Time.Advance(TimeSpan.FromMinutes(1));
        var result = (await runner.Service.SettledAsync(delivery.DeliveryId)).Result;

        Assert.Equal(SettleStatus.Succeeded, result.Status);
        Assert.Equal("failed", result.Outcome);
        Assert.Contains("time limit", result.Summary);
    }

    [Fact]
    public async Task An_action_cannot_use_a_folder_outside_the_checkout()
    {
        var sandbox = new RecordingSandbox();
        await using var runner = new RunnerHarness(sandbox: _ => sandbox);
        var delivery = CommandTask(runner, "echo unexpected", folder: "check/../..");

        Assert.True((await runner.DeliverAsync(delivery)).Accepted);
        var result = (await runner.Service.SettledAsync(delivery.DeliveryId)).Result;

        Assert.Equal("failed", result.Outcome);
        Assert.Contains("inside the checkout", result.Summary);
        Assert.False(sandbox.ProcessStarted);
    }

    private static TaskDelivery CommandTask(RunnerHarness runner, string command, string? folder = null, int? timeLimitMinutes = null,
        IReadOnlyDictionary<string, string>? variables = null, IReadOnlyList<RunnerSecretBinding>? secrets = null) =>
        runner.Task("dlv_command", agent: "missing-agent", environment: new RunEnvironment
        {
            Checkout = CheckoutMode.Empty,
            SetupCommand = "exit 1",
        }) with
        {
            RunnerAction = new RunnerAction
            {
                Kind = RunnerActionKinds.RunCommand,
                RunCommand = new RunCommandParameters
                {
                    Command = command, Folder = folder, TimeLimitMinutes = timeLimitMinutes, Variables = variables, Secrets = secrets,
                },
            },
        };

    private sealed class RecordingSandbox : IRunSandbox
    {
        public TaskCompletionSource StartedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ProcessStarted => StartedSignal.Task.IsCompleted;
        public ProcessLaunch? LastLaunch { get; private set; }

        public async Task PrepareAsync(RunWorkspace workspace, TaskDelivery delivery, PermissionProfile profile, CancellationToken cancellationToken)
        {
            var check = Directory.CreateDirectory(Path.Combine(workspace.WorkTree, "check")).FullName;
            await File.WriteAllTextAsync(Path.Combine(check, "marker.txt"), "from the checkout", cancellationToken);
        }

        public ProcessLaunch Wrap(ProcessLaunch launch, RunWorkspace workspace, PermissionProfile profile) => LastLaunch = launch;

        public void Started(RunWorkspace workspace, int processId) => StartedSignal.TrySetResult();
    }
}
