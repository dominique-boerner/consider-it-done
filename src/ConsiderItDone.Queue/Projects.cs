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

    /// <summary>The projects, by their names.</summary>
    public IReadOnlyList<Project> All()
    {
        using var connection = store.Open();
        using var command = QueueStore.Command(connection, "SELECT name, repository FROM projects ORDER BY name COLLATE NOCASE");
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
    /// The caller checks the name with <see cref="Refusal"/> first.
    /// </summary>
    public (bool Created, Project Project) Put(string name, string repository)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var created = Find(connection, name) is null;
        using (var command = QueueStore.Command(connection, """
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

    /// <summary>
    /// Adds a project only where its name is free, in whatever case: checked and written in one step,
    /// so that of two who add the same name at once one is told. The answer is the project that is
    /// there now: the new one, or the one that had the name. The caller checks with <see cref="Refusal"/> first.
    /// </summary>
    public (bool Added, Project Project) Add(string name, string repository)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        bool added;
        using (var command = QueueStore.Command(connection, """
                   INSERT INTO projects (name, repository) VALUES ($name, $repository)
                   ON CONFLICT (name) DO NOTHING
                   """,
                   ("$name", name),
                   ("$repository", repository.Trim())))
        {
            added = command.ExecuteNonQuery() == 1;
        }

        var project = Find(connection, name)!;
        transaction.Commit();
        return (added, project);
    }

    /// <summary>
    /// Changes where a project is cloned from; its name stays as it is spelled. Null where there is
    /// no such project: one that was removed meanwhile is not added again.
    /// The caller checks the address with <see cref="RepositoryRefusal"/> first.
    /// </summary>
    public Project? Change(string name, string repository)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        int changed;
        using (var command = QueueStore.Command(connection, "UPDATE projects SET repository = $repository WHERE name = $name",
                   ("$name", name),
                   ("$repository", repository.Trim())))
        {
            changed = command.ExecuteNonQuery();
        }

        var project = changed == 0 ? null : Find(connection, name);
        transaction.Commit();
        return project;
    }

    /// <summary>
    /// Removes a project, and with it who joined it: adding it again later brings none of them back.
    /// The answer is the project as it was, or null where there was none.
    /// </summary>
    public Project? Remove(string name)
    {
        using var connection = store.Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        if (Find(connection, name) is not { } project) return null;
        using (var command = QueueStore.Command(connection, "DELETE FROM projects WHERE name = $name", ("$name", name)))
        {
            command.ExecuteNonQuery();
        }

        QueueStore.Execute(connection, "DELETE FROM memberships WHERE project = $name", ("$name", project.Name));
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

    /// <summary>What is said of a name that <see cref="IsName"/> refuses.</summary>
    public const string NameRule = "The name of a project is 1 to 64 letters, digits, hyphens and underscores, the first a letter or a digit: what stands before the number in its keys, such as SHOP for SHOP-123.";

    /// <summary>What is said of a project without the address of its repository.</summary>
    public const string NeedsRepository = "A project needs \"repository\", the address it is cloned from.";

    /// <summary>
    /// Why a project of this name and address is not kept, as a sentence for whoever sent it; null
    /// where it can be. The API and the page of the projects both ask here, so that they refuse the same.
    /// </summary>
    public static string? Refusal(string name, string? repository) => !IsName(name) ? NameRule : RepositoryRefusal(repository);

    /// <summary>Why a text is not the address a project is cloned from: it is empty, or has a line break or another control character in it. Null where it can be.</summary>
    public static string? RepositoryRefusal(string? repository) =>
        repository?.Trim() is { Length: > 0 } address && !address.Any(char.IsControl) ? null : NeedsRepository;

    /// <summary>What is said where a project that is asked for is not there.</summary>
    public static string Missing(string name) => $"There is no project {name}.";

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
        using var command = QueueStore.Command(connection, ByName, ("$name", name));
        using var row = command.ExecuteReader();
        return row.Read() ? new Project(row.GetString(0), row.GetString(1)) : null;
    }
}
