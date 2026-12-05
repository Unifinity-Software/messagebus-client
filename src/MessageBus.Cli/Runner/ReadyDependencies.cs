using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using MessageBus.Mcp;

namespace MessageBus.Cli.Runner;

internal sealed class ReadyDependencies(RunWorkspace run, ReadyCopyStore store, Func<string, string?> locate,
    Func<ProcessLaunch, CancellationToken, Task<int>> execute, Action<string>? log)
{
    // Serialize a cold install for the same repository within this runner without keeping a lock per repository forever.
    private static readonly SemaphoreSlim[] InstallLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal async Task PrepareAsync(string repository, string checkout, bool primary, string trackedFiles, CancellationToken ct)
    {
        var files = trackedFiles.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t', 2))
            .Where(parts => parts.Length == 2 && parts[0].EndsWith(" 0", StringComparison.Ordinal))
            .ToDictionary(parts => parts[1], parts => parts[0], StringComparer.Ordinal);

        foreach (var recipe in Recipes(checkout, files, primary))
        {
            if (locate(recipe.Command) is not { } executable) continue;
            var key = Hash(repository, recipe.Command, recipe.Folder);
            var gate = InstallLocks[Convert.ToInt32(key[..2], 16) % InstallLocks.Length];
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await PrepareRecipeAsync(recipe, key, executable, checkout, files, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
            {
                log?.Invoke($"Couldn't prepare {recipe.Command} dependencies. The run can install them in its checkout.");
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private async Task PrepareRecipeAsync(Recipe recipe, string key, string executable, string checkout,
        IReadOnlyDictionary<string, string> files, CancellationToken ct)
    {
        var inputs = files.Where(file => IsDependencyInput(file.Key, recipe.Command == "dotnet")).ToArray();
        // A config link can read outside the checkout. Unmerged entries and submodules are also unsuitable.
        if (inputs.Any(file => !file.Value.StartsWith("100", StringComparison.Ordinal))) return;
        var directory = Path.Combine(checkout, recipe.Folder);
        if (!RunToolScope.IsInside(checkout, directory)) return;
        // Include toolchain changes as installed native packages can depend on the Node/Bun version.
        var fingerprint = Hash([.. ToolIdentity(executable), .. ToolIdentity(locate("node")),
            .. recipe.Commands.SelectMany(command => command).Select(arg => arg.Replace(run.Root, "<run>", StringComparison.Ordinal)),
            .. inputs.Select(file => file.Key + "\t" + file.Value)]);
        var lockFile = Path.Combine(checkout, recipe.LockFile);
        if (!RunToolScope.IsInside(checkout, lockFile)) return;
        // Local file dependencies may embed source that changes independently of the lockfile.
        var reusable = recipe.Command == "dotnet" || Path.GetExtension(lockFile) != ".lockb"
            && !File.ReadAllText(lockFile).Contains("file:", StringComparison.OrdinalIgnoreCase);
        var artifacts = recipe.Artifacts.Where(artifact => RunToolScope.IsInside(artifact.Boundary, artifact.Path)).ToArray();
        if (artifacts.Length != recipe.Artifacts.Count || artifacts.Any(artifact => Path.Exists(artifact.Path))) return;

        var restored = reusable && store.Restore(key, fingerprint, artifacts, ct);
        if (restored)
        {
            log?.Invoke($"Reused prepared {recipe.Command} dependencies.");
            // Some managers generate assets or links that refer to the current run's package paths.
            if (recipe.PackageCache is null || !Directory.Exists(recipe.PackageCache)) return;
        }
        else
        {
            log?.Invoke($"Preparing {recipe.Command} dependencies.");
        }

        foreach (var arguments in recipe.Commands)
        {
            ct.ThrowIfCancellationRequested();
            var exit = await execute(new ProcessLaunch
            {
                FileName = executable,
                WorkingDirectory = directory,
                Arguments = arguments,
                Environment = recipe.Environment,
            }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (exit != 0)
            {
                log?.Invoke($"Couldn't prepare {recipe.Command} dependencies (exit {exit}). The run can install them in its checkout.");
                return;
            }
        }

        if (recipe.Command == "dotnet" && recipe.Primary)
            run.ReadyNuGetPackages = recipe.PackageCache;
        if (reusable && !restored)
        {
            var installed = artifacts.Where(artifact => artifact.Path != recipe.PackageCache && Directory.Exists(artifact.Path)).ToArray();
            var downloads = artifacts.Where(artifact => artifact.Path == recipe.PackageCache && Directory.Exists(artifact.Path)).ToArray();
            if (installed.Length == 0) store.Save(key, fingerprint, downloads, ct);
            else
            {
                try { store.Save(key, fingerprint, installed, ct); }
                catch (IOException) when (downloads.Length > 0)
                {
                    // For example, pnpm's Windows junctions point at absolute paths in the original run.
                    store.Save(key, fingerprint, downloads, ct);
                }
            }
        }
    }

    private IEnumerable<Recipe> Recipes(string checkout, IReadOnlyDictionary<string, string> files, bool primary)
    {
        var manifests = files.Keys.Where(path => Path.GetFileName(path) == "package.json"
            && !path.Split('/').Contains("node_modules", StringComparer.OrdinalIgnoreCase)).ToArray();
        foreach (var manifest in manifests.OrderBy(path => path.Length))
        {
            var folder = Path.GetDirectoryName(manifest) ?? "";
            var nodeCache = Path.Combine(run.CacheDirectory, "dependency-downloads");
            var environment = new Dictionary<string, string?>
            {
                ["npm_config_cache"] = Path.Combine(nodeCache, "npm"),
                ["YARN_CACHE_FOLDER"] = Path.Combine(nodeCache, "yarn"),
                ["YARN_GLOBAL_FOLDER"] = Path.Combine(nodeCache, "yarn-global"),
                ["YARN_ENABLE_SCRIPTS"] = "false",
                ["BUN_INSTALL_CACHE_DIR"] = Path.Combine(nodeCache, "bun"),
                ["COREPACK_HOME"] = Path.Combine(nodeCache, "corepack"),
            };

            var npmLock = Lock("npm-shrinkwrap.json") ?? Lock("package-lock.json");
            var pnpmLock = Lock("pnpm-lock.yaml");
            var yarnLock = Lock("yarn.lock");
            var bunLock = Lock("bun.lock") ?? Lock("bun.lockb");
            // A checkout with competing lockfiles does not establish which installer to run.
            if (new[] { npmLock, pnpmLock, yarnLock, bunLock }.Count(path => path is not null) != 1) continue;
            var lockFile = (npmLock ?? pnpmLock ?? yarnLock ?? bunLock)!;
            if (!RunToolScope.IsInside(checkout, Path.Combine(checkout, lockFile))) continue;
            string command;
            string[] arguments;
            string? packageCache = null;
            if (npmLock is not null)
            {
                command = "npm";
                arguments = ["ci", "--ignore-scripts", "--no-audit", "--no-fund"];
            }
            else if (pnpmLock is not null)
            {
                command = "pnpm";
                packageCache = Path.Combine(nodeCache, "pnpm", Path.GetFileName(checkout), Hash(folder));
                arguments = ["install", "--frozen-lockfile", "--ignore-scripts", "--prefer-offline", "--package-import-method=copy",
                    "--store-dir", packageCache];
            }
            else if (yarnLock is not null)
            {
                command = "yarn";
                var modern = File.ReadLines(Path.Combine(checkout, yarnLock)).Take(10).Any(line => line == "__metadata:");
                if (modern)
                {
                    packageCache = Path.Combine(nodeCache, "yarn", Path.GetFileName(checkout), Hash(folder));
                    environment["YARN_ENABLE_GLOBAL_CACHE"] = "false";
                    environment["YARN_CACHE_FOLDER"] = packageCache;
                }
                arguments = modern ? ["install", "--immutable", "--mode=skip-build"]
                    : ["install", "--frozen-lockfile", "--ignore-scripts", "--non-interactive"];
            }
            else
            {
                command = "bun";
                arguments = ["install", "--frozen-lockfile", "--ignore-scripts"];
            }

            var artifacts = manifests.Select(path => Path.GetDirectoryName(path) ?? "").Where(path => IsUnder(folder, path))
                .Select(path => new ReadyCopyStore.Artifact(Path.Combine(checkout, path, "node_modules"), checkout,
                    Path.Combine("node", path, "node_modules"))).ToList();
            if (packageCache is not null) artifacts.Add(new(packageCache, run.Root, "packages"));
            yield return new Recipe(command, folder, lockFile, [arguments], environment, artifacts, primary, packageCache);

            string? Lock(string name)
            {
                var relative = Path.Combine(folder, name).Replace(Path.DirectorySeparatorChar, '/');
                return files.ContainsKey(relative) ? relative : null;
            }
        }

        var locks = files.Keys.Where(IsNuGetLock).ToArray();
        if (locks.Length == 0) yield break;
        var projects = files.Keys.Where(IsProject).Where(project => locks.Any(path =>
            Path.GetFileName(path).Equals("packages." + Path.GetFileNameWithoutExtension(project) + ".lock.json", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(path) == Path.GetDirectoryName(project)
            || path.Equals(Path.Combine(Path.GetDirectoryName(project) ?? "", "packages.lock.json").Replace(Path.DirectorySeparatorChar, '/'),
                StringComparison.OrdinalIgnoreCase))).ToArray();
        if (projects.Length == 0) yield break;

        var packages = primary ? Path.Combine(run.CacheDirectory, "nuget", "packages")
            : Path.Combine(run.CacheDirectory, "dependency-nuget", Path.GetFileName(checkout));
        yield return new Recipe("dotnet", "", locks[0],
            projects.Select(project => new[] { "restore", Path.Combine(".", project), "--locked-mode", "--disable-build-servers",
                "--packages", packages }).ToArray(), new Dictionary<string, string?>
                {
                    ["NUGET_HTTP_CACHE_PATH"] = Path.Combine(run.CacheDirectory, "nuget", "http"),
                    ["NUGET_PLUGINS_CACHE_PATH"] = Path.Combine(run.CacheDirectory, "nuget", "plugins"),
                },
            [new(packages, run.Root, "packages")], primary, packages);
    }

    private static bool IsUnder(string parent, string path) => parent.Length == 0 || path == parent
        || path.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static bool IsNuGetLock(string path) => Path.GetFileName(path).StartsWith("packages.", StringComparison.OrdinalIgnoreCase)
        && path.EndsWith(".lock.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsProject(string path) => Path.GetExtension(path).ToLowerInvariant() is ".csproj" or ".fsproj" or ".vbproj";

    private static bool IsDependencyInput(string path, bool dotnet)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        if (name == ".gitattributes") return true;
        var extension = Path.GetExtension(name);
        return dotnet
            ? IsProject(path) || IsNuGetLock(path) || extension is ".props" or ".targets" or ".sln" or ".slnx"
                || name is "nuget.config" or "global.json"
            : path.Split('/').Contains(".yarn", StringComparer.Ordinal) || extension == ".patch"
                || name is "package.json" or "package-lock.json" or "npm-shrinkwrap.json" or ".npmrc" or "pnpm-lock.yaml"
                    or "pnpm-workspace.yaml" or ".pnpmfile.cjs" or "pnpmfile.cjs" or "yarn.lock" or ".yarnrc" or ".yarnrc.yml"
                    or "bun.lock" or "bun.lockb" or "bunfig.toml";
    }

    private static string[] ToolIdentity(string? executable) => executable is null ? [] : [executable,
        File.GetLastWriteTimeUtc(executable).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)];

    internal static string Hash(params string[] values) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', values))));

    private sealed record Recipe(string Command, string Folder, string LockFile, IReadOnlyList<string[]> Commands,
        IReadOnlyDictionary<string, string?> Environment, IReadOnlyList<ReadyCopyStore.Artifact> Artifacts, bool Primary, string? PackageCache);
}
