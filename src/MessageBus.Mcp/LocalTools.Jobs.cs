using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;

namespace MessageBus.Mcp;

internal sealed partial class LocalTools
{
    private const string WorkflowsUnavailable = "Workflows are not switched on for this workspace.";

    private Task<bool> WorkflowsSupportedAsync(CancellationToken ct) => _o.Http.BaseAddress is null
        ? Task.FromResult(false)
        : TargetCapabilities.SupportsWorkflowsAsync(_o.Http, ct);

    private Task<bool> JobRestartSupportedAsync(CancellationToken ct) => _o.Http.BaseAddress is null
        ? Task.FromResult(false)
        : TargetCapabilities.SupportsAsync(_o.Http, WorkflowCapabilities.SignedJobRestart, ct);

    private string WorkflowRoute(string path) => $"api/w/{Uri.EscapeDataString(_ws)}/{path}";

    private async Task<ListWorkflowsResult> ListWorkflowsAsync(CancellationToken ct, string? workItem = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, WorkflowRoute("workflows"
            + (workItem is null ? "" : "?workItem=" + Uri.EscapeDataString(workItem))));
        var type = (JsonTypeInfo<WorkflowSummary[]>)MessageBusJson.Options.GetTypeInfo(typeof(WorkflowSummary[]));
        return new() { Workflows = await SendWorkflowRequestAsync(request, type, ct) };
    }

    private async Task<StartJobResult> StartJobAsync(StartJobInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.WorkItem))
            throw McpToolException.Invalid("workItem", "Give the tracker work item key.");
        if (string.IsNullOrWhiteSpace(input.Workflow))
            throw McpToolException.Invalid("workflow", "Give a workflow id or name.");
        if (input.RunsOn is not (null or "workspace" or "owner-runners"))
            throw McpToolException.Invalid("runsOn", "Use workspace or owner-runners.");

        if (input.Repository is not null && !await TargetCapabilities.SupportsAsync(_o.Http, WorkflowCapabilities.JobRepositorySelection, ct))
            throw McpToolException.Invalid("repository", "This server does not support choosing a job repository.");

        var workflow = FindWorkflow((await ListWorkflowsAsync(ct, input.WorkItem)).Workflows)
            ?? FindWorkflow((await ListWorkflowsAsync(ct)).Workflows)
            ?? throw McpToolException.NotFound("No workflow matches that id or name.");

        var issue = await GitHubWorkItem.ReadAsync(input.WorkItem, _o.Time, _o.RunWorkItemCommand, ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, WorkflowRoute("jobs"))
        {
            Content = JsonContent.Create(new StartJobRequest
            {
                WorkItem = input.WorkItem, WorkflowId = workflow.Id, Instructions = input.Instructions, Repository = input.Repository,
                LimitUsd = input.LimitUsd, RunsOn = input.RunsOn, WorkItemTitle = issue?.Title, WorkItemBody = issue?.Body,
            }, MessageBusJsonContext.Default.StartJobRequest),
        };
        var job = await SendWorkflowRequestAsync(request, WorkflowHttpJson.Default.WorkflowJobView, ct);
        return new() { JobId = job.Id, Url = JobUrl(job.Id), State = job.State, Workflow = job.Workflow };

        WorkflowSummary? FindWorkflow(IReadOnlyList<WorkflowSummary> workflows)
        {
            var byId = workflows.FirstOrDefault(w => w.Id.Equals(input.Workflow, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return byId;
            var matches = workflows.Where(w => w.Name.Equals(input.Workflow, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length > 1)
                throw McpToolException.Invalid("workflow", "More than one workflow has that name. Give its id.");
            return matches.FirstOrDefault();
        }
    }

    private async Task<JobStatusResult> JobStatusAsync(JobStatusInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.JobId) || input.JobId is "." or "..")
            throw McpToolException.Invalid("jobId", "Give the job id.");
        var route = WorkflowRoute($"jobs/{Uri.EscapeDataString(input.JobId)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, route);
        var job = await SendWorkflowRequestAsync(request, WorkflowHttpJson.Default.WorkflowJobView, ct);
        var slots = await ReadJobSlotsAsync(_o.Http, route, ct);
        return new()
        {
            JobId = job.Id, Url = JobUrl(job.Id), State = job.State, SpentUsd = job.SpentUsd,
            Title = job.Title, Description = job.Description,
            Plan = job.Plan, PlanUpdatedAt = job.PlanUpdatedAt,
            LimitUsd = job.LimitUsd, ActiveStepIds = job.ActiveStepIds ?? [], Steps = job.Steps ?? [],
            DrivenBy = job.DrivenBy, TakenOver = job.TakenOver, WorkItem = job.WorkItem, Path = job.Path,
            Slots = slots, IdleWarning = JobIdleWarning(slots, _o.Time), Idle = job.Idle,
        };
    }

    internal static async Task<JobSlots?> ReadJobSlotsAsync(HttpClient http, string jobRoute, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(jobRoute + "/slots", ct);
            return response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync(MessageBusJsonContext.Default.JobSlots, ct)
                : null;
        }
        catch (Exception e) when (e is JsonException or HttpRequestException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal static string? JobIdleWarning(JobSlots? slots, TimeProvider time) =>
        slots is { FreeSlots: > 0, WarnAt: { } warnAt } && warnAt <= time.GetUtcNow()
            ? $"Idle runner capacity: {slots.Running} running, {slots.FreeSlots} slots free. If more work is ready, send it."
            : null;

    private async Task<RestartJobResult> RestartJobAsync(RestartJobInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.JobId) || input.JobId is "." or "..")
            throw McpToolException.Invalid("jobId", "Give the job id.");
        if (string.IsNullOrWhiteSpace(input.StepId) || input.StepId is "." or "..")
            throw McpToolException.Invalid("stepId", "Give the step id.");
        if (!await JobRestartSupportedAsync(ct))
            throw new McpToolException(new McpError { Code = McpErrorCodes.Unsupported, Message = "This server does not support job restart from MCP yet." });

        using var request = new HttpRequestMessage(HttpMethod.Post,
            WorkflowRoute($"jobs/{Uri.EscapeDataString(input.JobId)}/steps/{Uri.EscapeDataString(input.StepId)}/restart"));
        using var response = await _o.Http.SendAsync(request, ct);
        await EnsureWorkflowSuccessAsync(response, request.Method, "No job or step matches those ids.", "job restart", ct);
        return new() { JobId = input.JobId, StepId = input.StepId };
    }

    /// <summary>The service's refusal text and optional field, with a fallback for short plain-text bodies.</summary>
    internal static async Task<(string? Message, string? Field)> ServiceErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = (await response.Content.ReadAsStringAsync(ct)).Trim();
        if (text.Length == 0) return default;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;
            return (ReadString(root, "error") ?? ReadString(root, "message"), ReadString(root, "field"));
        }
        catch (JsonException)
        {
            return (text.Length <= 500 && !text.StartsWith('<') ? text : null, null);
        }

        static string? ReadString(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
                return null;
            var value = property.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    private string JobUrl(string id) => $"{_o.Http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/jobs/{Uri.EscapeDataString(id)}";

    private async Task<T> SendWorkflowRequestAsync<T>(HttpRequestMessage request, JsonTypeInfo<T> type, CancellationToken ct,
        string unavailable = WorkflowsUnavailable, string endpoint = "workflow")
    {
        using var response = await _o.Http.SendAsync(request, ct);
        await EnsureWorkflowSuccessAsync(response, request.Method, unavailable, endpoint, ct);
        return await response.Content.ReadFromJsonAsync(type, ct)
            ?? throw new McpToolException(new McpError { Code = McpErrorCodes.Internal, Message = $"The {endpoint} endpoint returned an empty result." });
    }

    private static async Task EnsureWorkflowSuccessAsync(HttpResponseMessage response, HttpMethod method, string unavailable,
        string endpoint, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw McpToolException.NotFound(unavailable);
        if (!response.IsSuccessStatusCode)
        {
            var code = response.StatusCode switch
            {
                HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => McpErrorCodes.InvalidInput,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => McpErrorCodes.Forbidden,
                HttpStatusCode.Conflict => McpErrorCodes.Conflict,
                HttpStatusCode.TooManyRequests => McpErrorCodes.LimitReached,
                _ => McpErrorCodes.Unavailable,
            };
            var (message, field) = await ServiceErrorAsync(response, ct);
            throw new McpToolException(new McpError
            {
                Code = code,
                Message = message ?? $"The {endpoint} endpoint returned HTTP {(int)response.StatusCode}.",
                Field = field,
                Retryable = response.StatusCode == HttpStatusCode.TooManyRequests
                    || method == HttpMethod.Get && (int)response.StatusCode >= 500,
            });
        }
    }
}

internal sealed record WorkflowJobView(string Id, string State, JsonElement? Workflow, decimal SpentUsd,
    decimal? LimitUsd, IReadOnlyList<string>? ActiveStepIds, IReadOnlyList<JobStepRun>? Steps,
    string? DrivenBy, JsonElement? TakenOver, JsonElement? WorkItem, JsonElement? Path,
    string? Title, string? Description, string? Plan, DateTimeOffset? PlanUpdatedAt, MessageBus.Contracts.Projects.JobIdle? Idle = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkflowJobView))]
internal sealed partial class WorkflowHttpJson : JsonSerializerContext;
