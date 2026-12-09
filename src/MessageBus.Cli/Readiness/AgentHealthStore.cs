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

    /// <summary>The saved marks; empty when there is no file, null when it couldn't be read.</summary>
    public AgentHealthMarks? Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return new AgentHealthMarks();
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), AgentHealthJsonContext.Default.AgentHealthMarks) ?? new AgentHealthMarks();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
        }
    }

    /// <summary>Saves the marks; a write that fails leaves them only in the runner's memory.</summary>
    public void Save(AgentHealthMarks marks)
    {
        lock (Gate)
        {
            try
            {
                if (marks.Models.Count == 0 && marks.Agents.Count == 0)
                    File.Delete(FilePath);
                else
                    write(FilePath, JsonSerializer.Serialize(marks, AgentHealthJsonContext.Default.AgentHealthMarks));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Forgets every mark (an explicit rescan, a runner start).</summary>
    public void Clear() => Save(new AgentHealthMarks());

    /// <summary>For <c>mbus doctor</c>: each mark still in force, its agent, whether it stops the agent, and the line to show.</summary>
    public IEnumerable<(string What, bool Blocks, string Detail)> Describe(DateTimeOffset now)
    {
        var marks = Load() ?? new AgentHealthMarks();
        foreach (var agent in marks.Agents.Where(a => a.Until > now))
        {
            yield return (Name(agent.Agent), true,
                $"the runner stopped offering it work: {agent.Reason} This clears in {Duration(agent.Until - now)}, or at once with mbus connect --rescan.");
        }
        foreach (var model in marks.Models.Where(m => m.Until > now))
        {
            yield return ($"{Name(model.Agent)} models", false,
                $"the runner left out \"{model.Model}\" because the agent said it isn't available here. It comes back in {Duration(model.Until - now)}, or at once with mbus connect --rescan.");
        }
    }

    private static string Name(string agent) => AgentKinds.TryParse(agent, out var kind) ? AgentKinds.DisplayName(kind) : agent;

    private static string Duration(TimeSpan span) => span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min" : $"{Math.Max(1, (int)Math.Ceiling(span.TotalMinutes))} min";
}

/// <summary>The marks <see cref="AgentHealthStore"/> keeps.</summary>
public sealed record AgentHealthMarks
{
    /// <summary>Models an agent said it can't use here.</summary>
    public List<UnavailableModelMark> Models { get; init; } = [];

    /// <summary>Agents marked not ready after failing to start again and again.</summary>
    public List<FailingAgentMark> Agents { get; init; } = [];
}

/// <summary>A model an agent said isn't available, left out of its reported models until <see cref="Until"/>.</summary>
public sealed record UnavailableModelMark
{
    /// <summary>The agent's name (<c>copilot</c>).</summary>
    public required string Agent { get; init; }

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

    /// <summary>The reason sent to the service, with the fix.</summary>
    public required string Reason { get; init; }

    /// <summary>When it is offered work again.</summary>
    public DateTimeOffset Until { get; init; }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AgentHealthMarks))]
internal partial class AgentHealthJsonContext : JsonSerializerContext;
