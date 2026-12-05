using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Attachments.Client;
using MessageBus.Contracts.Mcp;
using MessageBus.Mcp;
using ModelContextProtocol.Protocol;

namespace MessageBus.Cli.Runner;

internal sealed class BranchCombiner(RunToolScope scope, string work, Action<ProcessStartInfo> prepareGit)
{
    internal static Tool Tool
    {
        get
        {
            using var schema = JsonDocument.Parse("""
                {"type":"object","properties":{"branches":{"type":"array","minItems":1,
                "items":{"type":"string"},"description":"Full branch refs in dependency order, as returned by fetch_attachment."}},
                "required":["branches"],"additionalProperties":false}
                """);
            return new Tool
            {
                Name = RunToolScope.CombineBranches,
                Description = "Combine already-fetched branch refs in dependency order, starting at this run's HEAD. Returns a new local branch and its commit, or the input branch and files that conflict. The checkout is unchanged.",
                InputSchema = schema.RootElement.Clone(),
            };
        }
    }

    internal async Task<CallToolResult> CallAsync(IDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        if (arguments is null || arguments.Count != 1 || !arguments.TryGetValue("branches", out var value)
            || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            throw McpToolException.Invalid("branches", "Give a nonempty array of full branch refs.");

        var branches = value.EnumerateArray().Select(branch =>
        {
            if (branch.ValueKind != JsonValueKind.String || branch.GetString() is not { } reference
                || !(reference.StartsWith("refs/heads/", StringComparison.Ordinal)
                    || reference.StartsWith("refs/remotes/", StringComparison.Ordinal))
                || reference.Contains('\0'))
                throw McpToolException.Invalid("branches", "Use full refs under refs/heads/ or refs/remotes/, as returned by fetch_attachment.");
            return reference;
        }).ToArray();

        var dotGit = Path.Combine(work, ".git");
        if (!scope.Contains(dotGit) || scope.RepositoryProblem(work) is not null)
            throw McpToolException.Forbidden("The working repository must be inside this task's run folder.");
        if (!Directory.Exists(dotGit) && !File.Exists(dotGit))
            throw McpToolException.NotFound("This run has no Git checkout.");

        using var git = Git.PrepareWith(prepareGit);
        var head = await Git.CommitIdAsync(work, "HEAD", ct).ConfigureAwait(false);
        var commits = new string[branches.Length];
        for (var i = 0; i < branches.Length; i++)
        {
            // Resolve exact refs up front. Revision expressions, abbreviated names and missing branches
            // must not affect any merge, and a ref moving later must not change which commit we merge.
            try
            {
                commits[i] = (await Git.RunAsync(work, ["show-ref", "--verify", "--hash", "--", branches[i]], ct)
                    .ConfigureAwait(false)).Trim();
            }
            catch (GitException e) when (e.RawOutput)
            {
                throw McpToolException.Invalid("branches", $"No local branch ref named '{branches[i]}'. Fetch the bundle into this run first.");
            }
        }

        for (var i = 0; i < commits.Length; i++)
        {
            var piece = commits[i];
            var ancestor = (await Git.RunAsync(work, ["merge-base", head, piece], ct).ConfigureAwait(false)).Trim();
            if (ancestor == piece) continue;
            if (ancestor == head)
            {
                head = piece;
                continue;
            }

            // The stdin form reports a per-merge status, even on conflict. It writes only Git objects.
            // Keep branches, the index and the working tree untouched until every input has merged.
            var output = await Git.RunAsync(work, ["merge-tree", "--write-tree", "--stdin", "-z", "--name-only", "--no-messages"],
                [$"{head} {piece}"], ct).ConfigureAwait(false);
            var fields = output.Split('\0');
            if (fields.Length < 3 || fields[0] is not ("0" or "1") || fields[1].Length == 0)
                throw new GitException("Git did not return a merge result.");
            if (fields[0] == "0")
            {
                return Result(new JsonObject
                {
                    ["status"] = "conflict",
                    ["branch"] = branches[i],
                    ["mergedBranches"] = Strings(branches.Take(i)),
                    ["files"] = Strings(fields.Skip(2).TakeWhile(file => file.Length != 0)),
                });
            }
            head = (await Git.RunAsync(work,
                ["-c", "user.name=messagebus.ai", "-c", "user.email=runner@messagebus.invalid", "-c", "commit.gpgSign=false",
                    "commit-tree", fields[1], "-p", head, "-p", piece, "-m", $"Merge {branches[i]}"], ct)
                .ConfigureAwait(false)).Trim();
        }

        var resultBranch = $"refs/heads/mbus-combined/{Guid.NewGuid():N}";
        ct.ThrowIfCancellationRequested();
        // Publish atomically. An empty old value asks Git to create the ref only if it does not exist.
        await Git.RunAsync(work, ["update-ref", resultBranch, head, ""], CancellationToken.None).ConfigureAwait(false);
        return Result(new JsonObject { ["status"] = "combined", ["branch"] = resultBranch, ["commit"] = head });
    }

    private static JsonArray Strings(IEnumerable<string> values) =>
        new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

    private static CallToolResult Result(JsonObject value)
    {
        using var json = JsonDocument.Parse(value.ToJsonString());
        return McpToolCatalog.Ok(json.RootElement);
    }
}
