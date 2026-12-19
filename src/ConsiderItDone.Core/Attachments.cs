namespace ConsiderItDone.Core;

/// <summary>
/// Images the user hands a run with its task, such as mockups of what is wanted. They are input to
/// the run and not part of the change: kept in the folder of the run, never in its worktree, and
/// read by the agents from there.
/// </summary>
public static class Attachments
{
    /// <summary>What the agents can look at as an image: what the Read tool of Claude Code shows as one. SVG it reads as text.</summary>
    public static IReadOnlyList<string> Extensions { get; } = [".png", ".jpg", ".jpeg", ".gif", ".webp"];

    /// <summary>The kinds of image in a word each, as the user is told them.</summary>
    public const string Kinds = "PNG, JPEG, GIF or WebP";

    public static bool IsImage(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Says before anything is set up what cannot be handed to the agents.</summary>
    /// <exception cref="PipelineException">A file is not there, or is not an image the agents can look at.</exception>
    public static void Check(IReadOnlyList<string> paths)
    {
        foreach (var path in paths)
        {
            if (!File.Exists(path)) throw new PipelineException($"'{path}' does not exist.");
            if (!IsImage(path)) throw new PipelineException(NotAnImage(path));
        }
    }

    /// <summary>"'x.bmp' is not an image the agents can look at: PNG, JPEG, GIF or WebP."</summary>
    public static string NotAnImage(string path) => $"'{Path.GetFileName(path)}' is not an image the agents can look at: {Kinds}.";

    /// <summary>
    /// Copies the images into the folder of the run. A name that is there already gets a number
    /// before its extension: mockup.png, mockup-2.png.
    /// </summary>
    /// <returns>The names they are kept under, in their order.</returns>
    public static List<string> Keep(RunStore store, string id, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return [];
        var folder = store.AttachmentsDir(id);
        Directory.CreateDirectory(folder);
        var kept = new List<string>();
        foreach (var path in paths)
        {
            var name = Free(folder, Path.GetFileName(path));
            File.Copy(path, Path.Combine(folder, name));
            kept.Add(name);
        }

        return kept;
    }

    private static string Free(string folder, string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var free = name;
        for (var number = 2; File.Exists(Path.Combine(folder, free)); number++) free = $"{stem}-{number}{extension}";
        return free;
    }
}
