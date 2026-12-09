using System.Text;
using System.Text.Json.Nodes;
using MessageBus.Contracts.Mcp;

namespace MessageBus.Mcp;

/// <summary>
/// Reports a send this machine refused before anything went out (a key that has to be replaced first, a body that looks
/// like a secret, a repository that can't be sent) to the job it was for, so the job's page says why no task arrived.
/// Only to a server that lists <see cref="SendRefusalsCapability"/>; the service records the sends it refuses itself.
/// Best effort: the agent gets the same refusal whether or not the report arrives.
/// </summary>
internal sealed partial class LocalTools
{
    internal const string SendRefusalsCapability = "sendRefusalsV1";

    private static readonly TimeSpan RefusalReportTimeout = TimeSpan.FromSeconds(5);

    private async Task ReportRefusalAsync(string? projectId, SendInput? input, McpError error)
    {
        // A server that can't be reached, or a tool the server lacks, isn't a refusal of this send.
        if (string.IsNullOrWhiteSpace(projectId) || _o.Http.BaseAddress is null || string.IsNullOrWhiteSpace(error.Message)
            || error.Code is McpErrorCodes.Unavailable or McpErrorCodes.Unsupported)
            return;
        try
        {
            using var timeout = new CancellationTokenSource(RefusalReportTimeout);
            if (!await TargetCapabilities.SupportsAsync(_o.Http, SendRefusalsCapability, timeout.Token)) return;
            var body = new JsonObject
            {
                ["to"] = input?.To?.ToString(), ["type"] = input?.Type, ["title"] = input?.Title,
                ["code"] = error.Code, ["message"] = error.Message,
            };
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"api/w/{Uri.EscapeDataString(_ws)}/projects/{Uri.EscapeDataString(projectId)}/send-refusals")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            using var response = await _o.Http.SendAsync(request, timeout.Token);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            // Best effort: the agent already has the refusal.
        }
    }
}
