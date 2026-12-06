using System.Text.Json;
using MessageBus.Contracts.Messaging;

namespace MessageBus.Contracts.Mcp;

/// <summary>
/// Input of the local <c>add_artifact</c> tool (and of <c>settle</c>'s <c>artifact</c> argument): one job artifact to
/// check, scan and record. The local server turns it into a <see cref="CreateJobArtifactRequest"/>, uploading
/// <see cref="Files"/> first. Requires <see cref="WorkflowCapabilities.JobArtifacts"/>.
/// </summary>
public sealed record AddArtifactInput
{
    /// <summary>
    /// The job. Defaults to the step's job, else the task's project (a hands-on job), else the job this session last
    /// ensured. A workflow step can only write to its own job.
    /// </summary>
    public string? JobId { get; init; }

    /// <summary>One of <see cref="JobArtifactKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>A short title.</summary>
    public required string Title { get; init; }

    /// <summary>A plain-text summary.</summary>
    public string? Summary { get; init; }

    /// <summary>The kind's content (<see cref="ReviewData"/>, <see cref="DesignData"/>, …): a JSON object, or a string holding one.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>A design's or document's Markdown; fills <c>data.body</c> when the data has none.</summary>
    public string? Body { get; init; }

    /// <summary>Files to attach, as paths inside the working folder.</summary>
    public IReadOnlyList<string> Files { get; set; } = [];

    /// <summary>The artifact this one replaces, <c>art_…</c>.</summary>
    public string? Supersedes { get; init; }
}

/// <summary>Result of <c>add_artifact</c>.</summary>
public sealed record AddArtifactResult
{
    /// <summary>The new artifact's id, <c>art_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Its kind.</summary>
    public required string Kind { get; init; }

    /// <summary>Its title.</summary>
    public required string Title { get; init; }

    /// <summary>Its page on the dashboard.</summary>
    public string? Url { get; init; }

    /// <summary><see cref="ArtifactOrigins.Prose"/> when the runner built it from the reply's prose; absent otherwise.</summary>
    public string? Origin { get; init; }
}

/// <summary>Input of the local <c>list_artifacts</c> tool.</summary>
public sealed record ListArtifactsInput
{
    /// <summary>The job; defaults as for <see cref="AddArtifactInput.JobId"/>.</summary>
    public string? JobId { get; init; }

    /// <summary>Only artifacts from this step.</summary>
    public string? StepId { get; init; }

    /// <summary>Only this kind.</summary>
    public string? Kind { get; init; }

    /// <summary>Only this round.</summary>
    public int? Round { get; init; }
}

/// <summary>Input of the local <c>read_artifact</c> tool.</summary>
public sealed record ReadArtifactInput
{
    /// <summary>The job; defaults as for <see cref="AddArtifactInput.JobId"/>.</summary>
    public string? JobId { get; init; }

    /// <summary>The artifact, <c>art_…</c>.</summary>
    public required string Id { get; init; }
}

/// <summary>Input of the local <c>update_items</c> tool.</summary>
public sealed record UpdateItemsInput
{
    /// <summary>The job; defaults as for <see cref="AddArtifactInput.JobId"/>.</summary>
    public string? JobId { get; init; }

    /// <summary>The artifact whose items change, <c>art_…</c>.</summary>
    public required string ArtifactId { get; init; }

    /// <summary>The changes, one per item.</summary>
    public IReadOnlyList<ItemUpdate> Items { get; set; } = [];
}

/// <summary>Result of <c>update_items</c>.</summary>
public sealed record UpdateItemsResult
{
    /// <summary>The artifact.</summary>
    public required string ArtifactId { get; init; }

    /// <summary>Every item's status after the change, by item id.</summary>
    public IReadOnlyDictionary<string, ItemStatus> Items { get; set; } = new Dictionary<string, ItemStatus>();

    /// <summary>The status row's new version.</summary>
    public string? Etag { get; init; }

    /// <summary>Items left as they were because someone else changed them first; read the artifact again to see why.</summary>
    public IReadOnlyList<string> Skipped { get; set; } = [];

    /// <summary>Anything else the caller should know.</summary>
    public string? Notice { get; init; }
}

/// <summary>
/// Input of the local <c>reply</c> tool: the agent's turn in a workflow step's conversation. Requires
/// <see cref="WorkflowCapabilities.StepConversations"/>.
/// </summary>
public sealed record ReplyInput
{
    /// <summary>The text, at most <see cref="JobArtifactSchemas.MaxTurnBytes"/> UTF-8 bytes.</summary>
    public required string Text { get; init; }

    /// <summary>Artifacts the turn refers to, <c>art_…</c>.</summary>
    public IReadOnlyList<string> ArtifactRefs { get; set; } = [];
}
