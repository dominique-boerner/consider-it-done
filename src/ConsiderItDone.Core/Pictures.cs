using System.Text;
using System.Text.Json;

namespace ConsiderItDone.Core;

/// <summary>A picture an agent looked at to check its work, as <c>pictures.json</c> names it.</summary>
public sealed class Picture
{
    /// <summary>Its name in the folder of the pictures.</summary>
    public string File { get; set; } = "";

    public string Shows { get; set; } = "";

    /// <summary>What the agent checked on it.</summary>
    public string Checked { get; set; } = "";
}

/// <summary>A picture the run keeps, with the path of its file.</summary>
public sealed record KeptPicture(Picture Picture, string Path)
{
    public string Name => Picture.File.Trim();

    /// <summary>"The pill in the light look. Checked: the text is readable."</summary>
    public string Caption =>
        string.Join(" ", new[] { Sentence(Picture.Shows), Picture.Checked.Trim().Length > 0 ? $"Checked: {Sentence(Picture.Checked)}" : "" }.Where(part => part.Length > 0));

    private static string Sentence(string text)
    {
        var line = Texts.OneLine(text);
        return line.Length == 0 || line.EndsWith('.') ? line : line + ".";
    }
}

/// <summary>
/// The pictures the agents looked at to check their work, such as a page rendered headless. They
/// lie in the folder of the run, never in its worktree, and go when the run goes; <c>pictures.json</c>
/// there names them, with what each shows and what was checked on it.
/// </summary>
public static class Pictures
{
    public const int Most = 20;
    public const long Largest = 2L * 1024 * 1024;
    public const string ListName = "pictures.json";

    /// <summary>The branch the pictures of pull requests are pushed to; it is never merged.</summary>
    public const string Branch = "cid/pictures";

    public static string Dir(RunStore store, string id) => System.IO.Path.Combine(store.RunDir(id), "pictures");

    /// <summary>
    /// The pictures the list names that can be kept: files of the folder itself, images, at most
    /// 2 MB each, the first 20; and for every other one, why it was left out.
    /// </summary>
    public static (IReadOnlyList<KeptPicture> Kept, IReadOnlyList<string> Left) Read(RunStore store, string id)
    {
        var folder = Dir(store, id);
        var list = System.IO.Path.Combine(folder, ListName);
        if (!File.Exists(list)) return ([], []);

        List<Picture>? named;
        try
        {
            named = JsonSerializer.Deserialize<List<Picture>>(RunStore.ReadShared(list), Json.Indented);
        }
        catch (JsonException)
        {
            return ([], [$"{ListName} is no list of pictures"]);
        }

        var kept = new List<KeptPicture>();
        var left = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Written by an agent: anything in it may be missing.
        foreach (var picture in (named ?? []).OfType<Picture>())
        {
            picture.Shows ??= "";
            picture.Checked ??= "";
            var name = (picture.File ?? "").Trim();
            if (name.Length == 0 || !seen.Add(name)) continue;
            var path = System.IO.Path.Combine(folder, name);
            if (System.IO.Path.GetFileName(name) != name) left.Add($"'{name}' is not a file of the folder of the pictures");
            else if (!Attachments.IsImage(name)) left.Add(Attachments.NotAnImage(name));
            else if (!File.Exists(path)) left.Add($"'{name}' is not in the folder of the pictures");
            else if (new FileInfo(path).Length > Largest) left.Add($"'{name}' is larger than 2 MB");
            else if (kept.Count >= Most) left.Add($"'{name}' is beyond the first {Most}");
            else
            {
                picture.File = name;
                kept.Add(new KeptPicture(picture, path));
            }
        }

        return (kept, left);
    }

    /// <summary>
    /// The fold of the pull request on what the agents looked at, which says how many pictures it
    /// holds: each picture with its caption, shown where it has an address, else named.
    /// </summary>
    public static string Section(IReadOnlyList<KeptPicture> pictures, IReadOnlyDictionary<string, string>? addresses = null)
    {
        if (pictures.Count == 0) return "";
        var text = new StringBuilder();
        foreach (var picture in pictures)
        {
            // What the agent wrote of it stands as text, so that it opens and closes none of cid's folds.
            var caption = PullRequestText.Inert(picture.Caption);
            text.Append(addresses is not null && addresses.TryGetValue(picture.Name, out var address)
                ? $"**{picture.Name}**: {caption}\n\n![{picture.Name}]({address})\n\n"
                : $"- `{picture.Name}`: {caption}\n");
        }

        return PullRequestText.Fold($"What the agents looked at: {Texts.Counted(pictures.Count, "picture")}", text.ToString());
    }

    /// <summary>
    /// The section as cid wrote it before the pictures were folded, under a heading of its own: a pull
    /// request text kept from then still names them so.
    /// </summary>
    internal static string Unfolded(IReadOnlyList<KeptPicture> pictures) =>
        pictures.Count == 0 ? "" : ("## What the agents looked at\n\n" + string.Concat(pictures.Select(picture => $"- `{picture.Name}`: {picture.Caption}\n"))).TrimEnd();

    /// <summary>
    /// "owner/name" where the remote is on GitHub, by its address as git uses it or as it was set,
    /// before a rewrite of the user's; null elsewhere, where pictures are named only.
    /// </summary>
    public static async Task<string?> GitHubRepositoryAsync(Git git, string remote, CancellationToken ct)
    {
        foreach (var address in new[]
                 {
                     await git.TryLineAsync(ct, "remote", "get-url", remote),
                     await git.TryLineAsync(ct, "config", "--get", $"remote.{remote}.url"),
                 })
        {
            var normal = Remotes.Normal(address ?? "");
            if (normal.StartsWith("github.com/", StringComparison.Ordinal) && normal.Count(c => c == '/') == 2) return normal["github.com/".Length..];
        }

        return null;
    }

    /// <summary>
    /// Pushes the pictures of a run to <see cref="Branch"/> on GitHub, in a folder named for the run,
    /// on top of what is there: only cid pushes there, and nothing of it is merged. Pushed again on
    /// top of a branch that moved meanwhile, up to three times.
    /// </summary>
    /// <param name="repository">"owner/name" on GitHub, for the addresses.</param>
    /// <returns>The address of each picture by its name, through the commit.</returns>
    public static async Task<IReadOnlyDictionary<string, string>> PushAsync(
        Git git, string remote, string repository, string runId, IReadOnlyList<KeptPicture> pictures, CancellationToken ct)
    {
        // The folder of the run: one tree of its pictures, the same however often it is pushed.
        var entries = new StringBuilder();
        foreach (var picture in pictures)
        {
            var blob = await git.LineAsync(ct, "hash-object", "-w", "--", picture.Path);
            entries.Append($"100644 blob {blob}\t{picture.Name}\n");
        }

        var folder = await git.LineWithInputAsync(entries.ToString(), ct, "mktree");
        for (var attempt = 1; ; attempt++)
        {
            var fetched = await git.TryRunAsync(ct, "fetch", "--quiet", remote, $"refs/heads/{Branch}");
            var parent = fetched.Code == 0 ? await git.LineAsync(ct, "rev-parse", "FETCH_HEAD") : null;
            var root = new StringBuilder();
            string? there = null;
            if (parent is not null)
            {
                foreach (var line in (await git.RunAsync(ct, "ls-tree", parent)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var name = line[(line.IndexOf('\t') + 1)..];
                    if (name == runId)
                        there = line.Split(' ', '\t')[2];
                    else
                        root.Append(line).Append('\n');
                }
            }

            var commit = parent;
            if (there != folder)
            {
                root.Append($"040000 tree {folder}\t{runId}\n");
                var tree = await git.LineWithInputAsync(root.ToString(), ct, "mktree");
                commit = parent is null
                    ? await git.LineAsync(ct, "commit-tree", tree, "-m", $"Pictures of run {runId}")
                    : await git.LineAsync(ct, "commit-tree", tree, "-p", parent, "-m", $"Pictures of run {runId}");
                var pushed = await git.TryRunAsync(ct, "push", "--quiet", remote, $"{commit}:refs/heads/{Branch}");
                if (pushed.Code != 0)
                {
                    if (attempt < 3) continue;
                    throw new PipelineException($"The pictures could not be pushed to {Branch}: {pushed.Err.Trim()}");
                }
            }

            return pictures.ToDictionary(
                picture => picture.Name,
                picture => $"https://github.com/{repository}/blob/{commit}/{Uri.EscapeDataString(runId)}/{Uri.EscapeDataString(picture.Name)}?raw=true");
        }
    }
}
