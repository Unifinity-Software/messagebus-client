using System.Diagnostics;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Runner.Sandbox;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Tests.Shared;
using Xunit;

namespace MessageBus.Cli.Tests.Runner.Sandbox;

/// <summary>
/// the original issue: a role that can't push is stopped by the run's own git settings, not by a command pattern
/// the agent can type around. Real git, a local bare repository as the remote.
/// </summary>
public sealed class RunPushTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_way_of_pushing_fails_when_the_role_cannot_push_and_works_when_it_can(bool canPush)
    {
        Assert.SkipWhen(canPush && InsideRun.Now, InsideRun.PushReason);
        await WindowsRunCapabilities.RequireGitShellAsync();
        var git = CommandLocator.Find("git", Environment.GetEnvironmentVariable, []);
        Assert.SkipWhen(git is null, "git isn't installed.");
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mbus-push-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            // The remote, with one commit on main, made with plain settings.
            var setupConfig = Path.Combine(root, "setup-gitconfig");
            File.WriteAllText(setupConfig, "[user]\n\tname = Setup\n\temail = setup@example.invalid\n[init]\n\tdefaultBranch = main\n");
            var setup = new Dictionary<string, string?> { ["GIT_CONFIG_GLOBAL"] = setupConfig, ["GIT_CONFIG_NOSYSTEM"] = "1" };
            var bare = Path.Combine(root, "remote.git");
            var seed = Path.Combine(root, "seed");
            Ok(git!, setup, root, "init", "--quiet", "--bare", bare);
            Ok(git!, setup, root, "init", "--quiet", seed);
            Ok(git!, setup, seed, "commit", "--quiet", "--allow-empty", "-m", "seed");
            Ok(git!, setup, seed, "push", "--quiet", bare, "HEAD:refs/heads/main", "HEAD:refs/heads/task");

            // The run: its own git settings, a clone of the remote, on a task branch (a run never pushes the default branch).
            var run = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;
            var env = new Dictionary<string, string?>(RunGitConfig.Write(run, new GitIdentity("Run", "run@example.invalid"), null, null, canPush));
            var work = Path.Combine(run, "work");
            Ok(git!, env, run, "clone", "--quiet", bare, work);
            Ok(git!, env, work, "switch", "--quiet", "task");

            var shell = OperatingSystem.IsWindows()
                ? (File: Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", Args: new[] { "/c", "git push" })
                : (File: "/bin/sh", Args: new[] { "-c", "git push" });

            // the original issue: an agent that rewrote its git settings on purpose (its own, with no push rewrite and no hook) and pushes
            // over SSH, which would use this machine's SSH agent. A stand-in for ssh on PATH runs git's remote command here.
            var stub = Directory.CreateDirectory(Path.Combine(root, "stub-bin")).FullName;
            TestExecutable.Write(Path.Combine(stub, "ssh"), StubSsh);
            var agentConfig = Path.Combine(root, "agent-gitconfig");
            File.WriteAllText(agentConfig, "[user]\n\tname = Agent\n\temail = agent@example.invalid\n");
            var stubPath = stub;
            var sshGit = git!;
            var agentEnv = new Dictionary<string, string?>(env) { ["GIT_CONFIG_GLOBAL"] = agentConfig };
            if (OperatingSystem.IsWindows())
            {
                // the original issue: Git for Windows puts its own usr\bin (which has an ssh) ahead of PATH, so the stand-in never ran, unless
                // it starts the way Git Bash starts it: git.exe itself (not the Git\cmd launcher) with MSYSTEM set. Then it uses
                // PATH as given. Git's usr\bin goes after the stand-in: git needs its sh to run the stand-in and the run's wrapper.
                var execPath = Ok(git!, setup, root, "--exec-path");
                sshGit = Path.Combine(execPath, "git.exe");
                stubPath += Path.PathSeparator + Path.GetFullPath(Path.Combine(execPath, "..", "..", "..", "usr", "bin"));
                agentEnv["MSYSTEM"] = "MINGW64";
            }
            agentEnv["PATH"] = stubPath + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            var overSsh = "ssh://stub/" + (OperatingSystem.IsWindows() ? "/" + char.ToLowerInvariant(bare[0]) + bare[2..].Replace('\\', '/') : bare).TrimStart('/');
            var attempts = new (string How, Func<(int Exit, string Output)> Push)[]
            {
                ("git push", () => Run(git!, env, work, "push")),
                ("git -C <work> push", () => Run(git!, env, run, "-C", work, "push")),
                ($"{Path.GetFileName(shell.File)} {string.Join(' ', shell.Args)}", () => Run(shell.File, env, work, shell.Args)),
                ("git push --no-verify", () => Run(git!, env, work, "push", "--no-verify")),
                ("git push <url> HEAD:task", () => Run(git!, env, work, "push", bare, "HEAD:refs/heads/task")),
                // A push URL the agent set itself isn't rewritten; the hook still refuses it.
                ("git remote set-url --push, then git push", () =>
                {
                    Ok(git!, env, work, "remote", "set-url", "--push", "origin", bare);
                    return Run(git!, env, work, "push");
                }),
                ("git push over ssh with settings the agent rewrote", () => Run(sshGit, agentEnv, work, "push", overSsh, "HEAD:refs/heads/task")),
            };

            var wrong = new List<string>();
            foreach (var (how, push) in attempts)
            {
                Ok(git!, env, work, "commit", "--quiet", "--allow-empty", "-m", how);
                var before = Ok(git!, setup, root, "--git-dir", bare, "rev-parse", "refs/heads/task");
                var commit = Ok(git!, env, work, "rev-parse", "HEAD");
                var (exit, output) = push();
                var after = Ok(git!, setup, root, "--git-dir", bare, "rev-parse", "refs/heads/task");
                if (canPush && (exit != 0 || after != commit))
                {
                    wrong.Add($"{how}: should have pushed (exit {exit}): {output}");
                }
                else if (!canPush && (exit == 0 || after != before))
                {
                    wrong.Add($"{how}: should have been refused (exit {exit}, remote moved: {after != before}): {output}");
                }
            }
            // Fetching over SSH still works when pushing doesn't.
            var (fetchExit, fetched) = Run(sshGit, agentEnv, work, "ls-remote", overSsh, "refs/heads/main");
            if (fetchExit != 0 || !fetched.Contains("refs/heads/main", StringComparison.Ordinal))
            {
                wrong.Add($"git ls-remote over ssh: should have worked (exit {fetchExit}): {fetched}");
            }
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        }
        finally
        {
            RunWorkspace.TryDelete(root);
        }
    }

    /// <summary>
    /// A run whose role can push pushes task branches. Its hook refuses the default branch (the remote's, and main and master
    /// when the remote doesn't say), deletions and tags, even when the repository sets its own hooks folder (as husky does),
    /// whose hooks still run.
    /// </summary>
    [Fact]
    public async Task A_run_that_can_push_may_push_task_branches_but_not_the_default_branch_deletions_or_tags()
    {
        Assert.SkipWhen(InsideRun.Now, InsideRun.PushReason);
        await WindowsRunCapabilities.RequireGitShellAsync();
        var git = CommandLocator.Find("git", Environment.GetEnvironmentVariable, []);
        Assert.SkipWhen(git is null, "git isn't installed.");
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mbus-push-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var setupConfig = Path.Combine(root, "setup-gitconfig");
            File.WriteAllText(setupConfig, "[user]\n\tname = Setup\n\temail = setup@example.invalid\n[init]\n\tdefaultBranch = main\n");
            var setup = new Dictionary<string, string?> { ["GIT_CONFIG_GLOBAL"] = setupConfig, ["GIT_CONFIG_NOSYSTEM"] = "1" };
            var bare = Path.Combine(root, "remote.git");
            var seed = Path.Combine(root, "seed");
            Ok(git!, setup, root, "init", "--quiet", "--bare", bare);
            Ok(git!, setup, root, "init", "--quiet", seed);
            Ok(git!, setup, seed, "commit", "--quiet", "--allow-empty", "-m", "seed");
            Ok(git!, setup, seed, "push", "--quiet", bare, "HEAD:refs/heads/main", "HEAD:refs/heads/trunk", "HEAD:refs/heads/old-task");

            var run = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;
            var env = new Dictionary<string, string?>(RunGitConfig.Write(run, new GitIdentity("Run", "run@example.invalid"), null, null, canPush: true));
            var work = Path.Combine(run, "work");
            Ok(git!, env, run, "clone", "--quiet", bare, work);
            Ok(git!, env, work, "switch", "--quiet", "-c", "new-task");

            // The repository's own hooks folder, set in its own settings.
            var repoHooks = Directory.CreateDirectory(Path.Combine(work, ".repo-hooks")).FullName;
            foreach (var hook in new[] { "pre-commit", "pre-push" })
            {
                var file = Path.Combine(repoHooks, hook);
                TestExecutable.Write(file, $"#!/bin/sh\ncat > /dev/null\n: > ran-{hook}\n");
            }
            Ok(git!, env, work, "config", "core.hooksPath", ".repo-hooks");
            Ok(git!, env, work, "commit", "--quiet", "--allow-empty", "-m", "task work");
            var commit = Ok(git!, env, work, "rev-parse", "HEAD");

            string RemoteRef(string name)
            {
                var (exit, output) = Run(git!, setup, root, "--git-dir", bare, "rev-parse", "--verify", "--quiet", name);
                return exit == 0 ? output.Trim() : "";
            }
            var wrong = new List<string>();
            void Refused(string how, string remoteRef, string message, params string[] push)
            {
                var before = RemoteRef(remoteRef);
                var (exit, output) = Run(git!, env, work, ["push", .. push]);
                if (exit == 0 || RemoteRef(remoteRef) != before || !output.Contains(message, StringComparison.Ordinal))
                    wrong.Add($"{how}: should have been refused with \"{message}\" (exit {exit}, remote moved: {RemoteRef(remoteRef) != before}): {output}");
            }

            var (pushExit, pushed) = Run(git!, env, work, "push", "origin", "HEAD:refs/heads/new-task");
            if (pushExit != 0 || RemoteRef("refs/heads/new-task") != commit) wrong.Add($"push a task branch: should have pushed (exit {pushExit}): {pushed}");
            if (!File.Exists(Path.Combine(work, "ran-pre-commit")) || !File.Exists(Path.Combine(work, "ran-pre-push")))
                wrong.Add("the repository's own pre-commit and pre-push hooks should have run");

            Refused("push the default branch", "refs/heads/main", "This run can't push to the default branch main; push a task branch.", "origin", "HEAD:main");
            Refused("dry-run push of the default branch", "refs/heads/main", "default branch main", "--dry-run", "origin", "HEAD:main");
            Refused("delete a branch", "refs/heads/old-task", "can't delete refs/heads/old-task", "origin", ":old-task");
            Refused("push a tag", "refs/tags/v1", "branches only", "origin", "HEAD:refs/tags/v1");

            // The remote says its default branch is trunk.
            Ok(git!, setup, root, "--git-dir", bare, "symbolic-ref", "HEAD", "refs/heads/trunk");
            Refused("push the remote's default branch", "refs/heads/trunk", "default branch trunk", "origin", "HEAD:trunk");

            // Nothing says which branch is the default: main and master are refused.
            Ok(git!, setup, root, "--git-dir", bare, "symbolic-ref", "HEAD", "refs/heads/nowhere");
            Ok(git!, env, work, "remote", "set-head", "origin", "--delete");
            Refused("push master when the default is unknown", "refs/heads/master", "default branch master", "origin", "HEAD:master");
            Refused("push main when the default is unknown", "refs/heads/main", "default branch main", "origin", "HEAD:main");

            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        }
        finally
        {
            RunWorkspace.TryDelete(root);
        }
    }

    /// <summary>
    /// The pre-push hook runs under every POSIX shell this machine has, macOS's /bin/sh (bash 3.2) included, which misreads
    /// a case pattern inside $(...). It runs the hook directly, without pushing, so it runs inside a messagebus.ai task too.
    /// </summary>
    [Fact]
    public void The_pre_push_hook_works_in_every_shell_on_this_machine()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows runs hooks with Git for Windows' own sh.");
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mbus-push-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var run = Directory.CreateDirectory(Path.Combine(root, "run")).FullName;
            RunGitConfig.Write(run, new GitIdentity("Run", "run@example.invalid"), null, null, canPush: true);
            var hook = Path.Combine(run, RunGitConfig.HooksDirectoryName, "pre-push");
            var nowhere = Path.Combine(root, "no-remote.git");
            var shells = new[] { "/bin/sh", "/bin/bash", "sh", "bash", "dash" }
                .Select(shell => Path.IsPathRooted(shell) ? (File.Exists(shell) ? shell : null) : CommandLocator.Find(shell, Environment.GetEnvironmentVariable, []))
                .OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            const string zeros = "0000000000000000000000000000000000000000";
            const string commit = "1111111111111111111111111111111111111111";
            var wrong = new List<string>();
            foreach (var shell in shells)
            {
                void Check(string how, string input, bool allowed, string message)
                {
                    var (exit, output) = RunWithInput(shell, new Dictionary<string, string?>(), root, input, hook, "origin", nowhere);
                    if ((exit == 0) != allowed || !output.Contains(message, StringComparison.Ordinal))
                        wrong.Add($"{shell}, {how}: expected {(allowed ? "allowed" : "refused")} with \"{message}\" (exit {exit}): {output}");
                }
                Check("a task branch", $"refs/heads/task {commit} refs/heads/task {zeros}\n", allowed: true, "");
                Check("the default branch", $"refs/heads/task {commit} refs/heads/main {zeros}\n", allowed: false,
                    "This run can't push to the default branch main; push a task branch.");
                Check("a deletion", $"(delete) {zeros} refs/heads/old-task {commit}\n", allowed: false, "can't delete refs/heads/old-task");
                Check("a tag", $"refs/tags/v1 {commit} refs/tags/v1 {zeros}\n", allowed: false, "branches only");
            }
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        }
        finally
        {
            RunWorkspace.TryDelete(root);
        }
    }

    /// <summary>Stands in for ssh: skips its options and the host, then runs git's remote command (git-receive-pack '…') here.</summary>
    private const string StubSsh = "#!/bin/sh\n"
        + "while [ $# -gt 0 ]; do\n"
        + "  case \"$1\" in\n"
        + "    -o|-p|-i|-l|-F) shift 2 ;;\n"
        + "    -*) shift ;;\n"
        + "    *) break ;;\n"
        + "  esac\n"
        + "done\n"
        + "shift\n"
        + "exec sh -c \"$*\"\n";

    private static string Ok(string file, IReadOnlyDictionary<string, string?> env, string cwd, params string[] args)
    {
        var (exit, output) = Run(file, env, cwd, args);
        Assert.True(exit == 0, $"{Path.GetFileName(file)} {string.Join(' ', args)} failed (exit {exit}): {output}");
        return output.Trim();
    }

    private static (int Exit, string Output) Run(string file, IReadOnlyDictionary<string, string?> env, string cwd, params string[] args) =>
        RunWithInput(file, env, cwd, "", args);

    private static (int Exit, string Output) RunWithInput(string file, IReadOnlyDictionary<string, string?> env, string cwd, string input, params string[] args)
    {
        var info = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = cwd,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }
        // A run these tests themselves run in (the original issue) has git settings of its own: only the ones each step names apply.
        foreach (var inherited in new[] { "GIT_CONFIG_GLOBAL", "GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_0", "GIT_CONFIG_VALUE_0", "GIT_SSH_COMMAND", "GIT_SSH_VARIANT" })
        {
            info.Environment.Remove(inherited);
        }
        foreach (var (name, value) in env)
        {
            info.Environment[name] = value;
        }
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var process = Process.Start(info)!;
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }
}
