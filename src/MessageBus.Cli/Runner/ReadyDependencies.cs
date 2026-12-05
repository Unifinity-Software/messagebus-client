using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MessageBus.Cli.Runner;

internal static class ReadyDependencies
{
    internal static bool HasIsolatedInstall(ProcessLaunch wrapped, string workRoot)
    {
        // LinuxSandbox hides the work root before binding the run back in. Its PID namespace also
        // ends descendants before the wrapped install returns. Basic isolation supplies neither.
        var arguments = wrapped.Arguments;
        if (arguments.Count < 2 || arguments[0] != "--new-session" || arguments[1] != "--unshare-pid")
            return false;
        var resolvedRoot = Sandbox.MacSandbox.RealPath(workRoot);
        for (var i = 2; i < arguments.Count - 1 && arguments[i] != "--chdir"; i++)
            if (arguments[i] == "--tmpfs" && arguments[i + 1] == resolvedRoot)
                return true;
        return false;
    }

    internal static bool CanInstall(string checkout, out string inputs)
    {
        inputs = "";
        if (new[] { ".npmrc", "binding.gyp", "yarn.lock", "pnpm-lock.yaml", "bun.lock", "bun.lockb" }
            .Any(name => Path.Exists(Path.Combine(checkout, name))))
            return false;

        var manifestPath = Path.Combine(checkout, "package.json");
        var shrinkwrap = Path.Combine(checkout, "npm-shrinkwrap.json");
        var lockPath = Path.Exists(shrinkwrap) ? shrinkwrap : Path.Combine(checkout, "package-lock.json");
        if (!File.Exists(manifestPath) || !File.Exists(lockPath)) return false;

        var manifestText = File.ReadAllText(manifestPath);
        using var manifest = JsonDocument.Parse(manifestText);
        if (manifest.RootElement.ValueKind != JsonValueKind.Object
            || manifest.RootElement.TryGetProperty("workspaces", out _)
            || manifest.RootElement.TryGetProperty("overrides", out _)
            || !HasRegistryDependencySpecs(manifest.RootElement)
            || NeedsLifecycleScripts(manifest.RootElement))
            return false;

        var lockText = File.ReadAllText(lockPath);
        using var lockfile = JsonDocument.Parse(lockText);
        inputs = Hash(manifestText, lockText);
        return lockfile.RootElement.ValueKind == JsonValueKind.Object
            && lockfile.RootElement.TryGetProperty("lockfileVersion", out var version)
            && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) && number is 2 or 3
            && lockfile.RootElement.TryGetProperty("packages", out var packages) && packages.ValueKind == JsonValueKind.Object
            && packages.TryGetProperty("", out var root) && root.ValueKind == JsonValueKind.Object
            && packages.EnumerateObject().All(package => IsRegistryPackage(package.Value, package.Name.Length == 0));
    }

    internal static bool CanReuseInstalled(string modules)
    {
        if (!Directory.Exists(modules)) return true;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var path in Directory.EnumerateFiles(modules, "*", options))
        {
            // The lockfile can omit a script marker, including for npm's implicit node-gyp install.
            if (Path.GetFileName(path) == "binding.gyp") return false;
            if (Path.GetFileName(path) != "package.json") continue;
            using var manifest = JsonDocument.Parse(File.ReadAllText(path));
            if (manifest.RootElement.ValueKind != JsonValueKind.Object || NeedsLifecycleScripts(manifest.RootElement))
                return false;
        }
        return true;
    }

    private static bool IsRegistryPackage(JsonElement package, bool root) =>
        package.ValueKind == JsonValueKind.Object
        && (!package.TryGetProperty("hasInstallScript", out var script) || script.ValueKind == JsonValueKind.False)
        && !package.TryGetProperty("link", out _)
        && HasRegistryDependencySpecs(package)
        && (root || package.TryGetProperty("resolved", out var resolved) && resolved.ValueKind == JsonValueKind.String
            && Uri.TryCreate(resolved.GetString(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.Host == "registry.npmjs.org" && uri.IsDefaultPort && uri.UserInfo.Length == 0
            && package.TryGetProperty("integrity", out var integrity) && integrity.ValueKind == JsonValueKind.String
            && HasSha512Integrity(integrity.GetString()!));

    private static bool HasSha512Integrity(string integrity)
    {
        const string prefix = "sha512-";
        Span<byte> digest = stackalloc byte[64];
        return integrity.StartsWith(prefix, StringComparison.Ordinal)
            && Convert.TryFromBase64Chars(integrity.AsSpan(prefix.Length), digest, out var length)
            && length == digest.Length;
    }

    private static bool HasRegistryDependencySpecs(JsonElement manifest)
    {
        foreach (var field in new[] { "dependencies", "devDependencies", "optionalDependencies", "peerDependencies" })
        {
            if (!manifest.TryGetProperty(field, out var dependencies)) continue;
            if (dependencies.ValueKind != JsonValueKind.Object || dependencies.EnumerateObject().Any(dependency =>
                dependency.Value.ValueKind != JsonValueKind.String || !IsRegistrySpec(dependency.Value.GetString()!)))
                return false;
        }
        return true;

        static bool IsRegistrySpec(string spec) => !spec.TrimStart().StartsWith('.')
            && spec.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '*' or '~' or '^' or '<' or '>' or '=' or '|' or '-' or '+');
    }

    private static bool NeedsLifecycleScripts(JsonElement manifest) =>
        manifest.TryGetProperty("scripts", out var scripts)
        && (scripts.ValueKind != JsonValueKind.Object || scripts.EnumerateObject().Any(script =>
            script.Name is "preinstall" or "install" or "postinstall" or "prepublish" or "preprepare" or "prepare" or "postprepare"));

    internal static string Hash(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', values))));
}
