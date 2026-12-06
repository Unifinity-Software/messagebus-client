using System.Globalization;
using System.Text;

namespace MessageBus.Cli.Runner.Sandbox;

/// <summary>
/// Issues a run's repository credential: short-lived and good for one repository only. Minting real
/// tokens from the customer's GitHub App or Azure DevOps identity is the integrations work (the original issue);
/// until one is registered, <see cref="NoRepoCredentials"/> gives runs none, and they work from git
/// bundles with no remote (as the acceptance run does).
/// </summary>
public interface IRepoCredentialSource
{
    /// <summary>What runs get, for the Runners page's Credentials line (one short sentence).</summary>
    string Description { get; }

    /// <summary>A credential for <see cref="RepoCredentialRequest.Repository"/>, or null when this source has none for it.</summary>
    Task<RepoCredential?> IssueAsync(RepoCredentialRequest request, CancellationToken cancellationToken);

    // A source that only supplies credentials cannot confirm why one was unavailable.
    internal async Task<RepoCredentialResult> IssueWithStatusAsync(RepoCredentialRequest request, CancellationToken cancellationToken) =>
        new(await IssueAsync(request, cancellationToken).ConfigureAwait(false), NoConnection: false);
}

internal readonly record struct RepoCredentialResult(RepoCredential? Credential, bool NoConnection);

/// <summary>What a run asks for.</summary>
public sealed record RepoCredentialRequest
{
    /// <summary>The delivery the run is for.</summary>
    public required string DeliveryId { get; init; }

    /// <summary>The workspace it came from.</summary>
    public required string WorkspaceId { get; init; }

    /// <summary>The task's repository (an https clone URL).</summary>
    public required Uri Repository { get; init; }

    /// <summary>Whether the run may push; when false the token should be read-only.</summary>
    public bool CanPush { get; init; }
}

/// <summary>A repository credential for one run.</summary>
public sealed record RepoCredential
{
    /// <summary>User name git sends (for example <c>x-access-token</c> for a GitHub App token).</summary>
    public required string UserName { get; init; }

    /// <summary>The token.</summary>
    public required string Secret { get; init; }

    /// <summary>When the issuer expires it; the run's credential helper stops answering then too.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>No repository credentials: runs use git bundles, or public repositories.</summary>
public sealed class NoRepoCredentials : IRepoCredentialSource
{
    /// <inheritdoc />
    public string Description => "None: runs get code from git bundles, not from your repositories.";

    /// <inheritdoc />
    public Task<RepoCredential?> IssueAsync(RepoCredentialRequest request, CancellationToken cancellationToken) => Task.FromResult<RepoCredential?>(null);

    Task<RepoCredentialResult> IRepoCredentialSource.IssueWithStatusAsync(RepoCredentialRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new RepoCredentialResult(null, NoConnection: true));
}

/// <summary>
/// A run's own git settings, in its run directory: no system or global git settings (so none of the
/// machine owner's credential helpers or tokens), the owner's name and email for commits, and a
/// credential helper that answers only for the task's repository and only while its credential
/// file exists. The runner deletes that file when the run ends.
/// </summary>
/// <remarks>
/// When the role can't push (the original issue), every push is sent to an address git refuses to use, however
/// the command is typed (<c>git push</c>, <c>git -C dir push</c>, from a script, with
/// <c>--no-verify</c>, or to a URL instead of a remote), and a pre-push hook refuses it as a second
/// layer. The run's repository credential is read-only too (the service issues it that way). An
/// agent that rewrites git's settings on purpose can get past the first two, not the third.
/// Pushes over SSH (the original issue), which would use the machine owner's SSH agent and keys rather than the run's
/// credential (on Windows the agent's named pipe is reachable from every run), also go through
/// <see cref="SshWrapperFileName"/>: git runs it for every SSH connection (<c>GIT_SSH_COMMAND</c>, which beats
/// any <c>core.sshCommand</c> or <c>-c</c> setting), and it refuses to start git's push program
/// (<c>git-receive-pack</c>) while fetches go through as before. Only clearing that variable gets past it.
/// When the role can push, the run's pre-push hook still refuses a push to the repository's default branch, any
/// deletion and any ref that isn't a branch (tags included): runs push task branches, and publication and merging are
/// a person's or a later step's. The hooks folder is set in the environment (<c>GIT_CONFIG_COUNT</c>), so a
/// repository's own <c>core.hooksPath</c> can't displace it; the repository's own hooks still run after the run's.
/// That stops a mistaken push, not a deliberate one: <c>--no-verify</c>, <c>-c core.hooksPath=…</c> or the token
/// used outside git get past it, so the repository's branch protection is what guarantees the default branch.
/// </remarks>
internal static class RunGitConfig
{
    public const string ConfigFileName = "gitconfig";
    public const string HelperFileName = "git-credential.sh";
    public const string CredentialFileName = "git-credential";
    public const string HooksDirectoryName = "git-hooks";
    public const string SshWrapperFileName = "git-ssh.sh";

    /// <summary>
    /// Where pushes go when the role can't push: a transport git is told never to use, named so that
    /// git's error says why (<c>fatal: transport 'this-role-cannot-push' not allowed</c>).
    /// </summary>
    public const string NoPushScheme = "this-role-cannot-push";

    /// <summary>Writes the run's git settings and, when given one, its credential.</summary>
    /// <param name="runRoot">The run's directory.</param>
    /// <param name="identity">Who commits are by.</param>
    /// <param name="repository">The task's repository, for the credential helper.</param>
    /// <param name="credential">The run's repository credential, if any.</param>
    /// <param name="canPush">The role's permission profile allows pushing.</param>
    /// <param name="ownerGitConfig">
    /// The owner's own git settings file, for a run that uses the owner's git sign-in (the original issue): it is included, and the
    /// system settings (where Git for Windows keeps its credential manager) stay on, so their credential helper answers.
    /// The no-push rules below still apply on top.
    /// </param>
    /// <param name="others">The task's other repositories (<see cref="Contracts.Messaging.RefKinds.Repository"/>), each with its own credential.</param>
    /// <returns>The variables that point git at them.</returns>
    public static IReadOnlyDictionary<string, string?> Write(string runRoot, GitIdentity identity, Uri? repository, RepoCredential? credential, bool canPush,
        string? sshProxy = null, string? ownerGitConfig = null, IReadOnlyList<(Uri Repository, RepoCredential Credential)>? others = null)
    {
        var config = new StringBuilder();
        if (ownerGitConfig is not null)
        {
            config.Append("# mbus: git settings for this run. The machine's owner lets their own projects use their git sign-in.\n")
                .Append("[include]\n")
                .Append("\tpath = ").Append(ConfigValue(ShellPath(ownerGitConfig))).Append('\n');
        }
        else
        {
            config.Append("# mbus: git settings for this run only. The machine's own git settings and credentials aren't used.\n");
        }
        config.Append("[user]\n")
            .Append("\tname = ").Append(ConfigValue(identity.Name)).Append('\n')
            .Append("\temail = ").Append(ConfigValue(identity.Email)).Append('\n');
        if (ownerGitConfig is null)
        {
            config.Append("[credential]\n")
                .Append("\thelper =\n");
        }
        List<(Uri Repository, RepoCredential Credential)> issued = repository is not null && credential is not null ? [(repository, credential)] : [];
        issued.AddRange(others ?? []);
        if (ownerGitConfig is null && issued.Count > 0)
        {
            var helper = Path.Combine(runRoot, HelperFileName);
            var answers = new List<(Uri Repository, string File)>();
            foreach (var (repo, issuedCredential) in issued)
            {
                // The main repository's file keeps its name; each other repository's gets a number.
                var file = Path.Combine(runRoot, answers.Count == 0 ? CredentialFileName
                    : CredentialFileName + "-" + (answers.Count + 1).ToString(CultureInfo.InvariantCulture));
                File.WriteAllText(file, string.Create(CultureInfo.InvariantCulture,
                    $"{issuedCredential.ExpiresAt.ToUnixTimeSeconds()}\nusername={issuedCredential.UserName}\npassword={issuedCredential.Secret}\n"));
                RestrictToOwner(file);
                answers.Add((repo, file));
            }
            File.WriteAllText(helper, HelperScript(answers));
            config.Append("\thelper = ").Append(ConfigValue("!sh " + ShellQuote(ShellPath(helper)))).Append('\n')
                .Append("\tuseHttpPath = true\n");
        }
        // Every run gets the run's own hooks folder: its pre-push hook decides what the run may push, and each other hook
        // passes on to the repository's own (husky, Git LFS...). The folder is set in the environment as well, which beats
        // a repository's own core.hooksPath (husky sets one on npm install); git before 2.31 reads only the settings file.
        var hooks = ShellPath(Directory.CreateDirectory(Path.Combine(runRoot, HooksDirectoryName)).FullName);
        // Without the owner's settings, only the repository's own can name a hooks folder: a forwarder can tell quickly.
        var quick = ownerGitConfig is null;
        WriteHook(hooks, "pre-push", PrePushScript(canPush, hooks, quick));
        foreach (var name in ForwardedHooks)
        {
            WriteHook(hooks, name, "#!/bin/sh\n" + ForwardToRepositoryHook(hooks, input: null, quick));
        }
        if (!canPush)
        {
            // An empty pushInsteadOf matches every push URL (a remote's or one typed out; https, ssh
            // or a local folder), and git refuses the transport it is rewritten to.
            config.Append("[url \"").Append(NoPushScheme).Append("://push-is-turned-off/\"]\n")
                .Append("\tpushInsteadOf = \"\"\n")
                .Append("[protocol \"").Append(NoPushScheme).Append("\"]\n")
                .Append("\tallow = never\n");
        }
        config.Append("[core]\n")
            .Append("\thooksPath = ").Append(ConfigValue(hooks)).Append('\n');
        var configFile = Path.Combine(runRoot, ConfigFileName);
        File.WriteAllText(configFile, config.ToString());
        var variables = new Dictionary<string, string?>
        {
            ["GIT_CONFIG_GLOBAL"] = configFile,
            ["GIT_CONFIG_NOSYSTEM"] = ownerGitConfig is null ? "1" : null,
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GCM_INTERACTIVE"] = "never",
            // Settings from the environment beat every settings file; only `git -c` on a command line beats them.
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = "core.hooksPath",
            ["GIT_CONFIG_VALUE_0"] = hooks,
        };
        if (!canPush || sshProxy is not null)
        {
            var wrapper = Path.Combine(runRoot, SshWrapperFileName);
            File.WriteAllText(wrapper, SshWrapperScript(!canPush, sshProxy));
            // git runs GIT_SSH_COMMAND with its own sh (Git for Windows brings one), so this works on every system.
            variables["GIT_SSH_COMMAND"] = "sh " + ShellQuote(ShellPath(wrapper));
            // Without it git guesses from "sh" that the command isn't OpenSSH, and wouldn't pass a port or protocol v2.
            variables["GIT_SSH_VARIANT"] = "ssh";
        }
        return variables;
    }

    /// <summary>
    /// Every SSH connection git makes in a run whose role can't push (the original issue): git passes the remote command
    /// (<c>git-receive-pack '&lt;repo&gt;'</c> for a push, <c>git-upload-pack</c> for a fetch) as an argument. A push
    /// is refused; anything else runs <c>ssh</c> as git would have.
    /// </summary>
    /// <summary>
    /// The run's ssh for git: refuses git's push program when the role can't push (the original issue; pushes over SSH would use this
    /// machine's SSH agent and keys), and with <paramref name="proxy"/> connects through the run's network proxy (the original issue),
    /// which the macOS sandbox requires.
    /// </summary>
    private static string SshWrapperScript(bool refusePush, string? proxy)
    {
        var script = new StringBuilder("#!/bin/sh\n");
        if (refusePush)
        {
            script.Append("""
                # mbus: this role can't push. Pushes over SSH would use this machine's SSH agent and keys.
                for arg in "$@"; do
                  case "$arg" in
                    *receive-pack*)
                      echo "mbus: this role's permission profile doesn't allow pushing. Hand the work back with the mbus tools instead." >&2
                      exit 1 ;;
                  esac
                done

                """.ReplaceLineEndings("\n"));
        }
        script.Append(proxy is null
            ? "exec ssh \"$@\"\n"
            : $"# mbus: through this run's network proxy.\nexec ssh -o {ShellQuote($"ProxyCommand=/usr/bin/nc -X connect -x {proxy} %h %p")} \"$@\"\n");
        return script.ToString();
    }

    /// <summary>
    /// The hooks the run's hooks folder passes on to the repository's own. Not the ones git runs for every ref or index
    /// update (<c>reference-transaction</c>, <c>post-index-change</c>): a forwarder there would slow every command.
    /// </summary>
    private static readonly string[] ForwardedHooks =
    [
        "applypatch-msg", "pre-applypatch", "post-applypatch", "pre-commit", "pre-merge-commit", "prepare-commit-msg",
        "commit-msg", "post-commit", "pre-rebase", "post-checkout", "post-merge", "post-rewrite",
    ];

    /// <summary>The message a push to the default branch gets.</summary>
    private const string DefaultBranchRefusal = "This run can't push to the default branch";

    private static void WriteHook(string hooks, string name, string script)
    {
        var file = Path.Combine(hooks, name);
        File.WriteAllText(file, script.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>
    /// The run's pre-push hook. A role that can't push: every push is refused. One that can: it may push branches, never
    /// the repository's default branch (what the remote says its HEAD is, what the clone recorded, and <c>main</c> and
    /// <c>master</c> whatever they say, so an unknown default still can't be pushed), and never delete a branch or tag.
    /// git gives the hook one line per ref it is about to update: <c>&lt;local ref&gt; &lt;local object&gt; &lt;remote
    /// ref&gt; &lt;remote object&gt;</c>, the local object all zeros for a deletion.
    /// </summary>
    private static string PrePushScript(bool canPush, string hooks, bool quick)
    {
        if (!canPush)
        {
            return """
                #!/bin/sh
                # mbus: this role can't push.
                echo "mbus: this role's permission profile doesn't allow pushing. Hand the work back with the mbus tools instead." >&2
                exit 1

                """;
        }
        return $$"""
            #!/bin/sh
            # mbus: what this run may push: branches, but not the repository's default branch, and no deletions.
            input=$(cat)
            defaults=' main master '
            for name in \
              "$(git ls-remote --symref "$2" HEAD 2>/dev/null | sed -n 's|^ref: refs/heads/\([^[:space:]]*\)[[:space:]]*HEAD$|\1|p')" \
              "$(git symbolic-ref --quiet refs/remotes/origin/HEAD 2>/dev/null)" \
              "$(git symbolic-ref --quiet "refs/remotes/$1/HEAD" 2>/dev/null)"; do
              name=${name#refs/remotes/*/}
              [ -z "$name" ] || defaults="$defaults$name "
            done
            # A function, not a loop inside $(...): macOS's /bin/sh (bash 3.2) misreads a case pattern's ) there.
            refusals() {
              while read -r local_ref local_oid remote_ref remote_oid; do
                [ -n "$remote_ref" ] || continue
                case "$local_oid" in
                  *[!0]*) ;;
                  *) echo "mbus: This run can't delete $remote_ref."; continue ;;
                esac
                branch=${remote_ref#refs/heads/}
                if [ "$branch" = "$remote_ref" ]; then
                  echo "mbus: This run can push branches only, not $remote_ref."
                  continue
                fi
                case "$defaults" in
                  *" $branch "*) echo "mbus: {{DefaultBranchRefusal}} $branch; push a task branch." ;;
                esac
              done
            }
            refused=$(printf '%s\n' "$input" | refusals)
            if [ -n "$refused" ]; then
              printf '%s\n' "$refused" >&2
              exit 1
            fi
            {{ForwardToRepositoryHook(hooks, input: "$input", quick)}}
            """;
    }

    /// <summary>
    /// Runs the repository's own hook of the same name, if it has one: from the hooks folder its own settings name, else its
    /// <c>.git/hooks</c>. <paramref name="input"/> is what to give it on standard input when the run's hook has read it
    /// already. With <paramref name="quick"/>, a repository whose settings name no hooks folder and that has no such hook
    /// is told apart without starting git (each git a hook starts costs a commit about 0.2 s on Windows).
    /// </summary>
    private static string ForwardToRepositoryHook(string hooks, string? input, bool quick)
    {
        var runnable = OperatingSystem.IsWindows() ? "-f" : "-x";
        var run = input is null
            ? "exec \"$dir/$hook\" \"$@\"\n"
            : $"{{ [ -z \"{input}\" ] || printf '%s\\n' \"{input}\"; }} | \"$dir/$hook\" \"$@\"\n";
        var shortcut = !quick ? "" : """
            if [ -z "$GIT_DIR" ] && [ -d .git ] && [ -f .git/config ] && [ ! -e ".git/hooks/$hook" ]; then
              own=
              while IFS= read -r line; do
                case "$line" in *[hH][oO][oO][kK][sS][pP][aA][tT][hH]*|*\[[iI][nN][cC][lL][uU][dD][eE]*) own=1; break ;; esac
              done < .git/config
              [ -n "$own" ] || exit 0
            fi

            """;
        return $$"""
            # mbus: the run's hooks folder stands in for the repository's, so this passes the hook on to the repository's own.
            hook=${0##*/}
            [ "$MBUS_FORWARDED_HOOK" != "$hook" ] || exit 0
            {{shortcut}}dir=$(GIT_CONFIG_COUNT=0 git rev-parse --git-path hooks 2>/dev/null) || exit 0
            if [ "$dir" = {{ShellQuote(hooks)}} ]; then
              dir=$(git rev-parse --git-common-dir 2>/dev/null) || exit 0
              dir=$dir/hooks
            fi
            [ {{runnable}} "$dir/$hook" ] || exit 0
            # A repository's hooks folder set to the run's own would otherwise come back here.
            export MBUS_FORWARDED_HOOK="$hook"
            {{run}}
            """;
    }

    /// <summary>Withdraws the run's credential: its helper finds no file and answers nothing.</summary>
    public static void Withdraw(string runRoot)
    {
        string[] files = [Path.Combine(runRoot, CredentialFileName)];
        try
        {
            files = [.. files, .. Directory.EnumerateFiles(runRoot, CredentialFileName + "-*")];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        foreach (var file in files)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// git's credential protocol on stdin (<c>protocol=</c>, <c>host=</c>, <c>path=</c> lines, then a
    /// blank line); the answer on stdout. POSIX sh, which git also brings with it on Windows.
    /// </summary>
    private static string HelperScript(IReadOnlyList<(Uri Repository, string File)> answers)
    {
        var cases = new StringBuilder();
        foreach (var (repository, file) in answers)
        {
            var host = repository.IsDefaultPort ? repository.Host : repository.Authority;
            cases.Append("  ").Append(ShellQuote(host.ToLowerInvariant() + "/" + RepoPath(repository.AbsolutePath)))
                .Append(") file=").Append(ShellQuote(ShellPath(file))).Append(" ;;\n");
        }
        var names = string.Join(", ", answers.Select(a => a.Repository.ToString()));
        return $$"""
            #!/bin/sh
            # mbus: this run's repository credentials. They answer only for {{names}},
            # and only while the run lasts: the runner deletes the credential files when the run ends.
            [ "$1" = get ] || exit 0
            protocol= host= path=
            cr=$(printf '\r')
            while IFS= read -r line; do
              line=${line%"$cr"}
              case "$line" in
                '') break ;;
                protocol=*) protocol=${line#protocol=} ;;
                host=*) host=${line#host=} ;;
                path=*) path=${line#path=} ;;
              esac
            done
            path=${path%/}
            case "$path" in *.[gG][iI][tT]) path=${path%????} ;; esac
            host=$(printf '%s' "$host" | tr '[:upper:]' '[:lower:]')
            [ "$protocol" = https ] || exit 0
            case "$host/$path" in
            {{cases}}  *) exit 0 ;;
            esac
            [ -f "$file" ] || exit 0
            expires=$(sed -n 1p "$file")
            [ "$(date +%s)" -lt "$expires" ] || exit 0
            sed -n '2,3p' "$file"

            """.ReplaceLineEndings("\n");
    }

    private static string RepoPath(string absolutePath)
    {
        var path = Uri.UnescapeDataString(absolutePath).Trim('/');
        return path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
    }

    /// <summary>A path as git's sh reads it: forward slashes (it accepts <c>C:/…</c> on Windows).</summary>
    private static string ShellPath(string path) => OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path;

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string ConfigValue(string value)
    {
        if (value.Contains('\n') || value.Contains('\r'))
        {
            throw new ArgumentException("A git setting can't span lines.", nameof(value));
        }
        return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static void RestrictToOwner(string file)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}

/// <summary>Who commits made in a run are by.</summary>
internal sealed record GitIdentity(string Name, string Email);
