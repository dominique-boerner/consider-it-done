using ConsiderItDone.Core;

namespace ConsiderItDone.Queue;

/// <summary>
/// The images of a task written on the pages: mockups or screenshots its developer shows the
/// agents. They are files in the data folder beside the database, a folder a task, and go with
/// the task. What is an image is decided here, on the server, by the name of a file and by its
/// first bytes, whatever the browser says of it.
/// </summary>
public sealed class TaskImages
{
    /// <summary>The most one image may weigh.</summary>
    public const long Largest = 10 * 1024 * 1024;

    /// <summary>The most images a task or a message takes.</summary>
    public const int Most = 10;

    public const string TooMany = "At most 10 images can be attached.";

    private readonly QueueStore _store;

    public TaskImages(QueueStore store)
    {
        _store = store;
        // What was attached to a task nobody sent, before the server stopped, and what no machine fetched.
        Drop(Drafts);
        Drop(Messages);
    }

    /// <summary>Where the images of a message wait for the machine the message goes to.</summary>
    private string Messages => Path.Combine(_store.Folder, "images", "messages");

    /// <summary>The messages whose images wait, each with the developer whose machine may fetch them, and their names.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Person, List<QueueImage> Images)> _messages = new();

    /// <summary>
    /// The images of a message to a run wait here until the machine of <paramref name="person"/> has
    /// fetched them: they go to the run and are not kept on the server.
    /// </summary>
    /// <returns>The name the message has for the machine, and its images.</returns>
    public (string Message, List<QueueImage> Images) Hand(Draft draft, string person)
    {
        var message = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Messages);
        Directory.Move(draft.Folder, Path.Combine(Messages, message));
        List<QueueImage> handed = [.. draft.Images];
        draft.Images.Clear();
        _messages[message] = (person, handed);
        return (message, handed);
    }

    /// <summary>The file of an image of a message, for the machine of the developer it was written by; null for anyone else and any other name.</summary>
    public string? PathOf(string message, string name, string person) =>
        _messages.TryGetValue(message, out var waiting) && waiting.Person == person
        && waiting.Images.FirstOrDefault(image => string.Equals(image.Name, name, StringComparison.Ordinal)) is { } image
        && Path.Combine(Messages, message, image.Name) is var path && File.Exists(path)
            ? path
            : null;

    /// <summary>The machine has answered: whatever it fetched, nothing of the message stays here.</summary>
    public void Withdraw(string message)
    {
        if (_messages.TryRemove(message, out _)) Drop(Path.Combine(Messages, message));
    }

    /// <summary>Where the images of tasks that are still being written are kept.</summary>
    private string Drafts => Path.Combine(_store.Folder, "images", "drafts");

    public static string TooLarge(string name) => $"'{name}' is larger than 10 MB.";

    /// <summary>The kind of image a file is by its first bytes, as its extension; null for anything else.</summary>
    public static string? Kind(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return ".png";
        if (head.StartsWith<byte>([0xFF, 0xD8, 0xFF])) return ".jpg";
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8)) return ".gif";
        if (head.Length >= 12 && head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return ".webp";
        return null;
    }

    /// <summary>What an image is served as: one of the four kinds, by its name, which was checked against its bytes when it came.</summary>
    public static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => "application/octet-stream",
    };

    /// <summary>The images of something that is being written: kept in a folder of their own until it is sent or left.</summary>
    public sealed class Draft(string folder) : IDisposable
    {
        public List<QueueImage> Images { get; } = [];

        internal string Folder => folder;

        public string PathOf(QueueImage image) => Path.Combine(folder, image.Name);

        public void Remove(QueueImage image)
        {
            if (!Images.Remove(image)) return;
            try
            {
                File.Delete(PathOf(image));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // It goes with its folder.
            }
        }

        public void Dispose()
        {
            Images.Clear();
            Drop(folder);
        }
    }

    public Draft Begin() => new(Path.Combine(Drafts, Guid.NewGuid().ToString("N")));

    /// <summary>
    /// Takes one file into a draft, read from <paramref name="open"/> up to the size an image may have.
    /// </summary>
    /// <returns>Null where it was kept; else the sentence that says why it was refused.</returns>
    public async Task<string?> AddAsync(Draft draft, string name, long size, Func<Stream> open, CancellationToken ct = default)
    {
        name = Named(draft, name);
        if (!Attachments.IsImage(name)) return Attachments.NotAnImage(name);
        if (draft.Images.Count >= Most) return TooMany;
        if (size > Largest) return TooLarge(name);

        Directory.CreateDirectory(draft.Folder);
        var path = Path.Combine(draft.Folder, name);
        var head = new byte[16];
        var known = 0;
        long written = 0;
        try
        {
            await using var to = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            await using var from = open();
            var buffer = new byte[81920];
            int count;
            while (written <= Largest && (count = await from.ReadAsync(buffer, ct)) > 0)
            {
                if (known < head.Length)
                {
                    var first = Math.Min(head.Length - known, count);
                    buffer.AsSpan(0, first).CopyTo(head.AsSpan(known));
                    known += first;
                }

                written += count;
                if (written <= Largest) await to.WriteAsync(buffer.AsMemory(0, count), ct);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Forget(path);
            return $"'{name}' could not be read.";
        }

        // The size the browser named is its word; what was read is counted here.
        var refused = written > Largest ? TooLarge(name)
            : Kind(head.AsSpan(0, known)) is { } kind && Fits(name, kind) ? null
            : Attachments.NotAnImage(name);
        if (refused is not null)
        {
            Forget(path);
            return refused;
        }

        draft.Images.Add(new QueueImage { Name = name, Size = written });
        return null;
    }

    /// <summary>The images of a draft become those of a task: its folder is moved, and the task lists them.</summary>
    public QueueTask? Keep(string taskId, Draft draft)
    {
        if (draft.Images.Count == 0) return _store.Get(taskId);
        var folder = _store.ImagesFolder(taskId);
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        Directory.Move(draft.Folder, folder);
        var task = _store.Attach(taskId, draft.Images);
        draft.Images.Clear();
        return task;
    }

    /// <summary>
    /// The file of an image of a task. The name is looked up among the names the task has, which
    /// were made here when the images came: nothing a caller writes becomes part of a path.
    /// </summary>
    public string? PathOf(QueueTask task, string name) =>
        task.Images.FirstOrDefault(image => string.Equals(image.Name, name, StringComparison.Ordinal)) is { } image
        && Path.Combine(_store.ImagesFolder(task.Id), image.Name) is var path && File.Exists(path)
            ? path
            : null;

    private static bool Fits(string name, string kind) =>
        Path.GetExtension(name).ToLowerInvariant() is var extension && (extension == kind || (kind == ".jpg" && extension == ".jpeg"));

    /// <summary>
    /// The name a file is kept under: its last part, with nothing in it that means something to a
    /// file system, and one the draft does not have yet. An image from the clipboard has no name of
    /// its own and is numbered: pasted-1.png, pasted-2.png.
    /// </summary>
    private static string Named(Draft draft, string name)
    {
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        name = new string([.. name.Select(letter => char.IsControl(letter) || ":*?\"<>|".Contains(letter) ? '-' : letter)]).Trim().TrimStart('.');
        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length == 0) stem = "image";
        if (stem.Length > 80) stem = stem[..80];
        var pasted = stem == "pasted";
        var free = pasted ? $"{stem}-1{extension}" : stem + extension;
        for (var number = 2; draft.Images.Any(image => string.Equals(image.Name, free, StringComparison.OrdinalIgnoreCase)); number++) free = $"{stem}-{number}{extension}";
        return free;
    }

    private static void Forget(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void Drop(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It stays until the next start.
        }
    }
}
