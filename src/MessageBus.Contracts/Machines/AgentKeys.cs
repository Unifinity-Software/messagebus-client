namespace MessageBus.Contracts.Machines;

/// <summary>
/// Agent keys (docs/protocol.md, "Agent keys"): organisation API keys an admin pastes on the dashboard and assigns to
/// runner groups and single machines. The service holds the value and seals a copy to the calling machine's device key
/// on every read (<see cref="MachineAgentKeys"/>).
/// </summary>
public static class AgentKeys
{
    /// <summary>What <c>GET /api/server</c> lists in its capabilities when the service keeps agent keys.</summary>
    public const string Capability = "agentKeysV1";

    /// <summary>The prefix of an agent key's id (<see cref="AgentKeyGrant.KeyId"/>).</summary>
    public const string IdPrefix = "akey_";

    /// <summary>The kind of a Claude Code key (an Anthropic API key), set as <see cref="AnthropicApiKey"/>.</summary>
    public const string ClaudeCode = "claude-code";

    /// <summary>The kind of a Codex key (an OpenAI API key), set as <see cref="CodexApiKey"/>.</summary>
    public const string Codex = "codex";

    /// <summary>
    /// The kind of a GitHub Copilot CLI token (a fine-grained <c>github_pat_</c>, <c>gho_</c> or <c>ghu_</c> token), set as
    /// <see cref="CopilotGitHubToken"/>.
    /// </summary>
    public const string Copilot = "copilot";

    /// <summary>The variable a Claude Code run gets its key in.</summary>
    public const string AnthropicApiKey = "ANTHROPIC_API_KEY";

    /// <summary>The variable a Codex run gets its key in.</summary>
    public const string CodexApiKey = "CODEX_API_KEY";

    /// <summary>The variable a GitHub Copilot CLI run gets its token in.</summary>
    public const string CopilotGitHubToken = "COPILOT_GITHUB_TOKEN";

    /// <summary>The variable <paramref name="kind"/>'s runs get the key in; null for a kind this client doesn't know.</summary>
    /// <param name="kind">An <see cref="AgentKeyGrant.Kind"/>.</param>
    public static string? VariableFor(string kind) => kind switch
    {
        ClaudeCode => AnthropicApiKey,
        Codex => CodexApiKey,
        Copilot => CopilotGitHubToken,
        _ => null,
    };
}

/// <summary>
/// <c>GET /api/w/{workspaceId}/agent-keys/mine?machineId=&lt;id&gt;</c>, signed as that machine: the agent keys the machine
/// uses, each sealed to its current device key.
/// </summary>
public sealed record MachineAgentKeys
{
    /// <summary>True when the machine is a shared runner (enrolled with a runner API key or token): it uses agent keys only.</summary>
    public bool Shared { get; init; }

    /// <summary>At most one key per kind: the one this machine uses.</summary>
    public IReadOnlyList<AgentKeyGrant> Keys { get; set; } = [];
}

/// <summary>One agent key as the service hands it to one machine (<see cref="MachineAgentKeys"/>).</summary>
public sealed record AgentKeyGrant
{
    /// <summary>The key's id (<c>akey_…</c>).</summary>
    public required string KeyId { get; init; }

    /// <summary>Which agent it is for (<see cref="AgentKeys.ClaudeCode"/>, <see cref="AgentKeys.Codex"/>, <see cref="AgentKeys.Copilot"/>).</summary>
    public required string Kind { get; init; }

    /// <summary>The name an admin gave it (<c>Company Anthropic</c>).</summary>
    public required string Label { get; init; }

    /// <summary>Goes up each time the value is replaced.</summary>
    public required int Version { get; init; }

    /// <summary>The group it reached this machine through; null when it is assigned to the machine itself.</summary>
    public string? GroupId { get; init; }

    /// <summary>
    /// The value sealed to the machine's current device key: two base64url parts joined by a dot, the encryption details
    /// JSON (whose <c>keyId</c> is the device key) and the sealed UTF-8 value, as <see cref="CentralAccountSeal.Sealed"/>.
    /// It carries no signature: it is the service's own answer to the machine's signed request.
    /// </summary>
    public required string Sealed { get; init; }
}
