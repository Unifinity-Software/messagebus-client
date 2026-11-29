using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MessageBus.Cli.Runner.Sandbox;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Runner;
using MessageBus.Crypto;

namespace MessageBus.Cli.Runner.Actions;

internal sealed class OpenPullRequestAction(
    IRepoCredentialSource credentials, HttpClient? http = null, string? pushDestination = null,
    HttpClient? azureDevOpsHttp = null) : IRunnerAction
{
    private static readonly HttpClient GitHub = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly Uri GitHubApi = new("https://api.github.com/");
    private static readonly HttpClient AzureDevOps = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly Uri AzureDevOpsApi = new("https://dev.azure.com/");
    private const string AutoMergeMutation = """
        mutation($id: ID!) {
          enablePullRequestAutoMerge(input: {pullRequestId: $id, mergeMethod: SQUASH}) {
            pullRequest { id }
          }
        }
        """;

    public string Kind => RunnerActionKinds.OpenPullRequest;

    public async Task<SettleResult> RunAsync(RunnerActionContext context, CancellationToken cancellationToken)
    {
        var delivery = context.Delivery;
        if (delivery.RunnerAction?.OpenPullRequest is not { } parameters || string.IsNullOrWhiteSpace(parameters.Base))
            return Failed("Missing pull request parameters.");

        var inputSteps = delivery.StepContext?.Inputs.Select(input => input.FromStep)
            .Distinct(StringComparer.Ordinal).ToArray() ?? [];
        if (!inputSteps.Contains(parameters.BranchFrom, StringComparer.Ordinal) || !inputSteps.All(IsStepDirectory))
            return Failed("Missing or invalid branch input.");

        var repository = delivery.Envelope.Refs.Select(RunWorkspace.RepositoryUrl)
            .Select(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri : null)
            .FirstOrDefault(uri => uri is not null);
        const string invalidRepository = "The task repository must be a GitHub or Azure DevOps HTTPS repository.";
        if (repository is null || !repository.IsDefaultPort
            || repository.UserInfo.Length != 0 || repository.Query.Length != 0 || repository.Fragment.Length != 0)
            return Failed(invalidRepository);

        var github = repository.Host == "github.com";
        var parts = github ? repository.AbsolutePath.Trim('/').Split('/') : repository.AbsolutePath[1..].Split('/');
        if (github)
        {
            if (parts is not [var owner, var name]) return Failed(invalidRepository);
            parts[1] = name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
            if (owner.Length == 0 || parts[1].Length == 0) return Failed(invalidRepository);
        }
        else if (repository.Host != "dev.azure.com" || parts is not [_, _, "_git", _]
            || parts.Any(part => part.Length == 0 || Uri.UnescapeDataString(part).IndexOfAny(['/', '\\']) >= 0))
        {
            return Failed(invalidRepository);
        }

        var operation = "Read workflow inputs";
        try
        {
            var branch = context.InputBranches.GetValueOrDefault(parameters.BranchFrom)
                ?? await ReadInputAsync(context, parameters.BranchFrom, "branch.txt", cancellationToken).ConfigureAwait(false);
            branch = branch?.Trim();
            if (string.IsNullOrWhiteSpace(branch))
                return Failed("Missing branch input.");

            var headRef = "refs/heads/" + branch;
            var baseRef = "refs/heads/" + parameters.Base;
            if (headRef.Equals(baseRef, StringComparison.OrdinalIgnoreCase)
                || !await RunnerGit.IsValidRefAsync(headRef, cancellationToken).ConfigureAwait(false)
                || !await RunnerGit.IsValidRefAsync(baseRef, cancellationToken).ConfigureAwait(false))
                return Failed("Invalid source or destination branch.");

            var repositoryName = github ? parts[0] + "/" + parts[1] : string.Join("/", parts[0], parts[1], parts[3]);
            var description = await DescriptionAsync(context, inputSteps, branch, repositoryName, github, cancellationToken)
                .ConfigureAwait(false);
            operation = "Request repository credential";
            var credential = await credentials.IssueAsync(new RepoCredentialRequest
            {
                DeliveryId = delivery.DeliveryId,
                WorkspaceId = delivery.Envelope.WorkspaceId,
                Repository = repository,
                CanPush = true,
            }, cancellationToken).ConfigureAwait(false);
            if (credential is null || string.IsNullOrEmpty(credential.Secret))
                return Failed("no repository credential");

            if (!github)
                return await OpenAzureDevOpsAsync(context, repository, parts, headRef, baseRef, description,
                    credential, parameters.AutoMerge is true, cancellationToken).ConfigureAwait(false);

            var owner = parts[0];
            var name = parts[1];
            var repo = owner + "/" + name;
            var pulls = $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls";
            var lookup = pulls + "?state=open&head=" + Uri.EscapeDataString(owner + ":" + branch);
            operation = "Look up the open pull request";
            var found = await FindAsync(lookup, credential.Secret, cancellationToken).ConfigureAwait(false);

            operation = "Push the branch";
            if (!await RunnerGit.PushBranchAsync(context.WorkDirectory, context.RunDirectory, headRef, repository,
                pushDestination ?? repository.AbsoluteUri, credential, cancellationToken).ConfigureAwait(false))
                return Failed("Git could not push the source branch.");

            if (found is null)
            {
                operation = "Open the pull request";
                using var response = await SendAsync(HttpMethod.Post, pulls, credential.Secret, new JsonObject
                {
                    ["head"] = branch,
                    ["base"] = parameters.Base,
                    ["title"] = delivery.Envelope.Title,
                    ["body"] = description,
                }, cancellationToken).ConfigureAwait(false);
                // Another delivery can create the PR after the lookup and before this request.
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                    found = await FindAsync(lookup, credential.Secret, cancellationToken).ConfigureAwait(false);
                found ??= await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            }

            operation = "Read the pull request reference";
            var number = found.Value.GetProperty("number").GetInt64();
            var url = found.Value.GetProperty("html_url").GetString();
            if (number <= 0 || url is null || url.Contains(credential.Secret, StringComparison.Ordinal))
                return Failed("GitHub did not return a usable pull request reference.");

            var reference = new Ref { Kind = "github.pr", Repo = repo, Number = number, Url = url };
            if (parameters.AutoMerge is true
                && (!found.Value.TryGetProperty("auto_merge", out var autoMerge) || autoMerge.ValueKind == JsonValueKind.Null))
            {
                operation = "Request pull request auto-merge";
                try
                {
                    var nodeId = found.Value.GetProperty("node_id").GetString();
                    if (string.IsNullOrWhiteSpace(nodeId))
                        return Failed("GitHub did not return the pull request node ID.", reference);
                    using var response = await SendAsync(HttpMethod.Post, "graphql", credential.Secret, new JsonObject
                    {
                        ["query"] = AutoMergeMutation,
                        ["variables"] = new JsonObject { ["id"] = nodeId },
                    }, cancellationToken).ConfigureAwait(false);
                    var result = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
                    if (result.TryGetProperty("errors", out _)
                        || result.GetProperty("data").GetProperty("enablePullRequestAutoMerge").GetProperty("pullRequest").GetProperty("id").GetString() != nodeId)
                        return Failed("GitHub did not enable pull request auto-merge.", reference);
                }
                catch (Exception ex) when (IsOperationFailure(ex, cancellationToken))
                {
                    return Failed(FailureReason(operation, ex), reference);
                }
            }

            return Opened(reference);
        }
        catch (RunnerGit.CredentialInOutputException)
        {
            return Failed("The branch's commit messages, change summary or evidence appear to contain a credential; remove it and run the step again.");
        }
        catch (Exception ex) when (IsOperationFailure(ex, cancellationToken))
        {
            return Failed(FailureReason(operation, ex));
        }
    }

    private async Task<SettleResult> OpenAzureDevOpsAsync(RunnerActionContext context, Uri repository,
        string[] parts, string headRef, string baseRef, string description, RepoCredential credential,
        bool autoMerge, CancellationToken ct)
    {
        var operation = "Push the branch";
        Ref? reference = null;
        try
        {
            if (!await RunnerGit.PushBranchAsync(context.WorkDirectory, context.RunDirectory, headRef, repository,
                pushDestination ?? repository.AbsoluteUri, credential, ct).ConfigureAwait(false))
                return Failed("Git could not push the source branch.");

            const string version = "api-version=7.1";
            var pulls = $"./{parts[0]}/{parts[1]}/_apis/git/repositories/{parts[3]}/pullrequests";
            var lookup = $"{pulls}?searchCriteria.sourceRefName={Uri.EscapeDataString(headRef)}"
                + $"&searchCriteria.targetRefName={Uri.EscapeDataString(baseRef)}&searchCriteria.status=active&{version}";
            var secret = credential.Secret;
            var segments = secret.Split('.');
            var authorization = segments.Length == 3
                && segments.All(segment => segment.Length > 0
                    && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                ? new AuthenticationHeaderValue("Bearer", secret)
                : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + secret)));

            operation = "Look up the open pull request";
            var found = await FindAzureDevOpsAsync(lookup, authorization, ct).ConfigureAwait(false);
            if (found is null)
            {
                operation = "Open the pull request";
                // Keep a surrogate pair intact if it straddles the description limit.
                if (description.Length > 4000)
                    description = description[..(char.IsHighSurrogate(description[3999]) ? 3999 : 4000)];
                using var response = await SendAzureDevOpsAsync(HttpMethod.Post, $"{pulls}?{version}", authorization, new JsonObject
                {
                    ["sourceRefName"] = headRef,
                    ["targetRefName"] = baseRef,
                    ["title"] = context.Delivery.Envelope.Title,
                    ["description"] = description,
                }, ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Conflict)
                    found = await FindAzureDevOpsAsync(lookup, authorization, ct).ConfigureAwait(false);
                found ??= await ReadJsonAsync(response, ct).ConfigureAwait(false);
            }

            operation = "Read the pull request reference";
            var id = found.Value.GetProperty("pullRequestId").GetInt64();
            if (id <= 0) return Failed("Azure DevOps did not return a usable pull request reference.");
            var idText = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            reference = new Ref
            {
                Kind = "ado.pr",
                Repo = string.Join("/", Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1]), Uri.UnescapeDataString(parts[3])),
                Number = id,
                Url = $"{repository.AbsoluteUri}/pullrequest/{idText}",
            };
            if (autoMerge && (!found.Value.TryGetProperty("autoCompleteSetBy", out var autoComplete)
                || autoComplete.ValueKind == JsonValueKind.Null))
            {
                operation = "Request pull request auto-complete";
                var creator = found.Value.GetProperty("createdBy").GetProperty("id").GetString();
                if (string.IsNullOrWhiteSpace(creator))
                    return Failed("Azure DevOps did not return the pull request creator ID.", reference);
                using var response = await SendAzureDevOpsAsync(HttpMethod.Patch, $"{pulls}/{idText}?{version}", authorization,
                    new JsonObject
                    {
                        ["autoCompleteSetBy"] = new JsonObject { ["id"] = creator },
                        ["completionOptions"] = new JsonObject { ["mergeStrategy"] = "squash" },
                    }, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
            }

            return Opened(reference);
        }
        catch (Exception ex) when (IsOperationFailure(ex, ct))
        {
            return Failed(FailureReason(operation, ex), reference);
        }
    }

    private async Task<JsonElement?> FindAzureDevOpsAsync(string lookup, AuthenticationHeaderValue authorization, CancellationToken ct)
    {
        using var response = await SendAzureDevOpsAsync(HttpMethod.Get, lookup, authorization, null, ct).ConfigureAwait(false);
        var results = (await ReadJsonAsync(response, ct).ConfigureAwait(false)).GetProperty("value");
        return results.GetArrayLength() > 0 ? results[0] : null;
    }

    private async Task<HttpResponseMessage> SendAzureDevOpsAsync(HttpMethod method, string path,
        AuthenticationHeaderValue authorization, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(azureDevOpsHttp?.BaseAddress ?? AzureDevOpsApi, path));
        request.Headers.Authorization = authorization;
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await (azureDevOpsHttp ?? AzureDevOps).SendAsync(request, ct).ConfigureAwait(false);
    }

    private async Task<JsonElement?> FindAsync(string lookup, string secret, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, lookup, secret, null, ct).ConfigureAwait(false);
        var results = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        return results.GetArrayLength() > 0 ? results[0] : null;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string secret, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(http?.BaseAddress ?? GitHubApi, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.UserAgent.ParseAdd("messagebus-runner");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await (http ?? GitHub).SendAsync(request, ct).ConfigureAwait(false);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        return json.RootElement.Clone();
    }

    private static async Task<string> DescriptionAsync(RunnerActionContext context, string[] steps, string branch,
        string repositoryName, bool github, CancellationToken ct)
    {
        var parameters = context.Delivery.RunnerAction!.OpenPullRequest!;
        var changes = await RunnerGit.DescribeChangesAsync(context.WorkDirectory, parameters.Base, branch, ct)
            .ConfigureAwait(false);
        var evidence = new StringBuilder();
        foreach (var step in steps)
        {
            var exhibits = await ReadInputAsync(context, step, "exhibits.json", ct).ConfigureAwait(false);
            if (exhibits is null) continue;
            if (SecretScanner.Scan(exhibits).Count > 0) throw new RunnerGit.CredentialInOutputException();
            using var json = JsonDocument.Parse(exhibits);
            foreach (var entry in json.RootElement.EnumerateArray())
            {
                var exhibit = MessageBusJson.Deserialize<ExhibitRef>(entry.GetRawText())!;
                if (SecretScanner.Scan(exhibit.Name).Count > 0 || SecretScanner.Scan(exhibit.Caption).Count > 0)
                    throw new RunnerGit.CredentialInOutputException();
                if (evidence.Length >= 1000) continue;
                evidence.Append("- ").Append(LimitText(exhibit.Name.ReplaceLineEndings(" "), 200));
                if (!string.IsNullOrWhiteSpace(exhibit.Caption))
                    evidence.Append(" — ").Append(LimitText(exhibit.Caption.ReplaceLineEndings(" "), 500));
                evidence.Append('\n');
            }
        }

        // StepContext supplies pointers, not commands or outcomes. Prepared inputs contain only
        // free-text reports and exhibits; neither is a reliable record of testing. Omit that section.
        var tail = new StringBuilder();
        if (evidence.Length > 0)
            tail.Append("\n\n## Evidence\n\n").Append(evidence.ToString().TrimEnd());
        if (WorkItemLine(context, repositoryName, github) is { } workItem)
            tail.Append("\n\n").Append(workItem);

        var size = changes?.Size ?? "File change summary unavailable (base or head history is missing).";
        var ending = "\n\n" + size.ReplaceLineEndings("\n") + tail;
        const string heading = "## What changed and why\n\n";
        var commits = changes is null ? "Commit history unavailable (base or head history is missing)."
            : string.IsNullOrWhiteSpace(changes.Value.Commits) ? "No commits since the base branch." : changes.Value.Commits;
        commits = string.Join('\n', commits.ReplaceLineEndings("\n").Split('\n').Where(line =>
            !line.TrimStart().StartsWith("Co-Authored-By:", StringComparison.OrdinalIgnoreCase)
            && !line.TrimStart().StartsWith("Signed-off-by:", StringComparison.OrdinalIgnoreCase)));
        commits = Regex.Replace(commits, @"@[A-Za-z0-9][A-Za-z0-9_-]*(?:/[A-Za-z0-9][A-Za-z0-9_-]*)?", "`$0`");
        // Reserve space for evidence and the closing reference, including for Azure DevOps.
        var description = heading + LimitText(commits, 4000 - heading.Length - ending.Length) + ending;
        if (SecretScanner.Scan(description).Count > 0)
            throw new RunnerGit.CredentialInOutputException();
        return description;
    }

    private static string LimitText(string text, int length)
    {
        if (text.Length <= length) return text;
        var end = Math.Max(0, length - 1);
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + "…";
    }

    private static string? WorkItemLine(RunnerActionContext context, string repositoryName, bool github)
    {
        var references = context.Delivery.Envelope.Refs;
        foreach (var reference in references)
        {
            var url = Uri.TryCreate(reference.Url, UriKind.Absolute, out var parsed)
                && parsed.Scheme == "https" && parsed.IsDefaultPort && parsed.UserInfo.Length == 0
                && parsed.Query.Length == 0 && parsed.Fragment.Length == 0 ? parsed : null;
            if (reference.Kind == RefKinds.GitHubIssue)
            {
                var parts = url?.Host == "github.com" ? url.AbsolutePath.Trim('/').Split('/') : [];
                var repo = reference.Repo ?? (parts is [var owner, var name, "issues", _] ? owner + "/" + name : null);
                var number = reference.Number ?? (parts is [_, _, "issues", var id]
                    && long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out var issue) ? issue : 0);
                if (number <= 0 || repo is null || repo.Length > 200 || repo.Split('/') is not [var user, var project]
                    || user.Length == 0 || project.Length == 0
                    || !repo.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')) continue;
                var issueNumber = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!github) return "Work item: https://github.com/" + repo + "/issues/" + issueNumber;
                return "Fixes " + (string.Equals(repositoryName, repo, StringComparison.OrdinalIgnoreCase) ? "#" : repo + "#")
                    + issueNumber;
            }
            if (reference.Kind == RefKinds.AdoWorkItem)
            {
                if (url is not null && url.AbsoluteUri.Length <= 500
                    && (url.Host == "dev.azure.com" || url.Host.EndsWith(".visualstudio.com", StringComparison.Ordinal)))
                    return "Work item: " + url.AbsoluteUri;
                if (reference.Number is > 0 && reference.Repo is { Length: <= 200 }
                    && reference.Repo.Split('/') is [var org, var project, _])
                    return $"Work item: https://dev.azure.com/{Uri.EscapeDataString(org)}/{Uri.EscapeDataString(project)}/_workitems/edit/"
                        + reference.Number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        return null;
    }

    private static bool IsStepDirectory(string step) =>
        !string.IsNullOrWhiteSpace(step) && step is not "." and not ".."
        && step.IndexOfAny(['/', '\\', ':']) < 0 && step.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static async Task<string?> ReadInputAsync(RunnerActionContext context, string step, string name, CancellationToken ct)
    {
        var metadata = Path.GetDirectoryName(context.InputsDirectory)!;
        var stepDirectory = Path.Combine(context.InputsDirectory, step);
        foreach (var directory in new[] { metadata, context.InputsDirectory, stepDirectory })
        {
            if (!Directory.Exists(directory)) return null;
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Workflow input directories must be local.");
        }

        var file = Path.Combine(stepDirectory, name);
        if (!File.Exists(file)) return null;
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Workflow input files must be local.");
        using var reader = File.OpenText(file);
        var buffer = new char[65537];
        var length = await reader.ReadBlockAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
        if (length == buffer.Length) throw new IOException("Workflow input files are too large.");
        return new string(buffer, 0, length);
    }

    private static bool IsOperationFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is (IOException or UnauthorizedAccessException or HttpRequestException
            or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or ArgumentException
            or OperationCanceledException);

    // Git output, remote bodies and exception text may echo credentials. Return only our own messages.
    private static string FailureReason(string operation, Exception ex) =>
        ex is HttpRequestException { StatusCode: { } status }
            ? $"{operation} failed (HTTP {(int)status})."
            : $"{operation} failed.";

    private static SettleResult Failed(string reason, Ref? reference = null) => new()
    {
        Status = SettleStatus.Failed,
        Outcome = "failed",
        Summary = reason,
        Error = reason,
        Refs = reference is null ? [] : [reference],
    };

    private static SettleResult Opened(Ref reference) => new()
    {
        Status = SettleStatus.Succeeded,
        Outcome = "opened",
        Summary = $"Pull request #{reference.Number} is open.",
        Refs = [reference],
    };
}
