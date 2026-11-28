namespace MessageBus.Contracts.Machines;

/// <summary>Central agent accounts (<see cref="CentralAccount"/>).</summary>
public static class CentralAccounts
{
    /// <summary>What <c>GET /api/server</c> lists in its capabilities when the service keeps central accounts.</summary>
    public const string Capability = "centralAccountsV1";

    /// <summary>The prefix of a central account's id, which an agent's <see cref="DetectedAgent.Account"/> carries as is.</summary>
    public const string IdPrefix = ContractIds.CentralAccount + "_";
}

/// <summary>
/// What a central account's sealed credential is (<see cref="CentralAccount.Credential"/>). The runner passes it to the
/// agent the way that agent reads it.
/// </summary>
public static class CentralCredentialKinds
{
    /// <summary>A Claude Code subscription token from <c>claude setup-token</c>, set as <c>CLAUDE_CODE_OAUTH_TOKEN</c>.</summary>
    public const string OAuthToken = "oauth-token";

    /// <summary>
    /// Codex's <c>auth.json</c> from a ChatGPT sign-in. It refreshes itself, so one machine at a time uses it
    /// (<see cref="CentralAccount.Exclusive"/>) and the runner seals the refreshed file back as a new version.
    /// </summary>
    public const string AuthFile = "auth-file";

    /// <summary>A Codex access token (ChatGPT Business and Enterprise), set as <c>CODEX_ACCESS_TOKEN</c>.</summary>
    public const string AccessToken = "access-token";

    /// <summary>A usage-billed API key: <c>ANTHROPIC_API_KEY</c> for Claude Code, <c>CODEX_API_KEY</c> for Codex.</summary>
    public const string ApiKey = "api-key";
}

/// <summary>
/// An agent account kept by the service for a workspace member, so many machines can run as it without signing in on
/// each one. The service holds its credential only as <see cref="CentralAccountSeal"/>s: sealed to each assigned
/// machine's device key by a machine that already holds it, so the service can't read it.
/// </summary>
public sealed record CentralAccount
{
    /// <summary>Account id (<c>acc_…</c>).</summary>
    public required string AccountId { get; init; }

    /// <summary>The agent it signs in.</summary>
    public required AgentKind Kind { get; init; }

    /// <summary>The name its owner gave it (<c>Max 2</c>).</summary>
    public required string Label { get; init; }

    /// <summary>What the sealed credential is (<see cref="CentralCredentialKinds"/>).</summary>
    public required string Credential { get; init; }

    /// <summary>True when one machine at a time may use it (Codex <c>auth.json</c>).</summary>
    public bool Exclusive { get; init; }

    /// <summary>The credential's current version; seals of older versions are no longer handed out.</summary>
    public required int Version { get; init; }

    /// <summary>The vendor account's key, as <see cref="DetectedAgent.AccountKey"/>, when the capturing machine could read it.</summary>
    public string? AccountKey { get; init; }

    /// <summary>The machines assigned to run as it.</summary>
    public IReadOnlyList<string> Machines { get; set; } = [];

    /// <summary>The assigned machines that hold a seal of the current version; the rest wait for a holder to seal it to them.</summary>
    public IReadOnlyList<string> Sealed { get; set; } = [];

    /// <summary>The member it belongs to (subject id).</summary>
    public required string OwnerSubjectId { get; init; }

    /// <summary>When it was added.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When its credential or assignment last changed.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }
}

/// <summary>
/// A central account's credential sealed to one machine's device key, signed by the device key of the machine that
/// sealed it. Machines check the signature before using it.
/// </summary>
/// <remarks>
/// <see cref="Sealed"/> is two base64url parts joined by a dot, as <see cref="Security.KeyGrant.SealedPrivateKey"/>:
/// the encryption details JSON (whose <c>keyId</c> is the machine key) and the sealed UTF-8 credential.
/// </remarks>
public sealed record CentralAccountSeal
{
    /// <summary>The account.</summary>
    public required string AccountId { get; init; }

    /// <summary>The credential version sealed.</summary>
    public required int Version { get; init; }

    /// <summary>The machine it is sealed to.</summary>
    public required string MachineId { get; init; }

    /// <summary>The credential, sealed to the machine's device key.</summary>
    public required string Sealed { get; init; }

    /// <summary>The machine that sealed it.</summary>
    public required string SealedBy { get; init; }

    /// <summary>The sealing machine's device key id.</summary>
    public required string SigningKeyId { get; init; }

    /// <summary>Signature over the seal, base64url.</summary>
    public required string Signature { get; init; }

    /// <summary>When it was sealed (the service sets its own).</summary>
    public DateTimeOffset? CreatedAt { get; init; }
}

/// <summary>
/// One run's hold on an <see cref="CentralAccount.Exclusive"/> account: no other run gets it until the lease is given
/// back or <see cref="Until"/> passes.
/// </summary>
public sealed record CentralAccountLease
{
    /// <summary>Lease id, to give it back with.</summary>
    public required string LeaseId { get; init; }
    /// <summary>When the service lets another run take the account if this one hasn't given it back.</summary>
    public required DateTimeOffset Until { get; init; }
}

/// <summary>POST, signed by the machine that captured the credential: add a central account.</summary>
public sealed record CreateCentralAccountRequest
{
    /// <summary>The agent it signs in.</summary>
    public required AgentKind Kind { get; init; }

    /// <summary>The name to show.</summary>
    public required string Label { get; init; }

    /// <summary>What the credential is (<see cref="CentralCredentialKinds"/>).</summary>
    public required string Credential { get; init; }

    /// <summary>True when one machine at a time may use it.</summary>
    public bool Exclusive { get; init; }

    /// <summary>The vendor account's key, when known.</summary>
    public string? AccountKey { get; init; }

    /// <summary>The machines to assign. The capturing machine is always one.</summary>
    public IReadOnlyList<string> Machines { get; set; } = [];

    /// <summary>Version 1 seals, at least the capturing machine's. Their <see cref="CentralAccountSeal.AccountId"/> is empty.</summary>
    public required IReadOnlyList<CentralAccountSeal> Seals { get; init; }
}

/// <summary>
/// PUT, signed by a machine that holds the account: seals of the current version for assigned machines that lack one,
/// or a new version (the current one plus one) sealed to every assigned machine, after the credential refreshed.
/// </summary>
public sealed record CentralAccountSealsRequest
{
    /// <summary>The version the seals carry.</summary>
    public required int Version { get; init; }

    /// <summary>The seals.</summary>
    public required IReadOnlyList<CentralAccountSeal> Seals { get; init; }
}
