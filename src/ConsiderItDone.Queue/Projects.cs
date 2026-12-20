using Microsoft.Data.Sqlite;

namespace ConsiderItDone.Queue;

/// <summary>A project of the team, as an issue tracker names it, and the address its repository is cloned from.</summary>
public sealed record Project(string Name, string Repository);

/// <summary>
/// The projects of the team and their repositories, such as SHOP at
/// <c>https://git.example.com/team/shop.git</c>. With them a sender of tasks names a project, or
/// only a key such as SHOP-123, and not the clone address: one rule of an issue tracker does for
/// every project. Names are compared ignoring case. A task keeps the address it got when it came
/// in: changing a project moves no task that is in the queue already.
/// </summary>
public sealed class Projects(QueueStore store)
{
    /// <summary>The lookup every task without a repository makes: by the primary key, so that it does not grow with the table.</summary>
    internal const string ByName = "SELECT name, repository FROM projects WHERE name = $name";

    private long _statements;

    /// <summary>How many statements this object ran on the table so far, for the tests that count what a request costs.</summary>
    internal long Statements => Interlocked.Read(ref _statements);

    /// <summary>The projects, by their names.</summary>
    public IReadOnlyList<Project> All()
    {
        using var connection = store.Open();
        using var command = Command(connection, "SELECT name, repository FROM projects ORDER BY name COLLATE NOCASE");
        using var row = command.ExecuteReader();
        var projects = new List<Project>();
        while (row.Read()) projects.Add(new Project(row.GetString(0), row.GetString(1)));
        return projects;
    }

    /// <summary>The project of a name, in whatever case; null where there is none.</summary>
    public Project? Find(string name)
    {
        using var connection = store.Open();
        return Find(connection, name);
    }

    /// <summary>
    /// Adds a project, or replaces the one of that name, which is then spelled as given here.
    /// The caller checks the name with <see cref="IsName"/> first.
    /// </summary>
    public (bool Created, Project Project) Put(string name, string repository)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var created = Find(connection, name) is null;
        using (var command = Command(connection, """
                   INSERT INTO projects (name, repository) VALUES ($name, $repository)
                   ON CONFLICT (name) DO UPDATE SET name = excluded.name, repository = excluded.repository
                   """,
                   ("$name", name),
                   ("$repository", repository.Trim())))
        {
            command.ExecuteNonQuery();
        }

        var project = Find(connection, name)!;
        transaction.Commit();
        return (created, project);
    }

    /// <summary>Removes a project; the answer is the project as it was, or null where there was none.</summary>
    public Project? Remove(string name)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (Find(connection, name) is not { } project) return null;
        using (var command = Command(connection, "DELETE FROM projects WHERE name = $name", ("$name", name)))
        {
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        return project;
    }

    /// <summary>
    /// Whether a text can be the name of a project: 1 to 64 ASCII letters, digits, hyphens and
    /// underscores, the first a letter or a digit. That is what stands before the number in a key.
    /// </summary>
    public static bool IsName(string name) =>
        name.Length is >= 1 and <= 64
        && char.IsAsciiLetterOrDigit(name[0])
        && name.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_');

    /// <summary>
    /// The project a key names by what stands before its number: SHOP for SHOP-123, MY-APP for
    /// MY-APP-7. Null for a key of another form.
    /// </summary>
    public static string? OfKey(string key)
    {
        var text = key.Trim();
        var hyphen = text.LastIndexOf('-');
        if (hyphen < 1 || hyphen == text.Length - 1) return null;
        return text.AsSpan(hyphen + 1).ContainsAnyExceptInRange('0', '9') ? null : text[..hyphen];
    }

    private Project? Find(SqliteConnection connection, string name)
    {
        using var command = Command(connection, ByName, ("$name", name));
        using var row = command.ExecuteReader();
        return row.Read() ? new Project(row.GetString(0), row.GetString(1)) : null;
    }

    private SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        Interlocked.Increment(ref _statements);
        return QueueStore.Command(connection, sql, values);
    }
}
