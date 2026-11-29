using System.CommandLine;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Scripts;

namespace MessageBus.Cli.Commands;

/// <summary><c>mbus factory</c>: the factories (one application's repositories, workflows and rules) you can see.</summary>
internal static class FactoryCommand
{
    internal static Command Create(CliHost host, CommonOptions options)
    {
        var command = new Command("factory", "List the factories you can work in.");
        var json = ScriptRunner.JsonOption();
        var list = new Command("list", "List your factories, their repositories and your role in each.") { json };
        list.SetAction((parse, ct) => WorkflowHttp.RunAsync(host, parse, options, parse.GetValue(json), async api =>
        {
            var factories = await api.FactoriesAsync(ct);
            api.Write(factories, () =>
            {
                foreach (var factory in factories)
                {
                    var role = factory!["role"]?.ToString();
                    host.Out.WriteLine($"{factory["name"]} ({factory["id"]}){(factory["isDefault"]?.GetValue<bool>() == true ? "  default" : "")}{(role is null ? "" : "  " + role)}");
                    foreach (var repo in factory["repositories"]?.AsArray() ?? [])
                        host.Out.WriteLine($"  {repo!["repository"]}  {repo["platform"]}{(repo["kind"] is { } kind ? "  " + kind : "")}");
                }
                if (factories.Count == 0) host.Out.WriteLine("You can't see any factories.");
            });
            return 0;
        }, ct));
        command.Subcommands.Add(list);
        return command;
    }
}
