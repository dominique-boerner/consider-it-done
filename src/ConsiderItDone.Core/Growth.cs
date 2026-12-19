using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace ConsiderItDone.Core;

/// <summary>How a file grew in the <see cref="Growth.Days"/> days before a commit, with lines as git counts them.</summary>
/// <param name="Path">From the root of the repository, with forward slashes, as git names it.</param>
/// <param name="Lines">Its lines at the commit.</param>
/// <param name="Before">Its lines at the start of the window, or when it was added where that was later.</param>
/// <param name="AddedAt">When it was added, where that was within the window; null otherwise.</param>
/// <param name="Commits">The commits to it within the window, merges left out.</param>
public sealed record FileGrowth(string Path, int Lines, int Before, DateTimeOffset? AddedAt, int Commits)
{
    public int Grown => Lines - Before;
}

/// <summary>
/// How the code grew, worked out with git before an agent starts. Each run sees only its own change, so
/// what grows by a little with every run is seen only here. Where git cannot say, as in a shallow clone,
/// there are fewer numbers or none; a run never fails over them.
/// </summary>
public static class Growth
{
    /// <summary>How far back from the commit the numbers look.</summary>
    public const int Days = 30;

    /// <summary>The files that grew most in the window before <paramref name="commit"/>, most first. Only files that grew; no binary or lock files.</summary>
    public static async Task<IReadOnlyList<FileGrowth>> MostAsync(Git git, string commit, int count, CancellationToken ct)
    {
        if (count <= 0 || await HistoryAsync(git, commit, ct) is not { } history) return [];
        var most = history.Changed.Keys
            .Where(path => !IsLock(path))
            .Select(path => (Path: path, Grown: history.Grown(path)))
            .Where(file => file.Grown > 0)
            .OrderByDescending(file => file.Grown)
            .ThenByDescending(file => history.CommitsTo(file.Path))
            .ThenBy(file => file.Path, StringComparer.Ordinal)
            .Take(count)
            .Select(file => file.Path)
            .ToList();
        return await history.OfAsync(git, commit, most, ct);
    }

    /// <summary>
    /// How the given files grew in the window before <paramref name="commit"/>, in their order. Files that
    /// are not there at it, or binary, are left out. Null where git cannot say, as in a shallow clone: then
    /// a file missing here may as well have been there.
    /// </summary>
    public static async Task<IReadOnlyList<FileGrowth>?> OfAsync(Git git, string commit, IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0) return [];
        if (await HistoryAsync(git, commit, ct) is not { } history) return null;
        return await history.OfAsync(git, commit, paths.Distinct().ToList(), ct);
    }

    /// <summary>The lines of the given files at <paramref name="commit"/>, by path. Files that are not there at it, or binary, are left out.</summary>
    public static async Task<IReadOnlyDictionary<string, int>> LinesAsync(Git git, string commit, IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        var lines = new Dictionary<string, int>(StringComparer.Ordinal);
        if (paths.Count == 0 || await git.EmptyTreeAsync(ct) is not { } empty) return lines;

        // Against the empty tree, every line of a file counts as added. In parts, as a command line has a limit.
        foreach (var part in paths.Distinct().Chunk(100))
        {
            var result = await git.TryRunAsync(ct, ["--literal-pathspecs", "diff", "--numstat", "-z", "--no-renames", empty, commit, "--", .. part]);
            if (result.Code != 0) continue;
            foreach (var entry in result.Out.Split('\0'))
            {
                if (Numstat(entry) is { } file) lines[file.Path] = file.Added;
            }
        }

        return lines;
    }

    /// <summary>Whether git or a package manager writes the file, so that nobody places code in it.</summary>
    public static bool IsLock(string path) =>
        path.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("-lock.json", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".lock.json", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith("-lock.yaml", StringComparison.OrdinalIgnoreCase);

    /// <param name="Changed">Lines added and deleted between the start of the window and the commit, for each file there at the commit that changed and is not binary.</param>
    /// <param name="New">The files that were not there at the start of the window.</param>
    /// <param name="Additions">The oldest addition of each file within the window: its lines then, and when.</param>
    /// <param name="Commits">The commits within the window, by file.</param>
    private sealed record History(
        Dictionary<string, (int Added, int Deleted)> Changed,
        HashSet<string> New,
        Dictionary<string, (int Lines, DateTimeOffset At)> Additions,
        Dictionary<string, int> Commits)
    {
        public int CommitsTo(string path) => Commits.GetValueOrDefault(path);

        public int Grown(string path) =>
            !Changed.TryGetValue(path, out var change) ? 0
            : New.Contains(path) ? change.Added - (Additions.TryGetValue(path, out var added) ? added.Lines : 0)
            : change.Added - change.Deleted;

        public async Task<IReadOnlyList<FileGrowth>> OfAsync(Git git, string commit, IReadOnlyList<string> paths, CancellationToken ct)
        {
            // A file that came within the window has all its lines in the diff from its start; the others are counted.
            var counted = await LinesAsync(git, commit, paths.Where(path => !(New.Contains(path) && Changed.ContainsKey(path))).ToList(), ct);
            var files = new List<FileGrowth>();
            foreach (var path in paths)
            {
                if (New.Contains(path) && Changed.TryGetValue(path, out var change))
                {
                    var added = Additions.TryGetValue(path, out var addition) ? addition : ((int Lines, DateTimeOffset At)?)null;
                    files.Add(new FileGrowth(path, change.Added, added?.Lines ?? 0, added?.At, CommitsTo(path)));
                }
                else if (counted.TryGetValue(path, out var lines))
                {
                    files.Add(new FileGrowth(path, lines, lines - Grown(path), null, CommitsTo(path)));
                }
            }

            return files;
        }
    }

    /// <summary>
    /// What was read of the history before a commit, for as long as something holds the <see cref="Git"/> it was
    /// read with: that history never changes, and a run asks for it in every round of the review.
    /// </summary>
    private static readonly ConditionalWeakTable<Git, ConcurrentDictionary<string, History>> Read = new();

    private static async Task<History?> HistoryAsync(Git git, string commit, CancellationToken ct)
    {
        // Only the full name of a commit stands for one history; a branch or HEAD moves on.
        if (!IsCommitName(commit)) return await ReadHistoryAsync(git, commit, ct);
        var known = Read.GetOrCreateValue(git);
        if (known.TryGetValue(commit, out var read)) return read;
        var history = await ReadHistoryAsync(git, commit, ct);
        if (history is not null) known[commit] = history;
        return history;
    }

    private static bool IsCommitName(string commit) =>
        commit.Length is 40 or 64 && commit.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static async Task<History?> ReadHistoryAsync(Git git, string commit, CancellationToken ct)
    {
        if (!long.TryParse(await git.TryLineAsync(ct, "log", "-1", "--format=%ct", commit), out var end)
            || await git.EmptyTreeAsync(ct) is not { } empty)
            return null;

        // The window starts where the main line stood then. Where it does not reach back so far, every file
        // came within the window, unless the clone is shallow: then nobody can tell.
        var since = end - Days * 24L * 60 * 60;
        var start = await git.TryLineAsync(ct, "rev-list", "-1", "--first-parent", $"--before=@{since}", commit);
        if (start is not { Length: > 0 })
        {
            if (await git.TryLineAsync(ct, "rev-parse", "--is-shallow-repository") != "false") return null;
            start = empty;
        }

        var diff = await git.TryRunAsync(ct, "diff", "--numstat", "-z", "--no-renames", "--diff-filter=d", start, commit);
        var created = await git.TryRunAsync(ct, "diff", "--name-only", "-z", "--no-renames", "--diff-filter=A", start, commit);
        if (diff.Code != 0 || created.Code != 0) return null;

        var changed = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        foreach (var entry in diff.Out.Split('\0'))
        {
            if (Numstat(entry) is { } file) changed[file.Path] = (file.Added, file.Deleted);
        }

        // Newest first, so that the oldest addition of a file is the one that stays.
        var additions = new Dictionary<string, (int, DateTimeOffset)>(StringComparer.Ordinal);
        var log = await git.TryRunAsync(ct, "log", $"--since=@{since + 1}", "--no-renames", "--diff-filter=A", "--numstat", "-z", "--format=%x01%cI", commit);
        foreach (var (head, entries) in Log(log))
        {
            if (!DateTimeOffset.TryParse(head, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
            foreach (var entry in entries)
            {
                if (Numstat(entry) is { } file) additions[file.Path] = (file.Added, at);
            }
        }

        var commits = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, paths) in Log(await git.TryRunAsync(ct, "log", $"--since=@{since + 1}", "--no-renames", "--name-only", "-z", "--format=%x01", commit)))
        {
            foreach (var path in paths.Distinct()) commits[path] = commits.GetValueOrDefault(path) + 1;
        }

        return new History(changed, created.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal), additions, commits);
    }

    /// <summary>What <c>git log -z</c> with a format that begins with \x01 says, commit by commit: the rest of the format, and the files below it.</summary>
    private static IEnumerable<(string Head, List<string> Entries)> Log(ProcResult result)
    {
        if (result.Code != 0) yield break;
        string? head = null;
        var entries = new List<string>();
        foreach (var raw in result.Out.Split('\0'))
        {
            var token = raw.TrimStart('\n');
            if (token.StartsWith('\x01'))
            {
                if (head is not null) yield return (head, entries);
                head = token[1..];
                entries = [];
            }
            else if (token.Length > 0 && head is not null)
            {
                entries.Add(token);
            }
        }

        if (head is not null) yield return (head, entries);
    }

    /// <summary>A line of <c>--numstat -z</c> without renames; null for a binary file, which git counts no lines of.</summary>
    private static (string Path, int Added, int Deleted)? Numstat(string entry)
    {
        var parts = entry.TrimStart('\n').Split('\t', 3);
        return parts.Length == 3 && int.TryParse(parts[0], out var added) && int.TryParse(parts[1], out var deleted) && parts[2].Length > 0
            ? (parts[2], added, deleted)
            : null;
    }
}
