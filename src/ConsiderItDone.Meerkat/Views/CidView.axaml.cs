using ConsiderItDone.Meerkat.ViewModels;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;

namespace ConsiderItDone.Meerkat.Views;

public partial class CidView : UserControl
{
    public CidView()
    {
        InitializeComponent();

        // Over a card or a button the pointer belongs to them, so the dots behind follow it on the way down, whoever handles it.
        AddHandler(PointerMovedEvent, (_, e) => Dots.Pointer = e.GetPosition(Dots), RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerExited += (_, _) => Dots.Pointer = null;
    }

    /// <summary>Opens the settings of Meerkat, where the repositories are named.</summary>
    public Action? OpenSettings { get; init; }

    private void OnOpenSettings(object? sender, RoutedEventArgs e) => OpenSettings?.Invoke();

    private void OnRepositoryChosen(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RepositoryChoice choice } || DataContext is not PageViewModel page) return;
        page.Repository = choice;
        RepositoryPicker.IsChecked = false;
    }

    private async void OnCopyPrClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ViewModels.RunViewModel run } button || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(run.PrText);

        // The button says that it worked, as nothing else on the page changes.
        button.Content = "Copied";
        await Task.Delay(1500);
        button.Content = "Copy as Markdown";
    }

    // A question of the agent is one keystroke away, as at a terminal: the button to allow has the focus.
    private void OnAllowAttached(object? sender, VisualTreeAttachmentEventArgs e) => (sender as Button)?.Focus();

    private void OnPermissionKeyDown(object? sender, KeyEventArgs e)
    {
        if ((sender as Control)?.DataContext is not PermissionPrompt prompt) return;

        // Enter on the button allows by itself. In the field for the reason it sends the reason, which is a refusal.
        if (e.Key == Key.Escape || (e.Key == Key.Enter && e.Source is TextBox))
        {
            prompt.Deny.Execute(null);
            e.Handled = true;
        }
    }
}
