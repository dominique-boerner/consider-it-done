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
            return JsonSerializer.Deserialize<RunState>(File.ReadAllText(path), Json.Indented);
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

    public void AppendJournal(string id, JournalEntry entry)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(RunDir(id));
            File.AppendAllText(FilePath(id, "journal.jsonl"), JsonSerializer.Serialize(entry, Json.Line) + "\n");
        }
    }

    public IReadOnlyList<JournalEntry> ReadJournal(string id)
    {
        var path = FilePath(id, "journal.jsonl");
        if (!File.Exists(path)) return [];
        return File.ReadAllLines(path)
            .Where(line => line.Length > 0)
            .Select(line => JsonSerializer.Deserialize<JournalEntry>(line, Json.Line)!)
            .ToList();
    }
}
