using System.Globalization;
using System.Text.Json;
using ConsiderItDone.Core;
using Microsoft.Data.Sqlite;

namespace ConsiderItDone.Queue;

/// <summary>
/// The tasks of the queue, in one SQLite file in its folder. Every change is one transaction whose
/// condition is in its statement, such as <c>WHERE status = 'open'</c> to take a task: of two who
/// take a task at the same moment, in this server or in another one on the same file, only one gets
/// it. Nothing is held in memory: every call reads the file, and a change that cannot be written is
/// not made at all.
/// </summary>
public sealed class QueueStore
{
    /// <summary>Where the JSON files of a queue before go once their tasks are in the file, in the folder of the queue.</summary>
    internal const string Imported = "json-imported";

    private const string Columns = "id, repository, title, text, key, link, status, taken_by, taken_at, run_id, pr_url, created_at";

    private readonly string _connection;

    /// <param name="folder">The folder of the queue; it and its file are made where they are not there yet.</param>
    /// <param name="wait">
    /// How long a call waits while someone else is writing the file, before it fails; 30 seconds
    /// where none is given. SQLite counts it in whole seconds.
    /// </param>
    public QueueStore(string folder, TimeSpan? wait = null)
    {
        Folder = Path.GetFullPath(folder);
        Database = Path.Combine(Folder, "cid-queue.db");
        Directory.CreateDirectory(Folder);

        // A connection for each call, closed after it: nothing holds the file between two requests
        // or after the server stopped, so that it can be copied then. SQLite keeps its rollback
        // journal, not a write-ahead log: the file is whole after every change, and nothing lies
        // beside it that a copy would have to take along.
        _connection = new SqliteConnectionStringBuilder
        {
            DataSource = Database,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = Math.Max(1, (int)Math.Ceiling((wait ?? TimeSpan.FromSeconds(30)).TotalSeconds)),
        }.ToString();

        Create();
        (TakenOver, NotTakenOver) = TakeOver();
    }

    public string Folder { get; }

    /// <summary>The one file the queue keeps its tasks in: <c>cid-queue.db</c> in <see cref="Folder"/>.</summary>
    public string Database { get; }

    /// <summary>How many tasks this start took over from the JSON files of a queue before.</summary>
    public int TakenOver { get; }

    /// <summary>What this start did not take over from the JSON files in the folder, and why, a sentence each.</summary>
    public IReadOnlyList<string> NotTakenOver { get; }

    /// <summary>The tasks, the oldest first; with a status, only those.</summary>
    public IReadOnlyList<QueueTask> List(QueueTaskStatus? status = null)
    {
        using var connection = Open();
        using var command = status is { } only
            ? Command(connection, $"SELECT {Columns} FROM tasks WHERE status = $status ORDER BY created_at, rowid", ("$status", Word(only)))
            : Command(connection, $"SELECT {Columns} FROM tasks ORDER BY created_at, rowid");
        using var reader = command.ExecuteReader();
        var tasks = new List<QueueTask>();
        while (reader.Read()) tasks.Add(Read(reader));
        return tasks;
    }

    public QueueTask? Get(string id)
    {
        using var connection = Open();
        return Find(connection, id);
    }

    /// <summary>
    /// Puts a task into the queue: one per key. Where an open or taken task of the same repository
    /// has the key already, it is the answer as it is, not accepted, and nothing is added; the key is
    /// compared ignoring case, and the repository as cid compares clones, so that its HTTPS and its
    /// SSH address are one. A key whose task is done comes in as a new task, as for an issue that
    /// was opened again; a task without a key always does. The check and the insert are one
    /// transaction that holds the lock for writing from its start, so that of two who post the same
    /// key at the same moment, in this server or in another one on the same file, one makes the task
    /// and the other is answered with it.
    /// </summary>
    public QueueAnswer Add(string repository, string title, string text, string key, string? link)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (key.Trim() is { Length: > 0 } named)
        {
            var normal = Remotes.Normal(repository);
            using var command = Command(connection,
                $"SELECT {Columns} FROM tasks WHERE key = $key COLLATE NOCASE AND status IN ('open', 'taken') ORDER BY created_at, rowid",
                ("$key", named));
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (Read(reader) is var known && Remotes.Normal(known.Repository) == normal) return new QueueAnswer(false, known);
            }
        }

        var id = NewId();
        while (Find(connection, id) is not null) id = NewId();
        Execute(connection, $"""
            INSERT INTO tasks ({Columns})
            VALUES ($id, $repository, $title, $text, $key, $link, 'open', NULL, NULL, NULL, NULL, $created_at)
            """,
            ("$id", id),
            ("$repository", repository.Trim()),
            ("$title", title.Trim()),
            ("$text", text.Trim()),
            ("$key", key.Trim()),
            ("$link", link is { Length: > 0 } ? link.Trim() : null),
            ("$created_at", Stamp(DateTimeOffset.UtcNow)));
        var task = Find(connection, id)!;
        transaction.Commit();
        return new QueueAnswer(true, task);
    }

    /// <summary>Takes a task for <paramref name="by"/>, unless it is not open: then it stays as it is. Null for a task that is not there.</summary>
    public QueueAnswer? Take(string id, string by, string? runId) =>
        Change(id, """
            UPDATE tasks SET status = 'taken', taken_by = $by, taken_at = $now, run_id = $run_id
            WHERE id = $id AND status = 'open'
            """,
            ("$by", by.Trim()),
            ("$now", Stamp(DateTimeOffset.UtcNow)),
            ("$run_id", runId is { Length: > 0 } ? runId : null));

    /// <summary>
    /// Puts a task back to open. Without <paramref name="by"/>, as by hand, whatever it was; with
    /// it, as at the end of a run, only while it is still taken by them. Null for a task that is not there.
    /// </summary>
    public QueueAnswer? Release(string id, string? by) =>
        Change(id, """
            UPDATE tasks SET status = 'open', taken_by = NULL, taken_at = NULL, run_id = NULL, pr_url = NULL
            WHERE id = $id AND ($by IS NULL OR (status = 'taken' AND taken_by = $by))
            """,
            ("$by", by?.Trim()));

    /// <summary>
    /// Marks a task done, by which run and with which pull request. Without <paramref name="by"/>,
    /// as by hand, whatever it was; with it, as at the end of a run, only while it is theirs: taken
    /// by them, or done by them already, as a run that was taken up again after its end says once
    /// more with its new pull request. Null for a task that is not there.
    /// </summary>
    public QueueAnswer? Done(string id, string? by, string? runId, string? prUrl) =>
        Change(id, """
            UPDATE tasks SET status = 'done', run_id = COALESCE($run_id, run_id), pr_url = $pr_url
            WHERE id = $id AND ($by IS NULL OR (status IN ('taken', 'done') AND taken_by = $by))
            """,
            ("$by", by?.Trim()),
            ("$run_id", runId is { Length: > 0 } ? runId : null),
            ("$pr_url", prUrl is { Length: > 0 } ? prUrl : null));

    /// <summary>
    /// Takes a task out of the queue for good: an open or a done one, and a taken one only with
    /// <paramref name="force"/>, since a run works on it; that run learns of it at its end. Not
    /// accepted for a taken one without it, which stays as it is. The answer holds the task as it was
    /// before; there is nothing that brings it back. Null for a task that is not there.
    /// </summary>
    public QueueAnswer? Remove(string id, bool force)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (Find(connection, id) is not { } task) return null;
        var removed = Execute(connection, "DELETE FROM tasks WHERE id = $id AND ($force OR status <> 'taken')", ("$id", id), ("$force", force));
        transaction.Commit();
        return new QueueAnswer(removed == 1, task);
    }

    /// <summary>
    /// One change of a task, as one transaction: the statement says itself whether it may be made,
    /// and the task is read as it is then, before anyone else can change it. A change that cannot be
    /// written throws, and the task stays as it was. Null for a task that is not there.
    /// </summary>
    private QueueAnswer? Change(string id, string sql, params (string Name, object? Value)[] values)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var changed = Execute(connection, sql, [("$id", id), .. values]);
        if (Find(connection, id) is not { } task) return null;
        transaction.Commit();
        return new QueueAnswer(changed == 1, task);
    }

    /// <summary>
    /// Makes the table of the tasks in a file that has none. Which tables the file has is said by its
    /// user_version: later tables of the server go into this file as well, under the next one.
    /// </summary>
    private void Create()
    {
        // A file that has its table is only read here: a start waits for nobody's change.
        using var connection = Open();
        if (Version(connection) >= 1) return;

        using var transaction = connection.BeginTransaction(deferred: false);
        if (Version(connection) >= 1) return; // Another server on the same folder was faster.
        Execute(connection, """
            CREATE TABLE tasks (
                id TEXT PRIMARY KEY,
                repository TEXT NOT NULL,
                title TEXT NOT NULL,
                text TEXT NOT NULL,
                key TEXT NOT NULL,
                link TEXT,
                status TEXT NOT NULL CHECK (status IN ('open', 'taken', 'done')),
                taken_by TEXT,
                taken_at TEXT,
                run_id TEXT,
                pr_url TEXT,
                created_at TEXT NOT NULL
            )
            """);
        Execute(connection, "PRAGMA user_version = 1");
        transaction.Commit();
    }

    /// <summary>
    /// Takes over the tasks a queue before kept as one JSON file each in the folder, with all they
    /// say, and then moves the files to json-imported: nothing is deleted. A task that is in the
    /// file of the queue already stays as it is there, as that is the newer one: a takeover that was
    /// cut off, or an old file put back, changes nothing. A file that is no task stays where it is.
    /// </summary>
    private (int TakenOver, IReadOnlyList<string> NotTakenOver) TakeOver()
    {
        var notTakenOver = new List<string>();
        var found = new List<(string Path, QueueTask Task)>();
        foreach (var path in Directory.EnumerateFiles(Folder, "*.json").Order(StringComparer.Ordinal).ToList())
        {
            var name = Path.GetFileName(path);
            try
            {
                var task = JsonSerializer.Deserialize<QueueTask>(File.ReadAllText(path), Json.Indented);
                if (task is not { Id.Length: > 0 })
                    notTakenOver.Add($"{name} in {Folder} is no task of the queue: it has no id. It stays where it is.");
                else if (!Enum.IsDefined(task.Status))
                    notTakenOver.Add($"{name} in {Folder} is no task of the queue: its status is none of open, taken and done. It stays where it is.");
                else
                    found.Add((path, task));
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
            {
                notTakenOver.Add($"{name} in {Folder} could not be read as a task of the queue, and stays where it is: {e.Message}");
            }
        }

        if (found.Count == 0) return (0, notTakenOver);

        var takenOver = 0;
        using (var connection = Open())
        using (var transaction = connection.BeginTransaction(deferred: false))
        {
            foreach (var (_, task) in found)
            {
                takenOver += Execute(connection, $"""
                    INSERT INTO tasks ({Columns})
                    VALUES ($id, $repository, $title, $text, $key, $link, $status, $taken_by, $taken_at, $run_id, $pr_url, $created_at)
                    ON CONFLICT (id) DO NOTHING
                    """,
                    ("$id", task.Id),
                    ("$repository", task.Repository ?? ""),
                    ("$title", task.Title ?? ""),
                    ("$text", task.Text ?? ""),
                    ("$key", task.Key ?? ""),
                    ("$link", task.Link),
                    ("$status", Word(task.Status)),
                    ("$taken_by", task.TakenBy),
                    ("$taken_at", task.TakenAt is { } takenAt ? Stamp(takenAt) : null),
                    ("$run_id", task.RunId),
                    ("$pr_url", task.PrUrl),
                    ("$created_at", Stamp(task.CreatedAt)));
            }

            transaction.Commit();
        }

        // Only once the tasks are in the file: a file that cannot be moved is read again at the next
        // start, which changes nothing.
        var aside = Path.Combine(Folder, Imported);
        foreach (var (path, _) in found)
        {
            try
            {
                Directory.CreateDirectory(aside);
                File.Move(path, Path.Combine(aside, Path.GetFileName(path)), overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                notTakenOver.Add(
                    $"{Path.GetFileName(path)} in {Folder} is taken over, but could not be moved to {Imported}: {e.Message} It is read again at the next start, which changes nothing.");
            }
        }

        return (takenOver, notTakenOver);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connection);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>A command on the connection, in the transaction it is in, if any.</summary>
    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    /// <summary>Runs a statement; how many rows it changed.</summary>
    private static int Execute(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        using var command = Command(connection, sql, values);
        return command.ExecuteNonQuery();
    }

    private static long Version(SqliteConnection connection)
    {
        using var command = Command(connection, "PRAGMA user_version");
        return (long)command.ExecuteScalar()!;
    }

    private static QueueTask? Find(SqliteConnection connection, string id)
    {
        using var command = Command(connection, $"SELECT {Columns} FROM tasks WHERE id = $id", ("$id", id));
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    /// <summary>A task as a row has it, in the order of <see cref="Columns"/>; a new one for every answer.</summary>
    private static QueueTask Read(SqliteDataReader row) => new()
    {
        Id = row.GetString(0),
        Repository = row.GetString(1),
        Title = row.GetString(2),
        Text = row.GetString(3),
        Key = row.GetString(4),
        Link = OrNull(row, 5),
        Status = Enum.Parse<QueueTaskStatus>(row.GetString(6), ignoreCase: true),
        TakenBy = OrNull(row, 7),
        TakenAt = OrNull(row, 8) is { } takenAt ? Time(takenAt) : null,
        RunId = OrNull(row, 9),
        PrUrl = OrNull(row, 10),
        CreatedAt = Time(row.GetString(11)),
    };

    private static string? OrNull(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);

    /// <summary>A status as the file and the JSON of the queue say it: open, taken or done.</summary>
    private static string Word(QueueTaskStatus status) => status.ToString().ToLowerInvariant();

    /// <summary>A time as the file keeps it: ISO 8601 in UTC, so that the times sort as text.</summary>
    private static string Stamp(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];
}
