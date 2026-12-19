using System.Text;

namespace ConsiderItDone.Core;

/// <summary>
/// What a person found after a run had ended, kept as rules that the next runs follow: the
/// implementer gets them with its task, and the reviewer checks the change against them. Those of
/// a repository are kept in it, in <c>.cid/rules.md</c>, where the team shares them and sees them in
/// its history; a user's own are kept in <c>rules.md</c> of the home folder and hold for every
/// repository. Both are plain text that people edit by hand. cid only ever appends a rule the user
/// agreed to, and never changes or removes one.
/// </summary>
public static class Rules
{
    /// <summary>Where the rules of a repository are kept, from the root of a checkout or worktree of it.</summary>
    public static string RepositoryPath(string root) => Path.Combine(root, ".cid", "rules.md");

    /// <summary>Where the user's own rules are kept, for every repository: beside the configuration, under <c>CID_HOME</c> where it is set.</summary>
    public static string OwnPath(RunStore store) => Path.Combine(store.Home, "rules.md");

    /// <summary>What a file of rules begins with that cid writes first.</summary>
    public const string Heading =
        "# Rules\n\n"
        + "The runs of cid follow these rules in this repository, and their review checks a change against them; "
        + "change or remove one by hand where it keeps being broken or no longer holds.\n";

    /// <summary>
    /// The rules as the implementer and the reviewer read them, each file as it is: those of the
    /// repository, as the branch of the run has them now, and the user's own. Read anew at each
    /// call, so that a rule kept or brought in by catching up counts from then on. Empty where
    /// neither file has any text; a file that is not there or cannot be read counts as none.
    /// </summary>
    /// <param name="worktree">The worktree of the run, whose <c>.cid/rules.md</c> is read.</param>
    public static string ForAgents(RunStore store, string worktree)
    {
        var repository = Read(RepositoryPath(worktree));
        var own = Read(OwnPath(store));
        if (repository.Length == 0 && own.Length == 0) return "";

        var text = new StringBuilder("## Rules of this repository\n\n");
        text.Append(
            "Rules kept from faults that people found after earlier runs had ended. Each holds for every change, this one too.\n");
        if (repository.Length > 0) text.Append("\n### Kept in the repository (.cid/rules.md)\n\n").Append(repository).Append('\n');
        if (own.Length > 0)
            text.Append("\n### The user's own rules (~/.consider-it-done/rules.md, for every repository)\n\n").Append(own).Append('\n');
        return text.ToString().TrimEnd();
    }

    /// <summary>
    /// Appends a rule to the rules of the repository, as an item of their list: <c>- </c> before its
    /// first line, and two spaces before each further one. Where there is no file yet, it is made,
    /// beginning with <see cref="Heading"/>, with LF line endings. A file that is there is only
    /// appended to, in the line endings it has: what people wrote in it stays as it is, byte for
    /// byte, and so does its history.
    /// </summary>
    /// <param name="root">The worktree of the run: the rule goes into its branch, and comes with its pull request.</param>
    /// <returns>False, and nothing written, where the rule is empty or stands there already.</returns>
    public static bool Keep(string root, string text)
    {
        var lines = Lines(text);
        if (lines.Count == 0) return false;

        var path = RepositoryPath(root);
        var written = File.Exists(path) ? File.ReadAllText(path) : "";
        var known = written.ReplaceLineEndings("\n");
        var rule = Plain(string.Join(' ', lines));
        if (Stated(known).Contains(rule)) return false;

        var before = known.TrimEnd();
        if (before.Length == 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Heading + "\n" + "- " + string.Join("\n  ", lines) + "\n", new UTF8Encoding(false));
            return true;
        }

        // Below the last rule, the list goes on; below anything else, it begins after a blank line.
        var last = before[(before.LastIndexOf('\n') + 1)..];
        var inList = last.TrimStart().StartsWith("- ", StringComparison.Ordinal) || last.TrimStart().StartsWith("* ", StringComparison.Ordinal) || last.StartsWith("  ", StringComparison.Ordinal);
        var newline = written.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var breaks = known[before.Length..].Count(c => c == '\n');
        var gap = string.Concat(Enumerable.Repeat(newline, Math.Max(0, (inList ? 1 : 2) - breaks)));
        File.AppendAllText(path, gap + "- " + string.Join(newline + "  ", lines) + newline, new UTF8Encoding(false));
        return true;
    }

    /// <summary>The rules that stand in a file already, each as one line with its spaces made single: to tell whether one is kept twice.</summary>
    private static HashSet<string> Stated(string file)
    {
        var rules = new HashSet<string>(StringComparer.Ordinal);
        StringBuilder? current = null;
        foreach (var line in file.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                if (current is not null) rules.Add(Plain(current.ToString()));
                current = new StringBuilder(trimmed[2..]);
            }
            else if (current is not null && trimmed.Length > 0 && line.StartsWith(' '))
            {
                current.Append(' ').Append(trimmed);
            }
            else if (current is not null)
            {
                rules.Add(Plain(current.ToString()));
                current = null;
            }
        }

        if (current is not null) rules.Add(Plain(current.ToString()));
        return rules;
    }

    /// <summary>The lines of a rule as the user put it, without empty ones, and without a bullet of their own in front.</summary>
    private static List<string> Lines(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        if (lines.Count > 0 && (lines[0].StartsWith("- ", StringComparison.Ordinal) || lines[0].StartsWith("* ", StringComparison.Ordinal)))
            lines[0] = lines[0][2..].Trim();
        return lines.Where(line => line.Length > 0).ToList();
    }

    private static string Plain(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Read(string path)
    {
        try
        {
            return File.Exists(path) ? RunStore.ReadShared(path).ReplaceLineEndings("\n").Trim() : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}
