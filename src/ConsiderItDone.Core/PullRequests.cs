using System.Text.Json;

namespace ConsiderItDone.Core;

/// <summary>Runs gh with the arguments given, in the folder given.</summary>
public delegate Task<ProcResult> GhRunner(IReadOnlyList<string> args, string directory, CancellationToken ct);

/// <summary>Whether a pull request can be merged as it stands, as its host says.</summary>
public enum Mergeable
{
    /// <summary>The host has not worked it out yet, or its tool could not say.</summary>
    Unknown,

    /// <summary>It can be merged as it stands.</summary>
    Yes,

    /// <summary>What was merged into the branch it goes to since touches the same lines: it has conflicts.</summary>
    Conflicting,
}

/// <summary>
/// A pull request as its host has it now: OPEN, MERGED or CLOSED, in the words of GitHub whatever
/// the host, and whether it can be merged as it stands.
/// </summary>
public sealed record PullRequestStatus(string State, Mergeable Mergeable)
{
    public bool IsOpen => State.Equals("OPEN", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Asks the host how the pull requests of runs stand once they are open: whether they are open
/// still, and whether what was merged meanwhile left them with conflicts. And what a request is
/// called, which its address says: a merge request on GitLab.
/// </summary>
public static class PullRequests
{
    /// <summary>gh as it is installed.</summary>
    public static GhRunner Gh => Forges.Installed.Gh;

    /// <summary>How one pull request stands; null where the tool of its host cannot tell, as without it or a network.</summary>
    public static Task<PullRequestStatus?> StatusAsync(string url, string directory, CancellationToken ct, Forges? forges = null) =>
        (forges ?? Forges.Installed).OfUrl(url).StatusAsync(url, directory, ct);

    /// <summary>
    /// The pull requests of a repository that are open, by their address, each with whether it can
    /// be merged as it stands: one call for all runs of the repository. A pull request that is not
    /// among them was merged or closed. Null where the tool of its host cannot tell.
    /// </summary>
    /// <param name="config">The configuration of the repository, which may say where it is hosted.</param>
    public static async Task<IReadOnlyDictionary<string, Mergeable>?> OpenAsync(
        string repository, CidConfig config, CancellationToken ct, Forges? forges = null)
    {
        try
        {
            var forge = await (forges ?? Forges.Installed).OfRepositoryAsync(repository, config, ct);
            return await forge.OpenAsync(repository, ct);
        }
        catch (PipelineException)
        {
            // Where the repository is hosted cannot be told.
            return null;
        }
    }

    /// <summary>What kind of host a request is on, by its address alone.</summary>
    public static ForgeKind KindOf(string? url) =>
        url is not null && url.Contains("/merge_requests/", StringComparison.Ordinal) ? ForgeKind.GitLab : ForgeKind.GitHub;

    /// <summary>"pull request", or "merge request" on GitLab.</summary>
    public static string Noun(ForgeKind kind) => kind == ForgeKind.GitLab ? "merge request" : "pull request";

    /// <inheritdoc cref="Noun(ForgeKind)"/>
    public static string Noun(string? url) => Noun(KindOf(url));

    /// <summary>"PR", or "MR" on GitLab.</summary>
    public static string Short(ForgeKind kind) => kind == ForgeKind.GitLab ? "MR" : "PR";

    /// <inheritdoc cref="Short(ForgeKind)"/>
    public static string Short(string? url) => Short(KindOf(url));

    /// <summary>"#12", or "!12" on GitLab; null where the address ends in no number of a request.</summary>
    public static string? Reference(string? url)
    {
        if (url is null) return null;
        var address = url.AsSpan().TrimEnd('/');
        var slash = address.LastIndexOf('/');
        if (slash < 0) return null;
        var number = address[(slash + 1)..];
        var before = address[..slash];
        if (number.Length == 0 || number.ContainsAnyExceptInRange('0', '9')) return null;
        if (before.EndsWith("/merge_requests", StringComparison.Ordinal)) return $"!{number}";
        return before.EndsWith("/pull", StringComparison.Ordinal) ? $"#{number}" : null;
    }

    /// <summary>"PR #12", or "MR !12" on GitLab; null where the address ends in no number of a request.</summary>
    public static string? Name(string? url) => Reference(url) is { } reference ? $"{Short(url)} {reference}" : null;

    /// <returns>What the tool wrote, where it ran and said it worked; otherwise null.</returns>
    internal static async Task<string?> TryAsync(Func<Task<ProcResult>> call)
    {
        try
        {
            var result = await call();
            return result.Code == 0 ? result.Out : null;
        }
        catch (PipelineException)
        {
            // The tool is not installed.
            return null;
        }
    }

    internal static string Text(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>The requests of a list by their address, in any case of its letters; one without an address is left out.</summary>
    internal static IReadOnlyDictionary<string, Mergeable> ByAddress(IEnumerable<(string Url, Mergeable Mergeable)> requests) =>
        requests
            .Where(request => request.Url.Length > 0)
            .GroupBy(request => request.Url, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(request => request.Key, request => request.First().Mergeable, StringComparer.OrdinalIgnoreCase);
}
