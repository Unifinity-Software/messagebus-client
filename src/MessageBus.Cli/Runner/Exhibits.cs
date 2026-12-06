using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Mcp;

namespace MessageBus.Cli.Runner;

/// <summary>Uploads a workflow step's exhibits and keeps the references for its settlement.</summary>
/// <param name="http">The service client authenticated with the runner's machine credentials.</param>
/// <param name="workspaceId">The workspace containing the job.</param>
/// <param name="step">Trusted context from the delivered task.</param>
/// <param name="workingDirectory">The run's working folder; exhibit paths must stay inside it.</param>
/// <param name="workspaceKey">Resolves the current, trusted workspace encryption key when needed.</param>
/// <param name="tempDirectory">The runner's scratch folder for sealed streams.</param>
public sealed class Exhibits(HttpClient http, string workspaceId, StepContext step, string workingDirectory,
    Func<CancellationToken, Task<PublicKeyInfo>> workspaceKey, string tempDirectory)
{
    private readonly List<Ref> _references = [];
    private readonly Dictionary<(string Hash, bool MarkedResult), Ref> _documents = [];
    private const int DocumentHashLimit = 1024 * 1024;
    private const string InvalidNameCharacters = "<>:\"/\\|?*";

    private string ResultName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(step.StepName)) return "result.md";
            var name = string.Concat(step.StepName.Select(c => char.IsControl(c) || InvalidNameCharacters.Contains(c) ? '_' : c))
                .TrimEnd(' ', '.');
            return name.Length == 0 ? "result.md" : name + ".md";
        }
    }
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
        { "document", "diagram", "plan", "screenshot", "video", "trace", "file" };

    /// <summary>The successfully uploaded exhibits to include in the step's settle refs.</summary>
    public IReadOnlyList<Ref> References { get { lock (_references) return _references.ToArray(); } }

    /// <summary>
    /// The agent's task, when the agent's own <c>add_exhibit</c> calls come through here: with
    /// <see cref="WorkflowCapabilities.JobArtifacts"/>, a document, plan, diagram or other file becomes a document
    /// artifact holding it, recorded in <see cref="Artifacts"/>. Null for a runner action's folder pickup.
    /// </summary>
    internal string? DeliveryId { get; init; }

    /// <summary>Where artifacts made from exhibits are recorded for the run's settle.</summary>
    internal RunArtifacts? Artifacts { get; init; }

    internal static Exhibits? Create(LocalServerOptions options, StepContext? step, string workingDirectory) =>
        step is null ? null : new Exhibits(options.Http, options.WorkspaceId!, step, workingDirectory, async ct =>
        {
            using var keys = new MachineKeys(options.Http, options.WorkspaceId!, options.MachineId,
                options.ConfigDirectory, options.Log, options.Time, options.MachineKeyPem);
            return await keys.RecipientAsync(null, ct).ConfigureAwait(false);
        }, options.TempDirectory!)
        {
            DeliveryId = options.Delivery is { } delivery ? options.Scope?.DeliveryId ?? delivery.DeliveryId : null,
            Artifacts = options.Artifacts,
        };

    /// <summary>Whether the service keeps job artifacts, which replace the runner's result document.</summary>
    internal Task<bool> JobArtifactsAsync(CancellationToken ct) => TargetCapabilities.SupportsAsync(http, WorkflowCapabilities.JobArtifacts, ct);

    /// <summary>Uploads one file immediately, returning its stored id and display metadata.</summary>
    public async Task<Ref> UploadAsync(string path, string? caption = null, string? kind = null, CancellationToken ct = default)
    {
        // Before the file is touched, so a wrong kind is reported as such whether or not the file can be read.
        CheckKind(kind);
        var full = Path.GetFullPath(path, workingDirectory);
        if (!RunToolScope.IsInside(workingDirectory, full))
            throw McpToolException.Invalid("path", "Exhibits must be inside the run's working folder, without symbolic links or junctions.");
        if (!File.Exists(full)) throw McpToolException.Invalid("path", "The exhibit file does not exist.");
        await using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var name = Path.GetFileName(full);
        return await UploadAsync(file, name, MediaTypeOf(name), caption, kind, runnerResult: false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads text the agent passed directly (it may not be able to write files), as a document called
    /// <paramref name="name"/>, with the same scanning, sealing and reuse as a file.
    /// </summary>
    public async Task<Ref> UploadTextAsync(string content, string name, string? caption = null, string? kind = null, CancellationToken ct = default)
    {
        CheckKind(kind);
        if (string.IsNullOrWhiteSpace(content)) throw McpToolException.Invalid("content", "Give the document's text.");
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name != name.Trim() || name.EndsWith('.')
            || name.Any(c => char.IsControl(c) || InvalidNameCharacters.Contains(c)))
            throw McpToolException.Invalid("name", "Give content a plain file name whose extension says what it is, such as design.md.");
        // The name's extension sets the media type; text under a name nothing recognises is plain text.
        var mediaType = MediaTypeOf(name);
        if (mediaType == MediaTypes.Binary) mediaType = "text/plain";
        else if (!IsTextMediaType(mediaType))
            throw McpToolException.Invalid("name", $"content is text, so it can't be a {Path.GetExtension(name)} file. Use a text extension such as .md, .txt, .json or .svg, or give the file's path instead.");
        using var text = new MemoryStream(Encoding.UTF8.GetBytes(content), writable: false);
        return await UploadAsync(text, name, mediaType, caption, kind, runnerResult: false, ct).ConfigureAwait(false);
    }

    internal async Task<Ref> UploadResultAsync(string markdown, CancellationToken ct)
    {
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(markdown), writable: false);
        var name = ResultName;
        return await UploadAsync(content, name, MediaTypeOf(name), step.StepName, "document", runnerResult: true, ct).ConfigureAwait(false);
    }

    private static string MediaTypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mp4" => "video/mp4", ".webm" => "video/webm", _ => MediaTypes.ForFileName(name),
    };

    private static void CheckKind(string? kind)
    {
        if (kind is not null && !Kinds.Contains(kind))
            throw McpToolException.Invalid("kind", "Use document, diagram, plan, screenshot, video, trace or file.");
    }

    private async Task<Ref> UploadAsync(Stream file, string name, string mediaType, string? caption, string? kind, bool runnerResult, CancellationToken ct)
    {
        kind ??= mediaType switch
        {
            "image/svg+xml" => "diagram", "application/zip" => "trace",
            _ when mediaType.StartsWith("image/", StringComparison.Ordinal) => "screenshot",
            _ when mediaType.StartsWith("video/", StringComparison.Ordinal) => "video",
            _ when mediaType.StartsWith("text/", StringComparison.Ordinal) || mediaType == "application/pdf" => "document",
            _ => "file",
        };

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var markedResult = runnerResult && await TargetCapabilities.SupportsAsync(http, WorkflowCapabilities.RunnerResultExhibits, ct).ConfigureAwait(false);
            string? hash = null;
            if (file.Length <= DocumentHashLimit && IsTextMediaType(mediaType))
            {
                using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                var text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                var normalized = text.ReplaceLineEndings("\n").TrimEnd();
                hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
                file.Position = 0;
                if (runnerResult && _documents.TryGetValue((hash, markedResult), out var existing)) return existing;
            }
            Scan(name, "name");
            Scan(caption, "caption");
            await ScanFileAsync(file, mediaType, ct).ConfigureAwait(false);
            if (!await TargetCapabilities.SupportsWorkflowsAsync(http, ct).ConfigureAwait(false))
                throw McpToolException.Unavailable("The service does not support workflow exhibits.");
            // A service with job artifacts keeps exhibits as job data and no longer sends keepExhibitsLocked, so a
            // flag that still arrives seals the file only for a service without them.
#pragma warning disable CS0618
            var locked = step.KeepExhibitsLocked == true && !await JobArtifactsAsync(ct).ConfigureAwait(false);
#pragma warning restore CS0618
            if (!runnerResult && !locked && DeliveryId is { } deliveryId && kind is "document" or "plan" or "diagram" or "file"
                && await JobArtifactsAsync(ct).ConfigureAwait(false))
                return await DocumentArtifactAsync(deliveryId, file, name, mediaType, caption, kind, ct).ConfigureAwait(false);
            // Sealing uses scratch storage, never an in-memory copy of a potentially large recording.
            await using var sealedFile = locked ? new FileStream(Path.Combine(tempDirectory, "exhibit-" + Guid.NewGuid().ToString("N")),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose) : null;
            HttpContent content;
            if (sealedFile is not null)
            {
                var sealedResult = await MessageCrypto.SealAsync(file, sealedFile, await workspaceKey(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                sealedFile.Position = 0;
                var prefix = Encoding.UTF8.GetBytes("mbus-sealed-exhibit/1\n" + MessageBusJson.Serialize(sealedResult.Encryption) + "\n");
                content = new SealedContent(prefix, sealedFile);
            }
            else content = new StreamContent(file);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var metadata = new JsonObject
            {
                ["round"] = step.Round, ["kind"] = kind, ["name"] = name, ["caption"] = caption,
                ["mediaType"] = mediaType, ["size"] = file.Length, ["locked"] = locked,
            };
            if (markedResult) metadata["result"] = true;
            using var multipart = new MultipartFormDataContent();
            multipart.Add(new StringContent(metadata.ToJsonString(), Encoding.UTF8, "application/json"), "exhibit");
            multipart.Add(content, "content", name);
            var route = $"api/w/{Uri.EscapeDataString(workspaceId)}/jobs/{Uri.EscapeDataString(step.JobId)}/steps/{Uri.EscapeDataString(step.StepId)}/exhibits";
            using var response = await http.PostAsync(route, multipart, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw Refusal(response.StatusCode, body);
            using var stored = JsonDocument.Parse(body);
            var id = stored.RootElement.GetProperty("id").GetString();
            if (string.IsNullOrWhiteSpace(id)) throw new JsonException("The service returned no exhibit id.");
            var reference = new Ref { Kind = RefKinds.Exhibit, Id = id,
                Exhibit = new ExhibitRef { Name = name, MediaType = mediaType, Size = file.Length, Caption = caption, Result = markedResult ? true : null } };
            lock (_references) _references.Add(reference);
            if (hash is not null) _documents.TryAdd((hash, markedResult), reference);
            return reference;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// A document, plan, diagram or other file the agent attached, kept as a document artifact holding it (job data,
    /// like the artifact): uploaded through the job-level exhibit route under the task's delivery, then attached.
    /// Recordings, traces and screenshots stay plain step exhibits.
    /// </summary>
    private async Task<Ref> DocumentArtifactAsync(string deliveryId, Stream file, string name, string mediaType, string? caption, string kind, CancellationToken ct)
    {
        var title = (string.IsNullOrWhiteSpace(caption) ? name : caption).Trim();
        if (title.Length > JobArtifactSchemas.MaxTitleLength) title = title[..JobArtifactSchemas.MaxTitleLength];
        var client = new JobArtifactsClient(http, workspaceId, deliveryId);
        var exhibitId = await client.UploadAsync(step.JobId, file, name, mediaType, kind, caption, step.Round, ct).ConfigureAwait(false);
        var view = await client.CreateAsync(step.JobId, new CreateJobArtifactRequest
        {
            Kind = JobArtifactKinds.Document, Title = title, Files = [new ArtifactFileAttach { ExhibitId = exhibitId, Caption = caption }],
        }, "", ct).ConfigureAwait(false);
        Artifacts?.Add(new AddArtifactResult { Id = view.Artifact.Id, Kind = view.Artifact.Kind, Title = view.Artifact.Title, Url = view.Url });
        return new Ref { Kind = RefKinds.Artifact, Id = view.Artifact.Id, Title = view.Artifact.Title, Url = view.Url };
    }

    /// <summary>Uploads every file left in a command's exhibits folder, using each file name as its caption.</summary>
    public Task<IReadOnlyList<Ref>> UploadFolderAsync(string folder, CancellationToken ct = default) =>
        UploadFolderAsync(folder, null, ct);

    internal async Task<IReadOnlyList<Ref>> UploadFolderAsync(string folder, Action<string, string>? refused, CancellationToken ct)
    {
        var full = Path.GetFullPath(folder, workingDirectory);
        if (!RunToolScope.IsInside(workingDirectory, full))
            throw McpToolException.Invalid("folder", "The exhibits folder must be inside the run's working folder.");
        if (!Directory.Exists(full)) return [];
        var uploaded = new List<Ref>();
        foreach (var file in Directory.EnumerateFiles(full, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).Order(StringComparer.Ordinal))
        {
            try { uploaded.Add(await UploadAsync(file, Path.GetFileName(file), ct: ct).ConfigureAwait(false)); }
            catch (Exception ex) when (refused is not null && ex is McpToolException or IOException or HttpRequestException or JsonException)
            {
                refused(Path.GetFileName(file), ex.Message);
            }
        }
        return uploaded;
    }

    private static McpToolException Refusal(HttpStatusCode status, string body)
    {
        string? code = null;
        var message = body;
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (json.RootElement.TryGetProperty("message", out var value) && value.ValueKind == JsonValueKind.String) message = value.GetString()!;
                if (json.RootElement.TryGetProperty("code", out value) && value.ValueKind == JsonValueKind.String) code = value.GetString();
            }
        }
        catch (JsonException) { }
        return new McpToolException(new McpError { Code = code ?? status switch
        {
            HttpStatusCode.BadRequest => McpErrorCodes.InvalidInput, HttpStatusCode.Forbidden => McpErrorCodes.Forbidden,
            HttpStatusCode.NotFound => McpErrorCodes.NotFound, HttpStatusCode.RequestEntityTooLarge => McpErrorCodes.TooLarge,
            _ => McpErrorCodes.Unavailable,
        }, Message = message, Retryable = (int)status >= 500 });
    }

    private static void Scan(string? text, string field)
    {
        var findings = SecretScanner.Scan(text);
        if (findings.Count > 0) throw McpToolException.Invalid(field,
            $"The exhibit {field} looks like it holds a secret ({string.Join(", ", findings.Select(f => f.Kind).Distinct())}). Take it out and send again; never pass credentials in exhibits.");
    }

    private static bool IsTextMediaType(string mediaType) => mediaType.StartsWith("text/", StringComparison.Ordinal)
        || mediaType is "application/json" or "application/xml" or "image/svg+xml";

    private static async Task ScanFileAsync(Stream file, string mediaType, CancellationToken ct)
    {
        var sample = new byte[4096];
        var count = await file.ReadAsync(sample, ct).ConfigureAwait(false);
        file.Position = 0;
        var text = IsTextMediaType(mediaType)
            || (count >= 2 && ((sample[0] == 0xff && sample[1] == 0xfe) || (sample[0] == 0xfe && sample[1] == 0xff)))
            || !sample.AsSpan(0, count).ContainsAnyInRange((byte)0, (byte)8)
                && !sample.AsSpan(0, count).ContainsAnyInRange((byte)14, (byte)31);
        if (text)
        {
            using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            Scan(await reader.ReadToEndAsync(ct).ConfigureAwait(false), "content");
        }
        file.Position = 0;
    }

    private sealed class SealedContent(byte[] prefix, Stream cipher) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = prefix.Length + cipher.Length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            await stream.WriteAsync(prefix, ct).ConfigureAwait(false);
            await cipher.CopyToAsync(stream, ct).ConfigureAwait(false);
        }
    }
}
