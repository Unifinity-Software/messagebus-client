using System.Diagnostics;
using System.Globalization;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Runner.Sandbox;
using MessageBus.Contracts.Roles;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

public sealed class WindowsTaskProcessTests
{
    internal static string FixturePath => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "process-fixture.exe" : "process-fixture");

    [Fact]
    public async Task Task_does_not_inherit_an_inheritable_runner_log_handle()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows handle inheritance.");
        using var folder = new Infrastructure.TestMachine();
        var log = Path.Combine(folder.Home, "runner-errors.log");
        // The helper owns the inheritable handle in a separate process, so unrelated parallel
        // tests that use Process.Start cannot accidentally inherit our deliberately exposed handle.
        using var agent = AgentProcess.Start(new ProcessLaunch
        {
            FileName = FixturePath, Arguments = ["--probe-log-inheritance", log],
            WorkingDirectory = folder.Home,
        });
        var code = await agent.WaitForExitAsync().WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(code == 0, string.Join("\n", agent.Tail()));
    }

    [Theory]
    [InlineData(IsolationLevel.Basic)]
    [InlineData(IsolationLevel.Off)]
    public async Task A_child_started_immediately_belongs_to_the_run_even_without_Started_notification(IsolationLevel level)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows job ownership.");
        using var folder = new Infrastructure.TestMachine();
        using var workspace = RunWorkspace.Create(folder.Home, "dlv_job", 1);
        Directory.CreateDirectory(workspace.WorkTree);
        var log = new StringWriter();
        var sandbox = RunIsolation.Create(new RunIsolationOptions
        {
            WorkRoot = folder.Home, HomeDirectory = folder.Home, Requested = level,
        }, log);
        Process? child = null;
        try
        {
            using (var agent = AgentProcess.Start(sandbox.Wrap(new ProcessLaunch
            {
                FileName = FixturePath,
                Arguments = ["--spawn-orphan"],
                WorkingDirectory = workspace.WorkTree,
            }, workspace, new PermissionProfile { Name = "worker" }),
                line => child = Process.GetProcessById(int.Parse(line, CultureInfo.InvariantCulture))))
            {
                Assert.Equal(0, await agent.WaitForExitAsync().WaitAsync(TestContext.Current.CancellationToken));
            }
            Assert.NotNull(child);
            // A setup command may leave a server for the agent; disposing that command must not stop it.
            Assert.False(child.HasExited);
            sandbox.Ended(workspace);
            Assert.True(child.HasExited);
            Assert.Contains("leftover processes from the task:", log.ToString());
            Assert.Contains("process-fixture", log.ToString());
        }
        finally
        {
            sandbox.Ended(workspace);
            if (child is not null)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(TestContext.Current.CancellationToken);
                child.Dispose();
            }
        }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Closing_the_job_ends_a_live_task_even_if_the_runner_did_not_clean_up()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows kill on job close.");
        using var job = WindowsJob.Create();
        using var agent = AgentProcess.Start(new ProcessLaunch
        {
            FileName = FixturePath, Arguments = ["--child"],
            WorkingDirectory = AppContext.BaseDirectory, WindowsJob = job,
        });
        using var child = Process.GetProcessById(agent.Id);
        job.Dispose();
        await agent.WaitForExitAsync().WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(child.HasExited);
    }
}
