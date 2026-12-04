using System.Collections;
using MessageBus.Cli.Runner.Sandbox;

namespace MessageBus.Cli.Runner;

internal static class RunnerSecretValues
{
    internal const string DeploymentPrefix = "MBUS_SECRET_";

    // Use single-line values so the process's streaming output filter can redact every literal occurrence.
    internal static bool IsValidValue(string? value) =>
        !string.IsNullOrEmpty(value) && value.AsSpan().IndexOfAny('\0', '\r', '\n') < 0;

    internal static IReadOnlyDictionary<string, string> FromDeployment()
    {
        var secrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string key || !key.StartsWith(DeploymentPrefix, StringComparison.Ordinal)) continue;
            var name = key[DeploymentPrefix.Length..];
            if (RunEnvironmentScrubber.IsCommandVariableName(name) && entry.Value is string value && IsValidValue(value)
                && !secrets.TryAdd(name, value))
                throw new CliException("The deployment defines duplicate runner secret names.");
        }
        return secrets;
    }
}
