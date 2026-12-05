using System.Text.Json.Nodes;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Mcp;
using MessageBus.Contracts.Machines;

namespace MessageBus.Cli.Connect;

/// <summary>One file <c>mbus connect</c> will write, shown before anything is written.</summary>
/// <param name="Agent">The agent it is for.</param>
/// <param name="Path">The file or folder.</param>
/// <param name="What">What changes, in a few words.</param>
/// <param name="Apply">Writes it.</param>
internal sealed record PlannedChange(AgentKind Agent, string Path, string What, Action Apply);

/// <summary>
/// What <c>mbus connect</c> writes for each agent it can set up: the MCP server entry that starts
/// <c>mbus mcp</c>, and the orchestrate skill. Agents mbus can't set up yet are left alone.
/// </summary>
internal static class AgentConnector
{
    /// <summary>Agents <c>mbus connect</c> can set up.</summary>
    public static readonly AgentKind[] Supported = [AgentKind.ClaudeCode, AgentKind.Codex, AgentKind.Copilot, AgentKind.OpenCode, AgentKind.Antigravity];

    public static IReadOnlyList<PlannedChange> Plan(CliHost host, AgentKind agent)
    {
        var locations = new AgentLocations(host);
        var launcher = Update.DotnetMcpLauncher.ForConnection(host);
        var command = launcher?.Launch ?? host.MbusCommand;
        var skill = host.Skills.GetFiles();
        var changes = new List<PlannedChange>();
        if (launcher is not null)
            changes.Add(new(agent, launcher.Directory, "install the mbus MCP launcher so updates can run during a session", launcher.Install));
        switch (agent)
        {
            case AgentKind.ClaudeCode:
                var claudeConfig = locations.ClaudeUserConfig;
                changes.Add(new PlannedChange(agent, claudeConfig,
                    JsonConfigFile.HasEntry(claudeConfig, "mcpServers") ? "update the mbus MCP server" : "add the mbus MCP server",
                    () => JsonConfigFile.SetEntry(claudeConfig, "mcpServers", ClaudeEntry(command))));
                break;
            case AgentKind.Codex:
                var codexConfig = locations.CodexConfig;
                changes.Add(new PlannedChange(agent, codexConfig,
                    CodexTomlConfig.HasMbus(codexConfig) ? "update [mcp_servers.mbus]" : "add [mcp_servers.mbus]",
                    () => CodexTomlConfig.SetMbus(codexConfig, command)));
                break;
            case AgentKind.Copilot:
                // the original issue: ~/.copilot/mcp-config.json, the file `copilot mcp add` writes.
                var copilotConfig = locations.CopilotMcpConfig;
                changes.Add(new PlannedChange(agent, copilotConfig,
                    JsonConfigFile.HasEntry(copilotConfig, "mcpServers") ? "update the mbus MCP server" : "add the mbus MCP server",
                    () => JsonConfigFile.SetEntry(copilotConfig, "mcpServers", CopilotEntry(command))));
                break;
            case AgentKind.OpenCode:
                var openCodeConfig = locations.OpenCodeConfig;
                var what = OpenCodeConfig.HasMbus(openCodeConfig) ? "update the mbus MCP server" : "add the mbus MCP server";
                changes.Add(new PlannedChange(agent, openCodeConfig,
                    OpenCodeConfig.HasComments(openCodeConfig) ? what + " (the comments in this file are removed)" : what,
                    () => OpenCodeConfig.SetMbus(openCodeConfig, command)));
                break;
            case AgentKind.Antigravity:
                var antigravityConfig = locations.AntigravityMcpConfig;
                changes.Add(new PlannedChange(agent, antigravityConfig,
                    JsonConfigFile.HasEntry(antigravityConfig, "mcpServers") ? "update the mbus MCP server" : "add the mbus MCP server",
                    () => JsonConfigFile.SetEntry(antigravityConfig, "mcpServers", AntigravityEntry(command))));
                break;
            default:
                throw new CliException($"mbus connect can't set up {AgentScanner.DisplayName(agent)} yet. Add the MCP server '{string.Join(' ', [command.Command, .. command.Args])}' to it by hand.");
        }
        AddSkill(changes, agent, SkillsRoot(locations, agent), host.Skills.Name, skill);
        return changes;
    }

    private static JsonObject AntigravityEntry(McpLaunchCommand command) => new()
    {
        ["command"] = command.Command,
        ["args"] = new JsonArray([.. command.Args.Select(a => (JsonNode?)JsonValue.Create(a))]),
        ["disabled"] = false,
    };

    private static JsonObject ClaudeEntry(McpLaunchCommand command) => new()
    {
        ["type"] = "stdio",
        ["command"] = command.Command,
        ["args"] = new JsonArray([.. command.Args.Select(a => (JsonNode?)JsonValue.Create(a))]),
        ["env"] = new JsonObject(),
    };

    /// <summary>Copilot CLI's entry: every tool, and two minutes per call (its 30 s default would cut a long mbus wait short).</summary>
    private static JsonObject CopilotEntry(McpLaunchCommand command) => new()
    {
        ["type"] = "local",
        ["command"] = command.Command,
        ["args"] = new JsonArray([.. command.Args.Select(a => (JsonNode?)JsonValue.Create(a))]),
        ["tools"] = new JsonArray("*"),
        ["timeout"] = Runner.Agents.CopilotAdapter.ToolTimeoutMilliseconds,
    };

    private static void AddSkill(List<PlannedChange> changes, AgentKind agent, string skillsRoot, string name, IReadOnlyList<SkillFile> files)
    {
        if (files.Count == 0)
        {
            return;
        }
        var folder = Path.Combine(skillsRoot, name);
        changes.Add(new PlannedChange(agent, folder, $"install the {name} skill ({files.Count} file{(files.Count == 1 ? "" : "s")})", () => WriteSkill(folder, files)));
    }

    internal static string SkillsRoot(AgentLocations locations, AgentKind agent) => agent switch
    {
        AgentKind.ClaudeCode => locations.ClaudeSkills,
        AgentKind.Codex => locations.CodexSkills,
        AgentKind.Copilot => locations.CopilotSkills,
        AgentKind.OpenCode => locations.OpenCodeSkills,
        AgentKind.Antigravity => locations.AntigravitySkills,
        _ => throw new ArgumentOutOfRangeException(nameof(agent)),
    };

    internal static bool HasInstalledSkill(string folder) =>
        HasSkillFile(folder) || (!Directory.Exists(folder) && HasSkillFile(SwapPath(folder) + ".previous"));

    private static bool HasSkillFile(string folder) =>
        File.Exists(Path.Combine(folder, "SKILL.md")) &&
        (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0;

    // Keep the staging and backup folders outside the skills root, on the same filesystem.
    private static string SwapPath(string folder) =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(folder))!, "." + Path.GetFileName(folder));

    internal static void WriteSkill(string folder, IReadOnlyList<SkillFile> files)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        var swap = SwapPath(folder);
        using var held = new FileStream(swap + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var pending = swap + ".tmp";
        var previous = swap + ".previous";

        // Recover a swap interrupted between moving the old skill away and publishing the new one.
        if (Directory.Exists(previous))
        {
            if (Directory.Exists(folder)) Directory.Delete(previous, recursive: true);
            else Directory.Move(previous, folder);
        }
        if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true);

        try
        {
            var root = Path.GetFullPath(pending) + Path.DirectorySeparatorChar;
            foreach (var file in files)
            {
                var target = Path.GetFullPath(Path.Combine(pending, file.RelativePath));
                if (!target.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, file.Content);
            }
            if (!Directory.Exists(pending)) return;
            if (Directory.Exists(folder)) Directory.Move(folder, previous);
            try
            {
                Directory.Move(pending, folder);
            }
            catch
            {
                if (Directory.Exists(previous) && !Directory.Exists(folder)) Directory.Move(previous, folder);
                throw;
            }
            if (Directory.Exists(previous)) Directory.Delete(previous, recursive: true);
        }
        finally
        {
            if (Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
        }
    }
}
