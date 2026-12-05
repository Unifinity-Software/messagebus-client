using System.Security.Cryptography;
using System.Text;
using MessageBus.Mcp;

namespace MessageBus.Cli.Runner;

internal static class ReadyDependencies
{
    internal sealed record Install(string Manager, string[] Arguments, Dictionary<string, string?> Environment,
        ReadyCopyStore.Artifact[] Artifacts, string[] CheckoutOutputs);

    internal static IEnumerable<Install> Detect(string checkout, string runRoot, string cache, string[] files)
    {
        bool Has(string name) => files.Contains(name, StringComparer.Ordinal);
        if (Has("package.json"))
        {
            if (Has("pnpm-lock.yaml"))
            {
                // pnpm creates junctions on Windows. Rebuild its links from a private copy of its store.
                yield return PackageCache("pnpm", ["install", "--frozen-lockfile", "--prefer-offline", "--store-dir",
                    Path.Combine(cache, "pnpm")], []);
            }
            else if (Has("yarn.lock") && RunToolScope.IsInside(checkout, Path.Combine(checkout, "yarn.lock")))
            {
                var modern = Has(".yarnrc.yml") || File.ReadLines(Path.Combine(checkout, "yarn.lock"))
                    .Any(line => line == "__metadata:");
                var environment = new Dictionary<string, string?> { ["YARN_CACHE_FOLDER"] = Path.Combine(cache, "yarn") };
                if (modern)
                {
                    environment["YARN_ENABLE_GLOBAL_CACHE"] = "false";
                    yield return PackageCache("yarn", ["install", "--immutable"], environment);
                }
                else
                {
                    yield return PackageCache("yarn", ["install", "--frozen-lockfile", "--prefer-offline", "--non-interactive"], environment, NodeModules());
                }
            }
            else if (Has("package-lock.json") || Has("npm-shrinkwrap.json"))
            {
                yield return PackageCache("npm", ["ci", "--prefer-offline", "--no-audit", "--no-fund"],
                    new() { ["npm_config_cache"] = Path.Combine(cache, "npm") }, NodeModules());
            }
        }

        if (files.Any(file => Path.GetFileName(file) == "packages.lock.json"))
        {
            var solutions = files.Where(file => Path.GetExtension(file) is ".sln" or ".slnx" && !file.Contains('/')).ToArray();
            var projects = files.Where(IsProject).ToArray();
            var target = solutions.Length == 1 ? solutions[0] : projects.Length == 1 ? projects[0] : null;
            if (target is not null)
            {
                var packages = Path.Combine(cache, "dotnet");
                yield return PackageCache("dotnet",
                    ["restore", "./" + target, "--locked-mode", "--disable-build-servers", "--packages", packages],
                    new()
                    {
                        ["NUGET_PACKAGES"] = packages,
                        ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(cache, "nuget-http"),
                        ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(cache, "nuget-plugins"),
                    });
            }
        }

        Install PackageCache(string manager, string[] arguments, Dictionary<string, string?> environment,
            string[]? checkoutOutputs = null) =>
            new(manager, arguments, environment, [new(Path.Combine(cache, manager), runRoot, manager)], checkoutOutputs ?? []);

        string[] NodeModules() => files.Where(file => Path.GetFileName(file) == "package.json")
            .Select(file => Path.Combine(checkout, Path.GetDirectoryName(file) ?? "", "node_modules"))
            .ToArray();
    }

    internal static string? Fingerprint(string checkout, string[] files, string manager)
    {
        var values = new List<string>();
        foreach (var file in files.Where(file => IsInput(file, manager)).Order(StringComparer.Ordinal))
        {
            var path = Path.Combine(checkout, file);
            if (!RunToolScope.IsInside(checkout, path)) return null;
            using var input = File.OpenRead(path);
            values.Add(file);
            values.Add(Convert.ToHexString(SHA256.HashData(input)));
        }
        return Hash([.. values]);
    }

    private static bool IsInput(string file, string manager)
    {
        var name = Path.GetFileName(file);
        return manager == "dotnet"
            ? IsProject(file) || Path.GetExtension(file) is ".sln" or ".slnx" or ".props" or ".targets"
                || name.Equals("nuget.config", StringComparison.OrdinalIgnoreCase)
                || name is "packages.lock.json" or "global.json" or "packages.config" or "Directory.Build.rsp"
            : name is "package.json" or "package-lock.json" or "npm-shrinkwrap.json" or ".npmrc"
                or "pnpm-lock.yaml" or "pnpm-workspace.yaml" or ".pnpmfile.cjs" or "pnpmfile.cjs"
                or "yarn.lock" or ".yarnrc" or ".yarnrc.yml"
                || file.StartsWith(".yarn/releases/", StringComparison.Ordinal)
                || file.StartsWith(".yarn/plugins/", StringComparison.Ordinal)
                || Path.GetExtension(file) == ".patch";
    }

    private static bool IsProject(string file) => Path.GetExtension(file) is ".csproj" or ".fsproj" or ".vbproj";

    internal static string Hash(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', values))));
}
