namespace MessageBus.Contracts.Messaging;

/// <summary>
/// One message in the conversation a person and an agent have at a workflow step. A conversation is job data, readable
/// by the service like the artifacts it shapes, not an end-to-end encrypted message.
/// </summary>
public sealed record ConversationTurn
{
    /// <summary>The turn id, <c>turn_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The step the conversation is at.</summary>
    public required string StepId { get; init; }

    /// <summary>
    /// Who wrote it: <see cref="ArtifactAuthorKinds.Person"/> (on the dashboard) or <see cref="ArtifactAuthorKinds.Agent"/>
    /// (through the step's run tools).
    /// </summary>
    public required ArtifactAuthor Author { get; init; }

    /// <summary>The text, at most <see cref="JobArtifactSchemas.MaxTurnBytes"/> UTF-8 bytes.</summary>
    public required string Text { get; init; }

    /// <summary>When it was stored.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The step's round.</summary>
    public int? Round { get; init; }

    /// <summary>For an agent's turn, the step attempt that wrote it.</summary>
    public int? Attempt { get; init; }

    /// <summary>Artifacts the turn refers to, <c>art_…</c>.</summary>
    public IReadOnlyList<string> ArtifactRefs { get; set; } = [];
}

/// <summary>Body of <c>POST /api/w/{workspaceId}/jobs/{jobId}/steps/{stepId}/conversation</c>.</summary>
public sealed record AddConversationTurnRequest
{
    /// <summary>The text; check it with <see cref="JobArtifactSchemas.Validate(AddConversationTurnRequest)"/>.</summary>
    public required string Text { get; init; }

    /// <summary>Artifacts the turn refers to.</summary>
    public IReadOnlyList<string> ArtifactRefs { get; set; } = [];
}

/// <summary>Result of <c>GET /api/w/{workspaceId}/jobs/{jobId}/steps/{stepId}/conversation</c>, oldest first.</summary>
public sealed record ConversationTurnList
{
    /// <summary>The turns.</summary>
    public IReadOnlyList<ConversationTurn> Turns { get; set; } = [];
}
