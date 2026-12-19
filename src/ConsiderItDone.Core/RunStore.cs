using System.Text;
using System.Text.Json;

namespace ConsiderItDone.Core;

/// <summary>
/// Where runs live on disk: <c>~/.consider-it-done</c>, or the folder named by <c>CID_HOME</c>.
/// Nothing is written into the repository a run works on.
/// </summary>
public sealed class RunStore
{
    private readonly object _gate = new();

    public RunStore(string? home = null)
    {
        Home = home
            ?? Environment.GetEnvironmentVariable("CID_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".consider-it-done");
    }

    public string Home { get; }
    public string RunsDir => Path.Combine(Home, "runs");
    public string WorktreesDir => Path.Combine(Home, "worktrees");
    public string ConfigPath => Path.Combine(Home, "config.json");

    public string RunDir(string id) => Path.Combine(RunsDir, id);
    public string FilePath(string id, string name) => Path.Combine(RunDir(id), name);

    /// <summary>Where the images the user handed a run with its task are kept: input to the run, not part of the change.</summary>
    public string AttachmentsDir(string id) => Path.Combine(RunDir(id), "attachments");

    /// <summary>The full paths of the images of a run that are there, in the order they were handed over.</summary>
    public IReadOnlyList<string> Attachments(RunState state) =>
        state.Attachments.Select(name => Path.Combine(AttachmentsDir(state.Id), name)).Where(File.Exists).ToList();

    public void Save(RunState state)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(RunDir(state.Id));
            var path = FilePath(state.Id, "run.json");
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state, Json.Indented));

            // Another surface may be reading the file at this moment; on Windows that blocks the swap.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 5)
                {
                    Thread.Sleep(20);
                }
            }
        }
    }

    public RunState? Load(string id)
    {
        var path = FilePath(id, "run.json");
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<RunState>(ReadShared(path), Json.Indented);
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>All runs, newest first.</summary>
    public IReadOnlyList<RunState> List()
    {
        if (!Directory.Exists(RunsDir)) return [];
        return Directory.GetDirectories(RunsDir)
            .Select(dir => Load(Path.GetFileName(dir)))
            .OfType<RunState>()
            .OrderByDescending(r => r.CreatedAt)
            .ToList();
    }

    public void Write(string id, string name, string content)
    {
        Directory.CreateDirectory(RunDir(id));
        File.WriteAllText(FilePath(id, name), content, new UTF8Encoding(false));
    }

    public void AppendJournal(string id, JournalEntry entry) => Append(id, "journal.jsonl", JsonSerializer.Serialize(entry, Json.Line));

    public void AppendChat(string id, ChatEntry entry) => Append(id, "chat.jsonl", JsonSerializer.Serialize(entry, Json.Line));

    /// <summary>
    /// Begins the conversation of a run at its first start, before anything is said in it. A run
    /// without it is one older than the chat, whose conversation is made from its journal; a run that
    /// wrote to its journal before anybody spoke would be taken for one.
    /// </summary>
    public void BeginChat(string id)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(RunDir(id));
            using var stream = new FileStream(FilePath(id, "chat.jsonl"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        }
    }

    private void Append(string id, string name, string line)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(RunDir(id));

            // Another surface may be reading the file at this moment. A run must not fail over that.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var stream = new FileStream(FilePath(id, name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    stream.Write(Encoding.UTF8.GetBytes(line + "\n"));
                    return;
                }
                catch (IOException) when (attempt < 20)
                {
                    Thread.Sleep(25);
                }
            }
        }
    }

    /// <summary>Reads a file of a run without keeping its writer out.</summary>
    public static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public IReadOnlyList<JournalEntry> ReadJournal(string id) => ReadLines<JournalEntry>(id, "journal.jsonl");

    /// <summary>The conversation of a run; empty for a run older than the chat.</summary>
    public IReadOnlyList<ChatEntry> ReadChat(string id) => ReadLines<ChatEntry>(id, "chat.jsonl");

    private List<T> ReadLines<T>(string id, string name)
    {
        var path = FilePath(id, name);
        if (!File.Exists(path)) return [];
        var entries = new List<T>();
        foreach (var line in ReadShared(path).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (JsonSerializer.Deserialize<T>(line, Json.Line) is { } entry) entries.Add(entry);
            }
            catch (JsonException)
            {
                // The last line, caught while it was being written; the next read has it whole.
            }
        }

        return entries;
    }
}
