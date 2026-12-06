namespace MessageBus.Contracts.Messaging;

/// <summary>Protocol capabilities for workflow-aware clients and services.</summary>
public static class WorkflowCapabilities
{
    /// <summary>The token in the service's server-info capabilities list.</summary>
    public const string Workflows = "workflows";

    /// <summary>The service accepts a separate repository when starting a workflow job.</summary>
    public const string JobRepositorySelection = "jobRepositorySelectionV1";

    /// <summary>The service accepts coordinator plans on hands-on jobs.</summary>
    public const string JobPlan = "jobPlanV1";

    /// <summary>The service accepts signed requests to start a workflow job again from a step.</summary>
    public const string SignedJobRestart = "signedJobRestartV1";

    /// <summary>The service lists workspace and factory activity in status.</summary>
    public const string WorkspaceStatus = "workspaceStatusV1";

    /// <summary>
    /// The server-info capability for runner result markers on exhibit uploads and settlement refs. Deprecated: under
    /// <see cref="JobArtifacts"/> the runner stops uploading a result document; still advertised and honoured until
    /// the deprecation period ends.
    /// </summary>
    public const string RunnerResultExhibits = "runnerResultExhibitsV1";

    /// <summary>The service supports workflow branch replies containing bundles for multiple repositories.</summary>
    public const string RepositoryBranches = "workflowRepositoryBranchesV1";

    /// <summary>
    /// The service stores job artifacts (<see cref="JobArtifact"/>): it serves the artifact routes, the job-level
    /// exhibit upload and the <c>X-Mbus-Delivery</c> header, and may send <see cref="StepInputKinds.Artifact"/> inputs.
    /// Without it the client uses none of them.
    /// </summary>
    public const string JobArtifacts = "jobArtifactsV1";

    /// <summary>
    /// The service keeps step conversations (<see cref="ConversationTurn"/>): it serves the conversation routes, accepts
    /// the <see cref="StepOutcomes.NeedsInput"/> outcome and may send <see cref="StepInputKinds.Conversation"/> inputs.
    /// </summary>
    public const string StepConversations = "stepConversationsV1";
}

/// <summary>Outcome words with a meaning of their own, beside the ones a workflow step declares.</summary>
public static class StepOutcomes
{
    /// <summary>
    /// The agent needs a person's answer before it can go on. The step waits for a person without holding a lease or a
    /// slot, and a person's message starts a new attempt with the conversation as input. Offered in
    /// <see cref="StepContext.AllowedOutcomes"/> only while the step may still wait (<see cref="StepContext.MaxInputRounds"/>).
    /// </summary>
    public const string NeedsInput = "needs-input";
}

/// <summary>The <see cref="StepInput.What"/> values.</summary>
public static class StepInputKinds
{
    /// <summary>The source step's reply: summary, details and documents.</summary>
    public const string Result = "result";

    /// <summary>The source step's code bundle, checked out as a branch.</summary>
    public const string Branch = "branch";

    /// <summary>The job's work item; nothing to fetch.</summary>
    public const string WorkItem = "work-item";

    /// <summary>A job artifact named by <see cref="StepInput.ArtifactId"/>, with its item statuses.</summary>
    public const string Artifact = "artifact";

    /// <summary>The step's conversation so far (<see cref="ConversationTurn"/>), for an attempt a person's message started.</summary>
    public const string Conversation = "conversation";
}

/// <summary>The <see cref="StepContext.CloseFindings"/> values: which review findings a fixing step must address before it succeeds.</summary>
public static class CloseFindingsModes
{
    /// <summary>Every blocking finding must be fixed or proposed as won't fix.</summary>
    public const string Blocking = "blocking";

    /// <summary>Every finding must be fixed or proposed as won't fix.</summary>
    public const string All = "all";

    /// <summary>No requirement (the default).</summary>
    public const string None = "none";
}

/// <summary>Which outcome word a review step reports for each verdict.</summary>
public sealed record VerdictOutcomes
{
    /// <summary>The outcome for <see cref="ReviewVerdicts.Approved"/>.</summary>
    public required string Approved { get; init; }

    /// <summary>The outcome for <see cref="ReviewVerdicts.ChangesNeeded"/>.</summary>
    public required string ChangesNeeded { get; init; }
}

/// <summary>Service-provided context for a task dispatched by a workflow step.</summary>
public sealed record StepContext
{
    /// <summary>The workflow job id.</summary>
    public required string JobId { get; init; }

    /// <summary>The step id in the published workflow.</summary>
    public required string StepId { get; init; }

    /// <summary>The step's display name.</summary>
    public required string StepName { get; init; }

    /// <summary>The execution round of the step.</summary>
    public required int Round { get; init; }

    /// <summary>
    /// Obsolete: whether exhibits must be sealed to the workspace key; missing means false. A service with
    /// <see cref="WorkflowCapabilities.JobArtifacts"/> no longer sends it and keeps exhibits as job data, and runners
    /// seal for it only on a service without job artifacts. Kept so older services and runners still read the field.
    /// </summary>
    [Obsolete("The service no longer sends keepExhibitsLocked: exhibits are job data on a service with job artifacts.")]
    public bool? KeepExhibitsLocked { get; init; }

    /// <summary>The outcome words the step can report.</summary>
    public required IReadOnlyList<string> AllowedOutcomes { get; init; }

    /// <summary>Pointers to earlier step results supplied as inputs.</summary>
    public required IReadOnlyList<StepInput> Inputs { get; init; }

    /// <summary>
    /// Artifact kinds (<see cref="JobArtifactKinds"/>) the step must produce before it can succeed. Sent only with
    /// <see cref="WorkflowCapabilities.JobArtifacts"/> to runners that report <c>artifacts-v1</c>.
    /// </summary>
    public IReadOnlyList<string>? RequiredArtifacts { get; init; }

    /// <summary>For a step that produces a review: the outcome word to report for each verdict.</summary>
    public VerdictOutcomes? VerdictOutcomes { get; init; }

    /// <summary>For a fixing step: one of <see cref="CloseFindingsModes"/>; absent means none.</summary>
    public string? CloseFindings { get; init; }

    /// <summary>How many times the step may wait for a person (<see cref="StepOutcomes.NeedsInput"/>); absent when it can't.</summary>
    public int? MaxInputRounds { get; init; }
}

/// <summary>A pointer to an input from an earlier workflow step.</summary>
public sealed record StepInput
{
    /// <summary>The source step id.</summary>
    public required string FromStep { get; init; }

    /// <summary>The thread containing the source result (for an artifact, the thread that produced it).</summary>
    public required string ThreadId { get; init; }

    /// <summary>The input to read, one of <see cref="StepInputKinds"/>; a runner ignores values it doesn't know.</summary>
    public required string What { get; init; }

    /// <summary>The artifact, <c>art_…</c>, for <see cref="StepInputKinds.Artifact"/>.</summary>
    public string? ArtifactId { get; init; }
}

/// <summary>Display metadata for a workflow exhibit.</summary>
public sealed record ExhibitRef
{
    /// <summary>The exhibit's display name.</summary>
    public required string Name { get; init; }

    /// <summary>The exhibit's media type.</summary>
    public required string MediaType { get; init; }

    /// <summary>The exhibit's size in bytes.</summary>
    public required long Size { get; init; }

    /// <summary>An optional caption.</summary>
    public string? Caption { get; init; }

    /// <summary>
    /// True for the runner's own step result document. Omitted for other exhibits. Deprecated with
    /// <see cref="WorkflowCapabilities.RunnerResultExhibits"/>.
    /// </summary>
    public bool? Result { get; init; }
}
