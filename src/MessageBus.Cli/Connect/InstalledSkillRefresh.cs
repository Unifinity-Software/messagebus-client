using System.Text.Json;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Update;
using MessageBus.Contracts.Machines;

namespace MessageBus.Cli.Connect;

internal static class InstalledSkillRefresh
{
    internal const string ExportCommand = "__export-orchestrate-skill";

    public static void Export(TextWriter output) =>
        output.WriteLine(JsonSerializer.Serialize(new EmbeddedSkillSource().GetFiles()));

    // The update applier may be the old executable. Read the resources from the installed release.
    public static async Task FromReleaseAsync(CliHost host, string executable, TextWriter log)
    {
        var installations = FindInstalled(host).ToArray();
        if (installations.Length == 0) return;

        var result = await CommandRunner.RunAsync(executable, [ExportCommand], CancellationToken.None).ConfigureAwait(false);
        if (result is not { ExitCode: 0 })
        {
            log.WriteLine("Could not read the orchestrate skill from the installed mbus release.");
            return;
        }

        SkillFile[]? files;
        try { files = JsonSerializer.Deserialize<SkillFile[]>(result.Output); }
        catch (JsonException)
        {
            log.WriteLine("Could not read the orchestrate skill from the installed mbus release.");
            return;
        }
        if (files is { Length: > 0 }) Refresh(installations, files, log);
    }

    public static void FromRunningRelease(CliHost host, TextWriter log)
    {
        var installations = FindInstalled(host).ToArray();
        if (installations.Length != 0 && host.Skills.GetFiles() is { Count: > 0 } files)
            Refresh(installations, files, log);
    }

    private static IEnumerable<(AgentKind Agent, string Folder)> FindInstalled(CliHost host)
    {
        var locations = new AgentLocations(host);
        foreach (var agent in AgentConnector.Supported)
        {
            var folder = Path.Combine(AgentConnector.SkillsRoot(locations, agent), host.Skills.Name);
            // Older connect versions left no installation record. Look for both things connect wrote.
            var directory = new DirectoryInfo(folder);
            if (!File.Exists(Path.Combine(folder, "SKILL.md")) || !directory.Exists
                || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;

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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.WriteLine($"Could not refresh the orchestrate skill for {name}: {DotnetToolUpdater.Diagnostic(ex.Message)}");
            }
        }
    }
}
