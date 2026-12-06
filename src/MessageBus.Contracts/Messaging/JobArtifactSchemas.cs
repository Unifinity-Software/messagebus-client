using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MessageBus.Contracts.Messaging;

/// <summary>
/// The shape and limits of job artifacts, checked the same way by the runner (before it uploads anything) and the
/// service (before it stores anything). Each check returns every problem it finds, up to <see cref="MaxErrors"/>, with
/// the JSON path at fault, so an agent can fix them in one go. Properties a check doesn't know are ignored, as
/// everywhere in the protocol.
/// </summary>
public static class JobArtifactSchemas
{
    /// <summary>The data shape version this protocol defines.</summary>
    public const int CurrentSchema = 1;

    /// <summary>Longest <see cref="JobArtifact.Title"/>, finding or task title, in characters.</summary>
    public const int MaxTitleLength = 200;

    /// <summary>Longest <see cref="JobArtifact.Summary"/>, in characters.</summary>
    public const int MaxSummaryLength = 2000;

    /// <summary>Largest <see cref="JobArtifact.Data"/>, in UTF-8 bytes of its JSON.</summary>
    public const int MaxDataBytes = 256 * 1024;

    /// <summary>Largest design or document body, in UTF-8 bytes.</summary>
    public const int MaxBodyBytes = 200 * 1024;

    /// <summary>Most findings, resolutions, tasks, failures or item updates in one artifact or call.</summary>
    public const int MaxListItems = 300;

    /// <summary>Most decisions in a design.</summary>
    public const int MaxDecisions = 100;

    /// <summary>Most open questions in a design.</summary>
    public const int MaxOpenQuestions = 100;

    /// <summary>Most commands in a test report.</summary>
    public const int MaxCommands = 100;

    /// <summary>Most files attached to one artifact.</summary>
    public const int MaxFiles = 20;

    /// <summary>Longest free text (a finding's detail, a decision's reasoning, an answer), in characters.</summary>
    public const int MaxTextLength = 8000;

    /// <summary>Longest item note, in characters.</summary>
    public const int MaxNoteLength = 2000;

    /// <summary>Longest item id (<c>F1</c>, <c>T3</c>, <c>Q2</c>), in characters.</summary>
    public const int MaxItemIdLength = 40;

    /// <summary>Largest conversation turn, in UTF-8 bytes.</summary>
    public const int MaxTurnBytes = 16 * 1024;

    /// <summary>Most artifacts one conversation turn can refer to.</summary>
    public const int MaxTurnArtifactRefs = 20;

    /// <summary>Most problems one check reports.</summary>
    public const int MaxErrors = 20;

    private const int MaxRefLength = 100;
    private const int MaxPathLength = 1000;
    private const int MaxFilesPerTask = 100;

    /// <summary>
    /// Reads an artifact's data: a JSON object, or a string holding one (some agents can only pass strings).
    /// False for anything else, including absent data.
    /// </summary>
    /// <param name="data">The data as sent.</param>
    /// <param name="value">The data object.</param>
    public static bool TryReadData(JsonElement? data, out JsonElement value)
    {
        value = default;
        if (data is not { } element) return false;
        if (element.ValueKind == JsonValueKind.Object)
        {
            value = element;
            return true;
        }
        if (element.ValueKind != JsonValueKind.String) return false;
        try
        {
            using var document = JsonDocument.Parse(element.GetString()!);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            value = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Checks a request to create an artifact: kind, title, data for the kind, files and limits.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The problems found, empty when it is valid. Paths are relative to the request (<c>data.findings[0].title</c>).</returns>
    public static IReadOnlyList<ArtifactFieldError> Validate(CreateJobArtifactRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var check = new Checker();
        var known = JobArtifactKinds.All.Contains(request.Kind);
        if (!known) check.Fail("kind", $"Must be one of {string.Join(", ", JobArtifactKinds.All)}.");
        check.Text("title", request.Title, required: true, MaxTitleLength);
        check.Text("summary", request.Summary, required: false, MaxSummaryLength);
        if (request.Schema is { } schema && schema != CurrentSchema) check.Fail("schema", $"Must be {CurrentSchema}.");
        if (request.Origin is { } origin)
        {
            if (origin != ArtifactOrigins.Structured && origin != ArtifactOrigins.Prose)
                check.Fail("origin", $"Must be {ArtifactOrigins.Structured} or {ArtifactOrigins.Prose}.");
            else if (origin == ArtifactOrigins.Prose && known && !JobArtifactKinds.ProseAllowed.Contains(request.Kind))
                check.Fail("origin", $"A {request.Kind} can't be written as prose; fill in its fields.");
        }
        if (request.Supersedes is { } supersedes) check.ArtifactId("supersedes", supersedes);

        var files = request.Files ?? [];
        if (files.Count > MaxFiles) check.Fail("files", $"At most {MaxFiles} files.");
        var exhibits = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Math.Min(files.Count, MaxFiles); i++)
        {
            var file = files[i];
            if (file is null) { check.Fail($"files[{i}]", "Must be an object."); continue; }
            if (check.Text($"files[{i}].exhibitId", file.ExhibitId, required: true, MaxRefLength) is { } id && !exhibits.Add(id))
                check.Fail($"files[{i}].exhibitId", $"{id} is listed twice.");
            check.Text($"files[{i}].caption", file.Caption, required: false, MaxTitleLength);
        }

        if (request.Data is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } && !TryReadData(request.Data, out _))
        {
            check.Fail("data", "Must be a JSON object, or a string holding one.");
            return check.Errors;
        }
        TryReadData(request.Data, out var data);
        var hasData = data.ValueKind == JsonValueKind.Object;
        if (hasData && Encoding.UTF8.GetByteCount(data.GetRawText()) > MaxDataBytes)
        {
            check.Fail("data", $"Is larger than {MaxDataBytes / 1024} KiB; attach long content as a file instead.");
            return check.Errors;
        }
        if (!known) return check.Errors;
        if (!hasData && request.Kind != JobArtifactKinds.Document)
        {
            check.Fail("data", $"A {request.Kind} needs its data.");
            return check.Errors;
        }
        switch (request.Kind)
        {
            case JobArtifactKinds.Review: Review(check, data, "data"); break;
            case JobArtifactKinds.Design: Design(check, data, "data"); break;
            case JobArtifactKinds.Plan: Plan(check, data, "data"); break;
            case JobArtifactKinds.TestReport: TestReport(check, data, "data"); break;
            case JobArtifactKinds.Document:
                var body = hasData ? check.String(data, "body", "data", required: false, MaxBodyBytes, bytes: true) : null;
                if (string.IsNullOrWhiteSpace(body) && files.Count == 0) check.Fail("data.body", "A document needs a body, files, or both.");
                break;
        }
        return check.Errors;
    }

    /// <summary>
    /// Checks item updates against an artifact: each id is one of its findings, tasks or questions, each status fits
    /// the item and the caller, and the fields each status needs are there.
    /// </summary>
    /// <param name="artifact">The artifact the items belong to.</param>
    /// <param name="updates">The updates.</param>
    /// <param name="byPerson">
    /// True for a person on the dashboard. False for any machine caller (an agent), which may only set a finding to
    /// <see cref="ItemStatuses.Fixed"/> or <see cref="ItemStatuses.WontFixProposed"/>, and must name the conversation turn
    /// an answer came from.
    /// </param>
    /// <returns>The problems found, empty when they are valid. Paths are relative to the request (<c>items[2].status</c>).</returns>
    public static IReadOnlyList<ArtifactFieldError> ValidateItemUpdates(JobArtifact artifact, IReadOnlyList<ItemUpdate> updates, bool byPerson)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(updates);
        var check = new Checker();
        var items = Items(artifact);
        if (items.Count == 0)
        {
            check.Fail("items", $"This {artifact.Kind} has no findings, tasks or questions to update.");
            return check.Errors;
        }
        if (updates.Count == 0) check.Fail("items", "List at least one item.");
        if (updates.Count > MaxListItems) check.Fail("items", $"At most {MaxListItems} items per call.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Math.Min(updates.Count, MaxListItems) && !check.Full; i++)
        {
            var path = $"items[{i}]";
            var update = updates[i];
            if (update is null) { check.Fail(path, "Must be an object."); continue; }
            if (check.Text($"{path}.id", update.Id, required: true, MaxItemIdLength) is not { } id) continue;
            if (!seen.Add(id)) { check.Fail($"{path}.id", $"{id} is listed twice."); continue; }
            if (!items.TryGetValue(id, out var item)) { check.Fail($"{path}.id", $"This artifact has no finding, task or question {id}."); continue; }
            if (check.Text($"{path}.status", update.Status, required: true, MaxItemIdLength) is not { } status) continue;

            IReadOnlyList<string> allowed = item switch
            {
                ItemKind.Finding => byPerson ? ItemStatuses.ForFindings : ItemStatuses.AgentFindingStatuses,
                ItemKind.Task => ItemStatuses.ForTasks,
                _ => byPerson ? ItemStatuses.ForQuestions : [ItemStatuses.Answered],
            };
            if (!allowed.Contains(status))
            {
                var what = item switch { ItemKind.Finding => "a finding", ItemKind.Task => "a task", _ => "a question" };
                var hint = item == ItemKind.Finding && !byPerson && status == ItemStatuses.WontFix
                    ? $" Propose it with {ItemStatuses.WontFixProposed} and a note; the next review or a person accepts it."
                    : "";
                check.Fail($"{path}.status", $"Must be one of {string.Join(", ", allowed)} for {what}.{hint}");
                continue;
            }
            if (update.FixedIn is not null && status != ItemStatuses.Fixed)
                check.Fail($"{path}.fixedIn", $"Only with {ItemStatuses.Fixed}.");
            check.Text($"{path}.fixedIn", update.FixedIn, required: false, MaxRefLength);
            check.Text($"{path}.note", update.Note, required: status == ItemStatuses.WontFixProposed, MaxNoteLength);
            var answered = status == ItemStatuses.Answered;
            if (!answered && update.Answer is not null) check.Fail($"{path}.answer", $"Only with {ItemStatuses.Answered}.");
            check.Text($"{path}.answer", update.Answer, required: answered, MaxTextLength);
            if (answered && !byPerson) check.Text($"{path}.fromTurn", update.FromTurn, required: true, MaxRefLength);
        }
        return check.Errors;
    }

    /// <summary>Checks a conversation turn: non-empty text within <see cref="MaxTurnBytes"/> and artifact ids.</summary>
    /// <param name="request">The turn.</param>
    /// <returns>The problems found, empty when it is valid.</returns>
    public static IReadOnlyList<ArtifactFieldError> Validate(AddConversationTurnRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var check = new Checker();
        check.Text("text", request.Text, required: true, MaxTurnBytes, bytes: true);
        var refs = request.ArtifactRefs ?? [];
        if (refs.Count > MaxTurnArtifactRefs) check.Fail("artifactRefs", $"At most {MaxTurnArtifactRefs} artifacts.");
        for (var i = 0; i < Math.Min(refs.Count, MaxTurnArtifactRefs); i++) check.ArtifactId($"artifactRefs[{i}]", refs[i]);
        return check.Errors;
    }

    private enum ItemKind { Finding, Task, Question }

    private static Dictionary<string, ItemKind> Items(JobArtifact artifact)
    {
        var items = new Dictionary<string, ItemKind>(StringComparer.Ordinal);
        if (!TryReadData(artifact.Data, out var data)) return items;
        void Add(string list, ItemKind kind)
        {
            if (!data.TryGetProperty(list, out var array) || array.ValueKind != JsonValueKind.Array) return;
            foreach (var item in array.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    items.TryAdd(id.GetString()!, kind);
        }
        switch (artifact.Kind)
        {
            case JobArtifactKinds.Review: Add("findings", ItemKind.Finding); break;
            case JobArtifactKinds.Plan: Add("tasks", ItemKind.Task); break;
            case JobArtifactKinds.Design: Add("tasks", ItemKind.Task); Add("openQuestions", ItemKind.Question); break;
        }
        return items;
    }

    private static void Review(Checker check, JsonElement data, string path)
    {
        check.String(data, "verdict", path, required: true, MaxItemIdLength, oneOf: [ReviewVerdicts.Approved, ReviewVerdicts.ChangesNeeded]);
        check.String(data, "commit", path, required: false, MaxRefLength);
        if (check.String(data, "subject", path, required: false, MaxRefLength) is { } subject) check.ArtifactId($"{path}.subject", subject);
        if (check.String(data, "previousReview", path, required: false, MaxRefLength) is { } previous) check.ArtifactId($"{path}.previousReview", previous);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (finding, at) in check.Objects(data, "findings", path, required: false, MaxListItems))
        {
            check.Id(finding, at, ids);
            check.Integer(finding, "line", at, required: false, min: 1);
            check.String(finding, "file", at, required: false, MaxPathLength);
            check.String(finding, "severity", at, required: true, MaxItemIdLength,
                oneOf: [FindingSeverities.Blocking, FindingSeverities.NonBlocking, FindingSeverities.Nit]);
            check.String(finding, "title", at, required: true, MaxTitleLength);
            check.String(finding, "detail", at, required: true, MaxTextLength);
            check.String(finding, "suggestion", at, required: false, MaxTextLength);
            check.String(finding, "carriesFrom", at, required: false, MaxItemIdLength);
        }
        var refs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (resolution, at) in check.Objects(data, "resolved", path, required: false, MaxListItems))
        {
            if (check.String(resolution, "findingRef", at, required: true, MaxItemIdLength) is { } finding && !refs.Add(finding))
                check.Fail($"{at}.findingRef", $"{finding} is resolved twice.");
            check.String(resolution, "disposition", at, required: true, MaxItemIdLength,
                oneOf: [ResolutionDispositions.FixedConfirmed, ResolutionDispositions.WontFixAccepted, ResolutionDispositions.Reopened]);
            check.String(resolution, "note", at, required: false, MaxNoteLength);
        }
    }

    private static void Design(Checker check, JsonElement data, string path)
    {
        check.String(data, "body", path, required: true, MaxBodyBytes, bytes: true);
        foreach (var (decision, at) in check.Objects(data, "decisions", path, required: false, MaxDecisions))
        {
            check.String(decision, "title", at, required: true, MaxTitleLength);
            check.String(decision, "choice", at, required: true, MaxTextLength);
            check.String(decision, "why", at, required: true, MaxTextLength);
            check.String(decision, "alternatives", at, required: false, MaxTextLength);
        }
        // Tasks and questions share one status row, so their ids must not collide.
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (question, at) in check.Objects(data, "openQuestions", path, required: false, MaxOpenQuestions))
        {
            check.Id(question, at, ids);
            check.String(question, "question", at, required: true, MaxTextLength);
            check.String(question, "recommendation", at, required: true, MaxTextLength);
            check.String(question, "answer", at, required: false, MaxTextLength);
            check.String(question, "answeredBy", at, required: false, MaxTitleLength);
        }
        Tasks(check, data, path, required: false, ids);
        check.Strings(data, "addresses", path, MaxListItems, MaxItemIdLength);
    }

    private static void Plan(Checker check, JsonElement data, string path) =>
        Tasks(check, data, path, required: true, new HashSet<string>(StringComparer.Ordinal));

    private static void Tasks(Checker check, JsonElement data, string path, bool required, HashSet<string> ids)
    {
        var tasks = check.Objects(data, "tasks", path, required, MaxListItems).ToList();
        if (required && tasks.Count == 0 && data.TryGetProperty("tasks", out var list) && list.ValueKind == JsonValueKind.Array)
            check.Fail($"{path}.tasks", "List at least one task.");
        var taskIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (task, at) in tasks)
        {
            if (check.Id(task, at, ids) is { } id) taskIds.Add(id);
            check.String(task, "title", at, required: true, MaxTitleLength);
            check.String(task, "role", at, required: false, MaxRefLength);
            check.Strings(task, "files", at, MaxFilesPerTask, MaxPathLength);
            check.Bool(task, "parallel", at);
            check.String(task, "size", at, required: false, MaxItemIdLength);
        }
        foreach (var (task, at) in tasks)
        {
            var self = task.TryGetProperty("id", out var own) && own.ValueKind == JsonValueKind.String ? own.GetString() : null;
            var dependsOn = check.Strings(task, "dependsOn", at, MaxListItems, MaxItemIdLength);
            for (var i = 0; i < dependsOn.Count; i++)
            {
                if (dependsOn[i] == self) check.Fail($"{at}.dependsOn[{i}]", "A task can't depend on itself.");
                else if (!taskIds.Contains(dependsOn[i])) check.Fail($"{at}.dependsOn[{i}]", $"No task {dependsOn[i]} in this list.");
            }
        }
    }

    private static void TestReport(Checker check, JsonElement data, string path)
    {
        check.String(data, "commit", path, required: false, MaxRefLength);
        foreach (var (command, at) in check.Objects(data, "commands", path, required: false, MaxCommands))
        {
            check.String(command, "command", at, required: true, MaxNoteLength);
            check.Integer(command, "exitCode", at, required: true, min: int.MinValue);
            check.Number(command, "durationSeconds", at, required: false);
        }
        check.Integer(data, "passed", path, required: true, min: 0);
        check.Integer(data, "failed", path, required: true, min: 0);
        check.Integer(data, "skipped", path, required: true, min: 0);
        foreach (var (failure, at) in check.Objects(data, "failures", path, required: false, MaxListItems))
        {
            check.String(failure, "name", at, required: true, MaxPathLength);
            check.String(failure, "message", at, required: false, MaxTextLength);
        }
    }

    /// <summary>Collects problems with their paths, stopping at <see cref="MaxErrors"/>.</summary>
    private sealed class Checker
    {
        private readonly List<ArtifactFieldError> _errors = [];

        public IReadOnlyList<ArtifactFieldError> Errors => _errors;

        public bool Full => _errors.Count >= MaxErrors;

        public void Fail(string field, string message)
        {
            if (!Full) _errors.Add(new ArtifactFieldError { Field = field, Message = message });
        }

        /// <summary>A text value already read off a typed request.</summary>
        public string? Text(string field, string? value, bool required, int max, bool bytes = false)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                if (required) Fail(field, "Is required.");
                return null;
            }
            if ((bytes ? Encoding.UTF8.GetByteCount(value) : value.Length) > max)
            {
                Fail(field, bytes ? $"Is longer than {max / 1024} KiB." : $"Is longer than {max} characters.");
                return null;
            }
            return value;
        }

        public void ArtifactId(string field, string value)
        {
            if (!value.StartsWith("art_", StringComparison.Ordinal) || value.Length > MaxRefLength)
                Fail(field, "Must be an artifact id (art_…).");
        }

        public string? String(JsonElement parent, string name, string path, bool required, int max, bool bytes = false,
            IReadOnlyList<string>? oneOf = null)
        {
            var field = $"{path}.{name}";
            if (!Present(parent, name, out var value))
            {
                if (required) Fail(field, "Is required.");
                return null;
            }
            if (value.ValueKind != JsonValueKind.String)
            {
                Fail(field, "Must be text.");
                return null;
            }
            var text = Text(field, value.GetString(), required, max, bytes);
            if (text is not null && oneOf is not null && !oneOf.Contains(text))
            {
                Fail(field, $"Must be one of {string.Join(", ", oneOf)}.");
                return null;
            }
            return text;
        }

        public string? Id(JsonElement item, string path, HashSet<string> ids)
        {
            if (String(item, "id", path, required: true, MaxItemIdLength) is not { } id) return null;
            if (!id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                Fail($"{path}.id", "Use letters, digits, '-', '_' or '.', such as F1 or T3.");
                return null;
            }
            if (!ids.Add(id))
            {
                Fail($"{path}.id", $"{id} is used twice.");
                return null;
            }
            return id;
        }

        public void Integer(JsonElement parent, string name, string path, bool required, int min)
        {
            var field = $"{path}.{name}";
            if (!Present(parent, name, out var value))
            {
                if (required) Fail(field, "Is required.");
                return;
            }
            var number = 0;
            var ok = value.ValueKind == JsonValueKind.Number ? value.TryGetInt32(out number)
                : value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
            if (!ok) Fail(field, "Must be a whole number.");
            else if (number < min) Fail(field, $"Must be at least {min}.");
        }

        public void Number(JsonElement parent, string name, string path, bool required)
        {
            var field = $"{path}.{name}";
            if (!Present(parent, name, out var value))
            {
                if (required) Fail(field, "Is required.");
                return;
            }
            var number = 0d;
            var ok = value.ValueKind == JsonValueKind.Number ? value.TryGetDouble(out number)
                : value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
            if (!ok || !double.IsFinite(number)) Fail(field, "Must be a number.");
            else if (number < 0) Fail(field, "Must be at least 0.");
        }

        public void Bool(JsonElement parent, string name, string path)
        {
            if (Present(parent, name, out var value) && value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                Fail($"{path}.{name}", "Must be true or false.");
        }

        public IEnumerable<(JsonElement Item, string Path)> Objects(JsonElement parent, string name, string path, bool required, int max)
        {
            var field = $"{path}.{name}";
            if (!Present(parent, name, out var value))
            {
                if (required) Fail(field, "Is required.");
                yield break;
            }
            if (value.ValueKind != JsonValueKind.Array)
            {
                Fail(field, "Must be a list.");
                yield break;
            }
            var count = value.GetArrayLength();
            if (count > max)
            {
                Fail(field, $"Has {count} entries; at most {max}.");
                yield break;
            }
            var i = 0;
            foreach (var item in value.EnumerateArray())
            {
                if (Full) yield break;
                var at = $"{field}[{i++}]";
                if (item.ValueKind != JsonValueKind.Object) Fail(at, "Must be an object.");
                else yield return (item, at);
            }
        }

        public List<string> Strings(JsonElement parent, string name, string path, int max, int maxLength)
        {
            var field = $"{path}.{name}";
            var result = new List<string>();
            if (!Present(parent, name, out var value)) return result;
            if (value.ValueKind != JsonValueKind.Array)
            {
                Fail(field, "Must be a list of text.");
                return result;
            }
            if (value.GetArrayLength() > max)
            {
                Fail(field, $"Has {value.GetArrayLength()} entries; at most {max}.");
                return result;
            }
            var i = 0;
            foreach (var item in value.EnumerateArray())
            {
                var at = $"{field}[{i++}]";
                if (item.ValueKind != JsonValueKind.String) Fail(at, "Must be text.");
                else if (Text(at, item.GetString(), required: true, maxLength) is { } text) result.Add(text);
            }
            return result;
        }

        private static bool Present(JsonElement parent, string name, out JsonElement value) =>
            parent.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;
    }
}
