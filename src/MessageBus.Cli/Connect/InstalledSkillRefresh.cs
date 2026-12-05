using System.Text.Json;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Update;
using MessageBus.Contracts.Machines;

namespace MessageBus.Cli.Connect;

internal static class InstalledSkillRefresh
{
    internal const string ExportCommand = "__export-orchestrate-skill";

    // Older update appliers read this JSON array. Preserve PascalCase RelativePath and base64 Content.
    public static void Export(TextWriter output) =>
        output.WriteLine(JsonSerializer.Serialize(new EmbeddedSkillSource().GetFiles()));

    // The update applier may be the old executable. Read the resources from the installed release.
    public static async Task FromReleaseAsync(CliHost host, string executable, TextWriter log)
    {
        try
        {
            var installations = FindInstalled(host).ToArray();
            if (installations.Length == 0) return;

            var result = await CommandRunner.RunAsync(executable, [ExportCommand], CancellationToken.None).ConfigureAwait(false);
            if (result is not { ExitCode: 0 })
                throw new InvalidDataException("The installed mbus release failed to export the skill.");

            var files = JsonSerializer.Deserialize<SkillFile[]>(result.Output);
            if (files is not { Length: > 0 } ||
                files.Any(file => file is null || string.IsNullOrEmpty(file.RelativePath) || file.Content is null))
                throw new InvalidDataException("The installed mbus release returned an invalid skill export.");

            Refresh(installations, files, log);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailure(log, "the installed mbus release", ex);
        }
    }

    public static void FromRunningRelease(CliHost host, TextWriter log)
    {
        try
        {
            var installations = FindInstalled(host).ToArray();
            if (installations.Length != 0 && host.Skills.GetFiles() is { Count: > 0 } files)
                Refresh(installations, files, log);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailure(log, "the running mbus release", ex);
        }
    }

    private static IEnumerable<(AgentKind Agent, string Folder)> FindInstalled(CliHost host)
    {
        var locations = new AgentLocations(host);
        foreach (var agent in AgentConnector.Supported)
        {
            var folder = Path.Combine(AgentConnector.SkillsRoot(locations, agent), host.Skills.Name);
            // Older connect versions left no installation record. Look for both things connect wrote.
            if (!AgentConnector.HasInstalledSkill(folder)) continue;

            var connected = agent switch
            {
                AgentKind.ClaudeCode => JsonConfigFile.HasEntry(locations.ClaudeUserConfig, "mcpServers"),
                AgentKind.Codex => CodexTomlConfig.HasMbus(locations.CodexConfig),
                AgentKind.Copilot => JsonConfigFile.HasEntry(locations.CopilotMcpConfig, "mcpServers"),
                AgentKind.OpenCode => OpenCodeConfig.HasMbus(locations.OpenCodeConfig),
                AgentKind.Antigravity => JsonConfigFile.HasEntry(locations.AntigravityMcpConfig, "mcpServers"),
                _ => false,
            };
            if (connected) yield return (agent, folder);
        }
    }

    private static void Refresh(IEnumerable<(AgentKind Agent, string Folder)> installations,
        IReadOnlyList<SkillFile> files, TextWriter log)
    {
        foreach (var (agent, folder) in installations)
        {
            var name = AgentScanner.DisplayName(agent);
            try
            {
                AgentConnector.WriteSkill(folder, files);
                log.WriteLine($"Refreshed the orchestrate skill for {name}.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailure(log, name, ex);
            }
        }
    }

    private static void LogFailure(TextWriter log, string source, Exception ex) =>
        log.WriteLine($"Could not refresh the orchestrate skill for {source}: {DotnetToolUpdater.Diagnostic(ex.Message.ReplaceLineEndings(" "))}");
}
