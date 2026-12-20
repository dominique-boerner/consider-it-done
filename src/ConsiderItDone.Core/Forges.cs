using System.Text.Json;

namespace ConsiderItDone.Core;

/// <summary>Where a repository is hosted, which says what its requests are and which tool speaks of them.</summary>
public enum ForgeKind
{
    /// <summary>Pull requests, through gh.</summary>
    GitHub,

    /// <summary>Merge requests, through glab: gitlab.com or a server of one's own.</summary>
    GitLab,
}

/// <summary>Runs glab with the arguments given, in the folder given.</summary>
public delegate Task<ProcResult> GlabRunner(IReadOnlyList<string> args, string directory, CancellationToken ct);

/// <summary>
/// What cid asks of the place a repository is hosted at: to open the request of a run, to give it
/// a new title and text, and to say how requests stand. One side per kind of host.
/// </summary>
public interface IForge
{
    ForgeKind Kind { get; }

    /// <summary>Opens the request from a branch that is pushed already.</summary>
    /// <param name="baseBranch">The branch it goes to; null for the one the host merges into by default.</param>
    /// <param name="bodyPath">The file that holds its text, in the folder of the run.</param>
    /// <returns>The address of the request.</returns>
    /// <exception cref="PipelineException">It could not be opened; the branch stays pushed.</exception>
    Task<string> CreateAsync(
        string head, string? baseBranch, string title, string bodyPath, string directory, Action<string> onActivity, CancellationToken ct);

    /// <summary>Gives a request that is open the title and the text given.</summary>
    /// <exception cref="PipelineException">It could not be changed.</exception>
    Task UpdateAsync(string url, string title, string bodyPath, string directory, Action<string> onActivity, CancellationToken ct);

    /// <summary>How one request stands; null where the tool cannot tell, as without it or a network.</summary>
    Task<PullRequestStatus?> StatusAsync(string url, string directory, CancellationToken ct);

    /// <summary>
    /// The requests of a repository that are open, by their address, each with whether it can be
    /// merged as it stands. A request that is not among them was merged or closed. Null where the
    /// tool cannot tell.
    /// </summary>
    Task<IReadOnlyDictionary<string, Mergeable>?> OpenAsync(string repository, CancellationToken ct);
}

/// <summary>
/// The tools that speak to the hosts, gh and glab, and which of them a repository or a request
/// that is open goes to. Tests give it fakes.
/// </summary>
public sealed class Forges(GhRunner? gh = null, GlabRunner? glab = null)
{
    /// <summary>gh and glab as they are installed.</summary>
    public static Forges Installed { get; } = new();

    public GhRunner Gh { get; } = gh ?? ((args, directory, ct) => Proc.RunAsync("gh", args, directory, ct));

    public GlabRunner Glab { get; } = glab ?? ((args, directory, ct) => Proc.RunAsync("glab", args, directory, ct));

    /// <summary>
    /// The side a request that is open is on, by its own address: the configuration is not asked
    /// again once it is open.
    /// </summary>
    public IForge OfUrl(string url)
    {
        if (PullRequests.KindOf(url) != ForgeKind.GitLab) return new GitHubForge(Gh);
        return GitLabForge.TryParse(url, out var host, out var project, out _)
            ? new GitLabForge(Glab, host, project)
            : new GitLabForge(Glab, "", "");
    }

    /// <summary>
    /// The side a repository is on. The host and the project are always those of the address of its
    /// remote; the configuration only says which tool speaks to them.
    /// </summary>
    /// <exception cref="PipelineException">
    /// <c>forge</c> is not a kind cid knows, or the repository is to be on GitLab and its remote has no address on a server.
    /// </exception>
    public async Task<IForge> OfRepositoryAsync(string repository, CidConfig config, CancellationToken ct)
    {
        var named = KindNamed(config.Forge);
        if (named == ForgeKind.GitHub) return new GitHubForge(Gh);

        // As git uses the address, then as it was set, before a rewrite of the user's.
        var git = new Git(repository);
        var address = await git.TryLineAsync(ct, "remote", "get-url", config.Remote) ?? "";
        var (host, path) = Remotes.Parse(address);
        if (host.Length == 0)
        {
            address = await git.TryLineAsync(ct, "config", "--get", $"remote.{config.Remote}.url") ?? "";
            (host, path) = Remotes.Parse(address);
        }

        var gitLab = named == ForgeKind.GitLab
            || host.Equals("gitlab.com", StringComparison.OrdinalIgnoreCase)
            || config.GitlabHosts.Any(entry => HostOf(entry).Equals(host, StringComparison.OrdinalIgnoreCase) && host.Length > 0);
        if (!gitLab) return new GitHubForge(Gh);
        if (host.Length == 0 || path.Length == 0)
            throw new PipelineException($"{config.Remote} has no address on a server, so cid cannot tell which GitLab project it is.");

        // The port of an SSH address is not the one of the API, but that of http and https is: glab
        // is not sent to another port of the machine than the one the repository is served on.
        if (Uri.TryCreate(address.Trim(), UriKind.Absolute, out var served)
            && (served.Scheme == Uri.UriSchemeHttps || served.Scheme == Uri.UriSchemeHttp) && !served.IsDefaultPort)
        {
            throw new PipelineException(
                $"{config.Remote} is on port {served.Port} of {host}, and cid does not reach a GitLab on a port of its own yet.");
        }

        return new GitLabForge(Glab, host, path);
    }

    /// <summary>What <c>forge</c> of the configuration names; null where it is left out.</summary>
    /// <exception cref="PipelineException">It names something else than "github" or "gitlab".</exception>
    public static ForgeKind? KindNamed(string forge) => forge.Trim().ToLowerInvariant() switch
    {
        "" => null,
        "github" => ForgeKind.GitHub,
        "gitlab" => ForgeKind.GitLab,
        _ => throw new PipelineException(
            $"\"forge\" is \"{forge}\" in the configuration; it is \"github\" or \"gitlab\", or left out to go by the address of the remote."),
    };

    /// <summary>The host an entry of <c>gitlab_hosts</c> names, written as a host or as an address.</summary>
    private static string HostOf(string entry)
    {
        var (host, path) = Remotes.Parse(entry);
        if (host.Length > 0) return host;
        return path.IndexOf('/') is >= 0 and var slash ? path[..slash] : path;
    }
}

/// <summary>GitHub, through gh.</summary>
public sealed class GitHubForge(GhRunner gh) : IForge
{
    /// <summary>The most characters GitHub takes as the text of a pull request.</summary>
    public const int MostText = 65_536;

    public ForgeKind Kind => ForgeKind.GitHub;

    public async Task<string> CreateAsync(
        string head, string? baseBranch, string title, string bodyPath, string directory, Action<string> onActivity, CancellationToken ct)
    {
        bodyPath = await FittedAsync(bodyPath, ct);
        List<string> args = ["pr", "create", "--head", head, "--title", title, "--body-file", bodyPath];
        if (baseBranch is not null) args.AddRange(["--base", baseBranch]);

        onActivity("gh pr create");
        var result = await gh(args, directory, ct);
        if (result.Code != 0)
            throw new PipelineException($"The branch is pushed, but gh pr create failed: {result.Err.Trim()}");

        return result.Out
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.StartsWith("http", StringComparison.Ordinal)) ?? result.Out.Trim();
    }

    public async Task UpdateAsync(string url, string title, string bodyPath, string directory, Action<string> onActivity, CancellationToken ct)
    {
        onActivity("gh pr edit");
        var result = await gh(["pr", "edit", url, "--title", title, "--body-file", await FittedAsync(bodyPath, ct)], directory, ct);
        if (result.Code != 0)
            throw new PipelineException($"The new commits are pushed, but gh pr edit failed: {result.Err.Trim()}");
    }

    /// <summary>
    /// The file with the text as GitHub takes it: the one given where it is short enough, else one
    /// beside it with the journal shortened. The text kept with the run stays whole.
    /// </summary>
    private static async Task<string> FittedAsync(string bodyPath, CancellationToken ct)
    {
        var text = await File.ReadAllTextAsync(bodyPath, ct);
        var fitted = PullRequestText.Fit(text, MostText);
        if (fitted == text) return bodyPath;
        var path = Path.Combine(Path.GetDirectoryName(bodyPath)!, "pr-fitted.md");
        await File.WriteAllTextAsync(path, fitted, ct);
        return path;
    }

    public async Task<PullRequestStatus?> StatusAsync(string url, string directory, CancellationToken ct)
    {
        var result = await PullRequests.TryAsync(() => gh(["pr", "view", url, "--json", "state,mergeable"], directory, ct));
        if (result is null) return null;
        try
        {
            var json = JsonDocument.Parse(result).RootElement;
            return new PullRequestStatus(PullRequests.Text(json, "state"), MergeableOf(PullRequests.Text(json, "mergeable")));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<string, Mergeable>?> OpenAsync(string repository, CancellationToken ct)
    {
        var result = await PullRequests.TryAsync(
            () => gh(["pr", "list", "--state", "open", "--limit", "200", "--json", "url,mergeable"], repository, ct));
        if (result is null) return null;
        try
        {
            return PullRequests.ByAddress(JsonDocument.Parse(result).RootElement
                .EnumerateArray()
                .Select(pull => (PullRequests.Text(pull, "url"), MergeableOf(PullRequests.Text(pull, "mergeable")))));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Mergeable MergeableOf(string text) => text.ToUpperInvariant() switch
    {
        "MERGEABLE" => Mergeable.Yes,
        "CONFLICTING" => Mergeable.Conflicting,
        _ => Mergeable.Unknown,
    };
}

/// <summary>
/// One project on GitLab, through <c>glab api</c>: the text of a request goes in a file, since a
/// command line holds less than a run writes. Every call names the host, which is the one of the
/// remote or of the request, never one the configuration says.
/// </summary>
/// <param name="host">The host of the server; empty for an address no request can be told from, of which nothing is asked.</param>
/// <param name="project">The path of the project, such as <c>team/sub/repo</c>.</param>
public sealed class GitLabForge(GlabRunner glab, string host, string project) : IForge
{
    private static readonly string[] StillChecking = ["checking", "unchecked", "preparing"];

    public ForgeKind Kind => ForgeKind.GitLab;

    public async Task<string> CreateAsync(
        string head, string? baseBranch, string title, string bodyPath, string directory, Action<string> onActivity, CancellationToken ct)
    {
        const string failed = "The branch is pushed, but glab could not open the merge request: ";
        var target = baseBranch;
        if (target is null)
        {
            // GitLab asks for the branch a merge request goes to, where gh takes the default one itself.
            onActivity($"glab api {Project(project)}");
            var answer = await RunAsync([Project(project)], directory, failed, ct);
            target = Parsed(answer.Out) is { } found ? PullRequests.Text(found, "default_branch") : "";
            if (answer.Code != 0 || target.Length == 0) throw new PipelineException(failed + Reason(answer));
        }

        var endpoint = $"{Project(project)}/merge_requests";
        var input = await InputAsync(bodyPath, ct, ("source_branch", head), ("target_branch", target), ("title", title));
        onActivity($"glab api POST {endpoint}");
        var result = await RunAsync([endpoint, "--method", "POST", "--header", "Content-Type: application/json", "--input", input], directory, failed, ct);
        if (result.Code != 0)
        {
            // GitLab refuses a second open merge request of a branch: where an attempt before this one
            // was cut off after GitLab had opened it, that one is the merge request of the run.
            if (await OpenedBeforeAsync(head, target, directory, ct) is not { } before) throw new PipelineException(failed + Reason(result));
            try
            {
                await UpdateAsync(before, title, bodyPath, directory, onActivity, ct);
            }
            catch (PipelineException e)
            {
                // It is open, and the run keeps its address: the next round or cid update gives it the text.
                onActivity($"{before} is open already, with the title and text of an earlier attempt: {e.Message}");
            }

            return before;
        }

        // The address is opened for the user and asked about later: only one of a merge request on the host that was asked.
        var url = Parsed(result.Out) is { } created ? PullRequests.Text(created, "web_url") : "";
        if (Endpoint(url) is null)
            throw new PipelineException($"The branch is pushed, but GitLab answered without the address of a merge request on {host}.");
        return url;
    }

    /// <summary>
    /// The address of the open merge request from one branch to another, where the project has one;
    /// null where it has none, where glab cannot tell, or where what it names is no merge request on this host.
    /// </summary>
    private async Task<string?> OpenedBeforeAsync(string head, string target, string directory, CancellationToken ct)
    {
        var endpoint = $"{Project(project)}/merge_requests?state=opened"
            + $"&source_branch={Uri.EscapeDataString(head)}&target_branch={Uri.EscapeDataString(target)}";
        var result = await PullRequests.TryAsync(() => glab(["api", endpoint, "--hostname", host], directory, ct));
        if (result is null || Parsed(result) is not { ValueKind: JsonValueKind.Array } found) return null;
        return found.EnumerateArray().Select(request => PullRequests.Text(request, "web_url")).FirstOrDefault(url => Endpoint(url) is not null);
    }

    public async Task UpdateAsync(string url, string title, string bodyPath, string directory, Action<string> onActivity, CancellationToken ct)
    {
        const string failed = "The new commits are pushed, but glab could not update the merge request: ";
        if (Endpoint(url) is not { } endpoint) throw new PipelineException($"{failed}{url} is not the address of a merge request.");

        var input = await InputAsync(bodyPath, ct, ("title", title));
        onActivity($"glab api PUT {endpoint}");
        var result = await RunAsync([endpoint, "--method", "PUT", "--header", "Content-Type: application/json", "--input", input], directory, failed, ct);
        if (result.Code != 0) throw new PipelineException(failed + Reason(result));
    }

    public async Task<PullRequestStatus?> StatusAsync(string url, string directory, CancellationToken ct)
    {
        if (Endpoint(url) is not { } endpoint) return null;
        var result = await PullRequests.TryAsync(() => glab(["api", endpoint, "--hostname", host], directory, ct));
        if (result is null || Parsed(result) is not { } json) return null;
        var state = PullRequests.Text(json, "state").ToLowerInvariant() switch
        {
            "opened" => "OPEN",
            "merged" or "locked" => "MERGED",
            "closed" => "CLOSED",
            _ => null,
        };
        return state is null ? null : new PullRequestStatus(state, MergeableOf(json));
    }

    public async Task<IReadOnlyDictionary<string, Mergeable>?> OpenAsync(string repository, CancellationToken ct)
    {
        if (host.Length == 0) return null;

        // Without the recheck GitLab leaves a merge request unchecked once the branch it goes to moves, until someone opens it.
        var endpoint = $"{Project(project)}/merge_requests?state=opened&per_page=100&with_merge_status_recheck=true";
        var result = await PullRequests.TryAsync(() => glab(["api", endpoint, "--hostname", host], repository, ct));
        if (result is null) return null;
        try
        {
            return PullRequests.ByAddress(JsonDocument.Parse(result).RootElement
                .EnumerateArray()
                .Select(request => (PullRequests.Text(request, "web_url"), MergeableOf(request))));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Takes the address of a merge request apart: http or https, and a path that ends in
    /// <c>/merge_requests/</c> and a number. No other address is opened for the user or asked about.
    /// </summary>
    /// <param name="project">The path of the project before <c>/-/merge_requests/</c>, or before <c>/merge_requests/</c> as older servers write it.</param>
    public static bool TryParse(string? url, out string host, out string project, out string number)
    {
        const string marker = "/merge_requests/";
        (host, project, number) = ("", "", "");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp)
            || address.Host.Length == 0
            || !address.IsDefaultPort)
        {
            return false;
        }

        var path = Uri.UnescapeDataString(address.AbsolutePath).TrimEnd('/');
        var at = path.LastIndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return false;

        var digits = path[(at + marker.Length)..];
        var before = path[..at];
        if (before.EndsWith("/-", StringComparison.Ordinal)) before = before[..^2];
        before = before.Trim('/');
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit) || before.Length == 0) return false;

        (host, project, number) = (address.Host, before, digits);
        return true;
    }

    /// <summary>Where the API has the merge request with the address given; null for an address that is none on this host.</summary>
    private string? Endpoint(string url) =>
        host.Length > 0 && TryParse(url, out var itsHost, out var itsProject, out var number) && itsHost.Equals(host, StringComparison.OrdinalIgnoreCase)
            ? $"{Project(itsProject)}/merge_requests/{number}"
            : null;

    private static string Project(string path) => $"projects/{Uri.EscapeDataString(path)}";

    /// <summary>Writes what a call sends into the folder of the run, with the text of the request as its description.</summary>
    /// <returns>The file to send.</returns>
    private static async Task<string> InputAsync(string bodyPath, CancellationToken ct, params (string Name, string Value)[] fields)
    {
        // A dictionary, so that no naming policy touches the names GitLab reads.
        var body = fields.ToDictionary(field => field.Name, field => field.Value);
        body["description"] = await File.ReadAllTextAsync(bodyPath, ct);
        var input = Path.Combine(Path.GetDirectoryName(bodyPath)!, "mr.json");
        await File.WriteAllTextAsync(input, JsonSerializer.Serialize(body), ct);
        return input;
    }

    /// <param name="failed">What to say first where glab is not installed: what was done already.</param>
    private async Task<ProcResult> RunAsync(IReadOnlyList<string> call, string directory, string failed, CancellationToken ct)
    {
        try
        {
            return await glab(["api", call[0], "--hostname", host, .. call.Skip(1)], directory, ct);
        }
        catch (PipelineException e)
        {
            throw new PipelineException(failed + e.Message);
        }
    }

    private static string Reason(ProcResult result) => result.Err.Trim().Length > 0 ? result.Err.Trim() : result.Out.Trim();

    private static JsonElement? Parsed(string text)
    {
        try
        {
            return JsonDocument.Parse(text).RootElement;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether GitLab found conflicts; not known while it is still checking, or where it does not say.</summary>
    private static Mergeable MergeableOf(JsonElement request)
    {
        if (StillChecking.Contains(PullRequests.Text(request, "detailed_merge_status"), StringComparer.OrdinalIgnoreCase)) return Mergeable.Unknown;
        if (request.ValueKind != JsonValueKind.Object || !request.TryGetProperty("has_conflicts", out var conflicts)) return Mergeable.Unknown;
        return conflicts.ValueKind switch
        {
            JsonValueKind.True => Mergeable.Conflicting,
            JsonValueKind.False => Mergeable.Yes,
            _ => Mergeable.Unknown,
        };
    }
}
