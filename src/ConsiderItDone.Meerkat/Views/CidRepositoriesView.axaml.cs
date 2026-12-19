using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace ConsiderItDone.Meerkat.Views;

public partial class CidRepositoriesView : UserControl
{
    public CidRepositoriesView()
    {
        InitializeComponent();
        Resources.MergedDictionaries.Add(new CidColors());

        // The file is edited elsewhere; coming back to the window shows what it says now.
        AttachedToVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window window) window.Activated += OnWindowActivated;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is Window window) window.Activated -= OnWindowActivated;
        };
    }

    private void OnWindowActivated(object? sender, EventArgs e) => (DataContext as RepositoriesViewModel)?.Reread();

    private void OnLinkClick(object? sender, RoutedEventArgs e) => (DataContext as RepositoriesViewModel)?.LinkTerminal();

    private async void OnOpenInstructionClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not InstructionEntry instruction || TopLevel.GetTopLevel(this)?.Launcher is not { } launcher) return;
        await launcher.LaunchFileInfoAsync(new FileInfo(instruction.Ensure()));
    }

    private async void OnOpenConfigClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RepositoriesViewModel viewModel || TopLevel.GetTopLevel(this)?.Launcher is not { } launcher) return;
        await launcher.LaunchFileInfoAsync(new FileInfo(viewModel.EnsureConfig()));
    }

    private async void OnAddClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not RepositoriesViewModel viewModel || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;

        var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose the folder of a git repository" });
        if (chosen.Count > 0 && chosen[0].TryGetLocalPath() is { } path) viewModel.Add(path);
    }
}
