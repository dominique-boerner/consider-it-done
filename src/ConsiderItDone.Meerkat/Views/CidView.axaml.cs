using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace ConsiderItDone.Meerkat.Views;

public partial class CidView : UserControl
{
    public CidView() => InitializeComponent();

    /// <summary>Opens the settings of Meerkat, where the repositories are named.</summary>
    public Action? OpenSettings { get; init; }

    private void OnOpenSettings(object? sender, RoutedEventArgs e) => OpenSettings?.Invoke();

    private async void OnCopyPrClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ViewModels.RunViewModel run } button || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(run.PrText);

        // The button says that it worked, as nothing else on the page changes.
        button.Content = "Copied";
        await Task.Delay(1500);
        button.Content = "Copy as Markdown";
    }
}
