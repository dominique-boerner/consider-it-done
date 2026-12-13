using System.Collections.ObjectModel;
using Avalonia.Controls;
using ConsiderItDone.Core;
using ConsiderItDone.Meerkat.ViewModels;
using ConsiderItDone.Meerkat.Views;
using Meerkat.Abstractions;

namespace ConsiderItDone.Meerkat;

/// <summary>What the user set about the widget, as Meerkat stores it.</summary>
public sealed class CidSettings
{
    /// <summary>The folders of the git repositories runs can be started in from Meerkat.</summary>
    public List<string> Repositories { get; set; } = [];

    /// <summary>Whether a run that waits for the user gets a card in the status bar.</summary>
    public bool CardWhenWaiting { get; set; } = true;

    /// <summary>Whether the stages of the run at work are kept in view below the status bar.</summary>
    public bool KeepRunInView { get; set; } = true;
}

/// <summary>
/// The page of the settings: the repositories as a section of its own, since a folder is chosen
/// with a dialog and not typed, and below it the options Meerkat draws.
/// </summary>
public sealed class CidSettingsPage(Func<CidSettings> read, Action<CidSettings> save, RunStore store) : IWidgetSettings
{
    public string? Description => "Runs a coding agent from analysis to pull request while you keep working.";

    public string? OptionsTitle => "Notifications";

    public IReadOnlyList<WidgetOption> Options =>
    [
        new WidgetToggleOption
        {
            Title = "Keep the run at work in view",
            Hint = "A card below the status bar with the stages of the run. It stays when the run has ended, until you have looked at it.",
            Default = true,
            Get = () => read().KeepRunInView,
            Set = value =>
            {
                var settings = read();
                settings.KeepRunInView = value;
                save(settings);
            },
        },
        new WidgetToggleOption
        {
            Title = "Show a card when a run waits for me",
            Hint = "A run that needs an answer stands still until it gets one. Without the card, only the entry in the status bar turns yellow.",
            Default = true,
            Get = () => read().CardWhenWaiting,
            Set = value =>
            {
                var settings = read();
                settings.CardWhenWaiting = value;
                save(settings);
            },
        },
    ];

    // A fresh view every time the settings open, on what is stored at that moment.
    public Control CreateSection() => new CidRepositoriesView { DataContext = new RepositoriesViewModel(read, save, store) };
}

/// <summary>A repository in the list of the settings.</summary>
public sealed class RepositoryEntry(string path, Action<string> remove)
{
    public string Name { get; } = new RepositoryChoice(path).Name;
    public string Path { get; } = path;
    public Command Remove { get; } = new(() => remove(path));
}

/// <summary>
/// One of the texts an agent is told. It ships with the program; to change it, the user gets a
/// copy in their own folder, which replaces the built-in text from then on.
/// </summary>
public sealed class InstructionEntry : Observable
{
    private static readonly (string File, string Name, string What)[] Known =
    [
        ("analysis", "Analyst", "Takes the task apart, asks what is unclear, and writes the plan."),
        ("implementation", "Implementer", "Builds what the requirements say."),
        ("mutation", "Mutation tester", "Proposes faults in the changed code that the tests should notice. Only where mutation testing is on."),
        ("review", "Reviewer", "Checks the change against the requirements."),
        ("review-previous", "Reviewer, from the second round", "What it is told about the rounds before."),
        ("fix", "Implementer, after a review", "Fixes what the reviewer found, or says why not."),
        ("report", "Reporter", "Writes the pull request from the journal."),
    ];

    private readonly string _file;

    private InstructionEntry(RunStore store, string file, string name, string what)
    {
        _file = file;
        Name = name;
        What = what;
        Path = Prompts.HomePath(store, file);
        Reset = new Command(() =>
        {
            if (File.Exists(Path)) File.Delete(Path);
            Reread();
        });
    }

    public static IReadOnlyList<InstructionEntry> All(RunStore store)
    {
        var entries = Known.Select(known => new InstructionEntry(store, known.File, known.Name, known.What)).ToList();

        // A copy that was opened and never changed is no text of the user's: left lying, it would
        // keep the built-in text of today when a later version brings a better one.
        foreach (var entry in entries.Where(entry => File.Exists(entry.Path) && !entry.IsChanged)) File.Delete(entry.Path);
        return entries;
    }

    public string Name { get; }
    public string What { get; }
    public string Path { get; }
    public Command Reset { get; }

    /// <summary>True when the user's folder holds a text for this that differs from the built-in one.</summary>
    public bool IsChanged
    {
        get
        {
            try
            {
                return File.Exists(Path) && Normal(File.ReadAllText(Path)) != Normal(Prompts.BuiltIn(_file));
            }
            catch (IOException)
            {
                return true;
            }
        }
    }

    public string State => IsChanged ? "changed by you" : "built in";

    /// <summary>Makes sure there is a file to open: the user's own, or a fresh copy of the built-in text.</summary>
    public string Ensure()
    {
        if (!File.Exists(Path))
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(Path, Prompts.BuiltIn(_file));
        }

        return Path;
    }

    public void Reread() => Raise(nameof(IsChanged), nameof(State));

    private static string Normal(string text) => text.ReplaceLineEndings("\n").Trim();
}

/// <summary>The repositories runs may work in. Every change is stored at once, as the settings have no save button.</summary>
public sealed class RepositoriesViewModel : Observable
{
    private readonly Func<CidSettings> _read;
    private readonly Action<CidSettings> _save;
    private string _error = "";

    private readonly RunStore _store;

    public RepositoriesViewModel(Func<CidSettings> read, Action<CidSettings> save, RunStore store)
    {
        _read = read;
        _save = save;
        _store = store;
        Instructions = InstructionEntry.All(store);
        Show();
    }

    /// <summary>The file that holds what the pipeline itself is set to; the terminal reads the same one.</summary>
    public string ConfigPath => _store.ConfigPath;

    /// <summary>What the stages run on right now, so that the file need not be opened to know: "Analysis opus · Implementation default · …".</summary>
    public string Models
    {
        get
        {
            try
            {
                var config = CidConfig.Load(_store, null);
                var models = string.Join("  ·  ", new[] { "analysis", "implementation", "review", "report" }
                    .Select(stage => $"{char.ToUpperInvariant(stage[0])}{stage[1..]} {config.ModelFor(stage) ?? "default"}"));
                if (config.Mutation.Trim().ToLowerInvariant() is var mutation and not MutationMode.Off)
                    models += $"  ·  mutation testing {mutation}";
                return config.Language.Trim().Length > 0 ? $"{models}  ·  writes {config.Language.Trim()}" : models;
            }
            catch (PipelineException e)
            {
                return e.Message;
            }
        }
    }

    /// <summary>
    /// Makes sure there is a file to open. A new one spells out what holds without it, so that
    /// whoever opens it sees what can be set; an empty model is the default of Claude Code.
    /// </summary>
    public string EnsureConfig()
    {
        if (!File.Exists(ConfigPath))
        {
            var defaults = new CidConfig();
            var models = new[] { "analysis", "implementation", "review", "report" }
                .Select(stage => $"\"{stage}\": \"{defaults.ModelFor(stage) ?? ""}\"");
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(
                ConfigPath,
                $"{{\n  \"models\": {{ {string.Join(", ", models)} }},\n  \"max_review_rounds\": {defaults.MaxReviewRounds},\n  \"language\": \"\",\n  \"mutation\": \"{defaults.Mutation}\"\n}}\n");
        }

        return ConfigPath;
    }

    /// <summary>Where the cid lies that came with the plugin.</summary>
    public string CliDirectory { get; init; } =
        Path.Combine(Path.GetDirectoryName(typeof(RepositoriesViewModel).Assembly.Location) ?? "", "cli");

    /// <summary>Whether setting cid up may put its folder on the PATH of the user. Tests leave the machine alone.</summary>
    public bool MayChangePath { get; init; } = true;

    private bool HasCli => Terminal.CommandIn(CliDirectory) is not null;
    private TerminalLink Link => Terminal.State(_store, CliDirectory);

    /// <summary>Whether a terminal starts the cid of this plugin, and what to do if not.</summary>
    public string TerminalState => !HasCli
        ? "This plugin was installed without cid for the terminal."
        : Link switch
        {
            TerminalLink.Here when Terminal.IsOnPath(_store) => "cid in a terminal starts the copy of this plugin: one installation, one version.",
            TerminalLink.Here => $"cid starts the copy of this plugin, but {Terminal.BinDirectory(_store)} is not on your PATH.",
            TerminalLink.Elsewhere => "cid in a terminal is an installation of its own, which can be at another version than this plugin.",
            _ => "cid is not set up for a terminal.",
        };

    public bool CanLink => HasCli && Link != TerminalLink.Here;
    public string LinkLabel => Link == TerminalLink.Elsewhere ? "Use the copy of the plugin" : "Set up cid";

    private string _linkError = "";

    public string LinkError
    {
        get => _linkError;
        private set
        {
            if (Set(ref _linkError, value)) Raise(nameof(HasLinkError));
        }
    }

    public bool HasLinkError => LinkError.Length > 0;

    /// <summary>Points cid in a terminal to the copy of this plugin.</summary>
    public void LinkTerminal()
    {
        try
        {
            Terminal.Link(_store, CliDirectory, MayChangePath);
            LinkError = "";
        }
        catch (PipelineException e)
        {
            LinkError = e.Message;
        }

        Reread();
    }

    /// <summary>What the agents are told, one entry for each text.</summary>
    public IReadOnlyList<InstructionEntry> Instructions { get; private set; } = [];

    /// <summary>Called when the settings come back into view: the files may have been edited meanwhile.</summary>
    public void Reread()
    {
        Raise(nameof(Models), nameof(TerminalState), nameof(CanLink), nameof(LinkLabel));
        foreach (var instruction in Instructions) instruction.Reread();
    }

    public ObservableCollection<RepositoryEntry> Repositories { get; } = [];
    public bool HasRepositories => Repositories.Count > 0;

    /// <summary>Why the folder chosen last was not added.</summary>
    public string Error
    {
        get => _error;
        private set
        {
            if (Set(ref _error, value)) Raise(nameof(HasError));
        }
    }

    public bool HasError => Error.Length > 0;

    /// <summary>Adds the folder the user chose, or says why it cannot be one of the repositories.</summary>
    public void Add(string folder)
    {
        var path = System.IO.Path.GetFullPath(folder).TrimEnd('\\', '/');
        if (!Directory.Exists(path))
        {
            Error = "This folder does not exist.";
            return;
        }

        // A worktree and a submodule have a file of that name instead of a folder.
        var git = System.IO.Path.Combine(path, ".git");
        if (!Directory.Exists(git) && !File.Exists(git))
        {
            Error = "This folder is not a git repository.";
            return;
        }

        var settings = _read();
        if (settings.Repositories.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            Error = "This repository is already in the list.";
            return;
        }

        settings.Repositories.Add(path);
        _save(settings);
        Error = "";
        Show();
    }

    private void Remove(string path)
    {
        var settings = _read();
        settings.Repositories.RemoveAll(entry => string.Equals(entry, path, StringComparison.OrdinalIgnoreCase));
        _save(settings);
        Error = "";
        Show();
    }

    private void Show()
    {
        Repositories.Clear();
        foreach (var path in _read().Repositories) Repositories.Add(new RepositoryEntry(path, Remove));
        Raise(nameof(HasRepositories));
    }
}
