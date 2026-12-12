namespace ConsiderItDone.Core;

/// <summary>Where a run begins.</summary>
/// <param name="Ref">What it is called: "HEAD" or "origin/main".</param>
/// <param name="BaseBranch">The branch a pull request of the run goes to; empty where there is none.</param>
public sealed record StartPoint(string Ref, string Commit, string BaseBranch);

/// <summary>
/// The two places a run can sensibly begin: where the checkout stands, and the newest state of the
/// main branch on the remote. They differ more often than one thinks: a checkout left on an old
/// branch would have the agents build on code that is long gone.
/// </summary>
/// <param name="Remote">Null where there is no remote or no main branch on it.</param>
/// <param name="Behind">How many commits the remote main branch has that the checkout lacks.</param>
public sealed record StartPoints(StartPoint Here, StartPoint? Remote, int Behind)
{
    /// <summary>True when the checkout lacks nothing of the remote main branch, so there is nothing to choose.</summary>
    public bool Agree => Remote is null || Behind == 0;

    public static async Task<StartPoints> FindAsync(string repository, CidConfig config, CancellationToken ct)
    {
        var git = new Git(repository);
        var here = new StartPoint(
            "HEAD",
            await git.LineAsync(ct, "rev-parse", "HEAD"),
            await git.LineAsync(ct, "branch", "--show-current"));

        // Without the fetch the answer would be as old as the last one. No remote, no network: then there is no second place.
        if (await git.TryLineAsync(ct, "fetch", "--quiet", config.Remote) is null) return new StartPoints(here, null, 0);

        var name = await git.TryLineAsync(ct, "symbolic-ref", "--short", $"refs/remotes/{config.Remote}/HEAD");
        if (string.IsNullOrEmpty(name))
        {
            name = null;
            foreach (var candidate in new[] { "main", "master" })
            {
                if (await git.TryLineAsync(ct, "rev-parse", "--verify", "--quiet", $"refs/remotes/{config.Remote}/{candidate}") is { Length: > 0 })
                {
                    name = $"{config.Remote}/{candidate}";
                    break;
                }
            }
        }

        if (name is null || await git.TryLineAsync(ct, "rev-parse", "--verify", "--quiet", name) is not { Length: > 0 } commit)
            return new StartPoints(here, null, 0);

        var remote = new StartPoint(name, commit, name[(config.Remote.Length + 1)..]);
        var behind = int.TryParse(await git.TryLineAsync(ct, "rev-list", "--count", $"HEAD..{name}"), out var count) ? count : 0;
        return new StartPoints(here, remote, behind);
    }

    /// <summary>Any commit the user names, such as a branch.</summary>
    public static async Task<StartPoint> NamedAsync(string repository, string reference, CidConfig config, CancellationToken ct)
    {
        var git = new Git(repository);
        var commit = await git.TryLineAsync(ct, "rev-parse", "--verify", "--quiet", reference + "^{commit}");
        if (string.IsNullOrEmpty(commit)) throw new PipelineException($"'{reference}' names no commit in this repository.");
        var prefix = config.Remote + "/";
        return new StartPoint(reference, commit, reference.StartsWith(prefix, StringComparison.Ordinal) ? reference[prefix.Length..] : reference);
    }
}
