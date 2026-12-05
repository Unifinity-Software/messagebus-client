using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using MessageBus.Cli.Runner.Sandbox;
using MessageBus.Contracts.Messaging;
using MessageBus.Crypto;

namespace MessageBus.Cli.Runner;

internal static class RunnerGit
{
    internal sealed class CredentialInOutputException : Exception;

    internal static Ref? RepositoryRef(IEnumerable<Ref> references)
    {
        // The main repository: the work's own refs first; a task that names only other repositories works in the first one.
        var all = references.ToArray();
        return Pick(all.Where(r => r.Kind != RefKinds.Repository)) ?? Pick(all.Where(r => r.Kind == RefKinds.Repository));

        static Ref? Pick(IEnumerable<Ref> refs)
        {
            var named = refs.Where(r => RunWorkspace.RepositoryUrl(r) is not null).ToArray();
            return named.FirstOrDefault(r => IsRemoteRepository(RunWorkspace.RepositoryUrl(r)!)) ?? named.FirstOrDefault();
        }
    }

    /// <summary>At most this many other repositories are checked out beside the main one.</summary>
    internal const int MaxOtherRepositories = 10;

    /// <summary>
    /// The task's other repositories (<see cref="RefKinds.Repository"/> refs with an HTTPS or SSH address), apart from the main
    /// one and without repeats, in the order the task gives them.
    /// </summary>
    internal static IReadOnlyList<Ref> OtherRepositoryRefs(IEnumerable<Ref> references)
    {
        var all = references.ToArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (RepositoryRef(all) is { } main && SameRepositoryKey(RunWorkspace.RepositoryUrl(main)) is { } mainKey) seen.Add(mainKey);
        return [.. all.Where(r => r.Kind == RefKinds.Repository
                && SameRepositoryKey(RunWorkspace.RepositoryUrl(r)) is { } key && seen.Add(key))
            .Take(MaxOtherRepositories)];
    }

    internal static IReadOnlyList<Uri> OtherRepositoryUris(IEnumerable<Ref> references) =>
        [.. OtherRepositoryRefs(references).Select(r => RepositoryUri(RunWorkspace.RepositoryUrl(r))!)];

    // host/path without .git, so https://github.com/a/b and https://GITHUB.com/a/b.git are one repository.
    private static string? SameRepositoryKey(string? address)
    {
        if (RepositoryUri(address) is not { } uri) return null;
        var path = Uri.UnescapeDataString(uri.AbsolutePath).Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        return uri.Host + "/" + path;
    }

    internal static bool IsRemoteRepository(string address) => RepositoryUri(address) is not null;

    internal static Uri? RepositoryUri(string? address)
    {
        if (string.IsNullOrEmpty(address) || address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\')) return null;
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "ssh" && !string.IsNullOrEmpty(uri.Host))
            return uri.Scheme == "https" && uri.UserInfo.Contains(':') ? null : uri;

        // SCP-style SSH: require the git user and a host, never a drive or relative path.
        if (!address.StartsWith("git@", StringComparison.Ordinal)) return null;
        var colon = address.IndexOf(':', 4);
        return colon > 4 && colon < address.Length - 1
            && Uri.CheckHostName(address[4..colon]) != UriHostNameType.Unknown
            ? new Uri("ssh://" + address[..colon] + "/" + address[(colon + 1)..]) : null;
    }

    // Runner-owned git commands need long paths and must not start inherited hooks or fsmonitor.
    internal static string[] Arguments(IEnumerable<string> args) =>
        ["-c", "core.longpaths=true", "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            "-c", "core.fsmonitor=false", .. args];

    // Local transport clears GIT_CONFIG_PARAMETERS before starting upload-pack. Pass our fixed settings
    // explicitly so the source can read long object paths too; these arguments contain no shell metacharacters.
    internal static string LocalUploadPack => "--upload-pack=git " + string.Join(' ', Arguments(["upload-pack"]));

    internal static string DescribePath(string error, string path, string description)
    {
        if (!OperatingSystem.IsWindows())
            return error.Replace(path, description, StringComparison.Ordinal);

        return error.Replace(path, description, StringComparison.OrdinalIgnoreCase)
            .Replace(path.Replace('\\', '/'), description, StringComparison.OrdinalIgnoreCase);
    }

    internal static Task<bool> IsValidRefAsync(string reference, CancellationToken ct) =>
        RunAsync(null, ["check-ref-format", reference], "", ct);

    internal static async Task<(string Commits, string Size)?> DescribeChangesAsync(
        string checkout, string baseBranch, string headBranch, CancellationToken ct)
    {
        foreach (var baseRef in BaseRefs(baseBranch))
        {
            var range = baseRef + "..refs/heads/" + headBranch;
            var commits = new StringBuilder();
            if (!await RunAsync(checkout, ["-c", "i18n.logOutputEncoding=UTF-8", "log", "--no-show-signature", "--no-notes", "--format=- %s%n%b",
                range, "--"], "", ct, output: commits, scanForCredentials: true).ConfigureAwait(false)) continue;
            var size = new StringBuilder();
            if (!await RunAsync(checkout, ["diff", "--no-ext-diff", "--no-textconv", "--shortstat",
                baseRef + "...refs/heads/" + headBranch, "--"], "", ct, output: size, scanForCredentials: true).ConfigureAwait(false)) continue;
            return (commits.ToString().Trim(), size.Length == 0 ? "0 files changed." : size.ToString().Trim());
        }
        return null;
    }

    private static string[] BaseRefs(string branch) => ["refs/remotes/origin/" + branch, "refs/heads/" + branch];

    internal static async Task<string?> ReadPullRequestTemplateAsync(string checkout, string baseBranch, CancellationToken ct)
    {
        const string path = ".github/pull_request_template.md";
        foreach (var baseRef in BaseRefs(baseBranch))
        {
            var commit = await ResolveCommitAsync(checkout, baseRef, ct).ConfigureAwait(false);
            if (commit is null) continue;

            var entry = new StringBuilder();
            if (!await RunAsync(checkout, ["--no-replace-objects", "ls-tree", "--full-tree", commit, "--", path],
                "", ct, output: entry).ConfigureAwait(false))
                throw new IOException("Git could not read the pull request template entry.");
            if (entry.Length == 0) return null;

            var fields = entry.ToString().Split([' ', '\t'], 4);
            if (fields is not ["100644" or "100755", "blob", var blob, _])
                throw new IOException("The pull request template must be a regular file.");

            var template = new StringBuilder();
            if (!await RunAsync(checkout, ["--no-replace-objects", "cat-file", "blob", blob], "", ct,
                output: template, maxOutputCharacters: 65536).ConfigureAwait(false))
                throw new IOException("Git could not read the pull request template.");
            return template.ToString();
        }
        return null;
    }

    internal static async Task<string?> ResolveCommitAsync(string checkout, string reference, CancellationToken ct)
    {
        var output = new StringBuilder();
        return await RunAsync(checkout, ["rev-parse", "--verify", "--end-of-options", reference + "^{commit}"], "", ct,
            output: output).ConfigureAwait(false)
            ? output.ToString().Trim()
            : null;
    }

    internal static async Task<bool> PushBranchAsync(string checkout, string runDirectory, string reference,
        Uri repository, string destination, RepoCredential credential, CancellationToken ct)
    {
        // Use a clean git config when the push process has credentials. Import only the selected ref.
        var staging = Directory.CreateDirectory(Path.Combine(runDirectory, "pull-request-" + Guid.NewGuid().ToString("N"))).FullName;
        if (!await RunAsync(staging, ["init", "--bare", "--template="], "", ct).ConfigureAwait(false)
            || !await RunAsync(staging, ["fetch", "--no-tags", "--no-write-fetch-head", LocalUploadPack,
                "--", checkout, reference + ":" + reference], "file", ct).ConfigureAwait(false))
            return false;

        // As with the run's credential helper, answer only for the requested HTTPS repository.
        // The token is inherited by this push and its helper through the environment only.
        const string helper = """
            !f() {
              [ "$1" = get ] || exit 0;
              protocol= host= path=;
              while IFS= read -r line && [ -n "$line" ]; do
                case "$line" in
                  protocol=*) protocol=${line#protocol=} ;;
                  host=*) host=${line#host=} ;;
                  path=*) path=${line#path=} ;;
                esac;
              done;
              if [ "$protocol" = https ] && [ "$host" = "$MBUS_PUSH_HOST" ] && [ "$path" = "$MBUS_PUSH_PATH" ]; then
                printf 'username=%s\npassword=%s\n' "$MBUS_PUSH_USER" "$MBUS_PUSH_SECRET";
              fi;
            }; f
            """;
        var useHttps = destination == repository.AbsoluteUri;
        var environment = useHttps ? new Dictionary<string, string>
        {
            ["MBUS_PUSH_HOST"] = repository.Authority,
            ["MBUS_PUSH_PATH"] = Uri.UnescapeDataString(repository.AbsolutePath.TrimStart('/')),
            ["MBUS_PUSH_USER"] = credential.UserName,
            ["MBUS_PUSH_SECRET"] = credential.Secret,
        } : null;
        return await RunAsync(staging, ["-c", "credential.helper=", "-c", "credential.helper=" + helper,
            "-c", "credential.useHttpPath=true", "-c", "http.followRedirects=false", "push", "--no-verify",
            "--", destination, reference + ":" + reference], useHttps ? "https" : "file", ct, environment)
            .ConfigureAwait(false);
    }

    private static async Task<bool> RunAsync(string? directory, string[] args, string protocol, CancellationToken ct,
        IReadOnlyDictionary<string, string>? credentials = null, StringBuilder? output = null, bool scanForCredentials = false,
        int? maxOutputCharacters = null)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory ?? "",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = output is null ? null : Encoding.UTF8,
        };
        foreach (var arg in Arguments(args)) start.ArgumentList.Add(arg);
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "never";
        start.Environment["GIT_ALLOW_PROTOCOL"] = protocol;
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        if (credentials is not null)
            foreach (var (key, value) in credentials) start.Environment[key] = value;

        ct.ThrowIfCancellationRequested();
        try
        {
            using var process = Process.Start(start);
            if (process is null) return false;
            start.Environment.Remove("MBUS_PUSH_SECRET");
            process.StandardInput.Close();
            try
            {
                // Capture only requested local metadata, bounded even for very large commit messages.
                await Task.WhenAll(output is null ? process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct)
                        : maxOutputCharacters is { } limit ? ReadBoundedTextAsync(process.StandardOutput, output, limit, ct)
                        : ReadOutputAsync(process.StandardOutput, output, scanForCredentials, ct),
                    process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct),
                    process.WaitForExitAsync(ct)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                throw;
            }
            return process.ExitCode == 0;
        }
        catch (Win32Exception e)
        {
            // Not a git failure: say why git didn't start, rather than look like "not a repository".
            throw new InvalidOperationException(MessageBus.Attachments.Client.Git.StartFailure(start, e), e);
        }
    }

    private static async Task ReadBoundedTextAsync(StreamReader reader, StringBuilder output, int limit, CancellationToken ct)
    {
        var buffer = new char[limit + 1];
        var length = await reader.ReadBlockAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
        if (length > limit)
        {
            await reader.BaseStream.CopyToAsync(Stream.Null, ct).ConfigureAwait(false);
            throw new IOException("The pull request template is too large.");
        }
        output.Append(buffer, 0, length);
    }

    private static async Task ReadOutputAsync(StreamReader reader, StringBuilder output, bool scanForCredentials, CancellationToken ct)
    {
        var containsCredential = false;
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            // Credential patterns do not span lines. Scan every full line, including output beyond
            // the capture cap, and keep draining the pipe so git can exit even after a match.
            if (scanForCredentials && SecretScanner.Scan(line).Count > 0) containsCredential = true;
            output.Append(line, 0, Math.Min(line.Length, 32768 - output.Length));
            if (output.Length < 32768) output.Append('\n');
        }
        if (output.Length > 0 && char.IsHighSurrogate(output[^1])) output.Length--;
        if (containsCredential) throw new CredentialInOutputException();
    }
}
