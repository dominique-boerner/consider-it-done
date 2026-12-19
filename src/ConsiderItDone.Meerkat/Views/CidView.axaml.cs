using ConsiderItDone.Meerkat.ViewModels;
using Avalonia.Controls;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace ConsiderItDone.Meerkat.Views;

public partial class CidView : UserControl
{
    public CidView()
    {
        InitializeComponent();
        Resources.MergedDictionaries.Add(new CidColors());

        // Over a card or a button the pointer belongs to them, so the dots behind follow it on the way down, whoever handles it.
        AddHandler(PointerMovedEvent, (_, e) => Dots.Pointer = e.GetPosition(Dots), RoutingStrategies.Tunnel, handledEventsToo: true);
        PointerExited += (_, _) => Dots.Pointer = null;

        // The field of the conversation sends on Enter, as a chat does, and the field for a task on Ctrl+Enter; a text box takes Enter for a new line before a handler on the way up sees it.
        AddHandler(KeyDownEvent, OnEnterKeyDown, RoutingStrategies.Tunnel);

        // Images dropped on the field for a task, or pasted into it, come with the task.
        TaskFrame.AddHandler(DragDrop.DragOverEvent, OnDragOverTask);
        TaskFrame.AddHandler(DragDrop.DropEvent, OnDropOnTask);
        TaskInput.PastingFromClipboard += OnPastingIntoTask;
    }

    /// <summary>The kinds of file the agents can look at as images, for the file picker.</summary>
    private static readonly FilePickerFileType ImageFiles = new("Images")
    {
        Patterns = [.. Core.Attachments.Extensions.Select(extension => "*" + extension)],
        MimeTypes = ["image/png", "image/jpeg", "image/gif", "image/webp"],
        AppleUniformTypeIdentifiers = ["public.png", "public.jpeg", "com.compuserve.gif", "org.webmproject.webp"],
    };

    private async void OnAttachClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PageViewModel page || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach images",
            AllowMultiple = true,
            FileTypeFilter = [ImageFiles],
        });
        page.Attach(files.Select(file => file.TryGetLocalPath()).OfType<string>());
    }

    // Only files are taken; text dragged onto the field is left to the text box.
    private static void OnDragOverTask(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnDropOnTask(object? sender, DragEventArgs e)
    {
        if (DataContext is not PageViewModel page || e.DataTransfer.TryGetFiles() is not { Length: > 0 } files) return;
        e.Handled = true;
        page.Attach(files.Select(file => file.TryGetLocalPath()).OfType<string>());
    }

    /// <summary>
    /// A screenshot pasted into the field for a task comes with it as an image. The text box pastes
    /// what text there is as ever; only where the clipboard holds a picture and no text is the
    /// picture taken, saved as a PNG of its own. A platform that offers no picture pastes as before.
    /// </summary>
    private async void OnPastingIntoTask(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PageViewModel page || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            if (await clipboard.TryGetTextAsync() is { Length: > 0 }) return;

            // Not disposed: what was copied within Meerkat is the very picture, and stays on the clipboard.
            if (await clipboard.TryGetBitmapAsync() is not { } bitmap) return;

            // While a run is set up the field takes nothing, so nothing is saved either.
            if (page.IsStarting) return;
            var path = page.NewPasted();
            bitmap.Save(path, PngBitmapEncoderOptions.Default);
            page.Attach([path]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            // The clipboard was taken by another program meanwhile, or the picture could not be kept: nothing is attached.
        }
    }

    private void OnImageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ImageFile image } && DataContext is PageViewModel page) page.OpenImage(image.Path);
    }

    /// <summary>Takes a picture an agent looked at along with what the user writes next.</summary>
    private void OnReplyToPicture(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ImageFile picture } || DataContext is not PageViewModel { Selected: { } run }) return;
        run.ReplyTo(picture);
        this.FindControl<TextBox>("ChatInput")?.Focus();
    }

    private void OnForgetPicture(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ImageFile picture } && DataContext is PageViewModel { Selected: { } run }) run.Forget(picture);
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
