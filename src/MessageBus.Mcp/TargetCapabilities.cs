using System.Net.Http.Headers;
using System.Text.Json;
using MessageBus.Contracts.Http;
using MessageBus.Contracts.Json;
using MessageBus.Contracts.Messaging;

namespace MessageBus.Mcp;

/// <summary>Fresh protocol discovery through the same authenticated HTTP client used for the operation.</summary>
public static class TargetCapabilities
{
    /// <summary>Whether the configured service runs workflows; nothing workflow-specific is sent until it does.</summary>
    public static Task<bool> SupportsWorkflowsAsync(HttpClient http, CancellationToken ct) =>
        SupportsAsync(http, WorkflowCapabilities.Workflows, ct);

    /// <summary>Reads the actual configured target with no positive cache. Failed or unrecognized discovery gives no support; caller cancellation is preserved.</summary>
    public static async Task<bool> SupportsAsync(HttpClient http, string capability, CancellationToken ct) =>
        await TrySupportsAsync(http, capability, ct).ConfigureAwait(false) ?? false;

    /// <summary>
    /// As <see cref="SupportsAsync"/>, but null when the service couldn't be asked (unreachable, an error status or an
    /// answer that isn't the service's), so a caller can fall back to what it last knew.
    /// </summary>
    public static async Task<bool?> TrySupportsAsync(HttpClient http, string capability, CancellationToken ct) =>
        await TryListAsync(http, ct).ConfigureAwait(false) is { } capabilities ? capabilities.Contains(capability, StringComparer.Ordinal) : null;

    /// <summary>Every capability the service advertises, read fresh; null when it couldn't be asked (as <see cref="TrySupportsAsync"/>).</summary>
    public static async Task<IReadOnlyList<string>?> TryListAsync(HttpClient http, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/server");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var info = MessageBusJson.Deserialize<ServerCapabilitiesResponse>(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (info is not { Product: "messagebus.ai", Capabilities: { } capabilities }) return null;
            return capabilities.All(value => value is not null) ? capabilities : [];
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
