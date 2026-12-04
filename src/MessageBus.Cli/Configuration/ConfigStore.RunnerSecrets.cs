using System.Text.Json;
using MessageBus.Cli.Runner.Sandbox;
using MessageBus.Cli.Security;

namespace MessageBus.Cli.Configuration;

internal sealed record StoredRunnerSecret(string Value, DateTimeOffset UpdatedAt);

public sealed partial class ConfigStore
{
    // Separate from the signing key so resetting or re-enrolling the runner does not overwrite either value.
    private IMachineKeyVault RunnerSecretVault()
    {
        if (OperatingSystem.IsWindows())
            return new DpapiKeyVault(Path.Combine(Directory, "runner-secrets.dpapi"), WriteOwnerOnly);
        if (OperatingSystem.IsMacOS() && File.Exists(SecurityTool.Path))
        {
            var scope = Path.Combine(Directory, "runner-secrets");
            // The Keychain tool updates an existing item atomically.
            return new KeychainKeyVault(scope, new SecurityTool(), new MacKeychainItems());
        }
        return new FileKeyVault(Path.Combine(Directory, "runner-secrets.json"), WriteOwnerOnly);
    }

    internal IReadOnlyDictionary<string, StoredRunnerSecret> ReadRunnerSecrets(bool unattended = false)
    {
        try
        {
            return InSecurityReadTransaction(_ => ReadRunnerSecrets(RunnerSecretVault(), unattended));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CliException)
        {
            throw new CliException("The runner secret store could not be read.");
        }
    }

    internal string? SaveRunnerSecret(string name, StoredRunnerSecret? value)
    {
        try
        {
            return InSecurityTransaction(_ =>
            {
                var vault = RunnerSecretVault();
                var secrets = ReadRunnerSecrets(vault, unattended: false);
                if (value is null && !secrets.Remove(name))
                    return null;
                if (value is not null)
                    secrets[name] = value;
                if (secrets.Count == 0)
                    vault.Delete();
                else
                    vault.Save(JsonSerializer.Serialize(secrets, CliJsonContext.Default.DictionaryStringStoredRunnerSecret));
                return vault.Description;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CliException)
        {
            throw new CliException("The runner secret store could not be updated. Check that it is accessible and try again.");
        }
    }

    private static Dictionary<string, StoredRunnerSecret> ReadRunnerSecrets(IMachineKeyVault vault, bool unattended)
    {
        var contents = unattended && vault is IKeychainVault keychain ? keychain.LoadWithoutPrompts() : vault.Load();
        if (contents is null) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var stored = JsonSerializer.Deserialize(contents, CliJsonContext.Default.DictionaryStringStoredRunnerSecret)
                ?? throw new JsonException();
            if (stored.Any(pair => !RunEnvironmentScrubber.IsCommandVariableName(pair.Key)
                || pair.Value is null || !Runner.RunnerSecretValues.IsValidValue(pair.Value.Value)))
                throw new JsonException();
            return new(stored, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new CliException("The runner secret store could not be read.");
        }
    }
}
