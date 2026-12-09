using System.Text.Json;
using System.Text.Json.Serialization;
using MessageBus.Cli.Runner.Agents;

namespace MessageBus.Cli.Readiness;

/// <summary>
/// What the runner has stopped offering on this machine for a while, so <c>mbus doctor</c> can show it and
/// <c>mbus connect --rescan</c> can clear it: models an agent said it can't use, and agents that failed to start
/// again and again (<see cref="RunnerReadiness"/>). Holds model names, agent names, times and one-line reasons only.
/// The runner empties it when it starts.
/// </summary>
public sealed class AgentHealthStore(string directory, Action<string, string> write)
{
    private static readonly object Gate = new();
    private string FilePath => Path.Combine(directory, "agent-health.json");

    /// <summary>The saved marks; empty when there is no file, null when it couldn't be read (another account's folder, say).</summary>
    public AgentHealthMarks? Load()
    {
        lock (Gate)
        {
            try
            {
                // Read without File.Exists first: it says false for a file this account may not read, too.
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), AgentHealthJsonContext.Default.AgentHealthMarks) ?? new AgentHealthMarks();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new AgentHealthMarks(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }
    }

    /// <summary>Saves the marks; false when the write failed, which leaves them only in the runner's memory.</summary>
    public bool Save(AgentHealthMarks marks)
    {
        lock (Gate)
        {
            try
            {
                if (marks.Models.Count == 0 && marks.Agents.Count == 0)
                    File.Delete(FilePath);
                else
                    write(FilePath, JsonSerializer.Serialize(marks, AgentHealthJsonContext.Default.AgentHealthMarks));
                return true;
            }
            catch (DirectoryNotFoundException) when (marks.Models.Count == 0 && marks.Agents.Count == 0) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Forgets every mark (an explicit rescan, a runner start); false when the file couldn't be deleted.</summary>
    public bool Clear() => Save(new AgentHealthMarks());

    /// <summary>
    /// The settings folder of the Windows runner service (mbus runner install --service), which keeps its own marks; null
    /// when the service isn't installed here.
    /// </summary>
    internal static string? WindowsServiceSettings()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var paths = Runner.Service.WindowsServicePaths.ForMachine();
            return Runner.Service.WindowsServicePaths.Exists(paths.Root) ? paths.Settings : null;
        }
        catch (Exception ex) when (ex is CliException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>For <c>mbus doctor</c>: each mark still in force, its agent, whether it stops the agent, and the line to show.</summary>
    public IEnumerable<(string What, bool Blocks, string Detail)> Describe(DateTimeOffset now)
    {
        var marks = Load() ?? new AgentHealthMarks();
        foreach (var agent in marks.Agents.Where(a => a.Until > now))
        {
            yield return (Name(agent.Agent, agent.Account), true,
                $"the runner stopped offering it work: {agent.Reason} This clears in {Duration(agent.Until - now)}, or at once with mbus connect --rescan.");
        }
        foreach (var model in marks.Models.Where(m => m.Until > now))
        {
            yield return ($"{Name(model.Agent, model.Account)} models", false,
                $"the runner left out \"{model.Model}\" because the agent couldn't use it here. It comes back in {Duration(model.Until - now)}, or at once with mbus connect --rescan.");
        }
    }

    private static string Name(string agent, string? account) =>
        (AgentKinds.TryParse(agent, out var kind) ? AgentKinds.DisplayName(kind) : agent) + (account is null ? "" : $" ({account})");

    private static string Duration(TimeSpan span) => span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min" : $"{Math.Max(1, (int)Math.Ceiling(span.TotalMinutes))} min";
}

/// <summary>The marks <see cref="AgentHealthStore"/> keeps.</summary>
public sealed record AgentHealthMarks
{
    /// <summary>Models an agent said it can't use here, or kept failing to start with.</summary>
    public List<UnavailableModelMark> Models { get; init; } = [];

    /// <summary>Agents marked not ready after failing to start again and again.</summary>
    public List<FailingAgentMark> Agents { get; init; } = [];
}

/// <summary>A model an agent said isn't available (or kept failing to start with), left out of its reported models until <see cref="Until"/>.</summary>
public sealed record UnavailableModelMark
{
    /// <summary>The agent's name (<c>copilot</c>).</summary>
    public required string Agent { get; init; }

    /// <summary>The account (an id from mbus account add); null for the agent's own sign-in.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Account { get; init; }

    /// <summary>The model as the task named it.</summary>
    public required string Model { get; init; }

    /// <summary>When it is offered again.</summary>
    public DateTimeOffset Until { get; init; }
}

/// <summary>An agent marked not ready after failing to start again and again, until <see cref="Until"/>.</summary>
public sealed record FailingAgentMark
{
    /// <summary>The agent's name (<c>copilot</c>).</summary>
    public required string Agent { get; init; }

    /// <summary>The account (an id from mbus account add); null for the agent's own sign-in.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Account { get; init; }

    /// <summary>The reason sent to the service, with the fix.</summary>
    public required string Reason { get; init; }

    /// <summary>When it is offered work again.</summary>
    public DateTimeOffset Until { get; init; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AgentHealthMarks))]
internal partial class AgentHealthJsonContext : JsonSerializerContext;
