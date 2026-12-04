using System.CommandLine;
using System.Text;
using MessageBus.Cli.Configuration;
using MessageBus.Cli.Hosting;
using MessageBus.Cli.Runner.Sandbox;
using MessageBus.Cli.Security;

namespace MessageBus.Cli.Runner;

internal static class RunnerSecretCommand
{
    internal static Command Create(CliHost host)
    {
        var name = new Argument<string>("name");
        var stdin = new Option<bool>("--stdin") { Description = "Read one line from standard input." };
        var set = new Command("set", "Save a secret for a run command step.") { name, stdin };
        set.SetAction(async (parse, ct) =>
        {
            var secretName = Name(parse.GetValue(name)!);
            var store = Store(host);
            var value = parse.GetValue(stdin) ? await host.In.ReadLineAsync(ct).ConfigureAwait(false) : Prompt(host);
            if (!RunnerSecretValues.IsValidValue(value))
                throw new CliException("Enter a non-empty, single-line secret value.");
            var location = store.SaveRunnerSecret(secretName, new(value!, host.Time.GetUtcNow()));
            host.Out.WriteLine($"Saved {secretName} {location}.");
            return 0;
        });

        var list = new Command("list", "Show the names of locally saved runner secrets.");
        list.SetAction(_ =>
        {
            var secrets = Store(host).ReadRunnerSecrets();
            foreach (var (secretName, item) in secrets.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                host.Out.WriteLine(FormattableString.Invariant($"{secretName}\t{item.UpdatedAt:u}"));
            if (secrets.Count == 0) host.Out.WriteLine("No runner secrets saved.");
            return 0;
        });

        var removeName = new Argument<string>("name");
        var remove = new Command("remove", "Remove a locally saved runner secret.") { removeName };
        remove.SetAction(parse =>
        {
            var secretName = Name(parse.GetValue(removeName)!);
            var removed = Store(host).SaveRunnerSecret(secretName, null);
            host.Out.WriteLine(removed is null ? $"No runner secret named {secretName}." : $"Removed {secretName}.");
            return 0;
        });
        return new Command("secret", "Manage the secrets this runner can give to a command.") { set, list, remove };
    }

    private static ConfigStore Store(CliHost host)
    {
        if (RunContext.IsInsideRun(host.GetEnvironmentVariable) || host.GetEnvironmentVariable("MBUS_DELIVERY_ID") is { Length: > 0 })
            throw new CliException("Manage runner secrets outside a task.");
        return new ConfigStore(host.ConfigDirectory, host.GetEnvironmentVariable(ConfigStore.KeyStoreVariable), host.GetEnvironmentVariable);
    }

    private static string Name(string name) => RunEnvironmentScrubber.IsCommandVariableName(name)
        ? name.ToUpperInvariant()
        : throw new CliException("Use an environment variable name that the runner does not reserve.");

    private static string Prompt(CliHost host)
    {
        if (Console.IsInputRedirected || !ReferenceEquals(host.In, Console.In))
            throw new CliException("Use --stdin when no terminal is available.");
        host.Error.Write("Secret value: ");
        host.Error.Flush();
        var value = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key == ConsoleKey.Backspace && value.Length > 0) value.Length--;
            else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        }
        host.Error.WriteLine();
        return value.ToString();
    }
}
