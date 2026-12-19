using System.Text.Json;

namespace ConsiderItDone.Core;

/// <summary>Runs gh with the arguments given, in the folder given.</summary>
public delegate Task<ProcResult> GhRunner(IReadOnlyList<string> args, string directory, CancellationToken ct);

/// <summary>Whether a pull request can be merged as it stands, as GitHub says.</summary>
public enum Mergeable
{
    /// <summary>GitHub has not worked it out yet, or gh could not say.</summary>
    Unknown,

    /// <summary>It can be merged as it stands.</summary>
    Yes,

    /// <summary>What was merged into the branch it goes to since touches the same lines: it has conflicts.</summary>
    Conflicting,
}

/// <summary>A pull request as GitHub has it now: OPEN, MERGED or CLOSED, and whether it can be merged as it stands.</summary>
public sealed record PullRequestStatus(string State, Mergeable Mergeable)
{
    public bool IsOpen => State.Equals("OPEN", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Asks GitHub, with gh, how the pull requests of runs stand once they are open: whether they are
/// open still, and whether what was merged meanwhile left them with conflicts.
/// </summary>
public static class PullRequests
{
    /// <summary>gh as it is installed.</summary>
    public static GhRunner Gh { get; } = (args, directory, ct) => Proc.RunAsync("gh", args, directory, ct);

    /// <summary>How one pull request stands; null where gh cannot tell, as without gh or a network.</summary>
    public static async Task<PullRequestStatus?> StatusAsync(string url, string directory, CancellationToken ct, GhRunner? gh = null)
    {
        var result = await TryAsync(gh, ["pr", "view", url, "--json", "state,mergeable"], directory, ct);
        if (result is null) return null;
        try
        {
            var json = JsonDocument.Parse(result).RootElement;
            return new PullRequestStatus(Text(json, "state"), MergeableOf(Text(json, "mergeable")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The pull requests of a repository that are open, by their address, each with whether it can
    /// be merged as it stands: one call for all runs of the repository. A pull request that is not
    /// among them was merged or closed. Null where gh cannot tell.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, Mergeable>?> OpenAsync(string repository, CancellationToken ct, GhRunner? gh = null)
    {
        var result = await TryAsync(gh, ["pr", "list", "--state", "open", "--limit", "200", "--json", "url,mergeable"], repository, ct);
        if (result is null) return null;
        try
        {
            return JsonDocument.Parse(result).RootElement
                .EnumerateArray()
                .Select(pull => (Url: Text(pull, "url"), Mergeable: MergeableOf(Text(pull, "mergeable"))))
                .Where(pull => pull.Url.Length > 0)
                .GroupBy(pull => pull.Url, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(pull => pull.Key, pull => pull.First().Mergeable, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <returns>What gh wrote, where it ran and said it worked; otherwise null.</returns>
    private static async Task<string?> TryAsync(GhRunner? gh, IReadOnlyList<string> args, string directory, CancellationToken ct)
    {
        try
        {
            var result = await (gh ?? Gh)(args, directory, ct);
            return result.Code == 0 ? result.Out : null;
        }
        catch (PipelineException)
        {
            // gh is not installed.
            return null;
        }
    }

    private static string Text(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static Mergeable MergeableOf(string text) => text.ToUpperInvariant() switch
    {
        "MERGEABLE" => Mergeable.Yes,
        "CONFLICTING" => Mergeable.Conflicting,
        _ => Mergeable.Unknown,
    };
}
