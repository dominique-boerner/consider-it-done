using Meerkat.Abstractions;

namespace ConsiderItDone.Meerkat;

/// <summary>What the user set about the widget, as Meerkat stores it.</summary>
public sealed class CidSettings
{
    /// <summary>The folders of the git repositories runs can be started in from Meerkat.</summary>
    public List<string> Repositories { get; set; } = [];

    /// <summary>Whether a run that waits for the user gets a card in the status bar.</summary>
    public bool CardWhenWaiting { get; set; } = true;
}

/// <summary>The page of the settings, as options Meerkat draws.</summary>
public sealed class CidSettingsPage(Func<CidSettings> read, Action<CidSettings> save) : IWidgetSettings
{
    public string? Description => "Where runs can be started from Meerkat, and how it tells you about them";

    public IReadOnlyList<WidgetOption> Options =>
    [
        new WidgetListOption
        {
            Title = "Repositories",
            Hint = "The folders of the git repositories a run can be started in, from the page and from the menu of a note.",
            Columns = [new WidgetListColumn("Folder") { IsCode = true }],
            Get = () => read().Repositories.Select(path => (IReadOnlyList<string>)[path]).ToList(),
            Add = entry =>
            {
                var path = entry.Count > 0 ? entry[0].Trim().Trim('"') : "";
                if (path.Length == 0) return "Enter the folder of a repository.";
                if (!Directory.Exists(path)) return "This folder does not exist.";
                path = Path.GetFullPath(path).TrimEnd('\\', '/');
                if (!Directory.Exists(Path.Combine(path, ".git")) && !File.Exists(Path.Combine(path, ".git")))
                    return "This folder is not the top of a git repository.";

                var settings = read();
                if (settings.Repositories.Contains(path, StringComparer.OrdinalIgnoreCase)) return "This repository is already in the list.";
                settings.Repositories.Add(path);
                save(settings);
                return null;
            },
            Remove = index =>
            {
                var settings = read();
                if (index < 0 || index >= settings.Repositories.Count) return;
                settings.Repositories.RemoveAt(index);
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
}
