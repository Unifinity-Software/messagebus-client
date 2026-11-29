namespace MessageBus.Contracts.Mcp;

/// <summary>Protocol capability for the workspace rule book.</summary>
public static class RuleCapabilities
{
    /// <summary>The token in the service's server-info capabilities list when agents can search the rule book and propose changes.</summary>
    public const string RuleBook = "ruleBookV1";
}

/// <summary>Search the workspace's active rules.</summary>
public sealed record RulesSearchInput
{
    /// <summary>Words that must all appear in a rule's title, text or tags.</summary>
    public string? Query { get; init; }

    /// <summary>Tags a rule must all have.</summary>
    public IReadOnlyList<string> Tags { get; set; } = [];

    /// <summary>Only this kind: must, known-issue or tip.</summary>
    public string? Kind { get; init; }
}

/// <summary>Active rules that match, best match first (at most 50).</summary>
public sealed record RulesSearchResult
{
    /// <summary>The matching rules.</summary>
    public required IReadOnlyList<RuleSummary> Rules { get; init; }
}

/// <summary>Where a rule applies. Every field that is set must match; none set means the whole workspace.</summary>
public sealed record RuleScope
{
    /// <summary>Factory id, such as <c>fac_example</c>.</summary>
    public string? Factory { get; init; }

    /// <summary>Workflow id.</summary>
    public string? Workflow { get; init; }

    /// <summary>Step id in that workflow.</summary>
    public string? Step { get; init; }

    /// <summary>Role name.</summary>
    public string? Role { get; init; }

    /// <summary>Repository, such as <c>gh:owner/repo</c>.</summary>
    public string? Repo { get; init; }
}

/// <summary>One active rule.</summary>
public sealed record RuleSummary
{
    /// <summary>Rule id; give it in <c>result.rulesApplied</c> and in proposals that change it.</summary>
    public required string Id { get; init; }

    /// <summary>The rule's current version.</summary>
    public int Version { get; init; }

    /// <summary>must, known-issue or tip.</summary>
    public required string Kind { get; init; }

    /// <summary>Short title.</summary>
    public required string Title { get; init; }

    /// <summary>What to do.</summary>
    public required string Text { get; init; }

    /// <summary>Where it applies.</summary>
    public RuleScope? Scope { get; init; }

    /// <summary>Tags.</summary>
    public IReadOnlyList<string> Tags { get; set; } = [];

    /// <summary>The broader rule this one replaces where both match.</summary>
    public string? Replaces { get; init; }
}

/// <summary>A rule as proposed.</summary>
public sealed record RuleDraft
{
    /// <summary>must (a hard instruction), known-issue (a problem and how to get past it) or tip.</summary>
    public required string Kind { get; init; }

    /// <summary>Short title.</summary>
    public required string Title { get; init; }

    /// <summary>What to do, in a few sentences.</summary>
    public required string Text { get; init; }

    /// <summary>Where it applies; leave out for the whole workspace.</summary>
    public RuleScope? Scope { get; init; }

    /// <summary>Tags.</summary>
    public IReadOnlyList<string> Tags { get; set; } = [];

    /// <summary>A broader rule's id this one replaces where both match.</summary>
    public string? Replaces { get; init; }
}

/// <summary>Propose a change to the rule book; a person approves it unless the workspace applies agent proposals at once.</summary>
public sealed record RulesProposeInput
{
    /// <summary>add (give rule), edit (one id in ruleIds and the new rule), retire (ruleIds) or merge (ruleIds and the rule that replaces them).</summary>
    public required string Action { get; init; }

    /// <summary>The rules to edit, retire or merge.</summary>
    public IReadOnlyList<string>? RuleIds { get; init; }

    /// <summary>The new or changed rule.</summary>
    public RuleDraft? Rule { get; init; }

    /// <summary>Why, in one or two sentences.</summary>
    public string? Reason { get; init; }

    /// <summary>The workflow job this came from, when there is one.</summary>
    public string? JobId { get; init; }
}

/// <summary>The proposal as recorded.</summary>
public sealed record RuleProposalResult
{
    /// <summary>Proposal id.</summary>
    public required string Id { get; init; }

    /// <summary>The action proposed.</summary>
    public required string Action { get; init; }

    /// <summary>pending (waits for a person), approved (applied at once) or rejected.</summary>
    public required string State { get; init; }
}
