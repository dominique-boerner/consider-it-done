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

    /// <summary>The repository the last run was started in from the page, chosen again when Meerkat starts.</summary>
    public string? LastRepository { get; set; }
}

/// <summary>
/// The page of the settings: the repositories as a section of its own, since a folder is chosen
/// with a dialog and not typed, and below it the options Meerkat draws.
/// </summary>
/// <param name="queueChanged">Called when the address of the queue or its token was stored.</param>
public sealed class CidSettingsPage(Func<CidSettings> read, Action<CidSettings> save, RunStore store, Action? queueChanged = null) : IWidgetSettings
{
    public string? Description => "Runs a coding agent from analysis to pull request while you keep working.";

    public string? OptionsTitle => "Runs";

    public IReadOnlyList<WidgetOption> Options =>
    [
        // Not a setting of the widget but of cid: it is in the configuration of the user, for the
        // runs at a terminal as much as for these, and read anew with every question.
        new WidgetToggleOption
        {
            Title = "Approve all",
            Hint = "cid allows what the agents would ask you first: commands such as dotnet test, and files outside the worktree. Pushing and opening a pull request stay with you, and so do the questions, the plan and the pull request. Holds at once, also for runs at work and runs at a terminal.",
            Default = false,
            Get = () => CidConfig.ApprovesAll(store),
            Set = value =>
            {
                // A configuration that cannot be read is not written over; the switch shows it off.
                try
                {
                    CidConfig.SetForUser(store, CidConfig.ApproveAllKey, value);
                }
                catch (PipelineException)
                {
                }
            },
        },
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

        // The queue is a setting of cid as well, in the configuration of the user: the terminal
        // takes from the same one. A repository cannot name it, so that it cannot have the token
        // sent elsewhere.
        new WidgetTextOption
        {
            Title = "Queue address",
            Hint = "Where the queue of your team is, such as https://queue.example.com. Its open tasks for your repositories are listed below the runs, and one is taken only when you press Take. Empty, there is no queue.",
            Placeholder = "https://queue.example.com",
            IsCode = true,
            Get = () => CidConfig.ForUser(store, CidConfig.QueueUrlKey),
            Set = value =>
            {
                value = value.Trim().TrimEnd('/');
                if (value.Length > 0 && !(Uri.TryCreate(value, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"))
                    return "An address such as https://queue.example.com.";
                return StoreForUser(CidConfig.QueueUrlKey, value);
            },
        },
        new WidgetTextOption
        {
            Title = "Queue token",
            Hint = "The token the queue was started with. It is kept in config.json in plain text, as the rest of the configuration of cid is.",
            IsCode = true,
            Get = () => CidConfig.ForUser(store, CidConfig.QueueTokenKey),
            Set = value => StoreForUser(CidConfig.QueueTokenKey, value.Trim()),
        },
    ];

    /// <summary>Writes a text to the user's configuration, or takes the key out where it is empty. Says what went wrong, or null.</summary>
    private string? StoreForUser(string key, string value)
    {
        try
        {
            CidConfig.SetForUser(store, key, value.Length > 0 ? value : null);
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }

        queueChanged?.Invoke();
        return null;
    }

    // A fresh view every time the settings open, on what is stored at that moment.
    public Control CreateSection() => new CidRepositoriesView { DataContext = new RepositoriesViewModel(read, save, store) };
}

/// <summary>One of the commands known for a kind of repository, to fill the two fields with.</summary>
public sealed class PresetEntry(MutationPreset preset, Action<MutationPreset> apply)
{
    public string Name { get; } = preset.Name;
    public Command Apply { get; } = new(() => apply(preset));
}

/// <summary>
/// A repository in the list of the settings, with what holds for the runs in it: the language they
/// write in and whether they try faults against the tests. It is edited where it stands, as a
/// machine is in the settings of Meerkat, and saved to the <c>.cid.json</c> of the repository,
/// where cid at a terminal reads it too. Nothing is written before the user says so.
/// </summary>
public sealed class RepositoryEntry : Observable
{
    private static readonly string[] Modes = [MutationMode.Off, MutationMode.Estimated, MutationMode.Measured];

    private readonly RunStore _store;
    private readonly Action<RepositoryEntry>? _opened;
    private CidConfig _config = new();
    private bool _edited;
    private bool _removing;
    private string _status = "";
    private string _language = "";
    private string _mode = MutationMode.Off;
    private string _test = "";
    private string _build = "";

    public RepositoryEntry(string path, Action<string> remove, RunStore store, Action<RepositoryEntry>? opened = null)
    {
        _store = store;
        _opened = opened;
        Path = path;
        Name = new RepositoryChoice(path).Name;
        Edit = new Command(Open);
        Save = new Command(Store);
        Cancel = new Command(Close);
        AskRemove = new Command(() => IsRemoving = true);
        Keep = new Command(() => IsRemoving = false);
        Remove = new Command(() => remove(path));
        Presets = MutationPreset.All.Select(preset => new PresetEntry(preset, Apply)).ToList();
        Load();
    }

    public string Name { get; }
    public string Path { get; }
    public Command Edit { get; }
    public Command Save { get; }
    public Command Cancel { get; }

    /// <summary>Asks first: taking a repository off the list is said twice.</summary>
    public Command AskRemove { get; }
    public Command Keep { get; }
    public Command Remove { get; }
    public IReadOnlyList<PresetEntry> Presets { get; }

    /// <summary>What differs from a run as it is without any setting, beside the name of the repository.</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (_config.Language.Trim() is { Length: > 0 } language) parts.Add($"writes {language}");
            if (Stored(_config.Mutation) is var mode && mode != MutationMode.Off) parts.Add($"mutation testing {mode}");
            return string.Join("  ·  ", parts);
        }
    }

    /// <summary>True while the form of this repository is open. One is open at a time.</summary>
    public bool IsEdited
    {
        get => _edited;
        private set => Set(ref _edited, value);
    }

    public bool IsRemoving
    {
        get => _removing;
        private set => Set(ref _removing, value);
    }

    /// <summary>The language as the agents are told it: "German", "Dutch". Empty follows the repository.</summary>
    public string Language
    {
        get => _language;
        set
        {
            if (Set(ref _language, value ?? "")) Raise(nameof(LanguageHint));
        }
    }

    public string LanguageHint => Language.Trim() is { Length: > 0 } language
        ? $"Questions, the plan, the journal and the pull request with its title are written in {language}. Commit messages follow the repository."
        : "Empty, everything is written in the language of the commits of this repository, whatever language the task is in.";

    public bool IsOff
    {
        get => _mode == MutationMode.Off;
        set
        {
            if (value) Choose(MutationMode.Off);
        }
    }

    public bool IsEstimated
    {
        get => _mode == MutationMode.Estimated;
        set
        {
            if (value) Choose(MutationMode.Estimated);
        }
    }

    public bool IsMeasured
    {
        get => _mode == MutationMode.Measured;
        set
        {
            if (value) Choose(MutationMode.Measured);
        }
    }

    public string ModeHint => _mode switch
    {
        MutationMode.Estimated =>
            "After the implementation an agent proposes small faults in the changed code and says, from reading the tests, which of them no test would notice. Nothing is run; the result is an estimate and is called one.",
        MutationMode.Measured =>
            "After the implementation an agent proposes small faults in the changed code. Each is put in place, the tests named for it are run, and it is taken out again. What the tests miss goes to the implementer.",
        _ => "Runs do not look for faults their tests would miss.",
    };

    public string MutationTest
    {
        get => _test;
        set => Set(ref _test, value ?? "");
    }

    public string MutationBuild
    {
        get => _build;
        set => Set(ref _build, value ?? "");
    }

    /// <summary>Why the form was not saved.</summary>
    public string Status
    {
        get => _status;
        private set
        {
            if (Set(ref _status, value)) Raise(nameof(HasStatus));
        }
    }

    public bool HasStatus => Status.Length > 0;

    public string ConfigPath => RepositoryConfig.PathOf(Path);

    /// <summary>Takes what the file says now: it may have been edited elsewhere. An open form keeps what was typed.</summary>
    public void Reread()
    {
        Load();
        Raise(nameof(Summary));
    }

    /// <summary>Closes the form without saving, as when the form of another repository is opened.</summary>
    public void Close()
    {
        IsRemoving = false;
        IsEdited = false;
    }

    private void Open()
    {
        Status = Load() ?? "";
        _language = _config.Language.Trim();
        _mode = Stored(_config.Mutation);
        _test = _config.MutationTest.Trim();
        _build = _config.MutationBuild.Trim();
        IsRemoving = false;
        Raise(
            nameof(Language), nameof(LanguageHint), nameof(IsOff), nameof(IsEstimated), nameof(IsMeasured), nameof(ModeHint),
            nameof(MutationTest), nameof(MutationBuild));
        IsEdited = true;
        _opened?.Invoke(this);
    }

    private void Store()
    {
        if (IsMeasured && MutationTest.Trim().Length == 0)
        {
            Status = "Say how one test is run. Without that, a run in this repository does not start.";
            return;
        }

        try
        {
            // What holds without the file anyway is left out of it, so that the file says only what is this repository's own.
            RepositoryConfig.Set(
                Path,
                ("language", Kept(Language.Trim(), Global(config => config.Language))),
                ("mutation", Kept(_mode, Stored(Global(config => config.Mutation)))),
                ("mutation_test", Kept(MutationTest.Trim(), Global(config => config.MutationTest))),
                ("mutation_build", Kept(MutationBuild.Trim(), Global(config => config.MutationBuild))));
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException)
        {
            Status = e.Message;
            return;
        }

        Status = "";
        Load();
        Raise(nameof(Summary));
        Close();
    }

    private void Choose(string mode)
    {
        if (_mode == mode) return;
        _mode = mode;

        // Measured needs to know how a test is run. Where the repository shows what it is, that is filled in.
        if (mode == MutationMode.Measured && MutationTest.Trim().Length == 0 && MutationPreset.For(Path) is { } preset) Apply(preset);
        Raise(nameof(IsOff), nameof(IsEstimated), nameof(IsMeasured), nameof(ModeHint));
    }

    private void Apply(MutationPreset preset)
    {
        MutationTest = preset.Test;
        MutationBuild = preset.Build;
    }

    private static string Stored(string mode) => mode.Trim().ToLowerInvariant() is var known && Modes.Contains(known) ? known : MutationMode.Off;

    private string Global(Func<CidConfig, string> value)
    {
        try
        {
            return value(CidConfig.Load(_store, null)).Trim();
        }
        catch (PipelineException)
        {
            return "";
        }
    }

    /// <summary>
    /// What to write for a value: nothing where it is what holds without the file anyway. An empty
    /// value is written out where the user's own file says something else, since it has to win.
    /// </summary>
    private static string? Kept(string value, string global) => value == global.Trim() ? null : value;

    /// <summary>Reads what holds for the repository. Returns what is wrong with its file, if something is.</summary>
    private string? Load()
    {
        try
        {
            _config = CidConfig.Load(_store, Path);
            return null;
        }
        catch (PipelineException e)
        {
            return e.Message;
        }
    }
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
        ("review-failures", "Reviewer of failure paths", "Asks what happens when something fails half way, when two do it at once, and when something waits. Beside the reviewer, in every round."),
        ("review-previous", "Reviewer, from the second round", "What it is told about the rounds before."),
        ("fix", "Implementer, after a review", "Fixes what the reviewer found, or says why not."),
        ("mutation-anew", "Mutation tester, after a fix", "Places a fault anew where the fix moved its code. Only where mutation testing is measured."),
        ("review-fixes", "Reviewer, of the fixes after the review", "Checks what the implementer changed for the findings after the review passed."),
        ("requests", "Implementer, at your word", "Does what you write to a run once the review began or the run ended."),
        ("catch-up", "Implementer, catching up", "Fits the change to what came in on the main branch meanwhile, and resolves the conflicts."),
        ("review-merge", "Reviewer, after catching up", "Checks only what bringing a reviewed change up to date changed: the merge and what was fixed for it."),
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
        foreach (var repository in Repositories) repository.Reread();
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

    /// <summary>One form is open at a time, so that it is plain which repository the fields belong to.</summary>
    private void Opened(RepositoryEntry entry)
    {
        foreach (var other in Repositories.Where(other => other != entry && other.IsEdited)) other.Close();
    }

    private void Show()
    {
        Repositories.Clear();
        foreach (var path in _read().Repositories) Repositories.Add(new RepositoryEntry(path, Remove, _store, Opened));
        Raise(nameof(HasRepositories));
    }
}
