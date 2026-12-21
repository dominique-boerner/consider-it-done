using ConsiderItDone.Core;

namespace ConsiderItDone.Queue.Components;

/// <summary>
/// The projects a person joined, and what that leaves on their pages. A repository, and a task by
/// its repository, belongs to the project whose clone address is the same, compared with
/// <see cref="Remotes.Normal"/> as tasks are matched to clones. Who joined nothing sees everything;
/// who joined something sees what is of those projects, and what belongs to no project, which cannot
/// be joined. The addresses are looked up in sets made once, so that matching every task and run of
/// a page grows with their number and not with that times the number of projects.
/// </summary>
public sealed class Joined
{
    /// <summary>Of whoever joined nothing, or of a page that has not read it yet.</summary>
    public static readonly Joined Nothing = new([], []);

    /// <summary>The addresses of every project, as <see cref="Remotes.Normal"/> gives them.</summary>
    private readonly HashSet<string> _projects = new(StringComparer.Ordinal);

    /// <summary>The joined project of each address; the first by name where two have one.</summary>
    private readonly Dictionary<string, Project> _joined = new(StringComparer.Ordinal);

    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="joined">The projects joined, by their names.</param>
    /// <param name="all">Every project there is.</param>
    public Joined(IEnumerable<Project> joined, IEnumerable<Project> all)
    {
        Projects = [.. joined];
        foreach (var project in all) _projects.Add(Remotes.Normal(project.Repository));
        foreach (var project in Projects)
        {
            var address = Remotes.Normal(project.Repository);
            _projects.Add(address);
            _joined.TryAdd(address, project);
            _names.Add(project.Name);
        }
    }

    /// <summary>The projects joined, by their names.</summary>
    public IReadOnlyList<Project> Projects { get; }

    /// <summary>Whether anything is joined, and the pages show less than everything.</summary>
    public bool Narrows => Projects.Count > 0;

    /// <summary>Whether the project of a name is joined, in whatever case the name is given.</summary>
    public bool Has(string name) => _names.Contains(name);

    /// <summary>Whether an address, as <see cref="Remotes.Normal"/> gives it, is that of a project, joined or not.</summary>
    public bool OfAnyProject(string normal) => _projects.Contains(normal);

    /// <summary>Whether an address, as <see cref="Remotes.Normal"/> gives it, is that of a joined project.</summary>
    public bool Holds(string normal) => _joined.ContainsKey(normal);

    /// <summary>The joined project of an address, as <see cref="Remotes.Normal"/> gives it; null where none is.</summary>
    public Project? JoinedProjectOf(string normal) => _joined.GetValueOrDefault(normal);

    /// <summary>Whether what is of an address, as <see cref="Remotes.Normal"/> gives it, is shown: everything while nothing is joined.</summary>
    public bool Shows(string normal) => !Narrows || Holds(normal) || !OfAnyProject(normal);

    /// <summary>
    /// Whether the queue lists a task of an address, as <see cref="Remotes.Normal"/> gives it, for a
    /// machine that serves these addresses: what the machine serves while nothing is joined; with
    /// projects joined, what of that is shown, and the joined projects also where the machine does
    /// not have them yet.
    /// </summary>
    public bool Lists(string normal, IReadOnlySet<string> served) =>
        Narrows ? (served.Contains(normal) && Shows(normal)) || Holds(normal) : served.Contains(normal);

    /// <summary>
    /// Which runs of a machine are shown, for one drawing of its list. A run says its repository by
    /// the name of its folder, which the machine serves under an address; a run in a folder the machine
    /// does not list belongs to no project, and is shown. Where two folders have the name, it is shown
    /// where either would be.
    /// </summary>
    public Func<RunReport, bool> ShowsRuns(IEnumerable<ServedRepository> served)
    {
        if (!Narrows) return _ => true;
        var shown = new Dictionary<string, bool>(StringComparer.Ordinal);
        // The address is made comparable by the runner already.
        foreach (var repository in served) shown[repository.Name] = shown.GetValueOrDefault(repository.Name) || Shows(repository.Remote);
        return run => !shown.TryGetValue(run.Repository, out var either) || either;
    }
}
