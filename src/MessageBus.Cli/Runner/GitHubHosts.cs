using MessageBus.Contracts.Messaging;

namespace MessageBus.Cli.Runner;

/// <summary>
/// Which GitHub a task's repository is on (the original issue): github.com, GitHub Enterprise Cloud with data residency
/// (<c>&lt;name&gt;.ghe.com</c>) or GitHub Enterprise Server (its own host). The service sends clone URLs and links for its
/// workspace's GitHub; the runner follows them and assumes github.com only when a ref gives no host.
/// </summary>
internal static class GitHubHosts
{
    public const string GitHubCom = "github.com";
    private const string GheCom = ".ghe.com";

    /// <summary>Whether <paramref name="host"/> is a GitHub Enterprise Cloud with data residency host, <c>&lt;name&gt;.ghe.com</c>.</summary>
    public static bool IsGheCom(string host) =>
        host.EndsWith(GheCom, StringComparison.OrdinalIgnoreCase) && host.Length > GheCom.Length;

    /// <summary>
    /// Whether the repository <paramref name="reference"/> names, at <paramref name="repository"/>, is on GitHub: github.com and
    /// ghe.com by their host; an Enterprise Server when the ref says GitHub (a <c>github.*</c> kind, or a
    /// <see cref="RefKinds.Repository"/> ref named <c>owner/repo</c>).
    /// </summary>
    public static bool IsGitHub(Ref reference, Uri repository)
    {
        var host = repository.Host;
        if (host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase)) return false;
        return host.Equals(GitHubCom, StringComparison.OrdinalIgnoreCase) || IsGheCom(host)
            || reference.Kind.StartsWith("github.", StringComparison.Ordinal)
            || reference.Kind == RefKinds.Repository && reference.Repo?.Split('/') is [{ Length: > 0 }, { Length: > 0 }];
    }

    /// <summary>
    /// The GitHub web host (and port, when not the default) a <c>github.*</c> ref's link puts its repository on; github.com when it
    /// has no HTTPS link into that repository.
    /// </summary>
    public static string WebAuthority(Ref reference) =>
        Uri.TryCreate(reference.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
            && url.UserInfo.Length == 0 && url.Host.Length > 0 && reference.Repo is { Length: > 0 } repo
            && Uri.UnescapeDataString(url.AbsolutePath).StartsWith("/" + repo + "/", StringComparison.OrdinalIgnoreCase)
            ? url.Authority.ToLowerInvariant()
            : GitHubCom;

    /// <summary>The REST API for a repository's GitHub: api.github.com, <c>api.&lt;name&gt;.ghe.com</c> or <c>&lt;host&gt;/api/v3</c>.</summary>
    public static Uri RestApi(Uri repository) => repository.Host.ToLowerInvariant() switch
    {
        GitHubCom => new Uri("https://api.github.com/"),
        var host when IsGheCom(host) => new Uri($"https://api.{host}/"),
        _ => new Uri($"https://{repository.Authority}/api/v3/"),
    };

    /// <summary>The GraphQL API for a repository's GitHub; an Enterprise Server has it at <c>/api/graphql</c>, not under <c>/api/v3</c>.</summary>
    public static Uri GraphQl(Uri repository) => repository.Host.ToLowerInvariant() switch
    {
        GitHubCom => new Uri("https://api.github.com/graphql"),
        var host when IsGheCom(host) => new Uri($"https://api.{host}/graphql"),
        _ => new Uri($"https://{repository.Authority}/api/graphql"),
    };

    /// <summary>
    /// The host the GitHub CLI should use in a run (its <c>GH_HOST</c>): the task's repository's GitHub when that isn't github.com;
    /// null for github.com, Azure DevOps and other git hosts.
    /// </summary>
    public static string? CliHost(IEnumerable<Ref> references)
    {
        if (RunnerGit.RepositoryRef(references) is not { } main
            || RunnerGit.RepositoryUri(RunWorkspace.RepositoryUrl(main)) is not { Scheme: "https" } repository
            || !IsGitHub(main, repository)
            || repository.Host.Equals(GitHubCom, StringComparison.OrdinalIgnoreCase)) return null;
        return repository.IsDefaultPort ? repository.Host.ToLowerInvariant() : repository.Authority.ToLowerInvariant();
    }
}
