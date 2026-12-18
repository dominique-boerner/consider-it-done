using ConsiderItDone.Meerkat.ViewModels;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace ConsiderItDone.Meerkat.Views;

public partial class CidView : UserControl
{
    public CidView()
    {
        InitializeComponent();

        // Over a card or a button the pointer belongs to them, so the dots behind follow it on the way down, whoever handles it.
        AddHandler(PointerMovedEvent, (_, e) => Dots.Pointer = e.GetPosition(Dots), RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerExited += (_, _) => Dots.Pointer = null;

        // The field of the conversation sends on Enter, as a chat does, and the field for a task on Ctrl+Enter; a text box takes Enter for a new line before a handler on the way up sees it.
        AddHandler(KeyDownEvent, OnEnterKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>Opens the settings of Meerkat, where the repositories are named.</summary>
    public Action? OpenSettings { get; init; }

    private void OnOpenSettings(object? sender, RoutedEventArgs e) => OpenSettings?.Invoke();

    private void OnRepositoryChosen(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RepositoryChoice choice } || DataContext is not PageViewModel page) return;
        page.Choose(choice);
        RepositoryPicker.IsChecked = false;
    }

    private async void OnCopyPrClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AgentMessage reporter } button || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(reporter.AttachmentCopy);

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

        // Enter on the button allows by itself; why not is said in the field of the conversation.
        if (e.Key == Key.Escape)
        {
            prompt.Deny.Execute(null);
            e.Handled = true;
        }
    }

    private static void OnEnterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        switch (e.Source)
        {
            // A task is often a whole issue, so Enter is a new line in it, and Ctrl+Enter sends it (Cmd+Enter on a Mac).
            case TextBox { Name: "TaskInput", DataContext: PageViewModel page } when e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta):
                e.Handled = true;
                if (page.Start.CanExecute(null)) page.Start.Execute(null);
                break;
            case TextBox { Name: "ChatInput", DataContext: RunViewModel run } when !e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                e.Handled = true;
                if (run.Send.CanExecute(null)) run.Send.Execute(null);
                break;
        }
    }

    // The conversation stays at its newest line while it grows, unless the user scrolled up to read.
    private void OnChatScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer chat || e.ExtentDelta.Y == 0) return;
        var wasAtEnd = chat.Offset.Y + chat.Viewport.Height >= chat.Extent.Height - Math.Max(e.ExtentDelta.Y, 0) - 48;
        if (wasAtEnd) chat.ScrollToEnd();
    }

    // Another run in the same place starts at its newest line too.
    private void OnChatDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is ScrollViewer chat) Dispatcher.UIThread.Post(chat.ScrollToEnd, DispatcherPriority.Background);
    }
}
