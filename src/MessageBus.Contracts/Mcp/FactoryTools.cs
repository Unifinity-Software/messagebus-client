namespace MessageBus.Contracts.Mcp;

/// <summary>Protocol capability for software factories.</summary>
public static class FactoryCapabilities
{
    /// <summary>
    /// The token in the service's server-info capabilities list when <c>find_project</c> and <c>ensure_project</c> read
    /// <c>factory</c> and the service answers <c>list_factories</c>.
    /// </summary>
    public const string Factories = "factoriesV1";
}

/// <summary>List the factories the caller can see.</summary>
public sealed record ListFactoriesInput;

/// <summary>The factories the caller can see.</summary>
public sealed record ListFactoriesResult
{
    /// <summary>Each visible factory.</summary>
    public required IReadOnlyList<FactorySummary> Factories { get; init; }
}

/// <summary>A factory: one application's repositories, workflows, rules and people inside a workspace.</summary>
public sealed record FactorySummary
{
    /// <summary>Factory id (<c>fac_…</c>).</summary>
    public required string Id { get; init; }

    /// <summary>Factory name.</summary>
    public required string Name { get; init; }

    /// <summary>One-line description, when it has one.</summary>
    public string? Description { get; init; }

    /// <summary>True for the workspace's first factory, which also owns every repository not assigned to another.</summary>
    public bool IsDefault { get; init; }

    /// <summary>The repositories assigned to it.</summary>
    public IReadOnlyList<FactoryRepositorySummary> Repositories { get; set; } = [];

    /// <summary>The caller's role in it (viewer, member, editor or factory-admin), when the service says.</summary>
    public string? Role { get; init; }

    /// <summary>Whether the caller can start work in it.</summary>
    public bool CanStartWork { get; set; } = true;
}

/// <summary>A repository in a factory.</summary>
public sealed record FactoryRepositorySummary
{
    /// <summary><c>github</c> or <c>ado</c>.</summary>
    public required string Platform { get; init; }

    /// <summary><c>owner/repo</c> on GitHub or <c>org/project/repo</c> on Azure DevOps.</summary>
    public required string Repository { get; init; }

    /// <summary>What it holds: service, app, tests, infra, docs or library.</summary>
    public string? Kind { get; init; }
}

/// <summary>The factory a request was resolved to, or one of the choices when the service couldn't tell.</summary>
public sealed record FactoryRef
{
    /// <summary>Factory id (<c>fac_…</c>).</summary>
    public required string Id { get; init; }

    /// <summary>Factory name.</summary>
    public required string Name { get; init; }

    /// <summary>How the service picked it (for example named, work item, repository, only or default), on a resolved factory.</summary>
    public string? How { get; init; }
}
