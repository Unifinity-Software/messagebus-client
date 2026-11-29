using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Mcp;
using MessageBus.Cli.Update;

namespace MessageBus.Cli.Connect;

/// <summary>Moves existing user-scope Claude Code and Codex launches off the tool store.</summary>
internal static class LegacyMcpLaunch
{
    public static void Migrate(CliHost host, DotnetToolInstall tool, TextWriter log, string? entry = null, string? dotnet = null)
    {
        if (host.ImageManaged || tool is not { ToolsPath: not null, Package: not null }) return;
        var locations = new AgentLocations(host);
        bool IsDirect(string command, IReadOnlyList<string> args)
        {
            bool IsShim(string path) => Path.IsPathFullyQualified(path)
                && (DotnetToolInstall.SamePath(path, Path.Combine(tool.ToolsPath, OperatingSystem.IsWindows() ? "mbus.exe" : "mbus"))
                    || OperatingSystem.IsWindows() && DotnetToolInstall.SamePath(path, Path.Combine(tool.ToolsPath, "mbus.cmd")));
            if (args is ["mcp"])
            {
                if (command.Equals("mbus", StringComparison.Ordinal) && ExecutableLocator.Find(host, command) is { OnPath: true } found)
                    command = found.Path;
                return IsShim(command);
            }
            if (args is ["/d", "/c", var shim, "mcp"] && OperatingSystem.IsWindows()
                && Path.IsPathFullyQualified(command) && DotnetToolInstall.SamePath(command, Path.Combine(Environment.SystemDirectory, "cmd.exe")))
                return IsShim(shim);
            return args is [var assembly, "mcp"]
                && string.Equals(Path.GetFileNameWithoutExtension(command), "dotnet", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(assembly) == "mbus.dll" && DotnetToolUpdateCommand.UsesInstall(tool, assembly);
        }

        McpLaunchCommand Install()
        {
            dotnet ??= ExecutableLocator.Find(host, "dotnet")?.Path
                ?? throw new CliException("The dotnet host could not be found for the mbus MCP launcher.");
            var connection = DotnetMcpLauncher.ForConnection(tool, entry ?? Assembly.GetEntryAssembly()!.Location, dotnet);
            connection.Install();
            return connection.Launch;
        }

        void TryMigrate(string agent, Func<bool> migrate)
        {
            try
            {
                if (migrate()) log.WriteLine($"Updated the mbus launch in {agent}. New sessions can stay open during mbus updates.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or CliException)
            {
                log.WriteLine($"Could not move the mbus launch in {agent}: {DotnetToolUpdater.Diagnostic(ex.Message)}");
            }
        }

        TryMigrate("Claude Code", () => JsonConfigFile.MigrateMbusLaunch(locations.ClaudeUserConfig, IsDirect, Install));
        TryMigrate("Codex", () => CodexTomlConfig.MigrateMbusLaunch(locations.CodexConfig, IsDirect, Install));
    }
}
