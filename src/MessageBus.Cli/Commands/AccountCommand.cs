using System.CommandLine;
using System.Diagnostics;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Runner.Agents;
using MessageBus.Cli.Server;
using MessageBus.Contracts.Machines;
using MessageBus.Mcp;
using Spectre.Console;

namespace MessageBus.Cli.Commands;

/// <summary>
/// <c>mbus account add|list|remove</c>: more Claude Code and Codex accounts on this machine. Each account is its own
/// settings folder, signed in with the agent's own login (a browser opens), and becomes its own agent on the dashboard,
/// so roles, pools and usage limits work per account. Sign-ins never leave this machine.
/// </summary>
internal static class AccountCommand
{
    public static Command Create(CliHost host, CommonOptions options)
    {
        var agent = new Argument<string?>("agent") { Description = "claude or codex. Asked when left out.", Arity = ArgumentArity.ZeroOrOne };
        var name = new Option<string?>("--name") { Description = "What to call the account, such as \"Max 2\". Asked when left out." };
        var noLogin = new Option<bool>("--no-login") { Description = "Only create the account; sign in later with mbus account login." };
        var central = new Option<bool>("--central") { Description = "Keep the account on the service, sealed to each machine you assign, so they don't sign in themselves." };
        var credential = new Option<string?>("--credential") { Description = "With --central: oauth-token (Claude, default), auth-file (Codex, default), access-token (Codex) or api-key." };
        var machines = new Option<string?>("--machines") { Description = "With --central: more machines to assign, by name (comma-separated), or all of yours. Assign more later on the dashboard." };
        // Set by the window the runner opens for the dashboard's "Add account": says where it came from, and keeps the window
        // open at the end so the person can read how it went.
        var fromDashboard = new Option<bool>("--from-dashboard") { Description = "Started from the messagebus.ai dashboard.", Hidden = true };
        var add = new Command("add", "Add another Claude Code or Codex account and sign in to it.") { agent, name, noLogin, central, credential, machines, fromDashboard };
        add.SetServerAction(host, async (parse, ct) =>
        {
            var context = CommandContext.Load(host, parse, options);
            var kind = parse.GetValue(agent) is { } given ? ParseKind(given) : AskKind(context);
            var label = parse.GetValue(name)?.Trim() is { Length: > 0 } typed ? typed : AskName(context, kind);
            if (parse.GetValue(central))
            {
                if (!parse.GetValue(fromDashboard))
                {
                    await CentralAccountCapture.AddAsync(context, kind, label, parse.GetValue(credential)?.Trim().ToLowerInvariant(), parse.GetValue(machines), ct);
                    return await ReportAsync(context, ct);
                }
                context.Console.MarkupLineInterpolated($"Adding the {AgentKinds.DisplayName(kind)} account [bold]{label}[/], as asked on the messagebus.ai dashboard.");
                try
                {
                    await CentralAccountCapture.AddAsync(context, kind, label, parse.GetValue(credential)?.Trim().ToLowerInvariant(), parse.GetValue(machines), ct);
                    var reported = await ReportAsync(context, ct);
                    context.Console.MarkupLine("Done. The account is on the dashboard now.");
                    return reported;
                }
                catch (CliException ex)
                {
                    context.Console.MarkupLineInterpolated($"[red]{ex.Message}[/]");
                    return 1;
                }
                finally
                {
                    await host.Out.WriteLineAsync("Press Enter to close this window.");
                    await host.Out.FlushAsync(ct);
                    await host.In.ReadLineAsync(ct);
                }
            }
            var store = Store(host);
            var account = store.Add(kind, label, host.Time.GetUtcNow());
            context.Console.MarkupLineInterpolated($"Added {AgentKinds.DisplayName(kind)} account [bold]{account.Label}[/].");
            if (!parse.GetValue(noLogin) && !await LoginAsync(context, store, account, ct)) return 1;
            return await ReportAsync(context, ct);
        });

        var which = new Argument<string>("account") { Description = "The account's name or id." };
        var login = new Command("login", "Sign in to an account again, for example after its sign-in expired.") { which };
        login.SetServerAction(host, async (parse, ct) =>
        {
            var context = CommandContext.Load(host, parse, options);
            var store = Store(host);
            var account = store.Find(parse.GetValue(which)!) ?? throw NotFound(parse.GetValue(which)!);
            if (!await LoginAsync(context, store, account, ct)) return 1;
            return await ReportAsync(context, ct);
        });

        var list = new Command("list", "List the accounts on this machine and whether each is signed in.");
        list.SetServerAction(host, async (parse, ct) =>
        {
            var context = CommandContext.Load(host, parse, options);
            var accounts = Store(host).Load();
            var centralAccounts = await CentralListAsync(context, ct);
            if (centralAccounts.Count > 0)
            {
                var shared = new Table().Border(TableBorder.Rounded).AddColumn("Central account").AddColumn("Agent").AddColumn("Machines").AddColumn("Here");
                foreach (var account in centralAccounts)
                    shared.AddRow(new Text(account.Account.Label), new Text(AgentKinds.DisplayName(account.Account.Kind)),
                        new Text($"{account.Account.Sealed.Count} of {account.Account.Machines.Count} have it"),
                        account.Here ? new Markup("[green]yes[/]") : new Markup("[grey]no[/]"));
                context.Console.Write(shared);
                if (accounts.Count == 0) return 0;
            }
            if (accounts.Count == 0)
            {
                context.Console.MarkupLine("This machine uses each agent's own sign-in only. Add another account with [bold]mbus account add[/].");
                return 0;
            }
            var scan = await AgentScanner.ScanAsync(host, ct);
            var table = new Table().Border(TableBorder.Rounded).AddColumn("Account").AddColumn("Agent").AddColumn("Signed in");
            foreach (var account in accounts)
            {
                var found = scan.FirstOrDefault(a => a.Kind == account.Kind && a.Account == account.Id);
                table.AddRow(new Text(account.Label), new Text(AgentKinds.DisplayName(account.Kind)),
                    found is { SignedIn: true } ? new Markup("[green]yes[/]") : new Markup("[yellow]no[/] (mbus account login)"));
            }
            context.Console.Write(table);
            return 0;
        });

        var remove = new Command("remove", "Remove an account and delete its sign-in from this machine.") { which };
        remove.SetServerAction(host, async (parse, ct) =>
        {
            var context = CommandContext.Load(host, parse, options);
            var store = Store(host);
            if (store.Find(parse.GetValue(which)!) is null
                && (await CentralListAsync(context, ct)).FirstOrDefault(c => c.Account.AccountId == parse.GetValue(which)!.Trim()
                    || string.Equals(c.Account.Label, parse.GetValue(which)!.Trim(), StringComparison.OrdinalIgnoreCase)) is { } shared)
            {
                if (!context.Confirm($"Remove central account {shared.Account.Label} from the service and from all {shared.Account.Machines.Count} machines?"))
                {
                    context.Console.MarkupLine("Nothing was changed.");
                    return 1;
                }
                await CentralRemoveAsync(context, shared.Account.AccountId, ct);
                context.Console.MarkupLineInterpolated($"Removed {shared.Account.Label}. To make its sign-in useless everywhere, also sign it out with the vendor (claude: revoke the token; codex: codex logout on a machine that has it).");
                return await ReportAsync(context, ct);
            }
            var account = store.Find(parse.GetValue(which)!) ?? throw NotFound(parse.GetValue(which)!);
            if (!context.Confirm($"Remove {AgentKinds.DisplayName(account.Kind)} account {account.Label} and delete its sign-in from this machine?"))
            {
                context.Console.MarkupLine("Nothing was changed.");
                return 1;
            }
            store.Remove(account);
            context.Console.MarkupLineInterpolated($"Removed {account.Label}.");
            return await ReportAsync(context, ct);
        });

        return new Command("account", "Use more than one Claude Code or Codex account on this machine.") { add, login, list, remove };
    }

    private static AgentAccountStore Store(CliHost host) => new(host.ConfigDirectory, host.HomeDirectory);

    /// <summary>The caller's central accounts, and whether this machine holds each one's current sign-in.</summary>
    private static async Task<IReadOnlyList<(CentralAccount Account, bool Here)>> CentralListAsync(CommandContext context, CancellationToken ct)
    {
        try
        {
            if (await CentralAccountVault.OpenAsync(context, ct) is not { } opened) return [];
            using var http = opened.Http;
            using var keys = opened.Keys;
            var accounts = await keys.CentralAccountsAsync(ct);
            var mine = await keys.CentralSealsAsync(ct);
            return [.. accounts.Select(a => (a, mine.Any(s => s.AccountId == a.AccountId && s.Version == a.Version)))];
        }
        catch (Exception ex) when (ex is HttpRequestException or MessageBus.Contracts.Mcp.McpToolException)
        {
            await context.Host.Error.WriteLineAsync($"Couldn't read central accounts: {ex.Message}");
            return [];
        }
    }

    private static async Task CentralRemoveAsync(CommandContext context, string accountId, CancellationToken ct)
    {
        if (await CentralAccountVault.OpenAsync(context, ct) is not { } opened) throw new CliException("This machine can't reach central accounts.");
        using var http = opened.Http;
        opened.Keys.Dispose();
        using var response = await http.DeleteAsync($"api/w/{Uri.EscapeDataString(context.Settings.Stored.WorkspaceId!)}/accounts/{Uri.EscapeDataString(accountId)}", ct);
        if (!response.IsSuccessStatusCode) throw new CliException($"Couldn't remove the account ({(int)response.StatusCode}).");
    }

    private static CliException NotFound(string name) =>
        new($"There is no account named {name} on this machine. See them with mbus account list.");

    private static AgentKind ParseKind(string text) => text.Trim().ToLowerInvariant() switch
    {
        "claude" or "claude-code" or "claudecode" => AgentKind.ClaudeCode,
        "codex" => AgentKind.Codex,
        _ => throw new CliException($"'{text}' can't have more accounts. Use claude or codex.", 2),
    };

    private static AgentKind AskKind(CommandContext context)
    {
        context.Host.Out.Write("Which agent is the account for? [claude/codex] ");
        context.Host.Out.Flush();
        return ParseKind(context.Host.In.ReadLine() ?? "");
    }

    private static string AskName(CommandContext context, AgentKind kind)
    {
        var suggested = $"{(kind == AgentKind.ClaudeCode ? "Claude" : "Codex")} {Store(context.Host).Load().Count(a => a.Kind == kind) + 2}";
        context.Host.Out.Write($"What should the account be called? [{suggested}] ");
        context.Host.Out.Flush();
        return context.Host.In.ReadLine()?.Trim() is { Length: > 0 } typed ? typed : suggested;
    }

    /// <summary>Runs the agent's own login with its settings folder pointed at the account's, then checks it worked.</summary>
    private static async Task<bool> LoginAsync(CommandContext context, AgentAccountStore store, AgentAccount account, CancellationToken ct)
    {
        var host = context.Host;
        var command = AgentKinds.Command(account.Kind);
        var executable = ExecutableLocator.Find(host, command)?.Path
            ?? throw new CliException($"{AgentKinds.DisplayName(account.Kind)} isn't installed here (no '{command}' command was found).");
        var folder = store.FolderOf(account);
        context.Console.MarkupLineInterpolated($"Sign in to the account you want as [bold]{account.Label}[/]. A browser opens; come back here when it says you're signed in.");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var arg in account.Kind == AgentKind.ClaudeCode ? new[] { "auth", "login" } : ["login"]) start.ArgumentList.Add(arg);
        foreach (var (variable, value) in SignInEnvironment.AccountVariables(account.Kind, folder))
        {
            if (value.Length == 0) start.Environment.Remove(variable);
            else start.Environment[variable] = value;
        }
        using (var process = Process.Start(start) ?? throw new CliException($"Couldn't start {command}."))
        {
            await process.WaitForExitAsync(ct);
        }
        var scan = await AgentScanner.ScanAsync(host, ct);
        if (scan.FirstOrDefault(a => a.Kind == account.Kind && a.Account == account.Id) is { SignedIn: true })
        {
            context.Console.MarkupLineInterpolated($"[green]{account.Label} is signed in.[/]");
            return true;
        }
        context.Console.MarkupLineInterpolated($"[yellow]{account.Label} isn't signed in yet.[/] Try again with [bold]mbus account login \"{account.Label}\"[/].");
        return false;
    }

    /// <summary>Sends the new agent list, so the dashboard and this machine's runner have the account straight away.</summary>
    private static async Task<int> ReportAsync(CommandContext context, CancellationToken ct)
    {
        if (context.Settings.Server is not { } server || !context.Settings.CanAuthenticate(context.Store))
        {
            context.Console.MarkupLine("[grey]This machine isn't signed in, so the dashboard gets the account when you run mbus login.[/]");
            return 0;
        }
        var inventory = await AgentScanner.BuildInventoryAsync(context.Host, context.Settings.Stored.MachineId, context.Settings.Location, ct);
        inventory = await CentralAccountVault.WithCentralAsync(context, inventory, ct);
        using var client = ServerConnection.CreateAuthenticatedClient(context.Host, context.Settings, context.Store, "cli");
        inventory = await Readiness.RoleKeyChecks.CheckAsync(context, inventory, ct);
        await ServerConnection.PutInventoryAsync(client, server, inventory, ct);
        context.Console.MarkupLine("The dashboard has the new list. A running runner picks the account up with its next task.");
        return 0;
    }
}
