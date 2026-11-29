using MessageBus.Cli.Update;

namespace MessageBus.Cli.Runner.Service;

/// <summary>
/// Keeps the launch agent alive across runner failures and updates. In a GUI domain's on-demand-only mode,
/// launchd can defer KeepAlive respawns indefinitely, even after a failed exit. Only an intentional stop ends
/// this supervisor; launchd's KeepAlive remains a fallback if the supervisor itself fails.
/// </summary>
internal static class MacRunnerSupervisor
{
    internal const string ArgumentMarker = "mbus-runner-supervisor";
    internal const int RestartDelaySeconds = 5;

    internal static bool HasUpdateHook(string script, string quotedHook)
    {
        var guard = $"if [ -f {quotedHook} ]; then";
        var background = $"/bin/sh {quotedHook} &";
        var supervised = $"run_child /bin/sh {quotedHook}";
        var lines = script.Split('\n');
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i - 1].Trim() == guard)
            {
                var invocation = lines[i].Trim();
                if (invocation == background || invocation == supervised)
                    return true;
            }
        }

        return false;
    }

    internal static string Script(string directory)
    {
        var stop = DotnetToolUpdater.Sh(Path.Combine(directory, RunnerInstance.StopFile));
        var hook = DotnetToolUpdater.Sh(Path.Combine(directory, "update", "wrapper.sh"));
        // The actual mbus command is passed as positional arguments, never evaluated as shell source.
        // Run children in the background so wait is interruptible and TERM reaches the active child.
        // This includes the updater and retry delay, so bootout cannot leave a supervisor restarting work.
        // Traps record intent and signal a tracked child; waiting and exit stay in normal flow.
        return $$"""
            child=
            stopping=
            stop_supervisor() {
                trap '' TERM INT
                if [ -n "$child" ]; then
                    kill -TERM "$child" 2>/dev/null || :
                    wait "$child" 2>/dev/null || :
                fi
                exit 0
            }
            request_stop() {
                stopping=1
                if [ -n "$child" ]; then
                    kill -TERM "$child" 2>/dev/null || :
                fi
            }
            trap request_stop TERM INT
            run_child() {
                [ -n "$stopping" ] && stop_supervisor
                "$@" &
                child=$!
                [ -n "$stopping" ] && stop_supervisor
                wait "$child"
                result=$?
                [ -n "$stopping" ] && stop_supervisor
                child=
            }
            while [ ! -f {{stop}} ]; do
                if [ -f {{hook}} ]; then
                    run_child /bin/sh {{hook}}
                fi
                [ -f {{stop}} ] && exit 0
                run_child "$@"
                [ "$result" -eq 0 ] && exit 0
                [ -f {{stop}} ] && exit 0
                printf 'mbus runner supervisor: runner exited with code %s; restarting in {{RestartDelaySeconds}} seconds.\n' "$result" >&2
                run_child sleep {{RestartDelaySeconds}}
            done
            exit 0
            """.ReplaceLineEndings("\n");
    }
}
