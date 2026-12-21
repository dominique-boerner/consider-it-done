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

    private const string Columns = "id, repository, title, text, key, link, status, taken_by, taken_at, run_id, pr_url, created_at, person";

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
        Images(connection, tasks);
        return tasks;
    }

    /// <summary>Where the images of a task are kept: a folder of its own beside the database.</summary>
    public string ImagesFolder(string id) => Path.Combine(Folder, "images", id);

    /// <summary>Notes the images of a task, whose files are in its folder already. Null for a task that is not there.</summary>
    public QueueTask? Attach(string id, IReadOnlyList<QueueImage> images)
    {
        QueueTask? task;
        using (var connection = Open())
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            if (Find(connection, id) is null) return null;
            var position = 0;
            foreach (var image in images)
            {
                Execute(connection, "INSERT OR REPLACE INTO task_images (task_id, position, name, size) VALUES ($id, $position, $name, $size)",
                    ("$id", id), ("$position", position++), ("$name", image.Name), ("$size", image.Size));
            }

            task = Find(connection, id);
            transaction.Commit();
        }

        Changed?.Invoke();
        return task;
    }

    /// <summary>The images of a task go with it: what the table says of them, and their files.</summary>
    private void Forget(string id)
    {
        using (var connection = Open()) Execute(connection, "DELETE FROM task_images WHERE task_id = $id", ("$id", id));
        // An id is made here, of letters and digits; anything else names no folder.
        if (id.Length > 0 && id.All(char.IsAsciiLetterOrDigit)) TaskImages.Drop(ImagesFolder(id));
    }

    /// <summary>Reads the images of the tasks into them, in the order they were attached.</summary>
    private static void Images(SqliteConnection connection, IReadOnlyList<QueueTask> tasks, string? only = null)
    {
        if (tasks.Count == 0) return;
        var byId = tasks.ToLookup(task => task.Id);
        using var command = only is null
            ? Command(connection, "SELECT task_id, name, size FROM task_images ORDER BY task_id, position")
            : Command(connection, "SELECT task_id, name, size FROM task_images WHERE task_id = $id ORDER BY position", ("$id", only));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            foreach (var task in byId[reader.GetString(0)]) task.Images.Add(new QueueImage { Name = reader.GetString(1), Size = reader.GetInt64(2) });
        }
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
                $"SELECT {Columns} FROM tasks WHERE key = $key COLLATE NOCASE AND status IN ('open', 'assigned', 'taken') ORDER BY created_at, rowid",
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
            VALUES ($id, $repository, $title, $text, $key, $link, 'open', NULL, NULL, NULL, NULL, $created_at, NULL)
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

    /// <summary>
    /// Takes a task for <paramref name="by"/>, unless it is not open: then it stays as it is. Null for
    /// a task that is not there. With <paramref name="person"/>, the id of whoever takes it with a
    /// token of their own, the task is theirs by that id from then on, whatever they are called.
    /// </summary>
    public QueueAnswer? Take(string id, string by, string? runId, string? person = null) =>
        Change(id, """
            UPDATE tasks SET status = 'taken', taken_by = $by, taken_at = $now, run_id = $run_id, person = $person
            WHERE id = $id AND (status = 'open' OR (status = 'assigned' AND person = $person))
            """,
            ("$by", by.Trim()),
            ("$now", Stamp(DateTimeOffset.UtcNow)),
            ("$run_id", runId is { Length: > 0 } ? runId : null),
            ("$person", person));

    /// <summary>
    /// Assigns an open task to a person, who took it in the browser: it waits for the runner on
    /// their machine, which takes it and starts its run. Only an open one, so of two who assign at
    /// the same moment one gets it. Null for a task that is not there.
    /// </summary>
    public QueueAnswer? Assign(string id, Person person) =>
        Change(id, """
            UPDATE tasks SET status = 'assigned', taken_by = $by, taken_at = $now, run_id = NULL, person = $person
            WHERE id = $id AND status = 'open'
            """,
            ("$by", person.FullName),
            ("$now", Stamp(DateTimeOffset.UtcNow)),
            ("$person", person.Id));

    /// <summary>
    /// Withdraws an assignment no machine took yet: the task is open again. Only whose it is can,
    /// or anyone where <paramref name="person"/> is null, as an admin. Null for a task that is not there.
    /// </summary>
    public QueueAnswer? Unassign(string id, string? person) =>
        Change(id, """
            UPDATE tasks SET status = 'open', taken_by = NULL, taken_at = NULL, run_id = NULL, person = NULL
            WHERE id = $id AND status = 'assigned' AND ($person IS NULL OR person = $person)
            """,
            ("$person", person));

    /// <summary>The tasks assigned to a person that no machine took yet, the oldest first.</summary>
    public IReadOnlyList<QueueTask> AssignedTo(string person) =>
        [.. List(QueueTaskStatus.Assigned).Where(task => task.Person == person)];

    /// <summary>
    /// Puts a task back to open. Without <paramref name="by"/>, as by hand, whatever it was; with
    /// it, as at the end of a run, only while it is still taken by them. Null for a task that is not there.
    /// </summary>
    /// <param name="person">Whoever asks with a token of their own: only while it is theirs, by their id, or was taken under their name before they had one.</param>
    public QueueAnswer? Release(string id, string? by, string? person = null) =>
        Change(id, $"""
            UPDATE tasks SET status = 'open', taken_by = NULL, taken_at = NULL, run_id = NULL, pr_url = NULL, person = NULL
            WHERE id = $id AND {Theirs("'taken'")}
            """,
            ("$by", by?.Trim()),
            ("$person", person));

    /// <summary>
    /// Marks a task done, by which run and with which pull request. Without <paramref name="by"/>,
    /// as by hand, whatever it was; with it, as at the end of a run, only while it is theirs: taken
    /// by them, or done by them already, as a run that was taken up again after its end says once
    /// more with its new pull request. Null for a task that is not there.
    /// </summary>
    /// <param name="person">Whoever asks with a token of their own: only while it is theirs, by their id, or was taken under their name before they had one.</param>
    public QueueAnswer? Done(string id, string? by, string? runId, string? prUrl, string? person = null)
    {
        var answer = Change(id, $"""
            UPDATE tasks SET status = 'done', run_id = COALESCE($run_id, run_id), pr_url = $pr_url
            WHERE id = $id AND {Theirs("'taken', 'done'")}
            """,
            ("$by", by?.Trim()),
            ("$person", person),
            ("$run_id", runId is { Length: > 0 } ? runId : null),
            ("$pr_url", prUrl is { Length: > 0 } ? prUrl : null));
        // The run has its own copies since it was started: the folder does not grow for ever.
        if (answer is { Accepted: true, Task.Images.Count: > 0 })
        {
            Forget(id);
            answer.Task.Images.Clear();
        }

        return answer;
    }

    /// <summary>
    /// Whether a task may be changed by whoever asks. With the token of the team: by anyone who
    /// names nobody, as by hand, or by whom it is taken under their name. With a token of their own:
    /// by whom it is taken under their id, or under their name before they had such a token.
    /// </summary>
    private static string Theirs(string statuses) => $"""
        (($person IS NULL AND ($by IS NULL OR (status IN ({statuses}) AND taken_by = $by)))
         OR ($person IS NOT NULL AND status IN ({statuses}) AND (person = $person OR (person IS NULL AND taken_by = $by))))
        """;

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
        if (removed == 1 && task.Images.Count > 0) Forget(id);
        return new QueueAnswer(removed == 1, task);
    }

    /// <summary>
    /// One change of a task, as one transaction: the statement says itself whether it may be made,
    /// and the task is read as it is then, before anyone else can change it. A change that cannot be
    /// written throws, and the task stays as it was. Null for a task that is not there.
    /// </summary>
    private QueueAnswer? Change(string id, string sql, params (string Name, object? Value)[] values)
    {
        QueueAnswer answer;
        // Who hears of the changes hears of them in the order they were written: the next change of
        // this server waits until this one is told. Its handlers only put a call in line.
        lock (_changing)
        {
            QueueTask before;
            using (var connection = Open())
            {
                // The transaction holds the lock for writing from its start: nobody changes the task between the two readings.
                using var transaction = connection.BeginTransaction(deferred: false);
                if (Find(connection, id) is not { } was) return null;
                before = was;
                var changed = Execute(connection, sql, [("$id", id), .. values]);
                if (Find(connection, id) is not { } task) return null;
                transaction.Commit();
                answer = new QueueAnswer(changed == 1, task);
            }

            if (answer.Accepted) TaskChanged?.Invoke(before, answer.Task);
        }

        // The pages are drawn anew outside of it: that reads the file, and may take a while.
        if (answer.Accepted) Changed?.Invoke();
        return answer;
    }

    /// <summary>Called whenever a task was added, changed or removed through this store, for the pages that show the queue. From any thread.</summary>
    public event Action? Changed;

    /// <summary>
    /// Called with a task as it was before and after each change this store accepted: taken,
    /// assigned, withdrawn, given back or done; not for a task added or removed. From any thread,
    /// in the order the changes were written, as the next change waits for its handlers: a handler
    /// must not block. What it keeps of the task it reads at once, since the caller goes on with the
    /// same objects.
    /// </summary>
    public event Action<QueueTask, QueueTask>? TaskChanged;

    private readonly Lock _changing = new();

    /// <summary>Says that the tasks changed, where the store itself does not know it.</summary>
    internal void Tell() => Changed?.Invoke();

    /// <summary>
    /// Makes the table of the tasks in a file that has none. Which tables the file has is said by its
    /// user_version: later tables of the server go into this file as well, under the next one.
    /// </summary>
    private void Create()
    {
        // A file that has its tables is only read here: a start waits for nobody's change.
        using var connection = Open();
        if (Version(connection) >= Newest) return;

        using var transaction = connection.BeginTransaction(deferred: false);
        var version = Version(connection); // Another server on the same folder may have been faster.
        if (version < 1) CreateTasks(connection);
        if (version < 2) CreatePeople(connection);
        if (version < 3) CreateProjects(connection);
        if (version < 4) CreateFigures(connection);
        if (version < 5) CreateImages(connection);
        if (version < 6) CreateMemberships(connection);
        transaction.Commit();
    }

    /// <summary>The user_version of a file that has every table this server knows.</summary>
    internal const long Newest = 6;

    /// <summary>
    /// Version 6: who joined which project, by the sub of their sign-in and the name of the project,
    /// compared ignoring case as the projects are. No foreign key holds them together, as SQLite
    /// keeps none unless asked on every connection: removing a project removes its memberships itself.
    /// </summary>
    private static void CreateMemberships(SqliteConnection connection)
    {
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS memberships (
                person TEXT NOT NULL,
                project TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY (person, project)
            )
            """);
        Execute(connection, "PRAGMA user_version = 6");
    }

    /// <summary>
    /// Version 5: the images of the tasks written on the pages, a row an image: its name, by which
    /// its file is found in the folder of the task, its size, and its place among the others.
    /// </summary>
    private static void CreateImages(SqliteConnection connection)
    {
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS task_images (
                task_id TEXT NOT NULL,
                position INTEGER NOT NULL,
                name TEXT NOT NULL,
                size INTEGER NOT NULL,
                PRIMARY KEY (task_id, name)
            )
            """);
        Execute(connection, "PRAGMA user_version = 5");
    }

    /// <summary>
    /// Version 4: what the runs of a developer came to, one row a run, as their machine reported it.
    /// The server keeps it after the run is gone from the machine, for the statistics.
    /// </summary>
    private static void CreateFigures(SqliteConnection connection)
    {
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS run_figures (
                person TEXT NOT NULL,
                run_id TEXT NOT NULL,
                repository TEXT NOT NULL,
                started_at TEXT NOT NULL,
                figures TEXT NOT NULL,
                PRIMARY KEY (person, run_id)
            )
            """);
        Execute(connection, "CREATE INDEX IF NOT EXISTS run_figures_by_day ON run_figures (person, started_at)");
        Execute(connection, "PRAGMA user_version = 4");
    }

    /// <summary>
    /// Version 3: the projects of the team, each with the address its repository is cloned from, so
    /// that a sender names a project, or a key of one, instead of the address.
    /// </summary>
    private static void CreateProjects(SqliteConnection connection)
    {
        Execute(connection, "CREATE TABLE projects (name TEXT PRIMARY KEY COLLATE NOCASE, repository TEXT NOT NULL)");
        Execute(connection, "PRAGMA user_version = 3");
    }

    /// <summary>
    /// Version 2: the machines of the developers with the tokens of their own, and the logins that
    /// wait to be confirmed. A task may be assigned as well, and says by the id of their identity
    /// provider whose it is; SQLite changes the states a column allows only in a new table, which the
    /// tasks are copied into.
    /// </summary>
    private static void CreatePeople(SqliteConnection connection)
    {
        Execute(connection, "ALTER TABLE tasks RENAME TO tasks_before");
        Execute(connection, """
            CREATE TABLE tasks (
                id TEXT PRIMARY KEY,
                repository TEXT NOT NULL,
                title TEXT NOT NULL,
                text TEXT NOT NULL,
                key TEXT NOT NULL,
                link TEXT,
                status TEXT NOT NULL CHECK (status IN ('open', 'assigned', 'taken', 'done')),
                taken_by TEXT,
                taken_at TEXT,
                run_id TEXT,
                pr_url TEXT,
                created_at TEXT NOT NULL,
                person TEXT
            )
            """);
        Execute(connection, """
            INSERT INTO tasks (id, repository, title, text, key, link, status, taken_by, taken_at, run_id, pr_url, created_at)
            SELECT id, repository, title, text, key, link, status, taken_by, taken_at, run_id, pr_url, created_at FROM tasks_before ORDER BY rowid
            """);
        Execute(connection, "DROP TABLE tasks_before");
        Execute(connection, """
            CREATE TABLE machines (
                person TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                full_name TEXT NOT NULL,
                machine TEXT NOT NULL,
                token_hash TEXT NOT NULL UNIQUE,
                created_at TEXT NOT NULL,
                seen_at TEXT
            )
            """);
        Execute(connection, """
            CREATE TABLE logins (
                device_hash TEXT PRIMARY KEY,
                user_code TEXT NOT NULL UNIQUE,
                machine TEXT NOT NULL,
                created_at TEXT NOT NULL,
                person TEXT,
                name TEXT,
                full_name TEXT
            )
            """);
        Execute(connection, "PRAGMA user_version = 2");
    }

    private static void CreateTasks(SqliteConnection connection)
    {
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
                    VALUES ($id, $repository, $title, $text, $key, $link, $status, $taken_by, $taken_at, $run_id, $pr_url, $created_at, NULL)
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

    internal SqliteConnection Open()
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
    internal static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    /// <summary>Runs a statement; how many rows it changed.</summary>
    internal static int Execute(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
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
        QueueTask? task;
        using (var reader = command.ExecuteReader()) task = reader.Read() ? Read(reader) : null;
        if (task is not null && Version(connection) >= 5) Images(connection, [task], id);
        return task;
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
        Person = OrNull(row, 12),
    };

    internal static string? OrNull(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);

    /// <summary>A status as the file and the JSON of the queue say it: open, taken or done.</summary>
    private static string Word(QueueTaskStatus status) => status.ToString().ToLowerInvariant();

    /// <summary>A time as the file keeps it: ISO 8601 in UTC, so that the times sort as text.</summary>
    internal static string Stamp(DateTimeOffset time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    internal static DateTimeOffset Time(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];
}
