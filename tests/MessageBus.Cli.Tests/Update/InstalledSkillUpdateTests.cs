using System.Text;
using System.Text.Json;
using MessageBus.Cli.Connect;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Runner.Service;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Cli.Update;
using MessageBus.Contracts.Releases;
using Xunit;

namespace MessageBus.Cli.Tests.Update;

public sealed class InstalledSkillUpdateTests
{
    private const string Skill = "skills/mbus-orchestrate/SKILL.md";

    [Theory]
    [InlineData(null)]
    [InlineData("[{}]")]
    [InlineData("[null]")]
    [InlineData("[{\"RelativePath\":\"SKILL.md\"}]")]
    public async Task Standalone_update_succeeds_and_only_replaces_the_skill_with_a_valid_export(string? invalidExport)
    {
        using var machine = new TestMachine();
        using var feed = new TestReleaseFeed();
        machine.Env["CODEX_HOME"] = Path.Combine(machine.Home, "custom-codex");
        machine.InstallAgent("codex", "codex-cli 0.50.0");
        machine.SkillFiles["SKILL.md"] = "old skill";
        machine.SkillFiles["obsolete.md"] = "removed in the next release";
        Assert.Equal(0, (await machine.RunAsync("connect", "--yes")).ExitCode);
        var config = Path.Combine(machine.Env["CODEX_HOME"], "config.toml");
        var before = File.ReadAllBytes(config);
        var untouched = machine.WriteHomeFile($".claude/{Skill}", "user-owned skill without an mbus MCP entry");
        var uninstalled = machine.WriteHomeFile(".copilot/mcp-config.json", """{"mcpServers":{"mbus":{"command":"mbus"}}}""");

        machine.Env[UpdateEnvVars.Feed] = feed.FeedFolder;
        machine.Env[UpdateEnvVars.Target] = feed.InstallCurrent();
        machine.Env[ReleaseKey.EnvVar] = feed.PublicKey;
        var current = Version.Parse(CliHost.Version.Split('+', '-')[0]);
        var version = $"{current.Major}.{current.Minor}.{current.Build + 1}";
        SkillFile[] files = [new("SKILL.md", Encoding.UTF8.GetBytes("new release skill"))];
        var payload = invalidExport ?? JsonSerializer.Serialize(files);
        var script = OperatingSystem.IsWindows()
            ? $"@echo off\r\nif \"%~1\"==\"{InstalledSkillRefresh.ExportCommand}\" (echo {payload}) else (echo {version})\r\n"
            : $"#!/bin/sh\nif [ \"$1\" = '{InstalledSkillRefresh.ExportCommand}' ]; then\n  printf '%s\\n' '{payload}'\nelse\n  printf '%s\\n' '{version}'\nfi\n";
        feed.Publish(version, script: script);

        var check = await machine.RunAsync("update", "--check");
        Assert.Equal(0, check.ExitCode);
        Assert.Equal("old skill", File.ReadAllText(Path.Combine(machine.Env["CODEX_HOME"], Skill)));
        var update = await machine.RunAsync("update");
        Assert.Equal(0, update.ExitCode);
        var refreshed = invalidExport is null;
        Assert.Contains(refreshed ? "Refreshed the orchestrate skill for Codex" : "Could not refresh the orchestrate skill", update.Error);
        Assert.Equal(refreshed ? "new release skill" : "old skill", File.ReadAllText(Path.Combine(machine.Env["CODEX_HOME"], Skill)));
        Assert.Equal(!refreshed, File.Exists(Path.Combine(machine.Env["CODEX_HOME"], "skills", "mbus-orchestrate", "obsolete.md")));
        Assert.Equal(before, File.ReadAllBytes(config));
        Assert.Equal("user-owned skill without an mbus MCP entry", File.ReadAllText(untouched));
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(uninstalled)!, "skills")));
    }

    [Theory]
    [InlineData(RunnerUpdateOutcome.Updated, "2.0.0", true, false)]
    [InlineData(RunnerUpdateOutcome.Updated, "2.0.0", true, true)]
    [InlineData(RunnerUpdateOutcome.Updated, "1.0.0", false, false)]
    [InlineData(RunnerUpdateOutcome.RolledBack, "1.0.0", false, false)]
    public async Task Runner_refreshes_only_after_a_matching_successful_update(RunnerUpdateOutcome outcome, string running, bool refresh, bool interruptedSwap)
    {
        using var machine = new TestMachine();
        machine.InstallAgent("claude", "2.1.3 (Claude Code)");
        machine.SkillFiles["SKILL.md"] = "old skill";
        Assert.Equal(0, (await machine.RunAsync("connect", "--yes")).ExitCode);
        var path = Path.Combine(machine.Home, ".claude", Skill);
        var backup = Path.Combine(machine.Home, ".claude", ".mbus-orchestrate.previous");
        if (interruptedSwap) Directory.Move(Path.GetDirectoryName(path)!, backup);
        machine.SkillFiles["SKILL.md"] = "updated runner skill";

        var host = machine.CreateHost();
        using var log = new StringWriter();
        var install = DotnetToolInstallTests.Install(Path.Combine(machine.Home, "tools"), running);
        var dotnet = Path.Combine(machine.Bin, "dotnet");
        var record = RunnerUpdateRecord.In(machine.MbusFolder);
        var updater = new DotnetToolUpdater(install, machine.MbusFolder, dotnet, log, record, running, machine.Time, () => ProcessTable.Empty)
        {
            RefreshSkills = () => InstalledSkillRefresh.FromRunningRelease(host, log),
        };
        var root = Path.Combine(machine.MbusFolder, "update");
        DotnetToolUpdater.Write(Path.Combine(root, "attempt.json"),
            new ToolUpdateAttempt("attempt", "1.0.0", "2.0.0", false, install.ToolsPath!, Path.Combine(install.ToolsPath!, "mbus"), dotnet, 1, false, 0));
        DotnetToolUpdater.Write(Path.Combine(root, "result.json"), new ToolUpdateResult("attempt", outcome, null, false));

        updater.Startup();

        Assert.False(Directory.Exists(backup));
        Assert.Equal(refresh ? "updated runner skill" : "old skill", File.ReadAllText(path));
        Assert.Equal(refresh, log.ToString().Contains("Refreshed the orchestrate skill for Claude Code", StringComparison.Ordinal));
    }
}
