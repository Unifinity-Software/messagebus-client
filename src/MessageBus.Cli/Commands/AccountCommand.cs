using System.CommandLine;
using System.Diagnostics;
using MessageBus.Cli.Agents;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Runner.Agents;
using MessageBus.Cli.Server;
using MessageBus.Contracts.Machines;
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
        var add = new Command("add", "Add another Claude Code or Codex account and sign in to it.") { agent, name, noLogin };
        add.SetAction(async (parse, ct) =>
        {
            var context = CommandContext.Load(host, parse, options);
            var kind = parse.GetValue(agent) is { } given ? ParseKind(given) : AskKind(context);
            var label = parse.GetValue(name)?.Trim() is { Length: > 0 } typed ? typed : AskName(context, kind);
            var store = Store(host);
            var account = store.Add(kind, label, host.Time.GetUtcNow());
            context.Console.MarkupLineInterpolated($"Added {AgentKinds.DisplayName(kind)} account [bold]{account.Label}[/].");
            if (!parse.GetValue(noLogin) && !await LoginAsync(context, store, account, ct)) return 1;
            return await ReportAsync(context, ct);
        });

        var which = new Argument<string>("account") { Description = "The account's name or id." };
        var login = new Command("login", "Sign in to an account again, for example after its sign-in expired.") { which };
        login.SetAction(async (parse, ct) =>
        {
            var context = CommandContext.Load(host, parse, options);
            var store = Store(host);
            var account = store.Find(parse.GetValue(which)!) ?? throw NotFound(parse.GetValue(which)!);
            if (!await LoginAsync(context, store, account, ct)) return 1;
            return await ReportAsync(context, ct);
        });

        var list = new Command("list", "List the accounts on this machine and whether each is signed in.");
        list.SetAction(async (parse, ct) =>
        {
            var context = CommandContext.Load(host, parse, options);
            var accounts = Store(host).Load();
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
        remove.SetAction(async (parse, ct) =>
        {
            var context = CommandContext.Load(host, parse, options);
            var store = Store(host);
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
        using var client = ServerConnection.CreateAuthenticatedClient(context.Host, context.Settings, context.Store, "cli");
        inventory = await Readiness.RoleKeyChecks.CheckAsync(context, inventory, ct);
        await ServerConnection.PutInventoryAsync(client, server, inventory, ct);
        context.Console.MarkupLine("The dashboard has the new list. A running runner picks the account up with its next task.");
        return 0;
    }
}
