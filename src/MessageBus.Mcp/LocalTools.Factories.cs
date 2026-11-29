using System.Text.Json.Serialization.Metadata;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Mcp;

namespace MessageBus.Mcp;

internal sealed partial class LocalTools
{
    private const string FactoriesUnavailable = "This service has no factories.";

    /// <summary>Whether the service has factories; nothing factory-specific is listed until it does.</summary>
    private Task<bool> FactoriesSupportedAsync(CancellationToken ct) => _o.Http.BaseAddress is null
        ? Task.FromResult(false)
        : TargetCapabilities.SupportsAsync(_o.Http, FactoryCapabilities.Factories, ct);

    private async Task<ListFactoriesResult> ListFactoriesAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, WorkflowRoute("factories"));
        var type = (JsonTypeInfo<FactorySummary[]>)MessageBusJson.Options.GetTypeInfo(typeof(FactorySummary[]));
        var factories = await SendWorkflowRequestAsync(request, type, ct, FactoriesUnavailable, "factories");
        // A viewer can look but not start work; the service may not say so itself.
        return new() { Factories = [.. factories.Select(f => f.Role == "viewer" ? f with { CanStartWork = false } : f)] };
    }
}
