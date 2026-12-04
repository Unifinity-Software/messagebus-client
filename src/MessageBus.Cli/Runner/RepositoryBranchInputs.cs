using System.Text.Json;
using MessageBus.Attachments.Client;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Runner;

namespace MessageBus.Cli.Runner;

internal sealed record PreparedPullRequestBranch(Ref Repository, Uri Address, string Checkout, string Branch);

internal static class RepositoryBranchInputs
{
    private sealed record Report(string Repository, string AttachmentId, string Branch, string Commit);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<IReadOnlyList<PreparedPullRequestBranch>?> PrepareAsync(TaskDelivery delivery, RunWorkspace workspace,
        ReceivedMessage result, IBundleSource source, string git, Func<ProcessLaunch, ProcessLaunch> wrap, bool requireEveryRepository,
        CancellationToken ct)
    {
        if (result.Body?.Data is not { ValueKind: JsonValueKind.Object } data
            || !data.TryGetProperty("repositoryBranches", out var reported)) return null;
        if (reported.ValueKind != JsonValueKind.Array || reported.GetArrayLength() is 0 or > RunnerGit.MaxOtherRepositories + 1)
            throw new IOException("The result did not name a valid set of repository branches.");

        var records = reported.Deserialize<Report[]>(Json) ?? throw new IOException("The result did not name repository branches.");
        var main = RunnerGit.RepositoryRef(delivery.Envelope.Refs);
        var expected = RunnerGit.OtherRepositoryRefs(delivery.Envelope.Refs).Prepend(main).OfType<Ref>()
            .Select(reference => (Reference: reference, Address: AddressOf(reference))).Where(x => x.Address is not null).ToList();
        var usedRepositories = new HashSet<string>(StringComparer.Ordinal);
        var usedAttachments = new HashSet<string>(StringComparer.Ordinal);
        var prepared = new List<PreparedPullRequestBranch>();
        foreach (var report in records)
        {
            if (report is null || SecondaryReturnBranch.RepositoryUri(report.Repository) is not { } address
                || !usedRepositories.Add(address.AbsoluteUri) || string.IsNullOrWhiteSpace(report.AttachmentId)
                || !usedAttachments.Add(report.AttachmentId) || string.IsNullOrWhiteSpace(report.Branch)
                || report.Commit is not { Length: 40 or 64 } commit || !commit.All(char.IsAsciiHexDigit))
                throw new IOException("The result contains an invalid or repeated repository branch.");

            var match = expected.FirstOrDefault(candidate => candidate.Address == address);
            if (match.Reference is null)
            {
                if (!requireEveryRepository) continue;
                throw new IOException("The result names a repository outside the delivery's allowed repositories.");
            }
            var bundle = result.Envelope.Attachments.FirstOrDefault(attachment =>
                attachment.Format == AttachmentFormat.GitBundle && attachment.Id == report.AttachmentId
                && (attachment.Branch is null || attachment.Branch == report.Branch));
            if (bundle is null) throw new IOException("The repository branch's bundle is missing.");
            var path = await source.FetchStepAttachmentAsync(bundle,
                Path.Combine(workspace.Root, "input-" + Guid.NewGuid().ToString("N") + ".bundle"), ct).ConfigureAwait(false)
                ?? throw new IOException("The repository branch's bundle could not be decrypted.");
            var header = GitBundles.ReadHeader(path);
            if (!header.Refs.TryGetValue("refs/heads/" + report.Branch, out var head) || !head.Equals(commit, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The repository bundle doesn't contain the reported branch and commit.");

            string checkout;
            string? error;
            if (ReferenceEquals(main, match.Reference))
            {
                checkout = workspace.WorkTree;
                error = await workspace.ImportStepBranchAsync(git, delivery, path, header, report.Branch, wrap, ct).ConfigureAwait(false);
            }
            else
            {
                checkout = workspace.OtherRepositories.FirstOrDefault(other =>
                    other.Error is null && SecondaryReturnBranch.RepositoryUri(other.Remote) == match.Address)?.Folder
                    ?? throw new IOException("The authorized repository couldn't be checked out for this step.");
                error = await workspace.ImportSecondaryStepBranchAsync(git, checkout, path, report.Branch, wrap, ct).ConfigureAwait(false);
            }

            if (error is not null) throw new IOException(error);
            prepared.Add(new(match.Reference, match.Address!, checkout, report.Branch));
        }

        if (prepared.Count == 0) throw new IOException("The result has no branch for this step's repositories.");
        return prepared;
    }

    private static Uri? AddressOf(Ref reference) => SecondaryReturnBranch.RepositoryUri(RunWorkspace.RepositoryUrl(reference));
}
