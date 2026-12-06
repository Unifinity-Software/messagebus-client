using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using MessageBus.Contracts.Http;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Crypto;

namespace MessageBus.Mcp;

/// <summary>
/// The job artifact, job-level exhibit and step conversation routes (<see cref="WorkflowCapabilities.JobArtifacts"/>,
/// <see cref="WorkflowCapabilities.StepConversations"/>), signed as this machine. A runner's task sends its delivery in
/// <see cref="MbusHeaders.Delivery"/>, which is what lets the service admit it; a job's coordinator sends none.
/// </summary>
/// <param name="http">The service, authenticated as this machine.</param>
/// <param name="workspaceId">The workspace.</param>
/// <param name="deliveryId">The runner's task, or null for the job's coordinator.</param>
internal sealed class JobArtifactsClient(HttpClient http, string workspaceId, string? deliveryId)
{
    internal const string NotFound = "That job or artifact wasn't found, or this task can't use it.";

    public Task<JobArtifactView> CreateAsync(string jobId, CreateJobArtifactRequest request, string fieldPrefix, CancellationToken ct) =>
        SendAsync<JobArtifactView>(HttpMethod.Post, Route(ApiRoutes.JobArtifacts, jobId), Json(request), null, fieldPrefix, ct)!;

    public Task<JobArtifactList> ListAsync(string jobId, string? stepId, string? kind, int? round, CancellationToken ct)
    {
        var query = new List<string>();
        if (stepId is not null) query.Add("stepId=" + Uri.EscapeDataString(stepId));
        if (kind is not null) query.Add("kind=" + Uri.EscapeDataString(kind));
        if (round is not null) query.Add("round=" + round.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var route = Route(ApiRoutes.JobArtifacts, jobId) + (query.Count > 0 ? "?" + string.Join('&', query) : "");
        return SendAsync<JobArtifactList>(HttpMethod.Get, route, null, null, "", ct)!;
    }

    public Task<JobArtifactView> ReadAsync(string jobId, string artifactId, CancellationToken ct) =>
        SendAsync<JobArtifactView>(HttpMethod.Get, Route(ApiRoutes.JobArtifact, jobId, artifactId), null, null, "", ct)!;

    /// <summary>The updated artifact, or null when another writer changed its items first (409).</summary>
    public Task<JobArtifactView?> UpdateItemsAsync(string jobId, string artifactId, IReadOnlyList<ItemUpdate> items, string? etag, CancellationToken ct) =>
        SendAsync<JobArtifactView>(HttpMethod.Post, Route(ApiRoutes.JobArtifactItems, jobId, artifactId),
            Json(new UpdateArtifactItemsRequest { Items = items }), etag, "", ct, conflictIsNull: true);

    public Task<ConversationTurnList> ReadConversationAsync(string jobId, string stepId, CancellationToken ct) =>
        SendAsync<ConversationTurnList>(HttpMethod.Get, Route(ApiRoutes.StepConversation, jobId, stepId: stepId), null, null, "", ct)!;

    public Task<ConversationTurn> AddTurnAsync(string jobId, string stepId, AddConversationTurnRequest turn, CancellationToken ct) =>
        SendAsync<ConversationTurn>(HttpMethod.Post, Route(ApiRoutes.StepConversation, jobId, stepId: stepId), Json(turn), null, "", ct)!;

    /// <summary>Uploads one file for an artifact through the job-level exhibit route; returns the exhibit id.</summary>
    public async Task<string> UploadAsync(string jobId, Stream content, string name, string mediaType, string kind, string? caption,
        int? round, CancellationToken ct)
    {
        var metadata = new JsonObject
        {
            ["round"] = round, ["kind"] = kind, ["name"] = name, ["caption"] = caption,
            ["mediaType"] = mediaType, ["size"] = content.Length, ["locked"] = false,
        };
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(metadata.ToJsonString(), Encoding.UTF8, "application/json"), "exhibit");
        var file = new StreamContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(file, "content", name);
        using var request = new HttpRequestMessage(HttpMethod.Post, Route(ApiRoutes.JobExhibits, jobId)) { Content = multipart };
        if (deliveryId is not null) request.Headers.TryAddWithoutValidation(MbusHeaders.Delivery, deliveryId);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Post, "", ct).ConfigureAwait(false);
        using var stored = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return stored.RootElement.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } value
            ? value
            : throw new McpToolException(new McpError { Code = McpErrorCodes.Internal, Message = "The service returned no exhibit id." });
    }

    private string Route(string template, string jobId, string? artifactId = null, string? stepId = null)
    {
        var route = template.Replace("{workspaceId}", Uri.EscapeDataString(workspaceId), StringComparison.Ordinal)
            .Replace("{jobId}", Uri.EscapeDataString(jobId), StringComparison.Ordinal);
        if (artifactId is not null) route = route.Replace("{artifactId}", Uri.EscapeDataString(artifactId), StringComparison.Ordinal);
        if (stepId is not null) route = route.Replace("{stepId}", Uri.EscapeDataString(stepId), StringComparison.Ordinal);
        return route.TrimStart('/');
    }

    private static StringContent Json<T>(T value) =>
        new(JsonSerializer.Serialize(value, (JsonTypeInfo<T>)MessageBusJson.Options.GetTypeInfo(typeof(T))), Encoding.UTF8, "application/json");

    private async Task<T?> SendAsync<T>(HttpMethod method, string route, HttpContent? content, string? etag, string fieldPrefix,
        CancellationToken ct, bool conflictIsNull = false) where T : class
    {
        using var request = new HttpRequestMessage(method, route) { Content = content };
        if (deliveryId is not null) request.Headers.TryAddWithoutValidation(MbusHeaders.Delivery, deliveryId);
        if (etag is not null) request.Headers.TryAddWithoutValidation("If-Match", etag);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (conflictIsNull && response.StatusCode == HttpStatusCode.Conflict) return null;
        await EnsureSuccessAsync(response, method, fieldPrefix, ct).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync((JsonTypeInfo<T>)MessageBusJson.Options.GetTypeInfo(typeof(T)), ct).ConfigureAwait(false)
            ?? throw new McpToolException(new McpError { Code = McpErrorCodes.Internal, Message = "The service returned an empty result." });
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, HttpMethod method, string fieldPrefix, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var (message, field) = await LocalTools.ServiceErrorAsync(response, ct).ConfigureAwait(false);
        throw new McpToolException(new McpError
        {
            Code = response.StatusCode switch
            {
                HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => McpErrorCodes.InvalidInput,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => McpErrorCodes.Forbidden,
                HttpStatusCode.NotFound => McpErrorCodes.NotFound,
                HttpStatusCode.Conflict => McpErrorCodes.Conflict,
                HttpStatusCode.RequestEntityTooLarge => McpErrorCodes.TooLarge,
                HttpStatusCode.TooManyRequests => McpErrorCodes.LimitReached,
                _ => McpErrorCodes.Unavailable,
            },
            Message = message ?? (response.StatusCode == HttpStatusCode.NotFound ? NotFound : $"The job artifact endpoint returned HTTP {(int)response.StatusCode}."),
            // The service's paths are relative to the request; the caller's argument name goes in front.
            Field = field is null ? null : fieldPrefix + field,
            Retryable = response.StatusCode == HttpStatusCode.TooManyRequests || method == HttpMethod.Get && (int)response.StatusCode >= 500,
        });
    }

    /// <summary>Refuses text that looks like it holds a secret, naming where it is.</summary>
    internal static void Scan(string? text, string field)
    {
        var findings = SecretScanner.Scan(text);
        if (findings.Count > 0)
            throw McpToolException.Invalid(field, $"This looks like it holds a secret ({string.Join(", ", findings.Select(f => f.Kind).Distinct())}). " +
                "Take it out and call again; never put credentials in job records.");
    }

    /// <summary>Scans every string (and property name) in <paramref name="value"/>, naming the first that holds a secret by its JSON path.</summary>
    internal static void Scan(JsonElement value, string path)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                Scan(value.GetString(), path);
                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    Scan(property.Name, path);
                    Scan(property.Value, path.Length == 0 ? property.Name : $"{path}.{property.Name}");
                }
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in value.EnumerateArray()) Scan(item, $"{path}[{i++}]");
                break;
        }
    }

    /// <summary>Scans a file's text (anything that doesn't look binary) for secrets, leaving the stream at its start.</summary>
    internal static async Task ScanFileAsync(Stream file, string mediaType, string field, CancellationToken ct)
    {
        var sample = new byte[4096];
        var count = await file.ReadAsync(sample, ct).ConfigureAwait(false);
        file.Position = 0;
        var text = IsText(mediaType)
            || (count >= 2 && ((sample[0] == 0xff && sample[1] == 0xfe) || (sample[0] == 0xfe && sample[1] == 0xff)))
            || !sample.AsSpan(0, count).ContainsAnyInRange((byte)0, (byte)8)
                && !sample.AsSpan(0, count).ContainsAnyInRange((byte)14, (byte)31);
        if (text)
        {
            using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            Scan(await reader.ReadToEndAsync(ct).ConfigureAwait(false), field);
        }
        file.Position = 0;
    }

    internal static bool IsText(string mediaType) => mediaType.StartsWith("text/", StringComparison.Ordinal)
        || mediaType is "application/json" or "application/xml" or "image/svg+xml";

    /// <summary>An exhibit kind for a file the service shows in an artifact, by its media type.</summary>
    internal static string ExhibitKind(string mediaType) => mediaType switch
    {
        "image/svg+xml" => "diagram",
        "application/zip" => "trace",
        _ when mediaType.StartsWith("image/", StringComparison.Ordinal) => "screenshot",
        _ when mediaType.StartsWith("video/", StringComparison.Ordinal) => "video",
        _ when mediaType.StartsWith("text/", StringComparison.Ordinal) || mediaType == "application/pdf" => "document",
        _ => "file",
    };

    /// <summary>A stable key for one artifact request, so a repeated call (a retried settle) doesn't record it twice.</summary>
    internal static string Key(string jobId, AddArtifactInput input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(jobId + "\n" + MessageBusJson.Serialize(input with { JobId = null }))));
}

/// <summary>
/// The artifacts one run (or one session) recorded: their refs for settle, their kinds for a step's required
/// artifacts, and each request's key, so a repeated call returns the first result. Shared by every connection to the
/// run's tools.
/// </summary>
internal sealed class RunArtifacts
{
    private readonly object _gate = new();
    private readonly List<(string Kind, Ref Ref)> _recorded = [];
    private readonly Dictionary<string, AddArtifactResult> _byKey = new(StringComparer.Ordinal);

    public IReadOnlyList<Ref> References { get { lock (_gate) return [.. _recorded.Select(r => r.Ref)]; } }

    public bool Has(string kind) { lock (_gate) return _recorded.Any(r => r.Kind == kind); }

    public AddArtifactResult? Find(string key) { lock (_gate) return _byKey.GetValueOrDefault(key); }

    public void Add(AddArtifactResult result, string? key = null)
    {
        lock (_gate)
        {
            if (!_recorded.Any(r => r.Ref.Id == result.Id))
                _recorded.Add((result.Kind, new Ref { Kind = RefKinds.Artifact, Id = result.Id, Title = result.Title }));
            if (key is not null) _byKey[key] = result;
        }
    }
}
