using System.Text;
using System.Text.Json.Serialization.Metadata;
using MessageBus.Contracts.Http;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;

namespace MessageBus.Mcp;

internal sealed partial class LocalTools
{
    private const string RulesUnavailable = "This service has no rule book.";
    private static readonly string[] RuleKinds = ["must", "known-issue", "tip"];
    private static readonly string[] RuleActions = ["add", "edit", "retire", "merge"];

    /// <summary>Whether the service lets agents search the rule book and propose changes; nothing rule-specific is sent until it does.</summary>
    private Task<bool> RulesSupportedAsync(CancellationToken ct) => _o.Http.BaseAddress is null
        ? Task.FromResult(false)
        : TargetCapabilities.SupportsAsync(_o.Http, RuleCapabilities.RuleBook, ct);

    private string RulesRoute(string path) => $"api/w/{Uri.EscapeDataString(_ws)}/agent-rules/{path}";

    private void AddRuleAgentHeader(HttpRequestMessage request)
    {
        if ((Delivery?.AgentId ?? _session?.AgentId) is { Length: > 0 } agentId)
            request.Headers.TryAddWithoutValidation(MbusHeaders.Agent, agentId);
    }

    private async Task<RulesSearchResult> RulesSearchAsync(RulesSearchInput input, CancellationToken ct)
    {
        if (input.Kind is { } kind && !RuleKinds.Contains(kind, StringComparer.Ordinal))
            throw McpToolException.Invalid("kind", "Use must, known-issue or tip.");
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(input.Query)) query.Add("q=" + Uri.EscapeDataString(input.Query.Trim()));
        var tags = input.Tags.Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim()).ToList();
        if (tags.Count > 0) query.Add("tags=" + Uri.EscapeDataString(string.Join(',', tags)));
        if (input.Kind is not null) query.Add("kind=" + Uri.EscapeDataString(input.Kind));
        using var request = new HttpRequestMessage(HttpMethod.Get, RulesRoute("search") + (query.Count > 0 ? "?" + string.Join('&', query) : ""));
        AddRuleAgentHeader(request);
        var type = (JsonTypeInfo<RuleSummary[]>)MessageBusJson.Options.GetTypeInfo(typeof(RuleSummary[]));
        return new() { Rules = await SendWorkflowRequestAsync(request, type, ct, RulesUnavailable, "rule book") };
    }

    private async Task<RuleProposalResult> RulesProposeAsync(RulesProposeInput input, CancellationToken ct)
    {
        if (!RuleActions.Contains(input.Action, StringComparer.Ordinal))
            throw McpToolException.Invalid("action", "Use add, edit, retire or merge.");
        if (input.Action is "add" or "edit" or "merge" && input.Rule is null)
            throw McpToolException.Invalid("rule", $"Give the rule to {input.Action}.");
        if (input.Action is not "add" && input.RuleIds is not { Count: > 0 })
            throw McpToolException.Invalid("ruleIds", $"Give the ids of the rules to {input.Action}.");
        if (input.Rule is { } rule && !RuleKinds.Contains(rule.Kind, StringComparer.Ordinal))
            throw McpToolException.Invalid("rule.kind", "Use must, known-issue or tip.");
        using var request = new HttpRequestMessage(HttpMethod.Post, RulesRoute("proposals"))
        {
            Content = new StringContent(MessageBusJson.Serialize(input), Encoding.UTF8, "application/json"),
        };
        AddRuleAgentHeader(request);
        var type = (JsonTypeInfo<RuleProposalResult>)MessageBusJson.Options.GetTypeInfo(typeof(RuleProposalResult));
        return await SendWorkflowRequestAsync(request, type, ct, RulesUnavailable, "rule book");
    }
}
