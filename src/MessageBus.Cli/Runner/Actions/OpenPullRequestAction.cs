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
    HttpClient? azureDevOpsHttp = null, TimeProvider? time = null) : IRunnerAction
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private static readonly HttpClient GitHub = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly HttpClient AzureDevOps = new(new HttpClientHandler { AllowAutoRedirect = false });
    private static readonly Uri AzureDevOpsApi = new("https://dev.azure.com/");
    private static readonly Regex MentionPrefix = new(
        @"(?<![A-Za-z0-9_])(?i:@|&#0*64(?:;|(?![0-9]))|&#x0*40(?:;|(?![0-9a-f]))|&commat;?)+",
        RegexOptions.CultureInvariant);

    private const string MergeQueueQuery = """
        query($owner: String!, $name: String!, $branch: String!) {
          repository(owner: $owner, name: $name) {
            mergeQueue(branch: $branch) { id }
          }
        }
        """;
    private const string PullQueueQuery = """
        query($id: ID!) {
          node(id: $id) {
            ... on PullRequest {
              isMergeQueueEnabled
              mergeQueueEntry { headCommit { oid } }
            }
          }
        }
        """;
    private const string AutoMergeMutation = """
        mutation($input: EnablePullRequestAutoMergeInput!) {
          enablePullRequestAutoMerge(input: $input) {
            pullRequest { id }
          }
        }
        """;

    private const string EnqueueMutation = """
        mutation($input: EnqueuePullRequestInput!) {
          enqueuePullRequest(input: $input) {
            mergeQueueEntry { id }
          }
        }
        """;

    public string Kind => RunnerActionKinds.OpenPullRequest;

    public async Task<SettleResult> RunAsync(RunnerActionContext context, CancellationToken cancellationToken)
    {
        if (context.RepositoryBranches.Count == 0)
            return await RunOneAsync(context, null, cancellationToken).ConfigureAwait(false);

        if (context.RepositoryBranches.Any(branch => !context.Delivery.Envelope.Refs.Contains(branch.Repository)
            || SecondaryReturnBranch.RepositoryUri(RunWorkspace.RepositoryUrl(branch.Repository)) != branch.Address))
            return Failed("The repository branch wasn't authorized for this step.");

        var references = new List<Ref>();
        foreach (var branch in context.RepositoryBranches)
        {
            var target = context with { WorkDirectory = branch.Checkout, InputsWorkTree = context.InputsWorkTree ?? context.WorkDirectory };
            var result = await RunOneAsync(target, branch, cancellationToken).ConfigureAwait(false);
            references.AddRange(result.Refs);
            if (result.Status != SettleStatus.Succeeded) return result with { Refs = references };
        }

        return new SettleResult { Status = SettleStatus.Succeeded, Outcome = "opened", Refs = references,
            Summary = references.Count == 1 ? "The pull request is ready." : $"{references.Count} pull requests are ready." };
    }

    private async Task<SettleResult> RunOneAsync(RunnerActionContext context, PreparedPullRequestBranch? prepared,
        CancellationToken cancellationToken)
    {
        var delivery = context.Delivery;
        if (delivery.RunnerAction?.OpenPullRequest is not { } parameters || string.IsNullOrWhiteSpace(parameters.Base))
            return Failed("Missing pull request parameters.");

        var inputSteps = delivery.StepContext?.Inputs.Select(input => input.FromStep)
            .Distinct(StringComparer.Ordinal).ToArray() ?? [];
        if (!inputSteps.Contains(parameters.BranchFrom, StringComparer.Ordinal) || !inputSteps.All(IsStepDirectory))
            return Failed("Missing or invalid branch input.");

        if (prepared?.Repository.Path is { Length: > 0 } defaultBranch)
            parameters = parameters with { Base = defaultBranch };
        var (repositoryRef, repository) = prepared is not null ? (prepared.Repository, prepared.Address) : delivery.Envelope.Refs
            .Select(r => (Ref: r, Uri: Uri.TryCreate(RunWorkspace.RepositoryUrl(r), UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps ? uri : null))
            .FirstOrDefault(pair => pair.Uri is not null);
        const string invalidRepository = "The task repository must be a GitHub or Azure DevOps HTTPS repository.";
        if (repository is null || !repository.IsDefaultPort
            || repository.UserInfo.Length != 0 || repository.Query.Length != 0 || repository.Fragment.Length != 0)
            return Failed(invalidRepository);

        // github.com, <name>.ghe.com or a GitHub Enterprise Server (the original issue).
        var github = GitHubHosts.IsGitHub(repositoryRef!, repository);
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
            var branch = prepared?.Branch ?? context.InputBranches.GetValueOrDefault(parameters.BranchFrom)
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
            var description = await DescriptionAsync(context, parameters, inputSteps, branch, repositoryName, github,
                github ? repository.Host : null, cancellationToken)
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
                return Failed(github
                    ? $"messagebus.ai has no GitHub token for {repositoryName}. Give the workspace's GitHub App access to it (on GitHub: the organization's Settings, GitHub Apps, Configure, Repository access), then retry this step."
                    : $"messagebus.ai has no Azure DevOps token for {repositoryName}. Let runs use the workspace's Azure DevOps connection (Settings, Integrations), then retry this step.");

            if (!github)
                return await OpenAzureDevOpsAsync(context, repository, parts, headRef, baseRef, description,
                    credential, parameters.AutoMerge is true, cancellationToken).ConfigureAwait(false);

            var owner = parts[0];
            var name = parts[1];
            var repo = owner + "/" + name;
            var pulls = new Uri(GitHubHosts.RestApi(repository), $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/pulls").AbsoluteUri;
            var graphQl = GitHubHosts.GraphQl(repository);
            var lookup = pulls + "?state=open&head=" + Uri.EscapeDataString(owner + ":" + branch);
            operation = "Look up the open pull request";
            var found = await FindAsync(lookup, credential.Secret, cancellationToken).ConfigureAwait(false);

            var existingPull = found is not null;
            string? headSha = null;
            var alreadyMerged = false;
            if (found is null)
            {
                operation = "Look up the merged pull request";
                headSha = await RunnerGit.ResolveCommitAsync(context.WorkDirectory, headRef, cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrEmpty(headSha))
                    return Failed("Git could not read the source branch head.");

                var closed = pulls + "?state=closed&head=" + Uri.EscapeDataString(owner + ":" + branch)
                    + "&base=" + Uri.EscapeDataString(parameters.Base);
                found = await FindMergedAsync(closed, headSha, credential.Secret, cancellationToken)
                    .ConfigureAwait(false);
                alreadyMerged = found is not null;
            }

            operation = "Push the branch";
            if (!alreadyMerged && !await RunnerGit.PushBranchAsync(context.WorkDirectory, context.RunDirectory, headRef, repository,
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
                {
                    found = await FindAsync(lookup, credential.Secret, cancellationToken).ConfigureAwait(false);
                    existingPull = found is not null;
                }
                found ??= await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            }

            operation = "Read the pull request reference";
            var number = found.Value.GetProperty("number").GetInt64();
            var url = found.Value.GetProperty("html_url").GetString();
            if (number <= 0 || url is null || url.Contains(credential.Secret, StringComparison.Ordinal))
                return Failed("GitHub did not return a usable pull request reference.");

            var reference = new Ref { Kind = "github.pr", Repo = repo, Number = number, Url = url };
            if (alreadyMerged)
                return Opened(reference, $"Pull request #{number} was already merged.");

            if (parameters.AutoMerge is true
                && (!found.Value.TryGetProperty("auto_merge", out var autoMerge) || autoMerge.ValueKind == JsonValueKind.Null))
            {
                headSha ??= await RunnerGit.ResolveCommitAsync(context.WorkDirectory, headRef, cancellationToken)
                    .ConfigureAwait(false);
                return await EnableAutoMergeAsync(pulls, graphQl, found.Value, reference, owner, name, parameters.Base,
                    headSha, existingPull, credential.Secret, cancellationToken)
                    .ConfigureAwait(false);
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

    private async Task<SettleResult> EnableAutoMergeAsync(string pulls, Uri graphQl, JsonElement pull, Ref reference,
        string owner, string name, string baseBranch, string? headSha, bool existingPull, string secret, CancellationToken ct)
    {
        var operation = "Read the base branch merge queue";
        HttpStatusCode? mergeStatus = null;
        try
        {
            if (!pull.TryGetProperty("node_id", out var id) || id.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(id.GetString()))
                return AutoMergeFailed(reference, "GitHub did not return the pull request node ID.");

            if (pull.TryGetProperty("base", out var pullBase))
                baseBranch = pullBase.GetProperty("ref").GetString() ?? baseBranch;
            var usesQueue = await UsesMergeQueueAsync(graphQl, owner, name, baseBranch, secret, ct).ConfigureAwait(false);
            var nodeId = id.GetString()!;
            if (existingPull && usesQueue != false)
            {
                var queue = await ReadPullQueueAsync(graphQl, nodeId, secret, ct).ConfigureAwait(false);
                if (headSha is not null && string.Equals(queue.Head, headSha, StringComparison.OrdinalIgnoreCase))
                    return Opened(reference);
                usesQueue ??= queue.Enabled;
            }

            operation = "Request pull request auto-merge";
            var input = new JsonObject { ["pullRequestId"] = nodeId };
            if (usesQueue != true) input["mergeMethod"] = "SQUASH";
            var result = await SendMutationAsync(graphQl, AutoMergeMutation, input, secret, ct).ConfigureAwait(false);
            if (!result.TryGetProperty("errors", out var errors))
            {
                return result.GetProperty("data").GetProperty("enablePullRequestAutoMerge")
                    .GetProperty("pullRequest").GetProperty("id").GetString() == nodeId
                    ? Opened(reference)
                    : AutoMergeFailed(reference, "GitHub did not confirm auto-merge.");
            }

            var note = GitHubErrorNote(errors, secret, out var cleanStatus);
            var number = reference.Number!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var pullPath = $"{pulls}/{number}";
            if (usesQueue is null)
            {
                var queue = await ReadPullQueueAsync(graphQl, nodeId, secret, ct).ConfigureAwait(false);
                if (headSha is not null && string.Equals(queue.Head, headSha, StringComparison.OrdinalIgnoreCase))
                    return Opened(reference);
                usesQueue = queue.Enabled;
            }

            if (usesQueue == true)
            {
                operation = "Enqueue the pull request";
                if (string.IsNullOrWhiteSpace(headSha))
                    return AutoMergeFailed(reference, "Git did not return the source branch head SHA.");

                string refusal;
                try
                {
                    var queued = await SendMutationAsync(graphQl, EnqueueMutation,
                        new JsonObject { ["pullRequestId"] = nodeId, ["expectedHeadOid"] = headSha }, secret, ct)
                        .ConfigureAwait(false);
                    if (!queued.TryGetProperty("errors", out var enqueueErrors))
                        return queued.GetProperty("data").GetProperty("enqueuePullRequest")
                            .GetProperty("mergeQueueEntry").GetProperty("id").ValueKind == JsonValueKind.String
                            ? Opened(reference)
                            : AutoMergeFailed(reference, "GitHub did not confirm the pull request was enqueued.");
                    var queueNote = GitHubErrorNote(enqueueErrors, secret, out _);
                    refusal = queueNote is null
                        ? note ?? "GitHub did not enqueue the pull request."
                        : $"GitHub refused to enqueue the pull request: {queueNote}";
                }
                catch (HttpRequestException ex) when (ex.StatusCode is not null && !ct.IsCancellationRequested)
                {
                    refusal = FailureReason(operation, ex);
                }

                if (existingPull)
                {
                    var queue = await ReadPullQueueAsync(graphQl, nodeId, secret, ct).ConfigureAwait(false);
                    if (string.Equals(queue.Head, headSha, StringComparison.OrdinalIgnoreCase))
                        return Opened(reference);
                }
                return AutoMergeFailed(reference, refusal);
            }

            if (!cleanStatus && !await IsCleanPullRequestAsync(pullPath, secret, ct).ConfigureAwait(false))
                return AutoMergeFailed(reference, note ?? "GitHub did not enable auto-merge.");

            operation = "Squash merge the pull request";
            if (string.IsNullOrWhiteSpace(headSha))
                return AutoMergeFailed(reference, "Git did not return the source branch head SHA.");

            using var merge = await SendAsync(HttpMethod.Put, $"{pullPath}/merge", secret,
                new JsonObject { ["merge_method"] = "squash", ["sha"] = headSha }, ct).ConfigureAwait(false);
            mergeStatus = merge.StatusCode;
            var merged = await ReadJsonAsync(merge, ct).ConfigureAwait(false);
            return merged.TryGetProperty("merged", out var confirmed) && confirmed.ValueKind == JsonValueKind.True
                ? Opened(reference, $"Pull request #{number} was opened and squash merged right away because there was nothing to wait for.")
                : AutoMergeFailed(reference, $"GitHub did not confirm the squash merge (HTTP {(int)merge.StatusCode}).");
        }
        catch (Exception ex) when (IsOperationFailure(ex, ct))
        {
            return AutoMergeFailed(reference, mergeStatus is { } status
                ? $"{operation} failed (HTTP {(int)status})."
                : FailureReason(operation, ex));
        }
    }

    private async Task<bool?> UsesMergeQueueAsync(Uri graphQl, string owner, string name, string branch, string secret,
        CancellationToken ct)
    {
        try
        {
            var result = await SendGraphQlAsync(graphQl, MergeQueueQuery,
                new JsonObject { ["owner"] = owner, ["name"] = name, ["branch"] = branch }, secret, ct)
                .ConfigureAwait(false);
            if (result.TryGetProperty("errors", out _)) return null;
            return result.GetProperty("data").GetProperty("repository").GetProperty("mergeQueue").ValueKind switch
            {
                JsonValueKind.Object => true,
                JsonValueKind.Null => false,
                _ => null,
            };
        }
        catch (Exception ex) when (IsOperationFailure(ex, ct))
        {
            return null;
        }
    }

    private Task<JsonElement> SendMutationAsync(Uri graphQl, string query, JsonObject input, string secret, CancellationToken ct) =>
        SendGraphQlAsync(graphQl, query, new JsonObject { ["input"] = input }, secret, ct);

    private async Task<JsonElement> SendGraphQlAsync(Uri graphQl, string query, JsonObject variables, string secret, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, graphQl.AbsoluteUri, secret, new JsonObject
        {
            ["query"] = query,
            ["variables"] = variables,
        }, ct).ConfigureAwait(false);
        return await ReadJsonAsync(response, ct).ConfigureAwait(false);
    }

    private async Task<(bool? Enabled, string? Head)> ReadPullQueueAsync(Uri graphQl, string nodeId, string secret,
        CancellationToken ct)
    {
        try
        {
            var result = await SendGraphQlAsync(graphQl, PullQueueQuery, new JsonObject { ["id"] = nodeId }, secret, ct)
                .ConfigureAwait(false);
            if (result.TryGetProperty("errors", out _)) return default;

            var pull = result.GetProperty("data").GetProperty("node");
            bool? enabled = pull.GetProperty("isMergeQueueEnabled").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
            var entry = pull.GetProperty("mergeQueueEntry");
            var head = entry.ValueKind == JsonValueKind.Object ? entry.GetProperty("headCommit") : default;
            return (enabled, head.ValueKind == JsonValueKind.Object ? head.GetProperty("oid").GetString() : null);
        }
        catch (Exception ex) when (IsOperationFailure(ex, ct))
        {
            return default;
        }
    }

    private async Task<bool> IsCleanPullRequestAsync(string pullPath, string secret, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (attempt > 0)
                    await Task.Delay(TimeSpan.FromSeconds(2), _time, ct).ConfigureAwait(false);

                using var response = await SendAsync(HttpMethod.Get, pullPath, secret, null, ct).ConfigureAwait(false);
                var pull = await ReadJsonAsync(response, ct).ConfigureAwait(false);
                if (pull.ValueKind != JsonValueKind.Object || !pull.TryGetProperty("mergeable", out var mergeable))
                    return false;
                if (mergeable.ValueKind == JsonValueKind.Null)
                    continue;

                return mergeable.ValueKind == JsonValueKind.True
                    && pull.TryGetProperty("mergeable_state", out var state)
                    && state.ValueKind == JsonValueKind.String && state.ValueEquals("clean");
            }
        }
        catch (Exception ex) when (IsOperationFailure(ex, ct))
        {
            // Keep the original auto-merge refusal when mergeability cannot be confirmed.
            return false;
        }
        return false;
    }

    // Only the GraphQL error message is eligible for display. Remote text can echo the credential.
    private static string? GitHubErrorNote(JsonElement errors, string secret, out bool cleanStatus)
    {
        cleanStatus = false;
        if (errors.ValueKind != JsonValueKind.Array) return null;

        string? note = null;
        foreach (var error in errors.EnumerateArray())
        {
            if (error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("message", out var message)
                || message.ValueKind != JsonValueKind.String)
                continue;

            var raw = message.GetString()!;
            var printable = new string(raw.Where(c => char.IsWhiteSpace(c)
                || (!char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)).ToArray());
            var text = string.Join(' ', printable.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            cleanStatus |= text.Contains("clean status", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Protected branch rules not configured for this branch", StringComparison.OrdinalIgnoreCase);
            if (raw.Contains(secret, StringComparison.Ordinal) || text.Contains(secret, StringComparison.Ordinal))
                continue;

            if (note is null && text.Length > 0)
                note = text.Length <= 300 ? text : text[..(char.IsHighSurrogate(text[299]) ? 299 : 300)].TrimEnd();
        }
        return note;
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
                    return AutoMergeOff(reference, "Azure DevOps did not return the pull request creator ID.", "Auto-complete");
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
            return reference is null ? Failed(FailureReason(operation, ex))
                : AutoMergeOff(reference, FailureReason(operation, ex), "Auto-complete");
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

    private async Task<JsonElement?> FindMergedAsync(string lookup, string headSha, string secret, CancellationToken ct)
    {
        const int pageSize = 100;
        const int maxPages = 10;
        for (var page = 1; page <= maxPages; page++)
        {
            using var response = await SendAsync(HttpMethod.Get, $"{lookup}&per_page={pageSize}&page={page}", secret, null, ct)
                .ConfigureAwait(false);
            var results = await ReadJsonAsync(response, ct).ConfigureAwait(false);
            foreach (var pull in results.EnumerateArray())
            {
                if (pull.TryGetProperty("merged_at", out var mergedAt) && mergedAt.ValueKind == JsonValueKind.String
                    && pull.GetProperty("head").GetProperty("sha").GetString()?.Equals(headSha, StringComparison.OrdinalIgnoreCase) == true)
                    return pull;
            }
            if (results.GetArrayLength() < pageSize) break;
        }
        return null;
    }

    // url: on the repository's GitHub API (GitHubHosts.RestApi or GraphQl).
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string secret, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(url));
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

    private static async Task<string> DescriptionAsync(RunnerActionContext context, OpenPullRequestParameters parameters,
        string[] steps, string branch, string repositoryName, bool github, string? gitHubHost, CancellationToken ct)
    {
        var howTested = parameters.HowTested ?? context.BranchReport?.HowTested;
        var reportedDocsImpact = parameters.DocsImpact ?? context.BranchReport?.DocsImpact;
        if (SecretScanner.Scan(howTested).Count > 0 || SecretScanner.Scan(reportedDocsImpact).Count > 0)
            throw new RunnerGit.CredentialInOutputException();

        var changes = await RunnerGit.DescribeChangesAsync(context.WorkDirectory, parameters.Base, branch, ct)
            .ConfigureAwait(false);
        var evidence = new StringBuilder();
        string? branchSummary = null;
        var summaries = new StringBuilder();
        var notes = new StringBuilder();
        foreach (var step in steps)
        {
            var summary = await ReadInputAsync(context, step, "summary.txt", ct).ConfigureAwait(false);
            var publishableNotes = context.PullRequestNotes.GetValueOrDefault(step);
            if (SecretScanner.Scan(summary).Count > 0 || SecretScanner.Scan(publishableNotes).Count > 0)
                throw new RunnerGit.CredentialInOutputException();
            if (!string.IsNullOrWhiteSpace(summary))
            {
                if (step == parameters.BranchFrom)
                    branchSummary = StripMentions(summary.Trim().ReplaceLineEndings("\n"));
                else
                    AppendStepText(summaries, step, summary);
            }
            if (!string.IsNullOrWhiteSpace(publishableNotes))
                AppendStepText(notes, step, publishableNotes);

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
                evidence.Append("- ").Append(LimitText(StripMentions(exhibit.Name.ReplaceLineEndings(" ")), 200));
                if (!string.IsNullOrWhiteSpace(exhibit.Caption))
                    evidence.Append(" — ").Append(LimitText(StripMentions(exhibit.Caption.ReplaceLineEndings(" ")), 500));
                evidence.Append('\n');
            }
        }

        const int descriptionLimit = 4000;
        string? template = null;
        try
        {
            template = await RunnerGit.ReadPullRequestTemplateAsync(context.WorkDirectory, parameters.Base, ct)
                .ConfigureAwait(false);
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            // A template that Git cannot read within the file type and size limits is optional.
        }
        if (SecretScanner.Scan(template).Count > 0) throw new RunnerGit.CredentialInOutputException();
        var templateSection = string.IsNullOrWhiteSpace(template) ? "" : "\n\n" + template.TrimEnd().ReplaceLineEndings("\n");
        if (!github) templateSection = LimitText(templateSection, 1000);

        var sectionLimit = github ? 16000 : 500;
        var intro = new StringBuilder();
        if (branchSummary is not null)
            intro.Append("## Summary\n\n").Append(LimitText(branchSummary, sectionLimit)).Append("\n\n");
        if (context.ServerUrl is { } server && context.Delivery.StepContext is { JobId.Length: > 0 } stepContext)
            intro.Append("[Workflow job](").Append(server.AbsoluteUri.TrimEnd('/')).Append("/jobs/")
                .Append(Uri.EscapeDataString(stepContext.JobId)).Append(")\n\n");
        if (summaries.Length > 0)
            intro.Append("## Step summaries\n\n").Append(LimitText(summaries.ToString().TrimEnd(), sectionLimit)).Append("\n\n");
        if (notes.Length > 0)
            intro.Append("## Step notes\n\n").Append(LimitText(notes.ToString().TrimEnd(), sectionLimit)).Append("\n\n");

        var heading = intro.Append("## What changed and why\n\n").ToString();
        var bodyLimit = github ? Math.Max(descriptionLimit, heading.Length + 2400)
            : descriptionLimit - templateSection.Length;
        var size = changes?.Size ?? "File change summary unavailable (base or head history is missing).";
        var ending = "\n\n" + size.ReplaceLineEndings("\n");
        if (!string.IsNullOrWhiteSpace(howTested))
            ending += "\n\n## How tested\n\n" + LimitText(StripMentions(howTested.Trim().ReplaceLineEndings("\n")), 1000);

        var footer = new StringBuilder();
        if (WorkItemLine(context, repositoryName, github, gitHubHost) is { } workItem)
            footer.Append("\n\n").Append(workItem);
        var docsImpact = string.IsNullOrWhiteSpace(reportedDocsImpact)
            ? "not reported"
            : LimitText(StripMentions(reportedDocsImpact.Trim().ReplaceLineEndings(" ")), 200);
        footer.Append("\n\nDocs impact: ").Append(docsImpact);

        const string evidenceHeading = "\n\n## Evidence\n\n";
        var evidenceBudget = bodyLimit - heading.Length - ending.Length - footer.Length - evidenceHeading.Length - 300;
        if (evidence.Length > 0 && evidenceBudget > 0)
            ending += evidenceHeading + LimitText(evidence.ToString().TrimEnd(), evidenceBudget);
        ending += footer;
        var commits = changes is null ? "Commit history unavailable (base or head history is missing)."
            : string.IsNullOrWhiteSpace(changes.Value.Commits) ? "No commits since the base branch." : changes.Value.Commits;
        commits = string.Join('\n', commits.ReplaceLineEndings("\n").Split('\n').Where(line =>
            !line.TrimStart().StartsWith("Co-Authored-By:", StringComparison.OrdinalIgnoreCase)
            && !line.TrimStart().StartsWith("Signed-off-by:", StringComparison.OrdinalIgnoreCase)));
        commits = StripMentions(commits);
        var description = heading + LimitText(commits, bodyLimit - heading.Length - ending.Length) + ending;
        description += github ? LimitText(templateSection, 65536 - description.Length) : templateSection;
        if (SecretScanner.Scan(description).Count > 0)
            throw new RunnerGit.CredentialInOutputException();
        return description;
    }

    private static string StripMentions(string text) => MentionPrefix.Replace(text, "");

    private static void AppendStepText(StringBuilder section, string step, string text) =>
        section.Append("### ").Append(step).Append("\n\n")
            .Append(StripMentions(text.Trim().ReplaceLineEndings("\n"))).Append("\n\n");

    private static string LimitText(string text, int length)
    {
        if (length <= 0) return "";
        if (text.Length <= length) return text;
        var end = length - 1;
        if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end] + "…";
    }

    private static string? WorkItemLine(RunnerActionContext context, string repositoryName, bool github, string? gitHubHost)
    {
        var references = context.Delivery.Envelope.Refs;
        foreach (var reference in references)
        {
            var url = Uri.TryCreate(reference.Url, UriKind.Absolute, out var parsed)
                && parsed.Scheme == "https" && parsed.IsDefaultPort && parsed.UserInfo.Length == 0
                && parsed.Query.Length == 0 && parsed.Fragment.Length == 0 ? parsed : null;
            if (reference.Kind == RefKinds.GitHubIssue)
            {
                var parts = url is not null && (url.Host == GitHubHosts.GitHubCom || GitHubHosts.IsGheCom(url.Host) || url.Host == gitHubHost)
                    ? url.AbsolutePath.Trim('/').Split('/') : [];
                var repo = reference.Repo ?? (parts is [var owner, var name, "issues", _] ? owner + "/" + name : null);
                var number = reference.Number ?? (parts is [_, _, "issues", var id]
                    && long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out var issue) ? issue : 0);
                if (number <= 0 || repo is null || repo.Length > 200 || repo.Split('/') is not [var user, var project]
                    || user.Length == 0 || project.Length == 0
                    || !repo.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')) continue;
                var issueNumber = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!github) return $"Work item: https://{(parts.Length > 0 ? url!.Host : GitHubHosts.GitHubCom)}/{repo}/issues/{issueNumber}";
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

    private static Task<string?> ReadInputAsync(RunnerActionContext context, string step, string name, CancellationToken ct) =>
        ReadLocalTextAsync(context.InputsWorkTree ?? context.WorkDirectory, [".mbus", "inputs", step], name, ct, MessageLimits.MaxBodyBytes);

    private static async Task<string?> ReadLocalTextAsync(string root, string[] directories, string name, CancellationToken ct,
        int maxCharacters)
    {
        var directory = root;
        foreach (var part in directories)
        {
            directory = Path.Combine(directory, part);
            if (!Directory.Exists(directory)) return null;
            if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Description source directories must be local.");
        }

        var file = Path.Combine(directory, name);
        if (!File.Exists(file)) return null;
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Description source files must be local.");
        using var reader = File.OpenText(file);
        var buffer = new char[maxCharacters + 1];
        var length = await reader.ReadBlockAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
        if (length == buffer.Length) throw new IOException("Description source files are too large.");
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

    private static SettleResult Failed(string reason) => new()
    {
        Status = SettleStatus.Failed,
        Outcome = "failed",
        Summary = reason,
        Error = reason,
    };

    private static SettleResult AutoMergeFailed(Ref reference, string reason) =>
        Failed($"Pull request #{reference.Number} is open. Auto-merge is off: {reason}") with { Refs = [reference] };

    private static SettleResult AutoMergeOff(Ref reference, string reason, string feature = "Auto-merge") =>
        Opened(reference, $"Pull request #{reference.Number} is open. {feature} is off: {reason}");

    private static SettleResult Opened(Ref reference, string? summary = null) => new()
    {
        Status = SettleStatus.Succeeded,
        Outcome = "opened",
        Summary = summary ?? $"Pull request #{reference.Number} is open.",
        Refs = [reference],
    };
}
