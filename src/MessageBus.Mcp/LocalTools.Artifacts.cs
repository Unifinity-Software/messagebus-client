using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;

namespace MessageBus.Mcp;

/// <summary>
/// The job artifact tools (<see cref="WorkflowCapabilities.JobArtifacts"/>) and the step conversation's <c>reply</c>
/// (<see cref="WorkflowCapabilities.StepConversations"/>). Everything is checked and secret-scanned here before it
/// leaves the machine; the service checks again with the same validator.
/// </summary>
internal sealed partial class LocalTools
{
    private const string ArtifactsUnavailable = "This service doesn't keep job artifacts.";
    private const string ConversationsUnavailable = "This service doesn't keep step conversations.";

    private Task<bool> ArtifactsSupportedAsync(CancellationToken ct) => _o.Http.BaseAddress is null
        ? Task.FromResult(false)
        : TargetCapabilities.SupportsAsync(_o.Http, WorkflowCapabilities.JobArtifacts, ct);

    private Task<bool> ConversationsSupportedAsync(CancellationToken ct) => _o.Http.BaseAddress is null
        ? Task.FromResult(false)
        : TargetCapabilities.SupportsAsync(_o.Http, WorkflowCapabilities.StepConversations, ct);

    /// <summary>
    /// The delivery whose binding lets the service admit artifact calls: the runner's task, unless it is a message to a
    /// session inbox (a resumed coordinator, which acts as the job's coordinator and sends none).
    /// </summary>
    private string? BoundDeliveryId => Delivery is { } d && d.Envelope.Target is not InboxTarget ? RunnerDeliveryId(d) : null;

    private JobArtifactsClient ArtifactClient => new(_o.Http, _ws, BoundDeliveryId);

    /// <summary>The job a call is about: the given one (a step may only name its own), else the step's, the task's project, or this session's job.</summary>
    private string ArtifactJob(string? given, string field)
    {
        var step = BoundDeliveryId is null ? null : Delivery!.StepContext;
        if (!string.IsNullOrWhiteSpace(given))
        {
            if (step is not null && given != step.JobId)
                throw McpToolException.Invalid(field, $"This step can only use its own job's artifacts ({step.JobId}).");
            return given;
        }
        return step?.JobId
            ?? (BoundDeliveryId is not null ? Delivery!.Envelope.ProjectId : null)
            ?? _sessionProject
            ?? throw McpToolException.Invalid(field, "Give jobId: the job the artifacts belong to (for a hands-on job, the projectId ensure_job returned).");
    }

    private Task<AddArtifactResult> AddArtifactAsync(AddArtifactInput input, CancellationToken ct) =>
        AddArtifactAsync(input, "", null, ct);

    /// <summary>
    /// Checks, scans and records one artifact. <paramref name="at"/> goes in front of every field the agent is told
    /// about (<c>artifact.</c> for settle's argument).
    /// </summary>
    private async Task<AddArtifactResult> AddArtifactAsync(AddArtifactInput input, string at, string? origin, CancellationToken ct)
    {
        var jobId = ArtifactJob(input.JobId, at + "jobId");
        var key = JobArtifactsClient.Key(jobId + "\n" + origin, input);
        if (_artifacts.Find(key) is { } earlier) return earlier;

        var data = input.Data is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } given
            ? JobArtifactSchemas.TryReadData(given, out var parsed) ? parsed : given
            : (JsonElement?)null;
        if (input.Body is { } body)
        {
            if (input.Kind is not (JobArtifactKinds.Design or JobArtifactKinds.Document))
                throw McpToolException.Invalid(at + "body", $"body is for a design or a document; put a {input.Kind}'s content in data.");
            var obj = data is { ValueKind: JsonValueKind.Object } d ? JsonNode.Parse(d.GetRawText())!.AsObject() : data is null ? new JsonObject() : null;
            if (obj is null) throw McpToolException.Invalid(at + "data", "Must be a JSON object, or a string holding one.");
            if (obj.ContainsKey("body")) throw McpToolException.Invalid(at + "body", "Give the body once: in body or in data.body.");
            obj["body"] = body;
            using var doc = JsonDocument.Parse(obj.ToJsonString());
            data = doc.RootElement.Clone();
        }

        var files = new List<(string Full, string Name, string MediaType)>();
        foreach (var (path, i) in (input.Files ?? []).Select((p, i) => (p, i)))
        {
            var field = $"{at}files[{i}]";
            if (string.IsNullOrWhiteSpace(path)) throw McpToolException.Invalid(field, "Give a file's path in the working folder.");
            var full = LocalPath(path, field);
            if (!File.Exists(full)) throw McpToolException.Invalid(field, $"{path} doesn't exist.");
            var name = Path.GetFileName(full);
            files.Add((full, name, MediaTypes.ForFileName(name)));
        }

        var request = new CreateJobArtifactRequest
        {
            Kind = input.Kind, Title = input.Title, Summary = input.Summary, Data = data, Supersedes = input.Supersedes, Origin = origin,
            // Stand-ins until the files are uploaded, so the counts are checked before anything leaves the machine.
            Files = [.. files.Select((_, i) => new ArtifactFileAttach { ExhibitId = "pending-" + i })],
        };
        if (JobArtifactSchemas.Validate(request) is { Count: > 0 } errors)
            throw new McpToolException(new McpError
            {
                Code = McpErrorCodes.InvalidInput, Field = at + errors[0].Field,
                Message = string.Join("\n", errors.Select(e => $"{at}{e.Field}: {e.Message}")),
            });
        JobArtifactsClient.Scan(input.Title, at + "title");
        JobArtifactsClient.Scan(input.Summary, at + "summary");
        if (data is { } content) JobArtifactsClient.Scan(content, at + "data");

        var streams = new List<FileStream>();
        try
        {
            foreach (var ((full, name, mediaType), i) in files.Select((f, i) => (f, i)))
            {
                var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                streams.Add(stream);
                JobArtifactsClient.Scan(name, $"{at}files[{i}]");
                await JobArtifactsClient.ScanFileAsync(stream, mediaType, $"{at}files[{i}]", ct);
            }
            var client = ArtifactClient;
            var round = BoundDeliveryId is null ? null : Delivery!.StepContext?.Round;
            var attached = new List<ArtifactFileAttach>();
            foreach (var ((_, name, mediaType), i) in files.Select((f, i) => (f, i)))
                attached.Add(new ArtifactFileAttach
                {
                    ExhibitId = await client.UploadAsync(jobId, streams[i], name, mediaType, JobArtifactsClient.ExhibitKind(mediaType), null, round, ct),
                });
            var view = await client.CreateAsync(jobId, request with { Files = attached }, at, ct);
            var result = new AddArtifactResult
            {
                Id = view.Artifact.Id, Kind = view.Artifact.Kind, Title = view.Artifact.Title, Url = view.Url,
                Origin = origin == ArtifactOrigins.Prose ? origin : null,
            };
            _artifacts.Add(result, key);
            return result;
        }
        finally
        {
            foreach (var stream in streams) await stream.DisposeAsync();
        }
    }

    private async Task<JobArtifactList> ListArtifactsAsync(ListArtifactsInput input, CancellationToken ct) =>
        await ArtifactClient.ListAsync(ArtifactJob(input.JobId, "jobId"), input.StepId, input.Kind, input.Round, ct);

    private async Task<JobArtifactView> ReadArtifactAsync(ReadArtifactInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Id)) throw McpToolException.Invalid("id", "Give the artifact's id (art_…).");
        return await ArtifactClient.ReadAsync(ArtifactJob(input.JobId, "jobId"), input.Id, ct);
    }

    /// <summary>
    /// Checks the changes against the artifact as an agent may make them, then posts them with the artifact's ETag. When
    /// another writer got there first, it reads again and re-applies, once, only the items the other writer didn't touch.
    /// </summary>
    private async Task<UpdateItemsResult> UpdateItemsAsync(UpdateItemsInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.ArtifactId)) throw McpToolException.Invalid("artifactId", "Give the artifact's id (art_…).");
        var jobId = ArtifactJob(input.JobId, "jobId");
        var client = ArtifactClient;
        var items = input.Items ?? [];
        var before = await client.ReadAsync(jobId, input.ArtifactId, ct);
        if (JobArtifactSchemas.ValidateItemUpdates(before.Artifact, items, byPerson: false) is { Count: > 0 } errors)
            throw new McpToolException(new McpError
            {
                Code = McpErrorCodes.InvalidInput, Field = errors[0].Field,
                Message = string.Join("\n", errors.Select(e => $"{e.Field}: {e.Message}")),
            });
        foreach (var (item, i) in items.Select((item, i) => (item, i)))
        {
            JobArtifactsClient.Scan(item.Note, $"items[{i}].note");
            JobArtifactsClient.Scan(item.Answer, $"items[{i}].answer");
        }

        var updated = await client.UpdateItemsAsync(jobId, input.ArtifactId, items, before.Etag, ct);
        IReadOnlyList<string> skipped = [];
        if (updated is null)
        {
            var fresh = await client.ReadAsync(jobId, input.ArtifactId, ct);
            skipped = [.. items.Where(item => !Equals(before.Items.GetValueOrDefault(item.Id), fresh.Items.GetValueOrDefault(item.Id))).Select(item => item.Id)];
            var rest = items.Where(item => !skipped.Contains(item.Id)).ToList();
            updated = rest.Count == 0 ? fresh : await client.UpdateItemsAsync(jobId, input.ArtifactId, rest, fresh.Etag, ct)
                ?? throw new McpToolException(new McpError
                {
                    Code = McpErrorCodes.Conflict, Retryable = true,
                    Message = "Someone else keeps changing this artifact's items. Read it again with read_artifact, then update what is still needed.",
                });
        }
        return new UpdateItemsResult
        {
            ArtifactId = input.ArtifactId, Items = updated.Items, Etag = updated.Etag, Skipped = skipped,
            Notice = skipped.Count == 0 ? null
                : $"Someone else changed {string.Join(", ", skipped)} first, so they were left as they are. Read the artifact to see their status.",
        };
    }

    private async Task<ConversationTurn> ReplyAsync(ReplyInput input, CancellationToken ct)
    {
        if (BoundDeliveryId is null || Delivery!.StepContext is not { } step)
            throw McpToolException.Invalid("text", "reply is for a workflow step a person is talking to; answer other tasks in settle's reply.");
        var turn = new AddConversationTurnRequest { Text = input.Text, ArtifactRefs = input.ArtifactRefs ?? [] };
        if (JobArtifactSchemas.Validate(turn) is { Count: > 0 } errors)
            throw McpToolException.Invalid(errors[0].Field, string.Join("\n", errors.Select(e => $"{e.Field}: {e.Message}")));
        JobArtifactsClient.Scan(input.Text, "text");
        return await ArtifactClient.AddTurnAsync(step.JobId, step.StepId, turn, ct);
    }

    /// <summary>
    /// For a runner's task settling: records settle's <c>artifact</c> argument, then makes sure a step that must produce
    /// artifacts has them before it may succeed. A missing design or document is built from the reply's prose (labelled
    /// as prose) unless the reply carries a private output; any other missing kind refuses the settle, so the agent can
    /// add it while it still runs.
    /// </summary>
    private async Task RecordSettleArtifactsAsync(SettleInput input, string? outcome, bool runnerTask, CancellationToken ct)
    {
        var supported = input.Artifact is not null || Delivery?.StepContext?.RequiredArtifacts is { Count: > 0 }
            ? await ArtifactsSupportedAsync(ct) : false;
        if (input.Artifact is { } artifact)
        {
            if (!supported) throw new McpToolException(new McpError { Code = McpErrorCodes.Unsupported, Message = ArtifactsUnavailable, Field = "artifact" });
            if (!runnerTask || BoundDeliveryId is null)
                throw McpToolException.Invalid("artifact", "settle records an artifact only for the task the runner started you for; use add_artifact.");
            await AddArtifactAsync(artifact, "artifact.", null, ct);
        }
        if (!supported || !runnerTask || Delivery?.StepContext is not { RequiredArtifacts: { Count: > 0 } required } step
            || input.Result.Status != SettleStatus.Succeeded || outcome == StepOutcomes.NeedsInput)
            return;

        var missing = required.Where(kind => !_artifacts.Has(kind)).Distinct(StringComparer.Ordinal).ToList();
        var reply = input.Reply;
        var prose = string.Join("\n\n", new[] { reply?.Summary, reply?.Details }.Where(text => !string.IsNullOrWhiteSpace(text)));
        var privateOutput = input.Result.Outputs?.Values.Any(value => value is null or { ValueKind: JsonValueKind.Null }) == true;
        foreach (var kind in missing.Where(kind => JobArtifactKinds.ProseAllowed.Contains(kind)).ToList())
        {
            if (prose.Length == 0 || privateOutput) break;
            var title = string.IsNullOrWhiteSpace(step.StepName) ? kind : step.StepName.Trim();
            var summary = reply?.Summary?.Trim();
            await AddArtifactAsync(new AddArtifactInput
            {
                Kind = kind,
                Title = title.Length <= JobArtifactSchemas.MaxTitleLength ? title : title[..JobArtifactSchemas.MaxTitleLength],
                Summary = summary is { Length: > JobArtifactSchemas.MaxSummaryLength } ? summary[..JobArtifactSchemas.MaxSummaryLength] : summary,
                Body = prose,
            }, "artifact.", ArtifactOrigins.Prose, ct);
            missing.Remove(kind);
        }
        if (missing.Count > 0)
            throw McpToolException.Invalid("artifact",
                $"This step must record {string.Join(" and ", missing.Select(kind => "a " + kind))} before it can succeed. " +
                $"Call add_artifact with kind {missing[0]} (or pass it as settle's artifact), then settle again.");
    }

    /// <summary>Refuses <c>jobId</c> on a send to a service that can't bind it, rather than dropping it silently.</summary>
    private async Task RequireJobBindingAsync(IEnumerable<(string? JobId, string Field)> jobs, CancellationToken ct)
    {
        var first = jobs.FirstOrDefault(job => job.JobId is not null);
        if (first.JobId is null || await ArtifactsSupportedAsync(ct)) return;
        throw McpToolException.Invalid(first.Field, ArtifactsUnavailable + " Send without jobId.");
    }
}
