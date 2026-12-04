using System.CommandLine;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Scripts;
using MessageBus.Cli.Server;
using MessageBus.Contracts.Mcp;
using MessageBus.Contracts.Messaging;
using MessageBus.Crypto;
using MessageBus.Mcp;

namespace MessageBus.Cli.Commands;

internal static class WorkflowCommand
{
    private const int MaxFileBytes = 64 * 1024;
    private const string FilesUnavailable = "This server can't export or import workflow files yet.";

    internal static Command Create(CliHost host, CommonOptions options)
    {
        var command = new Command("workflow", "Create, publish, list, inspect, export, import and check workflows.");
        var json = ScriptRunner.JsonOption();
        var factory = ScriptCommands.FactoryOption();
        factory.Description = "Only this factory's workflows, by name or id (see mbus factory list).";
        var list = new Command("list", "List the workspace's workflows.") { factory, json };
        list.SetAction((parse, ct) => WorkflowHttp.RunAsync(host, parse, options, parse.GetValue(json), async api =>
        {
            var factoryId = await api.ResolveFactoryAsync(parse.GetValue(factory), ct);
            var workflows = await api.GetAsync("workflows" + (factoryId is null ? "" : "?factory=" + WorkflowHttp.Escape(factoryId)), ct);
            api.Write(workflows, () =>
            {
                foreach (var workflow in workflows!.AsArray())
                    host.Out.WriteLine($"{workflow!["name"]} ({workflow["id"]})  {workflow["state"]}  {workflow["description"]}");
            });
            return 0;
        }, ct));
        command.Subcommands.Add(list);

        var name = new Argument<string>("name") { Description = "The workflow's name or id." };
        var showJson = ScriptRunner.JsonOption();
        var show = new Command("show", "Show a workflow's settings and published path.") { name, showJson };
        show.SetAction((parse, ct) => WorkflowHttp.RunAsync(host, parse, options, parse.GetValue(showJson), async api =>
        {
            var workflow = await api.ResolveWorkflowAsync(parse.GetValue(name)!, false, ct);
            var detail = await api.GetAsync($"workflows/{WorkflowHttp.Escape(workflow["id"]!.ToString())}", ct);
            api.Write(detail, () => WriteWorkflow(host.Out, detail!));
            return 0;
        }, ct));
        command.Subcommands.Add(show);

        command.Subcommands.Add(CreateDraft(host, options));
        command.Subcommands.Add(CreatePublish(host, options));
        command.Subcommands.Add(CreateExport(host, options));
        command.Subcommands.Add(CreateImport(host, options));

        var file = new Argument<string>("file") { Description = "A workflow YAML, repository Markdown or JSON path file." };
        var checkJson = ScriptRunner.JsonOption();
        var check = new Command("check", "Check a workflow path for errors and warnings.") { file, checkJson };
        check.SetAction((parse, ct) => WorkflowHttp.RunAsync(host, parse, options, parse.GetValue(checkJson), async api =>
        {
            var path = Path.GetFullPath(parse.GetValue(file)!, host.CurrentDirectory);
            var content = await ReadWorkflowFileAsync(path, ct);
            JsonObject? definition = null;
            try { definition = JsonNode.Parse(content) as JsonObject; }
            catch (JsonException) { }
            var result = await api.SendAsync(HttpMethod.Post, "workflows/check",
                definition ?? new JsonObject { ["content"] = content }, ct, fileCheck: definition is null);
            var problems = result?["problems"]?.AsArray() ?? [];
            var errors = problems.Any(p => p?["severity"]?.ToString() != "warning");
            api.Write(result, () =>
            {
                WriteProblems(host.Out, problems);
                if (problems.Count == 0) host.Out.WriteLine("The workflow path has no problems.");
            });
            return errors ? ScriptExitCodes.InvalidInput : 0;
        }, ct));
        command.Subcommands.Add(check);
        return command;
    }

    private static Command CreateDraft(CliHost host, CommonOptions options)
    {
        var name = new Argument<string>("name") { Description = "The new workflow's name." };
        var template = new Option<string?>("--template") { Description = "Start from this template, by name or id." };
        var factory = ScriptCommands.FactoryOption();
        factory.Description = "Create the workflow in this factory, by name or id (see mbus factory list).";
        var json = ScriptRunner.JsonOption();
        var command = new Command("create", "Create a draft workflow.") { name, template, factory, json };
        command.SetAction((parse, ct) => WorkflowHttp.RunAsync(host, parse, options, parse.GetValue(json), async api =>
        {
            var body = new JsonObject { ["name"] = parse.GetValue(name) };
            if (parse.GetValue(template) is { } selected)
            {
                var templates = (await api.SendAsync(HttpMethod.Get, "workflow-templates", null, ct, machineWrite: true))!.AsArray();
                var match = templates.FirstOrDefault(t => string.Equals(t?["id"]?.ToString(), selected, StringComparison.OrdinalIgnoreCase))
                    ?? templates.FirstOrDefault(t => string.Equals(t?["name"]?.ToString(), selected.Trim(), StringComparison.OrdinalIgnoreCase));
                body["templateId"] = match?["id"]?.ToString()
                    ?? throw new CliException($"No workflow template is called '{selected}'. Available templates: {string.Join(", ", templates.Select(t => t!["name"]!.ToString()))}.", ScriptExitCodes.InvalidInput);
            }
            if (await api.ResolveFactoryAsync(parse.GetValue(factory), ct) is { } factoryId) body["factoryId"] = factoryId;
            var workflow = await api.SendAsync(HttpMethod.Post, "workflows", body, ct, machineWrite: true);
            api.Write(workflow, () => host.Out.WriteLine($"Created draft {workflow!["name"]}: {api.Link("workflows", workflow["id"]!.ToString())}/edit"));
            return 0;
        }, ct));
        return command;
    }

    private static Command CreatePublish(CliHost host, CommonOptions options)
    {
        var name = new Argument<string>("name") { Description = "The workflow's name or id." };
        var json = ScriptRunner.JsonOption();
        var command = new Command("publish", "Publish a workflow's draft.") { name, json };
        command.SetAction((parse, ct) => WorkflowHttp.RunAsync(host, parse, options, parse.GetValue(json), async api =>
        {
            var workflow = await api.ResolveWorkflowAsync(parse.GetValue(name)!, false, ct);
            var id = workflow["id"]!.ToString();
            var result = await api.SendAsync(HttpMethod.Post, $"workflows/{WorkflowHttp.Escape(id)}/publish", null, ct, machineWrite: true);
            api.Write(result, () => host.Out.WriteLine($"Published {workflow["name"]}: {api.Link("workflows", id)}"));
            return 0;
        }, ct));
        return command;
    }

    private static Command CreateExport(CliHost host, CommonOptions options)
    {
        var name = new Argument<string>("name") { Description = "The workflow's name or id." };
        var version = new Option<string?>("--version") { Description = "A published version number or draft." };
        version.Validators.Add(result =>
        {
            var value = result.GetValue(version);
            if (value != "draft" && (!int.TryParse(value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var number) || number <= 0))
                result.AddError("--version must be a positive version number or draft.");
        });
        var output = new Option<string?>("--output") { Description = "Write the YAML to this file." };
        var command = new Command("export", "Export a workflow as YAML.") { name, version, output };
        command.SetAction((parse, ct) => WorkflowHttp.RunAsync(host, parse, options, false, async api =>
        {
            var workflow = await api.ResolveWorkflowAsync(parse.GetValue(name)!, false, ct);
            var route = $"workflows/{WorkflowHttp.Escape(workflow["id"]!.ToString())}/export";
            if (parse.GetValue(version) is { } selected) route += $"?version={WorkflowHttp.Escape(selected)}";
            using var response = await api.RequestAsync(HttpMethod.Get, route, null, ct, FilesUnavailable);
            var yaml = await response.Content.ReadAsStringAsync(ct);
            if (parse.GetValue(output) is { } file)
            {
                var path = Path.GetFullPath(file, host.CurrentDirectory);
                await File.WriteAllTextAsync(path, yaml, ct);
                host.Out.WriteLine(path);
            }
            else
            {
                await host.Out.WriteAsync(yaml.AsMemory(), ct);
            }
            return 0;
        }, ct));
        return command;
    }

    private static Command CreateImport(CliHost host, CommonOptions options)
    {
        var file = new Argument<string>("file") { Description = "A workflow YAML or repository Markdown file." };
        var into = new Option<string?>("--into") { Description = "Replace the draft of this workflow by name or id." };
        var name = new Option<string?>("--name") { Description = "Set the name of a new draft workflow." };
        var factory = ScriptCommands.FactoryOption();
        factory.Description = "Create the draft in this factory, by name or id (see mbus factory list). Cannot be combined with --into.";
        var json = ScriptRunner.JsonOption();
        var command = new Command("import", "Import a workflow file as a draft.") { file, into, name, factory, json };
        command.Validators.Add(result =>
        {
            if (result.GetValue(factory) is not null && result.GetValue(into) is not null)
                result.AddError("--factory cannot be combined with --into.");
        });
        command.SetAction((parse, ct) => WorkflowHttp.RunAsync(host, parse, options, parse.GetValue(json), async api =>
        {
            var path = Path.GetFullPath(parse.GetValue(file)!, host.CurrentDirectory);
            var body = new JsonObject { ["content"] = await ReadWorkflowFileAsync(path, ct) };
            if (parse.GetValue(name) is { } title) body["name"] = title;
            if (parse.GetValue(into) is { } target)
            {
                var existing = await api.ResolveWorkflowAsync(target, false, ct);
                body["workflowId"] = existing["id"]!.ToString();
            }
            else if (await api.ResolveFactoryAsync(parse.GetValue(factory), ct) is { } factoryId)
            {
                body["factoryId"] = factoryId;
            }

            var result = await api.SendAsync(HttpMethod.Post, "workflows/import", body, ct, FilesUnavailable);
            api.Write(result, () =>
            {
                var workflow = result!["workflow"]!;
                var link = api.Link("workflows", workflow["id"]!.ToString());
                host.Out.WriteLine($"Saved draft {workflow["name"]}: {link}/edit");
                WriteProblems(host.Out, result["problems"]?.AsArray() ?? []);
            });
            return 0;
        }, ct));
        return command;
    }

    private static async Task<string> ReadWorkflowFileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var bytes = new byte[MaxFileBytes + 1];
        var length = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        if (length > MaxFileBytes)
            throw new CliException("Workflow files must be 64 KiB or smaller.", ScriptExitCodes.InvalidInput);

        var offset = bytes.AsSpan(0, length).StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes, offset, length - offset);
        }
        catch (DecoderFallbackException)
        {
            throw new CliException("Save the workflow file as UTF-8 and try again.", ScriptExitCodes.InvalidInput);
        }
    }

    internal static void WriteProblems(TextWriter output, JsonArray problems)
    {
        foreach (var problem in problems.OrderBy(p => p?["severity"]?.ToString() == "warning"))
            output.WriteLine($"{problem?["severity"] ?? JsonValue.Create("error")}: {problem?["stepId"] ?? JsonValue.Create("path")}: {problem?["message"]}");
    }

    private static void WriteWorkflow(TextWriter output, JsonNode workflow)
    {
        output.WriteLine($"{workflow["name"]} ({workflow["id"]})  {workflow["state"]}, published version {workflow["publishedVersion"]}");
        output.WriteLine(workflow["description"]);
        if (workflow["settings"] is { } settings)
        {
            var start = settings["startsWhen"];
            output.WriteLine(start?["kind"]?.ToString() == "github-label"
                ? $"Starts when the {start["label"]} label is added. Repositories: {string.Join(", ", start["repositories"]?.AsArray().Select(r => r!.ToString()) ?? [])}."
                : "Starts when someone starts a job.");
            output.WriteLine(settings["runsOn"]?.ToString() == "owner-runners" ? "Runs on the starter's runners." : "Runs on workspace runners.");
            output.WriteLine($"Spending limit: {settings["spendingLimitUsd"]?.ToString() ?? "none"} USD. Loop limit: {settings["loopLimit"]}.");
            output.WriteLine(settings["whoCanStart"]?.ToString() == "admins" ? "Only admins can start jobs." : "Members can start jobs.");
            output.WriteLine(settings["asks"]?.ToString() == "role-owners" ? "Asks role owners for approval." : "Asks the starter for approval.");
            output.WriteLine(settings["keepExhibitsLocked"]?.GetValue<bool>() == true ? "Exhibits stay locked." : "Exhibits can be viewed in the dashboard.");
        }
        if (workflow["published"] is not { } path)
        {
            output.WriteLine("No published path.");
            return;
        }
        foreach (var step in path["steps"]?.AsArray() ?? [])
            output.WriteLine($"  {step!["id"]}: {step["name"]} ({step["type"]})");
        foreach (var arrow in path["arrows"]?.AsArray() ?? [])
            output.WriteLine($"  {arrow!["from"]} --{arrow["on"]?.ToString().Replace('-', ' ')}--> {arrow["to"]}" +
                (arrow["limit"] is { } limit ? $" (limit {limit}, then {arrow["onLimit"]})" : ""));
    }
}

/// <summary>The CLI's workflow HTTP calls; kept local until these service shapes are used by other client libraries.</summary>
internal sealed class WorkflowHttp(CommandContext context, HttpClient http, bool json)
{
    internal const string Disabled = "Workflows are not switched on for this workspace.";
    private const string MachineWriteUnavailable = "This server doesn't let a machine create or publish workflows yet; use the dashboard.";
    private const string OldPathRefusal = "Supply a path with steps and arrows.";
    private const string FileCheckUnavailable = "This server can only check JSON workflow paths; update the server or check a JSON path file.";
    internal CommandContext Context => context;
    internal HttpClient Http => http;
    private string Workspace => context.Settings.Stored.WorkspaceId!;
    internal static string Escape(string value) => Uri.EscapeDataString(value);

    internal string Link(string kind, string id) => $"{CommandContext.ServerText(context.Settings.Server!)}/{kind}/{Escape(id)}";
    internal string Route(string path) => $"api/w/{Escape(Workspace)}/{path}";

    internal Task<JsonNode?> GetAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Get, path, null, ct);

    internal async Task<HttpResponseMessage> RequestAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct,
        string notFoundMessage = Disabled, bool machineWrite = false, bool fileCheck = false,
        string capability = WorkflowCapabilities.Workflows, string unsupported = Disabled)
    {
        if (!await TargetCapabilities.SupportsAsync(http, capability, ct)) throw new CliException(unsupported);
        using var request = new HttpRequestMessage(method, Route(path));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            // An older service reads {content} as an empty path and refuses it; a newer one names what is wrong with the file.
            if (fileCheck && response.StatusCode == HttpStatusCode.NotFound)
                throw new CliException(FileCheckUnavailable, ScriptExitCodes.InvalidInput);
            if (fileCheck && response.StatusCode == HttpStatusCode.BadRequest)
                throw new CliException(await ErrorMessageAsync(response, ct) is { } reason && reason != OldPathRefusal ? reason : FileCheckUnavailable,
                    ScriptExitCodes.InvalidInput);
            if (machineWrite && response.StatusCode == HttpStatusCode.Forbidden && await ErrorMessageAsync(response, ct) is null)
                throw new CliException(MachineWriteUnavailable, ScriptExitCodes.Forbidden);
            if (machineWrite && path == "workflows" && response.StatusCode == HttpStatusCode.Conflict && await ErrorMessageAsync(response, ct) is null)
                throw new CliException("A workflow with this name already exists.", ScriptExitCodes.Conflict);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // A file route that exists answers an unknown workflow or version with its own message; a missing route has none.
                if (notFoundMessage != Disabled && await ErrorMessageAsync(response, ct) is { } missing)
                    throw new CliException(missing, ScriptExitCodes.InvalidInput);
                throw new CliException(notFoundMessage);
            }
            await EnsureSuccessAsync(response, ct);
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    internal async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct,
        string notFoundMessage = Disabled, bool machineWrite = false, bool fileCheck = false)
    {
        using var response = await RequestAsync(method, path, body, ct, notFoundMessage, machineWrite, fileCheck);
        var text = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private static async Task<string?> ErrorMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            if (JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) is JsonObject error)
            {
                var message = error["message"]?.ToString() ?? (error["error"] switch
                {
                    JsonObject nested => nested["message"]?.ToString(),
                    JsonValue value when value.TryGetValue<string>(out var detail) => detail,
                    _ => null,
                });
                if (error["problems"] is JsonArray { Count: > 0 } problems)
                {
                    using var output = new StringWriter();
                    if (!string.IsNullOrWhiteSpace(message)) output.WriteLine(message);
                    WorkflowCommand.WriteProblems(output, problems);
                    return output.ToString().TrimEnd();
                }
                return string.IsNullOrWhiteSpace(message) ? null : message;
            }
        }
        catch (JsonException) { }
        return null;
    }

    internal static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var message = await ErrorMessageAsync(response, ct);
        throw new CliException(message ?? $"The server refused the workflow command (HTTP {(int)response.StatusCode}).", response.StatusCode switch
        {
            HttpStatusCode.BadRequest => ScriptExitCodes.InvalidInput,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ScriptExitCodes.Forbidden,
            HttpStatusCode.Conflict => ScriptExitCodes.Conflict,
            _ => ScriptExitCodes.Failed,
        });
    }

    internal const string NoFactories = "This server has no factories yet.";

    /// <summary>The factories the caller can see (<c>GET factories</c>).</summary>
    internal async Task<JsonArray> FactoriesAsync(CancellationToken ct) =>
        (await SendAsync(HttpMethod.Get, "factories", null, ct, NoFactories))?.AsArray() ?? [];

    /// <summary>A factory's id from its id or name (either case); null when none was given.</summary>
    internal async Task<string?> ResolveFactoryAsync(string? nameOrId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return null;
        var factories = await FactoriesAsync(ct);
        var match = factories.FirstOrDefault(f => string.Equals(f?["id"]?.ToString(), nameOrId, StringComparison.OrdinalIgnoreCase))
            ?? factories.FirstOrDefault(f => string.Equals(f?["name"]?.ToString(), nameOrId.Trim(), StringComparison.OrdinalIgnoreCase));
        return match?["id"]?.ToString()
            ?? throw new CliException($"No factory is called '{nameOrId}'. Your factories: {string.Join(", ", factories.Select(f => f!["name"]!.ToString()))}.", ScriptExitCodes.InvalidInput);
    }

    internal async Task<JsonNode> ResolveWorkflowAsync(string name, bool publishedOnly, CancellationToken ct, string? factoryId = null, string? workItem = null)
    {
        var route = "workflows" + (factoryId is null ? "" : "?factory=" + Escape(factoryId));
        if (workItem is not null)
        {
            var preferred = (await GetAsync(route + (factoryId is null ? "?" : "&") + "workItem=" + Escape(workItem), ct))!.AsArray();
            if (FindMatch(preferred) is { } selected) return selected;
        }
        var workflows = (await GetAsync(route, ct))!.AsArray();
        if (FindMatch(workflows) is { } match) return match;
        throw new CliException($"Workflow '{name}' is unknown or unpublished. Available workflows: {string.Join(", ", workflows.Select(w => w!["name"]!.ToString()))}.", ScriptExitCodes.InvalidInput);

        JsonNode? FindMatch(JsonArray list)
        {
            var match = list.FirstOrDefault(w => string.Equals(w?["id"]?.ToString(), name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(w?["name"]?.ToString(), name, StringComparison.OrdinalIgnoreCase));
            return match is not null && (!publishedOnly || match["state"]?.ToString() == "published" && match["publishedVersion"] is not null)
                ? match : null;
        }
    }

    internal void Write(JsonNode? value, Action text)
    {
        if (json) context.Host.Out.WriteLine(value?.ToJsonString() ?? "{}");
        else text();
    }

    internal static async Task<int> RunAsync(CliHost host, ParseResult parse, CommonOptions options, bool json,
        Func<WorkflowHttp, Task<int>> action, CancellationToken ct)
    {
        try
        {
            var context = CommandContext.Load(host, parse, options);
            if (context.Settings.Stored.WorkspaceId is null || context.Settings.Server is null || !context.Settings.CanAuthenticate(context.Store))
                throw new CliException(ServerConnection.NotSignedIn().Message, ScriptExitCodes.Forbidden);
            using var http = ServerConnection.CreateAuthenticatedClient(host, context.Settings, context.Store, "cli");
            if (!await TargetCapabilities.SupportsWorkflowsAsync(http, ct)) throw new CliException(Disabled);
            return await action(new WorkflowHttp(context, http, json));
        }
        catch (ServerBindingException e)
        {
            return ServerCommandError.Report(host, e, json);
        }
        catch (Exception e) when (e is CliException or HttpRequestException or IOException or UnauthorizedAccessException or JsonException or CryptographicException or McpToolException)
        {
            var exitCode = e switch
            {
                CliException cli => cli.ExitCode,
                McpToolException tool => ScriptExitCodes.For(tool.Error.Code),
                MissingKeyException => ScriptExitCodes.Forbidden,
                HttpRequestException => ScriptExitCodes.Unavailable,
                _ => ScriptExitCodes.Failed,
            };
            host.Error.WriteLine(e.Message);
            if (json) host.Out.WriteLine(new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["code"] = e is McpToolException tool ? tool.Error.Code : exitCode switch
                    {
                        ScriptExitCodes.InvalidInput => McpErrorCodes.InvalidInput,
                        ScriptExitCodes.Forbidden => McpErrorCodes.Forbidden,
                        ScriptExitCodes.Conflict => McpErrorCodes.Conflict,
                        ScriptExitCodes.Unavailable => McpErrorCodes.Unavailable,
                        _ => McpErrorCodes.Internal,
                    },
                    ["message"] = e.Message,
                },
            }.ToJsonString());
            return exitCode;
        }
    }
}
