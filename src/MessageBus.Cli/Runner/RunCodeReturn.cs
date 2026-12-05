using System.Security.Cryptography;
using System.Text.Json;
using MessageBus.Attachments.Client;
using MessageBus.Cli.Commands;
using MessageBus.Cli.Server;
using MessageBus.Contracts.Http;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Runner;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using MessageBus.Mcp;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace MessageBus.Cli.Runner;

/// <summary>Returns code before the runner removes the only local copy.</summary>
internal static class RunCodeReturn
{
    private static readonly HttpClient Links = MessageBus.Attachments.Client.AttachmentTransfers.CreateHttpClient();
    private sealed record ReturnedBranch(string Repository, string AttachmentId, string Branch, string Commit);

    public static Func<RunWorkspace, TaskDelivery, string, string?, CancellationToken, Task<bool>>? Create(CommandContext context)
    {
        if (context.Settings.Stored.WorkspaceId is not { } workspace || context.Settings.Server is null) return null;
        var http = ServerConnection.CreateAuthenticatedClient(context.Host, context.Settings, context.Store, "runner");
        return async (run, delivery, branch, @base, ct) =>
        {
            using var keys = new MachineKeys(http, workspace, context.Settings.Stored.MachineId,
                context.Store.Directory, context.Host.Error, context.Host.Time, context.Store.LoadKeyPem);
            return await ReturnAsync(http, Links, workspace, run, delivery, branch, @base, ct, keys.RecipientAsync,
                (open, token) => keys.WithRingAsync(open, token)).ConfigureAwait(false);
        };
    }

    internal static async Task<bool> ReturnAsync(HttpClient http, HttpClient links, string workspace, RunWorkspace run,
        TaskDelivery delivery, string branch, string? baseCommit, CancellationToken ct, Func<MessageTarget?, CancellationToken, Task<PublicKeyInfo>> recipient,
        Func<Func<IKeyRing, Task<bool>>, CancellationToken, Task<bool>>? withKeys = null)
    {
        var secondary = delivery.StepContext is not null && run.SecondaryReturnBranches.Count > 0
            && await TargetCapabilities.SupportsAsync(http, WorkflowCapabilities.RepositoryBranches, ct).ConfigureAwait(false)
            ? run.SecondaryReturnBranches : [];
        if (!run.ReturnPrimaryBranch && secondary.Count == 0) return false;
        if (!run.ReturnPrimaryBranch && run.InheritedPrimaryBranch is { } inherited) branch = inherited;
        var returnPrimary = run.ReturnPrimaryBranch || secondary.Count > 0 && run.InheritedPrimaryBranch is not null;
        if (returnPrimary && !(run.LocalRepositoryAfterExit ?? RunCommits.IsLocalRepository(run)))
            throw new InvalidOperationException("The run's repository links to files outside its own checkout; keeping it for recovery.");
        using var gitSettings = Git.PrepareWith(start =>
        {
            var checkout = Path.GetFullPath(start.WorkingDirectory);
            var primary = Path.GetFullPath(run.WorkTree).Equals(checkout, StringComparison.Ordinal);
            if (!primary && !secondary.Any(candidate => Path.GetFullPath(candidate.Checkout).Equals(checkout, StringComparison.Ordinal)))
                throw new InvalidOperationException("The repository isn't one of the runner's working copies.");
            var args = start.ArgumentList.ToArray();
            start.ArgumentList.Clear();
            if (run.VerifiedReturnRevision is not null)
            {
                start.FileName = VerificationProcess.Git;
                start.Environment.Clear();
                start.Environment["PATH"] = "/usr/bin:/bin";
                start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
            }
            foreach (var entry in RunCommits.GitEnvironment(run)) start.Environment[entry.Key] = entry.Value;
            if (delivery.StepContext is not null || run.VerifiedReturnRevision is not null)
                start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
            MessageBus.Cli.Agents.CodexAuthentication.RemoveKeys(start.Environment);
            if (!RunCommits.IsLocalRepository(run, checkout)
                || !RunCommits.HasSafeConfigAsync(start.FileName, run, checkout).GetAwaiter().GetResult())
                throw new InvalidOperationException("The run repository is unsafe; keeping it for recovery.");
            foreach (var arg in RunCommits.GitArguments(checkout, args)) start.ArgumentList.Add(arg);
        });
        var task = delivery.Envelope;
        var head = returnPrimary
            ? await Git.CommitIdAsync(run.WorkTree, "refs/heads/" + branch, ct).ConfigureAwait(false) : null;
        var temp = Directory.CreateDirectory(Path.Combine(run.Root, "tmp")).FullName;
        var attachments = new AttachmentClient(http, links, workspace, temp);
        var exclusions = run.FullBundleFriction is null && delivery.StepContext is not null ? run.WorkflowReturnExclusions : null;
        if (run.VerifiedReturnRevision is { } expected)
        {
            if (head != expected) return false;
        }
        else if (head is not null && secondary.Count == 0)
        {
            // The settle file excludes attachments. Read the service's accepted replies instead.
            using var response = await http.GetAsync($"api/w/{Uri.EscapeDataString(workspace)}/threads/{Uri.EscapeDataString(task.ThreadId)}/messages", ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var replies = document.RootElement.EnumerateArray()
                .Select(e => e.Deserialize<MessageEnvelope>(MessageBusJson.Options)).OfType<MessageEnvelope>()
                .Where(m => m.Type == task.Type + ".reply" && m.ParentId == task.Id);
            if (delivery.StepContext is not null)
            {
                // Match how downstream steps choose the latest reply and its first bundle.
                var attachment = replies.OrderBy(m => m.Time).ThenBy(m => m.Id, StringComparer.Ordinal).LastOrDefault()?
                    .Attachments.FirstOrDefault(a => a.Format == AttachmentFormat.GitBundle);
                if (attachment is not null && withKeys is not null
                    && await IsUsableWorkflowBundleAsync(attachments, attachment, temp, run.WorkTree, head, exclusions ?? [], withKeys, ct).ConfigureAwait(false))
                    return true;
            }
            else
            {
                // Agents can return bundles without commit refs (as the local settle tool does).
                foreach (var attachment in replies.Where(m => m.Sender.AgentId == delivery.AgentId)
                    .SelectMany(m => m.Attachments).Where(a => a.Format == AttachmentFormat.GitBundle))
                {
                    if (attachment.Branch == branch) return true;
                    if (attachment.Branch is not { Length: > 0 } returnedBranch) continue;
                    try
                    {
                        if (await Git.CommitIdAsync(run.WorkTree, "refs/heads/" + returnedBranch, ct).ConfigureAwait(false) == head) return true;
                    }
                    catch (GitException)
                    {
                        // A reply may name a branch that is absent from this checkout.
                    }
                }
            }
        }

        var target = task.ReplyTo
            ?? (task.Sender is { Kind: SenderKind.Agent, AgentId: { } agent } ? new AgentTarget { AgentId = agent } : task.Target);
        // Use the local settle path, including rotation, trust, and grants to current holders.
        // A person with no ReplyTo reads the workspace key, just as in LocalTools.SettleAsync.
        var key = await recipient(task.ReplyTo as RoleTarget, ct).ConfigureAwait(false);
        var returned = new List<AttachmentRef>();
        var references = new List<Ref>();
        var repositoryBranches = new List<ReturnedBranch>();
        if (head is not null)
        {
            var returnBase = run.FullBundleFriction is null && delivery.StepContext is null ? baseCommit : null;
            var (attachment, bundle) = await attachments.SendGitBundleAsync(run.WorkTree, target, key, branch, returnBase,
                task.ThreadId, expectedHead: secondary.Count > 0 ? head : null, usePublishedBaseFallback: false, exclusions, ct)
                .ConfigureAwait(false);
            if (run.VerifiedReturnRevision is { } verified && bundle.HeadCommit != verified) return false;
            returned.Add(attachment);
            references.Add(new Ref { Kind = "git.commit", Sha = head });
            if (secondary.Count > 0)
            {
                var source = RunnerGit.RepositoryRef(task.Refs);
                if (source is null || SecondaryReturnBranch.RepositoryUri(RunWorkspace.RepositoryUrl(source)) is not { } repo)
                    return false;
                repositoryBranches.Add(new(repo.AbsoluteUri, attachment.Id, bundle.Branch, bundle.HeadCommit));
            }
        }

        foreach (var other in secondary)
        {
            var (attachment, bundle) = await attachments.SendGitBundleAsync(other.Checkout, target, key, other.Branch, null,
                task.ThreadId, expectedHead: other.Commit, usePublishedBaseFallback: false, ct).ConfigureAwait(false);
            returned.Add(attachment);
            repositoryBranches.Add(new(other.Repository, attachment.Id, bundle.Branch, bundle.HeadCommit));
        }
        var body = new MessageBody
        {
            Friction = run.FullBundleFriction is { } note ? [note] : [],
            Data = repositoryBranches.Count == 0 ? null : JsonSerializer.SerializeToElement(new
            {
                repositoryBranches = repositoryBranches.Select(item => new
                {
                    repository = item.Repository, attachmentId = item.AttachmentId, branch = item.Branch, commit = item.Commit,
                }).ToArray(),
            }),
            Summary = run.VerifiedReturnRevision is null
                ? "The runner returned the task's commits before cleaning up its worktree."
                : "The runner returned the exact commit used for required verification.",
        };
        var sealedBody = BodyCrypto.Seal(body, key);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, ApiRoutes.Mcp.TrimStart('/')),
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            AdditionalHeaders = new Dictionary<string, string> { [MbusHeaders.Agent] = delivery.AgentId },
        }, http, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct).ConfigureAwait(false);
        var input = new SettleInput
        {
            ThreadId = task.ThreadId, DeliveryId = delivery.DeliveryId, ReplyOnly = true,
            Attempt = await TargetCapabilities.SupportsAsync(http, "settleAttemptV1", ct).ConfigureAwait(false) ? delivery.Attempt : null,
            Result = new SettleResult
            {
                Status = SettleStatus.Succeeded, Summary = body.Summary,
                FrictionKinds = [.. body.Friction.Select(note => note.Kind)],
                Refs = references,
            },
            SealedReply = sealedBody.ToSealedBody(),
            Attachments = returned,
        };
        var json = JsonSerializer.SerializeToElement(input, MessageBusJson.Options);
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = McpToolNames.Settle,
            Arguments = json.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal),
        }, ct).ConfigureAwait(false);
        McpToolCatalog.ReadResult<SettleOutput>(result);
        run.ReturnedSecondaryBranches = secondary.Count > 0;
        return true;
    }

    /// <summary>Whether every commit in <paramref name="commits"/> is reachable from <paramref name="exclusions"/>.</summary>
    internal static async Task<bool> AreExcludedAsync(string repository, IReadOnlyList<string> commits,
        IReadOnlyList<string> exclusions, CancellationToken ct) =>
        // One exclusion per remote branch: on standard input, as a thousand of them overflow a Windows command line.
        string.IsNullOrWhiteSpace(await Git.RunAsync(repository, ["rev-list", "--max-count=1", "--stdin"],
            [.. commits, .. exclusions.Select(commit => "^" + commit)], ct).ConfigureAwait(false));

    private static async Task<bool> IsUsableWorkflowBundleAsync(AttachmentClient client, AttachmentRef attachment,
        string temp, string repository, string head, IReadOnlyList<string> exclusions,
        Func<Func<IKeyRing, Task<bool>>, CancellationToken, Task<bool>> withKeys, CancellationToken ct)
    {
        var file = Path.Combine(temp, Guid.NewGuid().ToString("N") + ".bundle");
        try
        {
            var link = await client.DownloadLinkAsync(attachment.Id, ct).ConfigureAwait(false);
            return await withKeys(async keys =>
            {
                await client.DownloadToFileAsync(attachment, link, file, keys, ct).ConfigureAwait(false);
                var header = GitBundles.ReadHeader(file);
                if (attachment.Branch is not { Length: > 0 } branch
                    || !header.Refs.TryGetValue("refs/heads/" + branch, out var advertised) || advertised != head)
                    return false;

                return header.Prerequisites.Count == 0 || exclusions.Count > 0 &&
                    await AreExcludedAsync(repository, header.Prerequisites, exclusions, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AttachmentTransferException or HttpRequestException or IOException or UnauthorizedAccessException
            or CryptographicException or MissingKeyException or McpToolException or GitException or JsonException)
        {
            // If the sender can't open its reply or verify its prerequisite commits, return a fresh bundle.
            return false;
        }
        finally
        {
            File.Delete(file);
        }
    }
}
