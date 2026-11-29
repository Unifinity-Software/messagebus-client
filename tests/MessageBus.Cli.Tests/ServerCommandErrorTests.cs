using System.Net;
using System.Text.Json.Nodes;
using MessageBus.Cli.Configuration;
using MessageBus.Cli.Scripts;
using MessageBus.Cli.Tests.Infrastructure;
using MessageBus.Contracts.Mcp;
using Xunit;

namespace MessageBus.Cli.Tests;

public sealed class ServerCommandErrorTests
{
    [Theory]
    [InlineData("machine")]
    [InlineData("connect")]
    [InlineData("account")]
    public async Task Other_command_families_report_discovery_failure_without_a_stack_trace(string family)
    {
        using var machine = new TestMachine();
        new ConfigStore(machine.MbusFolder, "file").Save(new CliConfig
        {
            Server = FakeServer.Url, WorkspaceId = "ws_test", MachineId = "mch_test", KeyStore = "file",
        });
        machine.Env["MBUS_API_KEY"] = "mbk_test";
        machine.Server.On(HttpMethod.Get, "/api/server", _ => new(HttpStatusCode.BadGateway));

        var run = await machine.RunAsync(family switch
        {
            "machine" => ["machine", "set-location", "Test lab"],
            "connect" => ["connect", "--rescan", "--json"],
            _ => ["account", "add", "codex", "--name", "Test account", "--no-login"],
        });

        const string message = "The server couldn't be reached (502). Try again in a moment.";
        Assert.Equal(ScriptExitCodes.Unavailable, run.ExitCode);
        Assert.Equal(message + Environment.NewLine, run.Error);
        if (family == "connect")
        {
            var error = JsonNode.Parse(run.Output)!["error"]!;
            Assert.Equal(McpErrorCodes.Unavailable, (string?)error["code"]);
            Assert.Equal(message, (string?)error["message"]);
        }
        else if (family == "machine") Assert.Empty(run.Output);
        else Assert.Contains("Added Codex account", run.Output);
        Assert.All(machine.Server.Requests, r =>
        {
            Assert.Equal("/api/server", r.Uri.AbsolutePath);
            Assert.Null(r.Header("Authorization"));
        });
    }
}
