using System.CommandLine;
using System.Text.Json.Nodes;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Scripts;
using MessageBus.Cli.Server;
using MessageBus.Contracts.Mcp;

namespace MessageBus.Cli.Commands;

internal static class ServerCommandError
{
    internal static void SetServerAction(this Command command, CliHost host,
        Func<ParseResult, CancellationToken, Task<int>> action, Option<bool>? json = null)
    {
        command.SetAction(async (parse, ct) =>
        {
            try { return await action(parse, ct); }
            catch (ServerBindingException ex) { return Report(host, ex, json is not null && parse.GetValue(json)); }
        });
    }

    internal static int Report(CliHost host, ServerBindingException exception, bool json)
    {
        var message = exception.Message;
        if (exception.IsTransientDiscoveryFailure)
        {
            // Discovery exposes its HTTP status in the refusal message; transport failures have none.
            const string prefix = "Anonymous discovery refused (";
            var status = "";
            if (message.StartsWith(prefix, StringComparison.Ordinal))
            {
                var end = message.IndexOf(')', prefix.Length);
                if (end > prefix.Length) status = " (" + message[prefix.Length..end] + ")";
            }
            message = $"The server couldn't be reached{status}. Try again in a moment.";
        }
        host.Error.WriteLine(message);
        if (json) host.Out.WriteLine(new JsonObject
        {
            ["error"] = new JsonObject { ["code"] = McpErrorCodes.Unavailable, ["message"] = message },
        }.ToJsonString());
        return ScriptExitCodes.Unavailable;
    }
}
