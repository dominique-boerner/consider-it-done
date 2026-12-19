using System.Text.Json;
using ConsiderItDone.Core;

namespace ConsiderItDone.Queue;

/// <summary>
/// The tasks of the queue: one JSON file per task in a folder, read when the server starts and
/// written on every change. One lock around every change, so that of two developers who take a
/// task at the same moment only one gets it.
/// </summary>
public sealed class QueueStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, QueueTask> _tasks = [];

    public QueueStore(string folder)
    {
        Folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(Folder);
        foreach (var path in Directory.EnumerateFiles(Folder, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<QueueTask>(File.ReadAllText(path), Json.Indented) is { Id.Length: > 0 } task)
                    _tasks[task.Id] = task;
            }
            catch (JsonException)
            {
                // A file nobody can read is no task; it stays where it is for a person to look at.
            }
        }
    }

    public string Folder { get; }

    /// <summary>The tasks, the oldest first; with a status, only those.</summary>
    public IReadOnlyList<QueueTask> List(QueueTaskStatus? status = null)
    {
        lock (_gate)
        {
            return _tasks.Values
                .Where(task => status is null || task.Status == status)
                .OrderBy(task => task.CreatedAt)
                .Select(Copy)
                .ToList();
        }
    }

    public QueueTask? Get(string id)
    {
        lock (_gate)
        {
            return _tasks.TryGetValue(id, out var task) ? Copy(task) : null;
        }
    }

    public QueueTask Add(string repository, string title, string text, string key, string? link)
    {
        lock (_gate)
        {
            var id = Guid.NewGuid().ToString("N")[..12];
            while (_tasks.ContainsKey(id)) id = Guid.NewGuid().ToString("N")[..12];
            var task = new QueueTask
            {
                Id = id,
                Repository = repository.Trim(),
                Title = title.Trim(),
                Text = text.Trim(),
                Key = key.Trim(),
                Link = link is { Length: > 0 } ? link.Trim() : null,
                Status = QueueTaskStatus.Open,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            Save(task);
            return Copy(task);
        }
    }

    /// <summary>Takes a task for <paramref name="by"/>, unless it is not open: then it stays as it is. Null for a task that is not there.</summary>
    public QueueAnswer? Take(string id, string by, string? runId)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var held)) return null;
            if (held.Status != QueueTaskStatus.Open) return new QueueAnswer(false, Copy(held));

            // Changed on a copy: one that cannot be written stays as it was, here as on the disk.
            var task = Copy(held);
            task.Status = QueueTaskStatus.Taken;
            task.TakenBy = by.Trim();
            task.TakenAt = DateTimeOffset.UtcNow;
            task.RunId = runId is { Length: > 0 } ? runId : null;
            Save(task);
            return new QueueAnswer(true, Copy(task));
        }
    }

    /// <summary>
    /// Puts a task back to open. Without <paramref name="by"/>, as by hand, whatever it was; with
    /// it, as at the end of a run, only while it is still taken by them. Null for a task that is not there.
    /// </summary>
    public QueueAnswer? Release(string id, string? by)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var held)) return null;
            if (by is not null && !(held.Status == QueueTaskStatus.Taken && held.TakenBy == by.Trim()))
                return new QueueAnswer(false, Copy(held));

            var task = Copy(held);
            task.Status = QueueTaskStatus.Open;
            task.TakenBy = null;
            task.TakenAt = null;
            task.RunId = null;
            task.PrUrl = null;
            Save(task);
            return new QueueAnswer(true, Copy(task));
        }
    }

    /// <summary>
    /// Marks a task done, by which run and with which pull request. Without <paramref name="by"/>,
    /// as by hand, whatever it was; with it, as at the end of a run, only while it is theirs: taken
    /// by them, or done by them already, as a run that was taken up again after its end says once
    /// more with its new pull request. Null for a task that is not there.
    /// </summary>
    public QueueAnswer? Done(string id, string? by, string? runId, string? prUrl)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(id, out var held)) return null;
            if (by is not null && !(held.Status is QueueTaskStatus.Taken or QueueTaskStatus.Done && held.TakenBy == by.Trim()))
                return new QueueAnswer(false, Copy(held));

            var task = Copy(held);
            task.Status = QueueTaskStatus.Done;
            if (runId is { Length: > 0 }) task.RunId = runId;
            task.PrUrl = prUrl is { Length: > 0 } ? prUrl : null;
            Save(task);
            return new QueueAnswer(true, Copy(task));
        }
    }

    /// <summary>
    /// Writes a task through a file beside it, so that nobody ever reads half of one, and only then
    /// holds it as it is now: a task that cannot be written, such as while a virus scanner holds its
    /// file, is not changed by the call that failed.
    /// </summary>
    private void Save(QueueTask task)
    {
        var path = Path.Combine(Folder, task.Id + ".json");
        var temp = Path.Combine(Folder, task.Id + ".tmp");
        File.WriteAllText(temp, JsonSerializer.Serialize(task, Json.Indented));

        // Someone may be reading the file at this moment, such as a backup; on Windows that blocks the swap.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                _tasks[task.Id] = task;
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 5)
            {
                Thread.Sleep(20);
            }
        }
    }

    /// <summary>What is handed out is a copy: the next change must not reach into an answer being written.</summary>
    private static QueueTask Copy(QueueTask task) =>
        JsonSerializer.Deserialize<QueueTask>(JsonSerializer.Serialize(task, Json.Line), Json.Line)!;
}
