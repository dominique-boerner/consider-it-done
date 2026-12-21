using ConsiderItDone.Core;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;

namespace ConsiderItDone.Queue.Components;

/// <summary>
/// The images of what is being written in a text field of the pages, a task or a message: taken
/// from its file field, checked by the server, and shown until it is sent or the page is left.
/// </summary>
public sealed class Attaching(TaskImages images, IJSRuntime script, string field) : IDisposable
{
    /// <summary>Where the browser shows each of them from, for the small picture beside its name.</summary>
    private readonly Dictionary<QueueImage, string> _previews = [];

    private TaskImages.Draft? _draft;

    /// <summary>The id of the file field the images come through.</summary>
    public string Field => field;

    public IReadOnlyList<QueueImage> Images => _draft?.Images ?? [];

    /// <summary>Why files were not attached, a sentence each.</summary>
    public List<string> Refused { get; private set; } = [];

    public string? Preview(QueueImage image) => _previews.GetValueOrDefault(image);

    /// <summary>Files chosen with the paperclip, pasted or dropped: each is checked here, whatever the browser says it is.</summary>
    public async Task AddAsync(InputFileChangeEventArgs chosen)
    {
        Refused = [];
        IReadOnlyList<IBrowserFile> files;
        try
        {
            files = chosen.GetMultipleFiles(100);
        }
        catch (InvalidOperationException)
        {
            Refused = [TaskImages.TooMany];
            return;
        }

        string?[] previews = [];
        try
        {
            previews = await script.InvokeAsync<string?[]?>("cid.previews", field) ?? [];
        }
        catch (Exception gone) when (gone is JSException or InvalidOperationException or OperationCanceledException)
        {
            // Without them an image shows by its name alone.
        }

        _draft ??= images.Begin();
        for (var index = 0; index < files.Count; index++)
        {
            var file = files[index];
            var refused = await images.AddAsync(_draft, file.Name, file.Size, () => file.OpenReadStream(TaskImages.Largest + 1));
            if (refused is not null)
            {
                if (!Refused.Contains(refused)) Refused.Add(refused);
            }
            else if (index < previews.Length && previews[index] is { } preview && preview.StartsWith("blob:", StringComparison.Ordinal))
            {
                _previews[_draft.Images[^1]] = preview;
            }
        }

        try
        {
            // So that the same file can be chosen again after it was removed.
            await script.InvokeVoidAsync("cid.chosen", field);
        }
        catch (Exception gone) when (gone is JSException or InvalidOperationException or OperationCanceledException)
        {
        }
    }

    public void Remove(QueueImage image)
    {
        _draft?.Remove(image);
        _previews.Remove(image);
        Refused = [];
    }

    /// <summary>What was attached, for whoever sends it: the field is empty afterwards. Null where there is nothing.</summary>
    public TaskImages.Draft? Take()
    {
        var draft = _draft is { Images.Count: > 0 } ? _draft : null;
        if (draft is null) _draft?.Dispose();
        _draft = null;
        _previews.Clear();
        Refused = [];
        return draft;
    }

    public static string Weight(long bytes) => bytes >= 1024 * 1024
        ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#} MB")
        : $"{Math.Max(1, (bytes + 512) / 1024)} KB";

    public void Dispose()
    {
        _draft?.Dispose();
        _draft = null;
    }
}
