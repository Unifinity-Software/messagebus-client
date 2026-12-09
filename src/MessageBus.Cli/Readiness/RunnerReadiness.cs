using System.Collections.Concurrent;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Runner.Agents;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Runner;

namespace MessageBus.Cli.Readiness;

/// <summary>
/// What this machine can take, as the runner knows it (the original issue, the original issue). At start-up and on each rescan it
/// learns the scan (<see cref="Scanned"/>): an agent the scan marked not ready (git doesn't work, it
/// can't use its sign-in) isn't offered work by the service, and a delivery for it anyway is declined
/// as <see cref="DeclineReason.MachineNotReady"/> (<see cref="Admit"/>). A run that fails because of
/// the machine rather than the task (macOS's git placeholder, "Not logged in") is handed back the
/// same way (<see cref="Watch"/>): its settle carries <see cref="RunnerSettle.Declined"/>, the agent
/// is marked not ready and the service is told at once, until the next rescan clears the mark.
/// A delivery for a not-ready agent means the service thinks otherwise (someone ran
/// <c>mbus connect --rescan</c> after a fix): it is declined, and the runner scans again (at most
/// once a minute) so it picks up the fix, or tells the service again that it isn't fixed.
/// </summary>
/// <param name="log">Status lines.</param>
/// <param name="time">Clock for how often a decline may start a scan.</param>
/// <param name="advice">
/// the original issue: rewrites the mbus commands in the lines printed here so they start this mbus (<see cref="Hosting.MbusOnPath.Advice"/>).
/// Only for this machine's own output: reasons sent to the service stay as they are, because the full path names the user's folders.
/// </param>
/// <param name="health">
/// Where the marks that outlast automatic rescans are kept, for <c>mbus doctor</c> and <c>mbus connect --rescan</c> (which empties it);
/// emptied here, because a runner start clears them.
/// </param>
/// <remarks>
/// Two kinds of marks outlast automatic rescans (a decline's, a reconnect's) and clear on an explicit one (the
/// dashboard's or <c>mbus connect --rescan</c>), a runner restart, or when their time is up:
/// a model a task named that the agent said isn't available (<see cref="ModelUnavailableFor"/>), left out of that
/// agent's models while the agent stays ready; and an agent that failed to start <see cref="StartupFailureLimit"/>
/// times within <see cref="StartupFailureWindow"/>, marked not ready for <see cref="FailingAgentFor"/>.
/// </remarks>
public sealed class RunnerReadiness(TextWriter log, TimeProvider? time = null, Func<string, string>? advice = null, AgentHealthStore? health = null)
{
    /// <summary>Shortest time between scans started by declines.</summary>
    public static readonly TimeSpan RescanInterval = TimeSpan.FromMinutes(1);

    /// <summary>How long a model the agent said isn't available stays out of its models.</summary>
    public static readonly TimeSpan ModelUnavailableFor = TimeSpan.FromHours(1);

    /// <summary>How many runs that failed to start, within <see cref="StartupFailureWindow"/>, mark the agent not ready.</summary>
    public const int StartupFailureLimit = 3;

    /// <summary>The window <see cref="StartupFailureLimit"/> failed starts must fall in.</summary>
    public static readonly TimeSpan StartupFailureWindow = TimeSpan.FromMinutes(30);

    /// <summary>How long an agent that kept failing to start stays not ready, unless an explicit rescan clears it first.</summary>
    public static readonly TimeSpan FailingAgentFor = TimeSpan.FromMinutes(30);

    private readonly object _gate = new();
    private readonly TextWriter _log = TextWriter.Synchronized(log);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private Func<CancellationToken, Task>? _rescan;
    private DateTimeOffset? _lastRescan;
    private readonly ConcurrentDictionary<string, (AgentKind Kind, string? Model)> _deliveries = new(StringComparer.Ordinal);
    private readonly Dictionary<(AgentKind Kind, string? Account), string> _scanned = [];
    private readonly Dictionary<AgentKind, string> _marked = [];
    private readonly Dictionary<(AgentKind Kind, string Model), DateTimeOffset> _unavailableModels = [];
    private readonly Dictionary<AgentKind, (string Reason, DateTimeOffset Until)> _failing = [];
    private readonly Dictionary<AgentKind, List<DateTimeOffset>> _failedStarts = [];
    private readonly AgentHealthStore? _health = Cleared(health);
    private ITimer? _expiry;
    private MachineInventory? _inventory;

    private static AgentHealthStore? Cleared(AgentHealthStore? health)
    {
        health?.Clear();
        return health;
    }

    /// <summary>
    /// Learns a fresh scan before it is sent: what it found not ready, and nothing marked since the last
    /// one (a rescan is how a fixed machine says so). Prints what is ready and what to fix.
    /// </summary>
    /// <returns>The inventory to send.</returns>
    public MachineInventory Scanned(MachineInventory inventory, Func<string, string?> env)
    {
        var agents = inventory.Agents.Select(a => a is { Found: true, SignedIn: false, NotReady: null }
            ? a with { NotReady = SignInChecks.NotSignedIn(a.Kind) } : a).ToList();
        var unavailable = agents.Where(a => !agents.Any(other => other.Kind == a.Kind && other is { Found: true, SignedIn: true, NotReady: null }))
            .Select(a => CapabilityNames.Format(CapabilityNames.AgentPrefix, AgentKinds.Name(a.Kind))).ToHashSet(StringComparer.Ordinal);
        inventory = inventory with { Agents = agents, Capabilities = [.. inventory.Capabilities.Where(c => !unavailable.Contains(c))] };
        lock (_gate)
        {
            _inventory = inventory;
            _scanned.Clear();
            _marked.Clear();
            foreach (var agent in inventory.Agents.Where(a => a is { Found: true, NotReady: not null }))
            {
                _scanned[(agent.Kind, agent.Account)] = agent.NotReady!;
            }
            // Marks that outlast this scan (unless mbus connect --rescan emptied the file or their time is up).
            Reload();
            inventory = Marked(inventory);
        }
        var found = inventory.Agents.Where(a => a.Found).ToList();
        var ready = found.Where(a => a is { Kind: not AgentKind.Codex, SignedIn: true, NotReady: null }).Select(a => $"{AgentKinds.DisplayName(a.Kind)}{(a.Version is { } v ? " " + v : "")}").ToList();
        var codexConfigured = found.Any(a => a is { Kind: AgentKind.Codex, SignedIn: true, NotReady: null });
        var tools = inventory.Capabilities.Where(c => c.StartsWith(CapabilityNames.ToolPrefix + ":", StringComparison.Ordinal))
            .Select(c => c[(CapabilityNames.ToolPrefix.Length + 1)..]).ToList();
        if (ready.Count > 0) _log.WriteLine($"Ready to run: {string.Join(", ", ready)}.");
        if (codexConfigured) _log.WriteLine($"Codex credentials configured. {Local(CodexAuthentication.VerifyAccess)}");
        if (ready.Count == 0 && !codexConfigured) _log.WriteLine("No agent on this machine can take work yet.");
        foreach (var problem in found.Where(a => a.NotReady is not null).GroupBy(a => a.NotReady!))
        {
            _log.WriteLine($"Not ready: {string.Join(", ", problem.Select(a => AgentKinds.DisplayName(a.Kind)))}. {Local(problem.Key)}");
        }
        if (found.Any(a => a is { Kind: AgentKind.ClaudeCode, NotReady: null }) && SignInChecks.SshKeychainWarning(env) is { } warning)
        {
            _log.WriteLine(warning);
        }
        _log.WriteLine(tools.Count > 0 ? $"Toolchains: {string.Join(", ", tools)}." : "No toolchains found (git, dotnet, node, …).");
        return inventory;
    }

    /// <summary>A line for this machine's own output, with its mbus commands starting this mbus.</summary>
    private string Local(string text) => advice?.Invoke(text) ?? text;

    /// <summary>Why a delivery for <paramref name="kind"/> can't run here now, or null; remembers the delivery's agent for its settle.</summary>
    public string? Admit(TaskDelivery delivery, AgentKind kind) => Admit(delivery, kind, null);

    /// <summary>Admission for a specific saved or central account; another account's missing sign-in does not block it.</summary>
    public string? Admit(TaskDelivery delivery, AgentKind kind, string? account)
    {
        var model = string.IsNullOrWhiteSpace(delivery.Model) ? null : delivery.Model;
        lock (_gate)
        {
            if (_failing.ContainsKey(kind) || model is not null && _unavailableModels.ContainsKey((kind, model)))
            {
                Reload(); // mbus connect --rescan may have cleared it since
            }
            if (_marked.TryGetValue(kind, out var reason) || _scanned.TryGetValue((kind, account), out reason)
                || _failing.TryGetValue(kind, out var failing) && (reason = failing.Reason) is not null)
            {
                RescanSoon();
                return Tagged(reason);
            }
            if (model is not null && _unavailableModels.TryGetValue((kind, model), out var until))
            {
                // The service's view is older than the mark: the rescan tells it again.
                RescanSoon();
                return Tagged($"{AgentKinds.DisplayName(kind)} said model \"{model}\" isn't available here. It is offered again in {Minutes(until - _time.GetUtcNow())} min, or at once after mbus connect --rescan.");
            }
        }
        _deliveries[delivery.DeliveryId] = (kind, model);
        return null;
    }

    /// <summary>
    /// An explicit rescan (the dashboard's, the service's on request): forgets the models and agents marked for a while,
    /// and the failed starts counted, before the scan that follows.
    /// </summary>
    public void ClearMarks()
    {
        bool had;
        lock (_gate)
        {
            had = _unavailableModels.Count > 0 || _failing.Count > 0;
            _unavailableModels.Clear();
            _failing.Clear();
            _failedStarts.Clear();
            _expiry?.Dispose();
            _expiry = null;
            _health?.Clear();
        }
        if (had) _log.WriteLine("Rescan: offering again the models and agents marked after failed runs.");
    }

    /// <summary>
    /// The reason as the thread shows it (its last error, and the reason of its status change):
    /// <c>machine-not-ready on {host}: …</c>. Orchestrators (the mbus-orchestrate skill) look for the literal
    /// <c>machine-not-ready</c> to tell a machine problem from a task failure.
    /// </summary>
    private string Tagged(string reason)
    {
        var host = _inventory?.HostName is { Length: > 0 } name ? " on " + name : "";
        return $"machine-not-ready{host}: {reason}";
    }

    /// <summary>How to scan again and send the result (the engine's rescan), for declines that may be out of date.</summary>
    public void RescanWith(Func<CancellationToken, Task> rescan) => _rescan = rescan;

    private void RescanSoon()
    {
        var now = _time.GetUtcNow();
        if (_rescan is not { } rescan || (_lastRescan is { } last && now - last < RescanInterval))
        {
            return;
        }
        _lastRescan = now;
        RescanInBackground(rescan);
    }

    private void RescanInBackground(Func<CancellationToken, Task> rescan)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await rescan(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                await _log.WriteLineAsync($"Couldn't scan this machine again: {ex.Message}").ConfigureAwait(false);
            }
        });
    }

    /// <summary>The service client the engine uses: settles of runs that failed because of the machine are handed back.</summary>
    public IRunnerServiceClient Watch(IRunnerServiceClient service) => new Watched(this, service);

    /// <summary>
    /// Whether a run's failure is the machine's, not the task's: git is macOS's placeholder or missing,
    /// or the agent can't use its sign-in (it answered without using the model). Null when it is the task's.
    /// </summary>
    internal static (bool WholeMachine, string Reason)? Classify(AgentKind kind, SettleResult result, bool usesDefault = true)
    {
        if (result.Status is not (SettleStatus.Failed or SettleStatus.Abandoned) || result.Error is not { Length: > 0 } error)
        {
            return null;
        }
        if (MachineTools.IsDeveloperToolsPlaceholder(error) || error.Contains("git isn't installed on this machine", StringComparison.Ordinal))
        {
            return (true, (MachineTools.IsDeveloperToolsPlaceholder(error)
                ? "git on this machine is only macOS's placeholder: Apple's command line developer tools aren't installed. Fix: run xcode-select --install on the Mac"
                : "git isn't installed on this machine. Fix: install git") + ", then mbus connect --rescan or restart mbus runner.");
        }
        var usedModel = UsedModel(result);
        if (!usedModel && usesDefault && kind == AgentKind.Copilot && result.ExitCode == 1
            && CopilotModelDiagnostic.Explain(error) is { } modelProblem)
        {
            return (false, modelProblem);
        }
        if (!usedModel && kind == AgentKind.Codex && CodexAuthentication.Refusal(error) is { } refusal)
        {
            return (false, refusal);
        }
        if (!usedModel && (error.Contains("Not logged in", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Please run /login", StringComparison.OrdinalIgnoreCase)
            || error.Contains("Invalid API key", StringComparison.OrdinalIgnoreCase)
            || kind == AgentKind.Copilot && error.Contains("Copilot can be authenticated", StringComparison.OrdinalIgnoreCase)))
        {
            if (kind is AgentKind.Copilot or AgentKind.OpenCode or AgentKind.Antigravity)
                return (false, SignInChecks.NotSignedIn(kind));
            return (false, $"{AgentKinds.DisplayName(kind)} couldn't use its sign-in when it ran here. Fix: {(kind == AgentKind.Codex ? "run codex login" : "run claude setup-token and set " + SignInChecks.ClaudeTokenVariable + " where mbus runner starts (for the runner service, run mbus runner install again from a shell where it is set), or start the runner from the machine's own terminal")}, then mbus connect --rescan or restart mbus runner.");
        }
        return null;
    }

    private RunnerSettle Review(RunnerSettle settle, out MachineInventory? changed)
    {
        changed = null;
        if (settle.Declined is not null)
        {
            return settle; // already handed back for its own reason (a declined run approval, the original issue)
        }
        if (!_deliveries.TryGetValue(settle.DeliveryId, out var agentInfo))
        {
            return settle;
        }
        if (Classify(agentInfo.Kind, settle.Result, agentInfo.Model is null) is not { } verdict)
        {
            changed = Health(settle.DeliveryId, agentInfo.Kind, agentInfo.Model, settle.Result);
            return settle;
        }
        var kind = agentInfo.Kind;
        lock (_gate)
        {
            foreach (var agent in verdict.WholeMachine ? (_inventory?.Agents.Where(a => a.Found).Select(a => a.Kind) ?? []).Append(kind) : [kind])
            {
                _marked[agent] = verdict.Reason;
            }
            changed = Annotated();
        }
        _log.WriteLine($"{settle.DeliveryId}: handed back, this machine isn't ready: {Local(verdict.Reason)}");
        return settle with
        {
            Declined = DeclineReason.MachineNotReady,
            Result = settle.Result with { Status = SettleStatus.Abandoned, Error = kind == AgentKind.Codex
                ? Tagged(verdict.Reason) : $"{Tagged(verdict.Reason)} ({settle.Result.Error})" },
        };
    }

    /// <summary>The last scan with what was marked since: those agents not ready, without their <c>agent:</c> capability.</summary>
    private MachineInventory? Annotated()
    {
        if (_inventory is not { } inventory)
        {
            return null;
        }
        inventory = Marked(inventory);
        var notReady = inventory.Agents.Where(a => a.NotReady is not null).Select(a => CapabilityNames.Format(CapabilityNames.AgentPrefix, AgentKinds.Name(a.Kind))).ToHashSet(StringComparer.Ordinal);
        return inventory with { RoleKeysReadable = null, Capabilities = [.. inventory.Capabilities.Where(c => !notReady.Contains(c))] };
    }

    /// <summary>
    /// The inventory with the marks applied (under the gate): agents marked not ready, without their <c>agent:</c> capability,
    /// and the models marked unavailable left out of their agent's models.
    /// </summary>
    private MachineInventory Marked(MachineInventory inventory)
    {
        Prune(_time.GetUtcNow());
        var agents = inventory.Agents.Select(a =>
        {
            if (a.Found && a.NotReady is null && (_marked.TryGetValue(a.Kind, out var reason) || _failing.TryGetValue(a.Kind, out var failing) && (reason = failing.Reason) is not null))
            {
                a = a with { NotReady = reason };
            }
            var gone = _unavailableModels.Keys.Where(k => k.Kind == a.Kind).Select(k => k.Model).ToHashSet(StringComparer.Ordinal);
            return gone.Count == 0 ? a : a with
            {
                Models = [.. a.Models.Where(m => !gone.Contains(m))],
                DefaultModel = a.DefaultModel is { } d && gone.Contains(d) ? null : a.DefaultModel,
            };
        }).ToList();
        var off = agents.Where(a => a.NotReady is not null && (_marked.ContainsKey(a.Kind) || _failing.ContainsKey(a.Kind)))
            .Select(a => CapabilityNames.Format(CapabilityNames.AgentPrefix, AgentKinds.Name(a.Kind))).ToHashSet(StringComparer.Ordinal);
        return inventory with { Agents = agents, Capabilities = [.. inventory.Capabilities.Where(c => !off.Contains(c))] };
    }

    private static bool UsedModel(SettleResult result) => result.Usage is { } usage && usage.TokensIn + usage.TokensOut > 0;

    /// <summary>
    /// A run that failed on the agent's side but not the whole agent's: a model the task named that the agent says isn't
    /// available (left out for a while), or another failed start (counted; enough of them mark the agent not ready).
    /// A success clears the count. Returns the inventory to send when a mark was made.
    /// </summary>
    private MachineInventory? Health(string deliveryId, AgentKind kind, string? model, SettleResult result)
    {
        var name = AgentKinds.DisplayName(kind);
        var now = _time.GetUtcNow();
        string line;
        MachineInventory? changed;
        lock (_gate)
        {
            if (result.Status == SettleStatus.Succeeded)
            {
                _failedStarts.Remove(kind);
                return null;
            }
            if (model is not null && !UsedModel(result) && kind == AgentKind.Copilot && result.Status is SettleStatus.Failed or SettleStatus.Abandoned
                && CopilotModelDiagnostic.Model(result.Error) is { } refused && string.Equals(refused, model, StringComparison.OrdinalIgnoreCase))
            {
                _unavailableModels[(kind, model)] = now + ModelUnavailableFor;
                line = $"{deliveryId}: {name} said model \"{model}\" isn't available here. The task goes back for another agent, and this machine stops offering that model for {name} for {ModelUnavailableFor.TotalMinutes:0} min (mbus connect --rescan offers it again).";
            }
            // Only the agent's own quick exits (AgentRun.FailedToStart); a checkout or other preparation failure has no exit code.
            else if (result is { Status: SettleStatus.Failed, FailureCategory: "not-started", ExitCode: not (null or 0) })
            {
                if (!_failedStarts.TryGetValue(kind, out var starts)) _failedStarts[kind] = starts = [];
                starts.RemoveAll(at => now - at >= StartupFailureWindow);
                starts.Add(now);
                if (starts.Count < StartupFailureLimit)
                {
                    return null;
                }
                _failedStarts.Remove(kind);
                var error = AgentText.OneLine(AgentRun.Readable(result.Error))?.TrimEnd('.') ?? "none";
                var reason = $"{name} failed to start {StartupFailureLimit} times in {StartupFailureWindow.TotalMinutes:0} minutes. Last error: {error}. Fix it, then run mbus connect --rescan.";
                _failing[kind] = (reason, now + FailingAgentFor);
                line = $"{deliveryId}: not offering {name} here for {FailingAgentFor.TotalMinutes:0} min: {reason}";
            }
            else
            {
                return null;
            }
            Saved();
            changed = Annotated();
        }
        _log.WriteLine(Local(line));
        return changed;
    }

    /// <summary>Drops marks whose time is up (under the gate).</summary>
    private void Prune(DateTimeOffset now)
    {
        foreach (var key in _unavailableModels.Where(m => m.Value <= now).Select(m => m.Key).ToList()) _unavailableModels.Remove(key);
        foreach (var key in _failing.Where(f => f.Value.Until <= now).Select(f => f.Key).ToList()) _failing.Remove(key);
    }

    /// <summary>Takes the saved marks again (under the gate), so a file mbus connect --rescan emptied clears them here too.</summary>
    private void Reload()
    {
        if (_health?.Load() is not { } saved) return;
        _unavailableModels.Clear();
        foreach (var mark in saved.Models)
            if (AgentKinds.TryParse(mark.Agent, out var kind)) _unavailableModels[(kind, mark.Model)] = mark.Until;
        _failing.Clear();
        foreach (var mark in saved.Agents)
            if (AgentKinds.TryParse(mark.Agent, out var kind)) _failing[kind] = (mark.Reason, mark.Until);
        Prune(_time.GetUtcNow());
        Schedule();
    }

    /// <summary>Saves the marks (under the gate) and wakes up when the first runs out.</summary>
    private void Saved()
    {
        Prune(_time.GetUtcNow());
        _health?.Save(new AgentHealthMarks
        {
            Models = [.. _unavailableModels.Select(m => new UnavailableModelMark { Agent = AgentKinds.Name(m.Key.Kind), Model = m.Key.Model, Until = m.Value })],
            Agents = [.. _failing.Select(f => new FailingAgentMark { Agent = AgentKinds.Name(f.Key), Reason = f.Value.Reason, Until = f.Value.Until })],
        });
        Schedule();
    }

    /// <summary>When the first mark runs out, scan again so the service hears it is back (under the gate).</summary>
    private void Schedule()
    {
        _expiry?.Dispose();
        _expiry = null;
        var first = _unavailableModels.Values.Concat(_failing.Values.Select(f => f.Until)).DefaultIfEmpty(DateTimeOffset.MaxValue).Min();
        if (first == DateTimeOffset.MaxValue) return;
        var due = first - _time.GetUtcNow();
        _expiry = _time.CreateTimer(_ =>
        {
            if (_rescan is { } rescan) RescanInBackground(rescan);
        }, null, due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private static int Minutes(TimeSpan span) => Math.Max(1, (int)Math.Ceiling(span.TotalMinutes));

    private sealed class Watched(RunnerReadiness readiness, IRunnerServiceClient inner) : IRunnerServiceClient
    {
        public Task<HeartbeatAck> HeartbeatAsync(RunnerHeartbeat heartbeat, CancellationToken cancellationToken) => inner.HeartbeatAsync(heartbeat, cancellationToken);

        public Task ProgressAsync(RunnerProgress progress, CancellationToken cancellationToken) => inner.ProgressAsync(progress, cancellationToken);

        public Task<IReadOnlyList<AgentInfo>> InventoryAsync(MachineInventory inventory, CancellationToken cancellationToken) => inner.InventoryAsync(inventory, cancellationToken);

        public Task<bool> SupportsWorkflowsAsync(CancellationToken cancellationToken) => inner.SupportsWorkflowsAsync(cancellationToken);

        public Task<IReadOnlyList<string>> CapabilitiesAsync(CancellationToken cancellationToken) => inner.CapabilitiesAsync(cancellationToken);

        public Task<RunnerWorkPolicy?> PolicyAsync(CancellationToken cancellationToken) => inner.PolicyAsync(cancellationToken);

        public Task<RunApprovalState?> RunApprovalAsync(RunApprovalRequest request, CancellationToken cancellationToken) =>
            inner.RunApprovalAsync(request, cancellationToken);

        public Task CapacityAsync(MessageBus.Contracts.Runner.AgentCapacityReport report, CancellationToken cancellationToken) => inner.CapacityAsync(report, cancellationToken);

        public Task UpdateProgressAsync(MessageBus.Contracts.Releases.RunnerUpdateProgress progress, CancellationToken cancellationToken) =>
            inner.UpdateProgressAsync(progress, cancellationToken);

        public async Task SettleAsync(RunnerSettle settle, CancellationToken cancellationToken)
        {
            var reviewed = readiness.Review(settle, out var changed);
            // A settle the runner retries is reviewed again, so the delivery is forgotten only once it got through.
            await inner.SettleAsync(reviewed, cancellationToken).ConfigureAwait(false);
            readiness._deliveries.TryRemove(settle.DeliveryId, out _);
            if (changed is null)
            {
                return;
            }
            try
            {
                // So the service stops offering the agent now, not at the next rescan.
                await inner.InventoryAsync(changed, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                await readiness._log.WriteLineAsync($"Couldn't tell the service this machine isn't ready: {ex.Message}").ConfigureAwait(false);
            }
        }
    }
}
