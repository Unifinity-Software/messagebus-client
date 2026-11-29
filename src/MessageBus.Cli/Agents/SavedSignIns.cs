using System.Text.Json.Nodes;
using MessageBus.Cli.Connect;

namespace MessageBus.Cli.Agents;

/// <summary>Credential evidence when a CLI has no read-only sign-in status command.</summary>
internal static class SavedSignIns
{
    internal static bool Claude(AgentLocations loc, Func<string, string?> env) =>
        Has(env("ANTHROPIC_API_KEY")) || Has(env(SignInChecks.ClaudeTokenVariable))
        || JsonConfigFile.TryRead(loc.ClaudeCredentials)?["claudeAiOauth"] is JsonObject oauth
            && (Has(Text(oauth["refreshToken"])) || Has(Text(oauth["accessToken"])) && Unexpired(oauth["expiresAt"], loc.Now));

    internal static bool Codex(AgentLocations loc, Func<string, string?> env)
    {
        var auth = JsonConfigFile.TryRead(loc.CodexAuth);
        return CodexAuthentication.ReadKey(env) is not null || Has(Text(auth?["OPENAI_API_KEY"]))
            || auth?["tokens"] is JsonObject tokens && (Has(Text(tokens["refresh_token"])) || Has(Text(tokens["access_token"])));
    }

    internal static bool Copilot(AgentLocations loc, Func<string, string?> env)
    {
        // Copilot 1.0.114 has no read-only auth-status command. Its login help documents this
        // precedence and rejects classic PATs; installation/repository tokens cannot request Copilot.
        // logged_in_users is account metadata, not evidence that the OS keyring holds a token.
        var token = new[] { "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" }.Select(env).FirstOrDefault(Has);
        return token is not null && (token.StartsWith("github_pat_", StringComparison.Ordinal) || token.StartsWith("gho_", StringComparison.Ordinal));
    }

    internal static bool OpenCode(AgentLocations loc, Func<string, string?> env)
    {
        if (Has(env("ANTHROPIC_API_KEY")) || Has(env(CodexAuthentication.OpenAiKey))) return true;
        return JsonConfigFile.TryRead(loc.OpenCodeAuth)?.Any(provider => provider.Value is JsonObject auth
            && (Text(auth["type"]) == "api" && Has(Text(auth["key"]))
                || Text(auth["type"]) == "oauth" && (Has(Text(auth["refresh"]))
                    || Has(Text(auth["access"])) && Unexpired(auth["expires"], loc.Now)))) == true;
    }

    internal static bool Antigravity(AgentLocations loc, Func<string, string?> env)
    {
        if (Has(env("GEMINI_API_KEY")) && string.Equals(Text(JsonConfigFile.TryRead(loc.AntigravitySettings)?["modelProvider"]), "gemini", StringComparison.OrdinalIgnoreCase))
            return true;
        var adcEnabled = string.Equals(env("AGY_ADC_AUTH"), "true", StringComparison.OrdinalIgnoreCase)
            || JsonConfigFile.TryRead(loc.AntigravityConfig)?["userSettings"] is JsonObject settings
                && settings["enableAdc"] is JsonValue value && value.TryGetValue<bool>(out var enabled) && enabled;
        if (!adcEnabled) return false;
        var file = env("GOOGLE_APPLICATION_CREDENTIALS") ?? Path.Combine(
            env("CLOUDSDK_CONFIG") ?? (OperatingSystem.IsWindows()
                ? Path.Combine(env("APPDATA") ?? loc.HomeDirectory, "gcloud") : Path.Combine(loc.HomeDirectory, ".config", "gcloud")),
            "application_default_credentials.json");
        var adc = JsonConfigFile.TryRead(file);
        return Text(adc?["type"]) switch
        {
            "authorized_user" => Has(Text(adc?["client_id"])) && Has(Text(adc?["client_secret"])) && Has(Text(adc?["refresh_token"])),
            "service_account" => Has(Text(adc?["client_email"])) && Has(Text(adc?["private_key"])),
            _ => false,
        };
    }

    private static bool Has(string? value) => !string.IsNullOrWhiteSpace(value);
    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static bool Unexpired(JsonNode? node, DateTimeOffset now) => node is JsonValue value
        && value.TryGetValue<long>(out var expires) && expires > now.ToUnixTimeMilliseconds();
}
