namespace MessageBus.Contracts.Messaging;

/// <summary>
/// Tasks held for prerequisites (<see cref="Mcp.SendInput.DependsOn"/>): a task names the <c>labels.task</c> of tasks in
/// the same job and stays queued until, for every label, the job's latest thread with that label has replied with a
/// result that isn't a failure. The client sends <c>dependsOn</c> only when the service advertises
/// <see cref="Capability"/>; otherwise it refuses the send rather than drop the prerequisites.
/// </summary>
public static class TaskDependencies
{
    /// <summary>The token in the service's server-info capabilities list.</summary>
    public const string Capability = "taskDependenciesV1";

    /// <summary>Most labels one task may depend on.</summary>
    public const int MaxLabels = 32;

    /// <summary>The label key that names a task within its job (<c>labels.task</c>).</summary>
    public const string TaskLabel = "task";

    /// <summary><see cref="Mcp.StatusQueueWait.Reason"/>: held until its prerequisites in <see cref="Mcp.StatusQueueWait.WaitingFor"/> pass.</summary>
    public const string WaitingForPrerequisites = "prerequisites";

    /// <summary>
    /// <see cref="Mcp.StatusQueueWait.Reason"/>: a prerequisite failed or was cancelled. The task stays held until a later
    /// round of it succeeds, or someone cancels the task.
    /// </summary>
    public const string PrerequisiteFailed = "prerequisite-failed";

    /// <summary>The error message when the service doesn't advertise <see cref="Capability"/>.</summary>
    public const string Unsupported =
        "This server can't hold tasks for prerequisites yet; send the task when its prerequisite's review passes";
}
