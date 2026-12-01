using System.Text;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Runner;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Machines;
using MessageBus.Contracts.Messaging;
using MessageBus.Contracts.Runner;
using MessageBus.Contracts.Security;
using MessageBus.Crypto;
using Xunit;

namespace MessageBus.Cli.Tests.Runner;

/// <summary>
/// Agent keys (docs/protocol.md, "Agent keys"): a shared runner runs its agents only with the keys assigned on the
/// dashboard, each key reaches only its own agent's runs, and a change notice makes the runner read them again.
/// </summary>
public sealed class AgentKeyTests
{
    private const string Workspace = "ws_test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_shared_runner_with_a_Claude_key_is_ready_and_only_Claude_runs_get_it()
    {
        var keys = new FakeAgentKeys(new AgentKeyState(true, new Dictionary<AgentKind, AgentKeyInUse>
        {
            [AgentKind.ClaudeCode] = new("akey_claude", AgentKind.ClaudeCode, "Company Anthropic", 1, "grp_docker", "fixture-anthropic-key"),
            [AgentKind.Codex] = new("akey_codex", AgentKind.Codex, "Company OpenAI", 1, null, "fixture-openai-key"),
        }));
        // A token stored on the machine for its own Claude Code sign-in doesn't reach the runs.
        await using var h = new RunnerHarness(agentsInstalled: true, agentKeys: keys,
            agentEnvironment: new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = "fixture-machine-token" });

        await h.Engine.RescanAsync(Ct);
        var claude = Assert.Single((await h.Service.NextInventoryAsync()).Agents, a => a.Kind == AgentKind.ClaudeCode);
        Assert.True(claude.SignedIn);
        Assert.Null(claude.NotReady);

        const string names = "ANTHROPIC_API_KEY,CLAUDE_CODE_OAUTH_TOKEN,CODEX_API_KEY";
        Assert.True((await h.DeliverAsync(h.Task("dlv_claude", directives: d => d["env"] = names))).Accepted);
        Assert.True((await h.DeliverAsync(h.Task("dlv_codex", "agt_codex", directives: d => d["env"] = names))).Accepted);
        Assert.Equal(SettleStatus.Succeeded, (await h.Service.SettledAsync("dlv_claude")).Result.Status);
        Assert.Equal(SettleStatus.Succeeded, (await h.Service.SettledAsync("dlv_codex")).Result.Status);

        Assert.Equal(["ANTHROPIC_API_KEY=fixture-anthropic-key", "CLAUDE_CODE_OAUTH_TOKEN=<unset>", "CODEX_API_KEY=<unset>"],
            File.ReadAllLines(Path.Combine(h.WorkTreeOf("dlv_claude"), "env.txt")));
        Assert.Equal(["ANTHROPIC_API_KEY=<unset>", "CLAUDE_CODE_OAUTH_TOKEN=<unset>", "CODEX_API_KEY=fixture-openai-key"],
            File.ReadAllLines(Path.Combine(h.WorkTreeOf("dlv_codex"), "env.txt")));
    }

    [Fact]
    public async Task A_shared_runner_with_only_a_local_sign_in_and_no_key_is_not_ready()
    {
        var shared = new AgentKeyState(true, new Dictionary<AgentKind, AgentKeyInUse>());
        // The scan found Claude Code signed in on the machine (claude login, or ANTHROPIC_API_KEY in the runner's environment).
        var scanned = new MachineInventory
        {
            MachineId = "mch_test", HostName = "runner", Os = MachineOs.Linux, OsVersion = "Linux", Architecture = CpuArchitecture.X64,
            CliVersion = "1.0.0", Slots = 1, ScannedAt = DateTimeOffset.UnixEpoch,
            Capabilities = ["os:linux", "agent:claude-code"],
            Agents = [new DetectedAgent { Kind = AgentKind.ClaudeCode, Found = true, SignedIn = true }],
        };

        var applied = AgentKeyRules.Apply(scanned, shared);

        var claude = Assert.Single(applied.Agents);
        Assert.False(claude.SignedIn);
        Assert.Equal(AgentKeyRules.NoKey, claude.NotReady);
        Assert.DoesNotContain("agent:claude-code", applied.Capabilities);

        // A task for it anyway is handed back as the machine's problem, not run with the machine's own sign-in.
        await using var h = new RunnerHarness(agentsInstalled: true, agentKeys: new FakeAgentKeys(shared),
            agentEnvironment: new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "fixture-machine-key" });
        var decision = await h.DeliverAsync(h.Task("dlv_nokey"));
        Assert.False(decision.Accepted);
        Assert.Equal(DeclineReason.MachineNotReady, decision.Reason);
    }

    [Fact]
    public async Task A_change_notice_reads_the_keys_again_and_reports_the_agents()
    {
        var keys = new FakeAgentKeys(new AgentKeyState(true, new Dictionary<AgentKind, AgentKeyInUse>())) { Changes = true };
        await using var h = new RunnerHarness(agentsInstalled: true, agentKeys: keys);

        var answer = await h.Routes.HandleAsync("POST", RunnerRoutes.AgentKeys, "{}", Ct);

        Assert.Equal(204, answer.StatusCode);
        await h.Service.NextInventoryAsync();
        Assert.Equal(1, keys.Reads);
    }

    [Fact]
    public async Task The_runner_opens_keys_sealed_to_its_device_key_and_keeps_them_for_a_restart_offline()
    {
        using var machine = new TestMachine();
        using var deviceKey = KeyPair.GenerateP256();
        var server = machine.Server;
        var supported = false;
        server.On(HttpMethod.Get, "/api/server", _ => FakeServer.Json(FakeServer.ConfiguredServerInfo with
            { Capabilities = supported ? [AgentKeys.Capability] : [] }));
        server.On(HttpMethod.Get, $"/api/w/{Workspace}/agent-keys/mine", _ => FakeServer.Json(new MachineAgentKeys
        {
            Shared = true,
            Keys =
            [
                new AgentKeyGrant
                {
                    KeyId = "akey_1", Kind = AgentKeys.ClaudeCode, Label = "Company Anthropic", Version = 2, GroupId = "grp_docker",
                    Sealed = AccountSealCrypto.SealText(Encoding.UTF8.GetBytes("fixture-anthropic-key"), Info(deviceKey, "mch_runner")),
                },
            ],
        }));
        var cache = new AgentKeyCache(machine.MbusFolder, (path, bytes) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        });
        var reachable = true;
        AgentKeyVault Vault() => new(() => new HttpClient(reachable ? server : new Unreachable(), disposeHandler: false) { BaseAddress = new Uri(FakeServer.Url + "/") },
            Workspace, "mch_runner", deviceKey.ExportPem, cache, TextWriter.Null);

        // A service without agent keys: nothing is read and the runner behaves as before.
        var vault = Vault();
        Assert.False(await vault.RefreshAsync(Ct));
        Assert.Null(vault.Current);
        Assert.DoesNotContain(server.Requests, r => r.Uri.AbsolutePath.Contains("agent-keys", StringComparison.Ordinal));

        supported = true;
        Assert.True(await vault.RefreshAsync(Ct));
        var key = vault.Current!.Keys[AgentKind.ClaudeCode];
        Assert.True(vault.Current.Shared);
        Assert.Equal(("fixture-anthropic-key", "grp_docker", 2), (key.Value, key.GroupId, key.Version));
        Assert.False(await vault.RefreshAsync(Ct));
        Assert.DoesNotContain("fixture-anthropic-key", File.ReadAllText(cache.Path));

        // Restarted while the service can't be reached: the last answer opens from the cache.
        reachable = false;
        var restarted = Vault();
        await restarted.RefreshAsync(Ct);
        Assert.Equal("fixture-anthropic-key", restarted.Current!.Keys[AgentKind.ClaudeCode].Value);
    }

    private static PublicKeyInfo Info(KeyPair key, string machineId) => new()
    {
        KeyId = ContractIds.New(ContractIds.EncryptionKey, DateTimeOffset.UnixEpoch), Scope = KeyScope.Machine, Owner = machineId,
        Version = 1, Algorithm = key.Algorithm, PublicKey = key.PublicKey.ToBase64(), Fingerprint = key.PublicKey.Fingerprint, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("No route to the service.");
    }

    private sealed class FakeAgentKeys(AgentKeyState state) : IAgentKeys
    {
        private int _reads;

        public bool Changes { get; init; }

        public int Reads => Volatile.Read(ref _reads);

        public AgentKeyState? Current => state;

        public Task<bool> RefreshAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            return Task.FromResult(Changes);
        }
    }
}
