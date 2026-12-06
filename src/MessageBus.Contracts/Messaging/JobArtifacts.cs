using System.Text.Json;

namespace MessageBus.Contracts.Messaging;

/// <summary>
/// The <see cref="JobArtifact.Kind"/> values: what a job artifact records. An artifact is a structured record a job
/// keeps (a review, a design, a plan, a test report or a document). It is job data, readable by the service, not an
/// end-to-end encrypted message.
/// </summary>
public static class JobArtifactKinds
{
    /// <summary>A code or design review: a verdict and findings (<see cref="ReviewData"/>).</summary>
    public const string Review = "review";

    /// <summary>A design: Markdown body, decisions and open questions (<see cref="DesignData"/>).</summary>
    public const string Design = "design";

    /// <summary>A plan: tasks with dependencies (<see cref="PlanData"/>).</summary>
    public const string Plan = "plan";

    /// <summary>A test report: commands run, counts and failures (<see cref="TestReportData"/>).</summary>
    public const string TestReport = "test-report";

    /// <summary>A document: Markdown body, files, or both (<see cref="DocumentData"/>).</summary>
    public const string Document = "document";

    /// <summary>Every kind in this version, in display order.</summary>
    public static IReadOnlyList<string> All { get; } = [Review, Design, Plan, TestReport, Document];

    /// <summary>The kinds that may be written as prose (<see cref="ArtifactOrigins.Prose"/>); the others must be structured.</summary>
    public static IReadOnlyList<string> ProseAllowed { get; } = [Design, Document];
}

/// <summary>The <see cref="JobArtifact.Origin"/> values.</summary>
public static class ArtifactOrigins
{
    /// <summary>Written by an agent or person through the artifact's structure (the default when absent).</summary>
    public const string Structured = "structured";

    /// <summary>Built by the runner from a step's prose reply; shown as "Written as prose". Design and document only.</summary>
    public const string Prose = "prose";
}

/// <summary>The <see cref="ArtifactAuthor.Kind"/> values.</summary>
public static class ArtifactAuthorKinds
{
    /// <summary>A coding agent, through a runner or the local MCP server.</summary>
    public const string Agent = "agent";

    /// <summary>A person on the dashboard.</summary>
    public const string Person = "person";

    /// <summary>The service itself, for an action step's artifact.</summary>
    public const string Service = "service";
}

/// <summary>The <see cref="ReviewData.Verdict"/> values.</summary>
public static class ReviewVerdicts
{
    /// <summary>The reviewer approves the change.</summary>
    public const string Approved = "approved";

    /// <summary>The reviewer wants changes before approving.</summary>
    public const string ChangesNeeded = "changes-needed";
}

/// <summary>The <see cref="ReviewFinding.Severity"/> values.</summary>
public static class FindingSeverities
{
    /// <summary>Must be addressed before approval.</summary>
    public const string Blocking = "blocking";

    /// <summary>Should be addressed, but does not block approval.</summary>
    public const string NonBlocking = "non-blocking";

    /// <summary>A small style or wording point.</summary>
    public const string Nit = "nit";
}

/// <summary>The <see cref="ReviewResolution.Disposition"/> values: how a later review round settles an earlier finding.</summary>
public static class ResolutionDispositions
{
    /// <summary>The reviewer confirms the finding was fixed.</summary>
    public const string FixedConfirmed = "fixed-confirmed";

    /// <summary>The reviewer accepts an agent's proposal not to fix the finding.</summary>
    public const string WontFixAccepted = "wont-fix-accepted";

    /// <summary>The reviewer reopens the finding.</summary>
    public const string Reopened = "reopened";
}

/// <summary>
/// The <see cref="ItemStatus.Status"/> and <see cref="ItemUpdate.Status"/> values. Items are a review's findings, a
/// plan's or design's tasks and a design's open questions.
/// </summary>
public static class ItemStatuses
{
    /// <summary>A finding or question nobody has addressed yet (the status of every item until an update).</summary>
    public const string Open = "open";

    /// <summary>A finding the fixing agent or a person says is fixed.</summary>
    public const string Fixed = "fixed";

    /// <summary>
    /// A finding an agent proposes not to fix, with a reason in <see cref="ItemUpdate.Note"/>. It counts as closed only
    /// once the next review round accepts it or a person accepts it on the dashboard.
    /// </summary>
    public const string WontFixProposed = "wont-fix-proposed";

    /// <summary>A finding accepted as not to be fixed. Only a person or a later review round sets it, never an agent.</summary>
    public const string WontFix = "wont-fix";

    /// <summary>A finding a later review round or a person reopened.</summary>
    public const string Reopened = "reopened";

    /// <summary>A task not started.</summary>
    public const string Todo = "todo";

    /// <summary>A task in progress.</summary>
    public const string Doing = "doing";

    /// <summary>A task finished.</summary>
    public const string Done = "done";

    /// <summary>A task that will not be done.</summary>
    public const string Dropped = "dropped";

    /// <summary>An open question with an answer (<see cref="ItemUpdate.Answer"/>).</summary>
    public const string Answered = "answered";

    /// <summary>Statuses a review finding can have.</summary>
    public static IReadOnlyList<string> ForFindings { get; } = [Open, Fixed, WontFixProposed, WontFix, Reopened];

    /// <summary>Statuses an agent (any machine caller) may give a finding: never <see cref="WontFix"/>.</summary>
    public static IReadOnlyList<string> AgentFindingStatuses { get; } = [Fixed, WontFixProposed];

    /// <summary>Statuses a plan or design task can have.</summary>
    public static IReadOnlyList<string> ForTasks { get; } = [Todo, Doing, Done, Dropped];

    /// <summary>Statuses a design's open question can have.</summary>
    public static IReadOnlyList<string> ForQuestions { get; } = [Open, Answered];
}

/// <summary>
/// A job artifact: an immutable, structured record a step, a job's coordinator or the service adds to a job. A
/// correction is a new artifact naming the old one in <see cref="Supersedes"/>. Item statuses live beside it
/// (<see cref="JobArtifactView.Items"/>), not in it.
/// </summary>
public sealed record JobArtifact
{
    /// <summary>The artifact id, <c>art_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The job it belongs to.</summary>
    public required string JobId { get; init; }

    /// <summary>The workflow step that produced it; absent for the coordinator's own artifacts.</summary>
    public string? StepId { get; init; }

    /// <summary>The step's round.</summary>
    public int? Round { get; init; }

    /// <summary>The step attempt within the round.</summary>
    public int? Attempt { get; init; }

    /// <summary>The thread of the task that produced it.</summary>
    public string? ThreadId { get; init; }

    /// <summary>The delivery that produced it.</summary>
    public string? DeliveryId { get; init; }

    /// <summary>One of <see cref="JobArtifactKinds"/>; a reader skips kinds it doesn't know.</summary>
    public required string Kind { get; init; }

    /// <summary>A short title, at most <see cref="JobArtifactSchemas.MaxTitleLength"/> characters.</summary>
    public required string Title { get; init; }

    /// <summary>A plain-text summary, at most <see cref="JobArtifactSchemas.MaxSummaryLength"/> characters.</summary>
    public string? Summary { get; init; }

    /// <summary>When the service stored it.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it and its files are deleted; absent while the job runs (the service's fallback then applies).</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Who wrote it.</summary>
    public required ArtifactAuthor CreatedBy { get; init; }

    /// <summary>The version of <see cref="Data"/>'s shape; this protocol defines version 1.</summary>
    public int Schema { get; set; } = JobArtifactSchemas.CurrentSchema;

    /// <summary>
    /// The kind's structured content (<see cref="ReviewData"/>, <see cref="DesignData"/>, <see cref="PlanData"/>,
    /// <see cref="TestReportData"/> or <see cref="DocumentData"/>), at most <see cref="JobArtifactSchemas.MaxDataBytes"/>.
    /// Read it with <see cref="Json.MessageBusJson.Deserialize{T}(string)"/>.
    /// </summary>
    public JsonElement? Data { get; init; }

    /// <summary>Files that are part of the artifact (exhibits), at most <see cref="JobArtifactSchemas.MaxFiles"/>.</summary>
    public IReadOnlyList<ArtifactFile> Files { get; set; } = [];

    /// <summary>
    /// Lowercase hex SHA-256 the service computes over the stored data bytes followed by each file as
    /// <c>exhibitId:sha256\n</c>, files sorted by exhibit id. Approving a design binds to this value. Clients never compute it.
    /// </summary>
    public string? Sha256 { get; init; }

    /// <summary>The artifact this one replaces, <c>art_…</c>.</summary>
    public string? Supersedes { get; init; }

    /// <summary>One of <see cref="ArtifactOrigins"/>; absent means <see cref="ArtifactOrigins.Structured"/>.</summary>
    public string? Origin { get; init; }
}

/// <summary>Who wrote an artifact, an item update or a conversation turn.</summary>
public sealed record ArtifactAuthor
{
    /// <summary>One of <see cref="ArtifactAuthorKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>The agent, <c>agt_…</c>, for an agent.</summary>
    public string? AgentId { get; init; }

    /// <summary>The agent's role, when it ran under one.</summary>
    public string? Role { get; init; }

    /// <summary>The agent's machine, <c>mch_…</c>.</summary>
    public string? MachineId { get; init; }

    /// <summary>The person's subject id, for a person.</summary>
    public string? SubjectId { get; init; }

    /// <summary>A display name.</summary>
    public required string Name { get; init; }
}

/// <summary>A file that is part of an artifact: an exhibit the service stored and hashed.</summary>
public sealed record ArtifactFile
{
    /// <summary>The exhibit id.</summary>
    public required string ExhibitId { get; init; }

    /// <summary>The file name.</summary>
    public required string Name { get; init; }

    /// <summary>The media type.</summary>
    public required string MediaType { get; init; }

    /// <summary>The size in bytes.</summary>
    public required long Size { get; init; }

    /// <summary>Lowercase hex SHA-256 of the stored bytes, computed by the service.</summary>
    public required string Sha256 { get; init; }

    /// <summary>An optional caption.</summary>
    public string? Caption { get; init; }
}

/// <summary>An uploaded exhibit to attach to a new artifact.</summary>
public sealed record ArtifactFileAttach
{
    /// <summary>The exhibit id returned by the job-level exhibit upload.</summary>
    public required string ExhibitId { get; init; }

    /// <summary>An optional caption.</summary>
    public string? Caption { get; init; }
}

/// <summary>
/// Body of <c>POST /api/w/{workspaceId}/jobs/{jobId}/artifacts</c>. The step, round, attempt, thread and delivery
/// come from the caller's delivery binding, never from the body. Check it with <see cref="JobArtifactSchemas.Validate(CreateJobArtifactRequest)"/>.
/// </summary>
public sealed record CreateJobArtifactRequest
{
    /// <summary>One of <see cref="JobArtifactKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>A short title.</summary>
    public required string Title { get; init; }

    /// <summary>A plain-text summary.</summary>
    public string? Summary { get; init; }

    /// <summary>The shape version of <see cref="Data"/>; absent means <see cref="JobArtifactSchemas.CurrentSchema"/>.</summary>
    public int? Schema { get; init; }

    /// <summary>The kind's content: a JSON object, or a string holding one.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>Exhibits uploaded for this artifact.</summary>
    public IReadOnlyList<ArtifactFileAttach> Files { get; set; } = [];

    /// <summary>The artifact this one replaces.</summary>
    public string? Supersedes { get; init; }

    /// <summary>One of <see cref="ArtifactOrigins"/>; absent means structured.</summary>
    public string? Origin { get; init; }
}

/// <summary>
/// An artifact with its item statuses, as <c>GET …/artifacts/{artifactId}</c>, the create route and the item update
/// route return it.
/// </summary>
public sealed record JobArtifactView
{
    /// <summary>The artifact.</summary>
    public required JobArtifact Artifact { get; init; }

    /// <summary>Item statuses by item id; an item that isn't listed is <see cref="ItemStatuses.Open"/> (tasks: <see cref="ItemStatuses.Todo"/>).</summary>
    public IReadOnlyDictionary<string, ItemStatus> Items { get; set; } = new Dictionary<string, ItemStatus>();

    /// <summary>The status row's version; send it as <c>If-Match</c> when updating items.</summary>
    public string? Etag { get; init; }

    /// <summary>The artifact's page on the dashboard.</summary>
    public string? Url { get; init; }
}

/// <summary>Result of <c>GET /api/w/{workspaceId}/jobs/{jobId}/artifacts</c>, newest first.</summary>
public sealed record JobArtifactList
{
    /// <summary>The job's artifacts the caller may read.</summary>
    public IReadOnlyList<JobArtifactSummary> Artifacts { get; set; } = [];
}

/// <summary>An artifact as a list shows it: no data, plus a few facts for the row.</summary>
public sealed record JobArtifactSummary
{
    /// <summary>The artifact id.</summary>
    public required string Id { get; init; }

    /// <summary>One of <see cref="JobArtifactKinds"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>The title.</summary>
    public required string Title { get; init; }

    /// <summary>The summary.</summary>
    public string? Summary { get; init; }

    /// <summary>The producing step, if any.</summary>
    public string? StepId { get; init; }

    /// <summary>The step's round.</summary>
    public int? Round { get; init; }

    /// <summary>The step attempt.</summary>
    public int? Attempt { get; init; }

    /// <summary>When it was stored.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it expires, once known.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Who wrote it.</summary>
    public required ArtifactAuthor CreatedBy { get; init; }

    /// <summary>The artifact it replaces.</summary>
    public string? Supersedes { get; init; }

    /// <summary>A later artifact that replaces this one.</summary>
    public string? SupersededBy { get; init; }

    /// <summary>Facts for the row; fields that don't apply to the kind are absent.</summary>
    public ArtifactFacts? Facts { get; init; }
}

/// <summary>Counts and outcomes a list row shows without reading the artifact's data.</summary>
public sealed record ArtifactFacts
{
    /// <summary>A review's verdict.</summary>
    public string? Verdict { get; init; }

    /// <summary>A review's blocking findings that are not yet closed.</summary>
    public int? OpenBlockers { get; init; }

    /// <summary>A review's findings.</summary>
    public int? Findings { get; init; }

    /// <summary>A test report's passed count.</summary>
    public int? Passed { get; init; }

    /// <summary>A test report's failed count.</summary>
    public int? Failed { get; init; }

    /// <summary>A test report's skipped count.</summary>
    public int? Skipped { get; init; }

    /// <summary>A plan's or design's tasks.</summary>
    public int? Tasks { get; init; }

    /// <summary>Of <see cref="Tasks"/>, those done.</summary>
    public int? TasksDone { get; init; }

    /// <summary>A design's open questions without an answer.</summary>
    public int? OpenQuestions { get; init; }

    /// <summary>The artifact's files.</summary>
    public int? Files { get; init; }
}

/// <summary>Data of a <see cref="JobArtifactKinds.Review"/> artifact.</summary>
public sealed record ReviewData
{
    /// <summary>One of <see cref="ReviewVerdicts"/>.</summary>
    public required string Verdict { get; init; }

    /// <summary>The commit reviewed.</summary>
    public string? Commit { get; init; }

    /// <summary>The artifact reviewed (for example a design), <c>art_…</c>.</summary>
    public string? Subject { get; init; }

    /// <summary>The previous round's review artifact, whose findings this round carries or resolves.</summary>
    public string? PreviousReview { get; init; }

    /// <summary>Findings, at most <see cref="JobArtifactSchemas.MaxListItems"/>.</summary>
    public IReadOnlyList<ReviewFinding> Findings { get; set; } = [];

    /// <summary>How this round settles findings from earlier rounds (never its own).</summary>
    public IReadOnlyList<ReviewResolution> Resolved { get; set; } = [];
}

/// <summary>One review finding.</summary>
public sealed record ReviewFinding
{
    /// <summary>The finding id, such as <c>F1</c>; stable across rounds (see <see cref="CarriesFrom"/>).</summary>
    public required string Id { get; init; }

    /// <summary>The file, relative to the repository root.</summary>
    public string? File { get; init; }

    /// <summary>The line, from 1.</summary>
    public int? Line { get; init; }

    /// <summary>One of <see cref="FindingSeverities"/>.</summary>
    public required string Severity { get; init; }

    /// <summary>A short title.</summary>
    public required string Title { get; init; }

    /// <summary>What is wrong and why it matters.</summary>
    public required string Detail { get; init; }

    /// <summary>A suggested fix.</summary>
    public string? Suggestion { get; init; }

    /// <summary>The id of the same finding in the previous review, when it carries over.</summary>
    public string? CarriesFrom { get; init; }
}

/// <summary>How a review round settles a finding from an earlier round.</summary>
public sealed record ReviewResolution
{
    /// <summary>The earlier finding's id.</summary>
    public required string FindingRef { get; init; }

    /// <summary>One of <see cref="ResolutionDispositions"/>.</summary>
    public required string Disposition { get; init; }

    /// <summary>Why.</summary>
    public string? Note { get; init; }
}

/// <summary>Data of a <see cref="JobArtifactKinds.Design"/> artifact.</summary>
public sealed record DesignData
{
    /// <summary>The design in Markdown, at most <see cref="JobArtifactSchemas.MaxBodyBytes"/> UTF-8 bytes.</summary>
    public required string Body { get; init; }

    /// <summary>Decisions made, at most <see cref="JobArtifactSchemas.MaxDecisions"/>.</summary>
    public IReadOnlyList<DesignDecision> Decisions { get; set; } = [];

    /// <summary>Questions for a person, each with a recommendation, at most <see cref="JobArtifactSchemas.MaxOpenQuestions"/>.</summary>
    public IReadOnlyList<OpenQuestion> OpenQuestions { get; set; } = [];

    /// <summary>Tasks the design breaks into, if it lists them.</summary>
    public IReadOnlyList<PlanTask> Tasks { get; set; } = [];

    /// <summary>Review findings this version addresses, by id.</summary>
    public IReadOnlyList<string> Addresses { get; set; } = [];
}

/// <summary>A design decision.</summary>
public sealed record DesignDecision
{
    /// <summary>What was decided about.</summary>
    public required string Title { get; init; }

    /// <summary>The choice made.</summary>
    public required string Choice { get; init; }

    /// <summary>Why.</summary>
    public required string Why { get; init; }

    /// <summary>The alternatives considered.</summary>
    public string? Alternatives { get; init; }
}

/// <summary>A design's question for a person.</summary>
public sealed record OpenQuestion
{
    /// <summary>The question id, such as <c>Q1</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The question.</summary>
    public required string Question { get; init; }

    /// <summary>The recommended answer.</summary>
    public required string Recommendation { get; init; }

    /// <summary>The answer, when a new design version records one.</summary>
    public string? Answer { get; init; }

    /// <summary>The person who gave <see cref="Answer"/>, by display name.</summary>
    public string? AnsweredBy { get; init; }
}

/// <summary>Data of a <see cref="JobArtifactKinds.Plan"/> artifact.</summary>
public sealed record PlanData
{
    /// <summary>The tasks, 1 to <see cref="JobArtifactSchemas.MaxListItems"/>.</summary>
    public IReadOnlyList<PlanTask> Tasks { get; set; } = [];
}

/// <summary>A task in a plan or design.</summary>
public sealed record PlanTask
{
    /// <summary>The task id, such as <c>T1</c>.</summary>
    public required string Id { get; init; }

    /// <summary>What to do.</summary>
    public required string Title { get; init; }

    /// <summary>The role that should do it.</summary>
    public string? Role { get; init; }

    /// <summary>Files it touches.</summary>
    public IReadOnlyList<string> Files { get; set; } = [];

    /// <summary>Ids of tasks that must finish first.</summary>
    public IReadOnlyList<string> DependsOn { get; set; } = [];

    /// <summary>Whether it can run beside other tasks.</summary>
    public bool? Parallel { get; init; }

    /// <summary>A rough size, such as <c>S</c>, <c>M</c> or <c>L</c>.</summary>
    public string? Size { get; init; }
}

/// <summary>Data of a <see cref="JobArtifactKinds.TestReport"/> artifact.</summary>
public sealed record TestReportData
{
    /// <summary>The commit tested.</summary>
    public string? Commit { get; init; }

    /// <summary>The commands run.</summary>
    public IReadOnlyList<TestCommand> Commands { get; set; } = [];

    /// <summary>Tests passed.</summary>
    public required int Passed { get; init; }

    /// <summary>Tests failed.</summary>
    public required int Failed { get; init; }

    /// <summary>Tests skipped.</summary>
    public required int Skipped { get; init; }

    /// <summary>Failures, at most <see cref="JobArtifactSchemas.MaxListItems"/>.</summary>
    public IReadOnlyList<TestFailure> Failures { get; set; } = [];
}

/// <summary>A command a test report ran.</summary>
public sealed record TestCommand
{
    /// <summary>The command line.</summary>
    public required string Command { get; init; }

    /// <summary>Its exit code.</summary>
    public required int ExitCode { get; init; }

    /// <summary>How long it ran.</summary>
    public double? DurationSeconds { get; init; }
}

/// <summary>A failed test.</summary>
public sealed record TestFailure
{
    /// <summary>The test's name.</summary>
    public required string Name { get; init; }

    /// <summary>The failure message.</summary>
    public string? Message { get; init; }
}

/// <summary>Data of a <see cref="JobArtifactKinds.Document"/> artifact; a document has a body, files, or both.</summary>
public sealed record DocumentData
{
    /// <summary>The document in Markdown, at most <see cref="JobArtifactSchemas.MaxBodyBytes"/> UTF-8 bytes.</summary>
    public string? Body { get; init; }
}

/// <summary>The current status of one item (finding, task or question).</summary>
public sealed record ItemStatus
{
    /// <summary>One of <see cref="ItemStatuses"/>.</summary>
    public required string Status { get; init; }

    /// <summary>The commit that fixed a finding.</summary>
    public string? FixedIn { get; init; }

    /// <summary>A note, such as why a finding won't be fixed.</summary>
    public string? Note { get; init; }

    /// <summary>A question's answer.</summary>
    public string? Answer { get; init; }

    /// <summary>The person the answer came from, when an agent recorded it from a conversation.</summary>
    public ArtifactAuthor? AnsweredBy { get; init; }

    /// <summary>Who made this change.</summary>
    public required ArtifactAuthor By { get; init; }

    /// <summary>When.</summary>
    public required DateTimeOffset At { get; init; }
}

/// <summary>A change to one item, in the body of <c>POST …/artifacts/{artifactId}/items</c>.</summary>
public sealed record ItemUpdate
{
    /// <summary>The item id.</summary>
    public required string Id { get; init; }

    /// <summary>The new status; see <see cref="ItemStatuses"/> for which statuses each item and caller may set.</summary>
    public required string Status { get; init; }

    /// <summary>The commit that fixed a finding; only with <see cref="ItemStatuses.Fixed"/>.</summary>
    public string? FixedIn { get; init; }

    /// <summary>A note; required with <see cref="ItemStatuses.WontFixProposed"/>.</summary>
    public string? Note { get; init; }

    /// <summary>The answer; required with <see cref="ItemStatuses.Answered"/>.</summary>
    public string? Answer { get; init; }

    /// <summary>
    /// The conversation turn the answer came from; required when an agent records an answer, so the service can
    /// attribute it to the person who wrote that turn.
    /// </summary>
    public string? FromTurn { get; init; }
}

/// <summary>Body of <c>POST /api/w/{workspaceId}/jobs/{jobId}/artifacts/{artifactId}/items</c>, sent with <c>If-Match</c>.</summary>
public sealed record UpdateArtifactItemsRequest
{
    /// <summary>The changes, one per item.</summary>
    public IReadOnlyList<ItemUpdate> Items { get; set; } = [];
}

/// <summary>One refusal from <see cref="JobArtifactSchemas"/>.</summary>
public sealed record ArtifactFieldError
{
    /// <summary>The JSON path at fault, relative to the checked value, such as <c>data.findings[3].detail</c>.</summary>
    public required string Field { get; init; }

    /// <summary>What is wrong, written for an agent.</summary>
    public required string Message { get; init; }
}
