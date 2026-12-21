using System.Text;

namespace ConsiderItDone.Core;

/// <summary>What a run changed against the commit it started from, what is not committed yet included, as the page of the run shows it.</summary>
public sealed class RunDiff
{
    /// <summary>The files in the order of their paths.</summary>
    public List<DiffFile> Files { get; set; } = [];

    public int Added { get; set; }

    public int Removed { get; set; }
}

public sealed class DiffFile
{
    public const string WasAdded = "added", WasRemoved = "removed", WasRenamed = "renamed", WasChanged = "changed";

    public string Path { get; set; } = "";

    /// <summary>The path before, where the file was renamed.</summary>
    public string? Before { get; set; }

    /// <summary>added, removed, renamed or changed.</summary>
    public string Kind { get; set; } = WasChanged;

    public int Added { get; set; }

    public int Removed { get; set; }

    /// <summary>Its lines, in stretches; none where <see cref="LeftOut"/> says why.</summary>
    public List<DiffHunk> Hunks { get; set; } = [];

    /// <summary>Why the lines of the file are not here: it is binary, or too large; null where they are.</summary>
    public string? LeftOut { get; set; }
}

/// <summary>One stretch of a file: where it begins before and after, and its lines, each with ' ', '+' or '-' in front.</summary>
public sealed class DiffHunk
{
    public int OldStart { get; set; }

    public int NewStart { get; set; }

    /// <summary>What git says the stretch is in, such as the method: the text after the second "@@".</summary>
    public string In { get; set; } = "";

    public List<string> Lines { get; set; } = [];
}

/// <summary>Reads the diff of a run from git, and keeps it small enough to be sent in one message.</summary>
public static class Diffs
{
    /// <summary>The most a single file may hold to be sent with its lines.</summary>
    public const int FileBytes = 200 * 1024, FileLines = 2000;

    /// <summary>The most the lines of all files may hold together: the hub takes 4 MB a message.</summary>
    public const int AllBytes = 1536 * 1024;

    public const string Binary = "A binary file: its lines are not shown.";

    /// <summary>A file git does not know yet is read up to this size to count its lines.</summary>
    public const int Counted = 20 * 1024 * 1024;

    public static string TooBig(long bytes) => $"Too large to show here: {bytes / (1024 * 1024)} MB. Look at it in the worktree or in the pull request.";

    public static string TooLarge(int lines) =>
        $"Too large to show here: {lines.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} changed lines. Look at it in the worktree or in the pull request.";

    public const string TooMuch = "Left out, as the files before it hold 1.5 MB already. Look at it in the worktree or in the pull request.";

    /// <summary>
    /// The diff of a run: its worktree against the commit it started from, with the files git does
    /// not know yet as added; where the worktree is gone, its branch against that commit. Null
    /// where neither can be read.
    /// </summary>
    public static async Task<RunDiff?> ReadAsync(RunState state, CancellationToken ct)
    {
        if (state.BaseCommit.Length == 0) return null;
        string[] diff = ["diff", "--no-color", "--no-ext-diff", "--no-textconv", "--find-renames", "--src-prefix=a/", "--dst-prefix=b/"];
        if (state.WorktreePath.Length > 0 && Directory.Exists(state.WorktreePath))
        {
            var git = new Git(state.WorktreePath);
            var changed = await git.TryRunAsync(ct, [.. diff, state.BaseCommit, "--"]);
            if (changed.Code != 0) return null;
            var files = Parse(changed.Out);
            var unknown = await git.TryRunAsync(ct, "ls-files", "--others", "--exclude-standard", "-z");
            if (unknown.Code == 0)
            {
                foreach (var path in unknown.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries)) files.Add(Untracked(state.WorktreePath, path));
            }

            return Limited(files);
        }

        if (state.Branch.Length > 0 && Directory.Exists(state.RepoPath))
        {
            var branch = await new Git(state.RepoPath).TryRunAsync(ct, [.. diff, state.BaseCommit, state.Branch, "--"]);
            return branch.Code == 0 ? Limited(Parse(branch.Out)) : null;
        }

        return null;
    }

    /// <summary>The files of what "git diff" printed.</summary>
    public static List<DiffFile> Parse(string text)
    {
        var files = new List<DiffFile>();
        DiffFile? file = null;
        DiffHunk? hunk = null;
        string? from = null, to = null;
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                file = new DiffFile { Path = Both(line["diff --git ".Length..]) };
                files.Add(file);
                (hunk, from, to) = (null, null, null);
                continue;
            }

            if (file is null) continue;
            if (hunk is null)
            {
                // The head of a file: what kind of change it is, and its paths.
                if (line.StartsWith("new file mode", StringComparison.Ordinal)) file.Kind = DiffFile.WasAdded;
                else if (line.StartsWith("deleted file mode", StringComparison.Ordinal)) file.Kind = DiffFile.WasRemoved;
                else if (line.StartsWith("rename from ", StringComparison.Ordinal)) (file.Kind, file.Before) = (DiffFile.WasRenamed, Unquoted(line["rename from ".Length..]));
                else if (line.StartsWith("rename to ", StringComparison.Ordinal)) file.Path = Unquoted(line["rename to ".Length..]);
                else if (line.StartsWith("--- ", StringComparison.Ordinal)) from = Named(line[4..], "a/");
                else if (line.StartsWith("+++ ", StringComparison.Ordinal))
                {
                    to = Named(line[4..], "b/");
                    if ((to ?? from) is { } named) file.Path = named;
                }
                else if (line.StartsWith("Binary files ", StringComparison.Ordinal) || line.StartsWith("GIT binary patch", StringComparison.Ordinal)) file.LeftOut = Binary;
            }

            if (line.StartsWith("@@ ", StringComparison.Ordinal) && Stretch(line) is { } begun)
            {
                hunk = begun;
                file.Hunks.Add(hunk);
            }
            else if (hunk is not null && line.Length > 0 && line[0] is ' ' or '+' or '-' or '\\')
            {
                hunk.Lines.Add(line);
                if (line[0] == '+') file.Added++;
                else if (line[0] == '-') file.Removed++;
            }
            else if (hunk is not null && line.Length == 0 && file.Hunks.Count > 0)
            {
                // An empty line of the file without its blank in front, as some gits print it, or the end of the text.
            }
        }

        return files;
    }

    /// <summary>A file git does not know yet, as one that was added: all its lines.</summary>
    private static DiffFile Untracked(string worktree, string path)
    {
        var file = new DiffFile { Path = path.Replace('\\', '/'), Kind = DiffFile.WasAdded };
        try
        {
            var full = System.IO.Path.Combine(worktree, path);
            var info = new FileInfo(full);
            if (!info.Exists) return file;
            using var stream = info.OpenRead();
            var head = new byte[(int)Math.Min(8000, info.Length)];
            var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            if (head.AsSpan(0, read).Contains((byte)0))
            {
                file.LeftOut = Binary;
                return file;
            }

            if (info.Length > Counted)
            {
                file.LeftOut = TooBig(info.Length);
                return file;
            }

            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            // A file far over the limit is counted and not kept.
            var keep = info.Length <= FileBytes;
            var hunk = new DiffHunk { OldStart = 0, NewStart = 1 };
            while (reader.ReadLine() is { } line)
            {
                file.Added++;
                if (keep && file.Added <= FileLines) hunk.Lines.Add("+" + line);
            }

            if (!keep || file.Added > FileLines) file.LeftOut = TooLarge(file.Added);
            else if (hunk.Lines.Count > 0) file.Hunks.Add(hunk);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It changed or went while it was read: the next look has it.
        }

        return file;
    }

    /// <summary>
    /// The files in the order of their paths, with their numbers, and without the lines of a file
    /// that is too large or comes after too much: each such file says why.
    /// </summary>
    public static RunDiff Limited(List<DiffFile> files)
    {
        var diff = new RunDiff { Files = [.. files.OrderBy(file => file.Path, StringComparer.Ordinal)] };
        long all = 0;
        foreach (var file in diff.Files)
        {
            diff.Added += file.Added;
            diff.Removed += file.Removed;
            if (file.LeftOut is not null)
            {
                file.Hunks = [];
                continue;
            }

            long bytes = 0;
            var lines = 0;
            foreach (var hunk in file.Hunks)
            {
                lines += hunk.Lines.Count;
                foreach (var line in hunk.Lines) bytes += Encoding.UTF8.GetByteCount(line) + 1;
            }

            if (bytes > FileBytes || lines > FileLines) (file.Hunks, file.LeftOut) = ([], TooLarge(file.Added + file.Removed));
            else if (all + bytes > AllBytes) (file.Hunks, file.LeftOut) = ([], TooMuch);
            else all += bytes;
        }

        return diff;
    }

    /// <summary>"@@ -12,7 +12,9 @@ void Greet()": where a stretch begins before and after, and what it is in.</summary>
    private static DiffHunk? Stretch(string line)
    {
        var end = line.IndexOf(" @@", 3, StringComparison.Ordinal);
        if (end < 0) return null;
        var parts = line[3..end].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !parts[0].StartsWith('-') || !parts[1].StartsWith('+')) return null;
        static int Start(string range) => int.TryParse(range[1..].Split(',')[0], out var start) ? start : 0;
        return new DiffHunk { OldStart = Start(parts[0]), NewStart = Start(parts[1]), In = line[(end + 3)..].Trim() };
    }

    /// <summary>The path of a "---" or "+++" line without its prefix; null for /dev/null, where the file is not there on that side.</summary>
    private static string? Named(string value, string prefix)
    {
        value = Unquoted(value.TrimEnd('\t'));
        if (value == "/dev/null") return null;
        return value.StartsWith(prefix, StringComparison.Ordinal) ? value[prefix.Length..] : value;
    }

    /// <summary>The path of "a/x b/x", for a file whose head says no more, as a binary one: both halves are the same.</summary>
    private static string Both(string rest)
    {
        var quoted = rest.LastIndexOf(" \"b/", StringComparison.Ordinal);
        if (quoted >= 0) return Unquoted(rest[(quoted + 1)..])[2..];
        var half = (rest.Length - 5) / 2;
        return half > 0 && rest.StartsWith("a/", StringComparison.Ordinal) && rest.Length == 2 * half + 5 ? rest[2..(2 + half)] : rest;
    }

    /// <summary>A path as git writes it between quotes where it holds a character it escapes.</summary>
    private static string Unquoted(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"') return value;
        var text = new StringBuilder();
        for (var index = 1; index < value.Length - 1; index++)
        {
            if (value[index] != '\\' || index + 1 >= value.Length - 1)
            {
                text.Append(value[index]);
                continue;
            }

            index++;
            text.Append(value[index] switch { 't' => '\t', 'n' => '\n', _ => value[index] });
        }

        return text.ToString();
    }
}
