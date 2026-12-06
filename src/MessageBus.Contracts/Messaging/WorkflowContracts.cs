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

    /// <summary>The server-info capability for runner result markers on exhibit uploads and settlement refs.</summary>
    public const string RunnerResultExhibits = "runnerResultExhibitsV1";

    /// <summary>The service supports workflow branch replies containing bundles for multiple repositories.</summary>
    public const string RepositoryBranches = "workflowRepositoryBranchesV1";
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

    /// <summary>Whether exhibits must be sealed to the workspace key; missing means false.</summary>
    public bool? KeepExhibitsLocked { get; init; }

    /// <summary>The outcome words the step can report.</summary>
    public required IReadOnlyList<string> AllowedOutcomes { get; init; }

    /// <summary>Pointers to earlier step results supplied as inputs.</summary>
    public required IReadOnlyList<StepInput> Inputs { get; init; }
}

/// <summary>A pointer to an input from an earlier workflow step.</summary>
public sealed record StepInput
{
    /// <summary>The source step id.</summary>
    public required string FromStep { get; init; }

    /// <summary>The thread containing the source result.</summary>
    public required string ThreadId { get; init; }

    /// <summary>The input to read, such as <c>result</c> or <c>branch</c>.</summary>
    public required string What { get; init; }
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

    /// <summary>True for the runner's own step result document. Omitted for other exhibits.</summary>
    public bool? Result { get; init; }
}
