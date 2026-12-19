using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>
/// Images as small pictures of themselves, from the path of their file: decoded to the width they
/// are shown at, not at their full size. A file that cannot be read or decoded has none, and its
/// name stands alone.
/// </summary>
public static class Thumbnails
{
    /// <summary>On a chip below the field for a task.</summary>
    public static IValueConverter Small { get; } = new FuncValueConverter<string?, Bitmap?>(path => Decode(path, 96));

    /// <summary>In the bubble of the task, at most about 160 high.</summary>
    public static IValueConverter Large { get; } = new FuncValueConverter<string?, Bitmap?>(path => Decode(path, 480));

    private static Bitmap? Decode(string? path, int width)
    {
        if (path is not { Length: > 0 } || !File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, width);
        }
        catch (Exception)
        {
            // Whatever the decoder makes of a file that is no image it can read: the name says enough.
            return null;
        }
    }
}
