using ConsiderItDone.Queue.Components;

namespace ConsiderItDone.Queue;

/// <summary>
/// Which projects each person joined, kept on the server by the <c>sub</c> of their sign-in, so that
/// it holds on every device they sign in on. Who joined something sees on their pages only what is
/// of those projects, and of repositories that belong to no project. A project is joined by its name;
/// a membership of a project that is gone counts for nothing.
/// </summary>
public sealed class Memberships(QueueStore store)
{
    /// <summary>Called with the id of a person whenever they joined or left a project, for their pages that are open. From any thread.</summary>
    public event Action<string>? Changed;

    /// <summary>What a person joined, with all the projects there are, read at once.</summary>
    public Joined Of(string person)
    {
        using var connection = store.Open();
        using var command = QueueStore.Command(connection, """
            SELECT p.name, p.repository, m.person IS NOT NULL
            FROM projects p LEFT JOIN memberships m ON m.project = p.name AND m.person = $person
            ORDER BY p.name COLLATE NOCASE
            """,
            ("$person", person));
        using var row = command.ExecuteReader();
        var (all, joined) = (new List<Project>(), new List<Project>());
        while (row.Read())
        {
            var project = new Project(row.GetString(0), row.GetString(1));
            all.Add(project);
            if (row.GetBoolean(2)) joined.Add(project);
        }

        return new Joined(joined, all);
    }

    /// <summary>
    /// Joins a person to a project, in whatever case its name is given; joining it again changes
    /// nothing. Only a project that is there can be joined: checked and written in one step. False
    /// where there is no such project.
    /// </summary>
    public bool Join(string person, string project)
    {
        bool exists;
        using (var connection = store.Open())
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            QueueStore.Execute(connection, """
                INSERT INTO memberships (person, project)
                SELECT $person, name FROM projects WHERE name = $project
                ON CONFLICT DO NOTHING
                """,
                ("$person", person),
                ("$project", project));
            exists = Exists(connection, project);
            transaction.Commit();
        }

        if (exists) Changed?.Invoke(person);
        return exists;
    }

    /// <summary>A person leaves a project; leaving one they had not joined changes nothing. False where there is no such project.</summary>
    public bool Leave(string person, string project)
    {
        bool exists;
        using (var connection = store.Open())
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            QueueStore.Execute(connection, "DELETE FROM memberships WHERE person = $person AND project = $project", ("$person", person), ("$project", project));
            exists = Exists(connection, project);
            transaction.Commit();
        }

        if (exists) Changed?.Invoke(person);
        return exists;
    }

    private static bool Exists(Microsoft.Data.Sqlite.SqliteConnection connection, string project)
    {
        using var command = QueueStore.Command(connection, "SELECT 1 FROM projects WHERE name = $name", ("$name", project));
        return command.ExecuteScalar() is not null;
    }
}
