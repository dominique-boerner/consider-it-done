using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// What WCAG 2.1 AA asks of the colours of the pages, as far as a program can check it: computed
/// from the stylesheet as the server serves it, for the dark look and the light one.
/// </summary>
public sealed class LooksTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly WebApplicationFactory<Program> _server;

    public LooksTests()
    {
        _server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", "s3cret");
            builder.UseSetting("CID_QUEUE_DATA", Path.Combine(_root, "queue"));
        });
    }

    public void Dispose()
    {
        _server.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task The_number_on_the_bell_and_the_pictures_of_the_bar_keep_their_contrast_in_the_dark_and_the_light_look()
    {
        var sheet = await _server.CreateClient().GetStringAsync("/app.css");
        var dark = Colours(Regex.Match(sheet, @":root\s*\{(?<in>[^}]*)\}").Groups["in"].Value);
        var light = Colours(Regex.Match(sheet, @"prefers-color-scheme:\s*light\)\s*\{\s*:root\s*\{(?<in>[^}]*)\}").Groups["in"].Value);
        Assert.NotEmpty(light);

        // The bar and its badge are drawn with these, and nothing else.
        Assert.Matches(@"\.badge\s*\{[^}]*background:\s*var\(--warning\);\s*color:\s*var\(--on-solid\);", sheet);
        Assert.Matches(@"\.topbar\s*\{[^}]*background:\s*var\(--side\);", sheet);
        Assert.Matches(@"button\.bare\s*\{[^}]*color:\s*var\(--muted\);", sheet);

        foreach (var (look, colours) in new[] { ("dark", dark), ("light", light) })
        {
            // 1.4.3: the number is text, and small.
            var number = Contrast(colours["--on-solid"], colours["--warning"]);
            Assert.True(number >= 4.5, $"The number on the bell has {number:0.00}:1 in the {look} look, and needs 4.5:1.");
            // 1.4.11: the pictures of the buttons are what one sees of them.
            var picture = Contrast(colours["--muted"], colours["--side"]);
            Assert.True(picture >= 3, $"The pictures of the bar have {picture:0.00}:1 in the {look} look, and need 3:1.");
        }
    }

    [Fact]
    public void Contrast_is_computed_as_WCAG_says()
    {
        Assert.Equal(21, Contrast((0, 0, 0), (255, 255, 255)), 2);
        Assert.Equal(1, Contrast((18, 52, 86), (18, 52, 86)), 2);
        // #767676 on white is the grey that just passes for text.
        Assert.Equal(4.54, Contrast((0x76, 0x76, 0x76), (255, 255, 255)), 2);
    }

    /// <summary>The colours a block of custom properties sets, by their names; what is no plain colour is left out.</summary>
    private static Dictionary<string, (int R, int G, int B)> Colours(string block) =>
        Regex.Matches(block, @"(?<name>--[\w-]+)\s*:\s*#(?<hex>[0-9a-fA-F]{6})\s*;")
            .ToDictionary(set => set.Groups["name"].Value, set =>
            {
                var hex = set.Groups["hex"].Value;
                return (int.Parse(hex[..2], NumberStyles.HexNumber), int.Parse(hex[2..4], NumberStyles.HexNumber), int.Parse(hex[4..], NumberStyles.HexNumber));
            });

    /// <summary>The contrast of two colours as WCAG computes it: from 1, for the same colour, to 21, for black on white.</summary>
    private static double Contrast((int R, int G, int B) one, (int R, int G, int B) other)
    {
        var (lighter, darker) = (Math.Max(Luminance(one), Luminance(other)), Math.Min(Luminance(one), Luminance(other)));
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double Luminance((int R, int G, int B) colour) =>
        0.2126 * Channel(colour.R) + 0.7152 * Channel(colour.G) + 0.0722 * Channel(colour.B);

    private static double Channel(int value)
    {
        var part = value / 255.0;
        return part <= 0.03928 ? part / 12.92 : Math.Pow((part + 0.055) / 1.055, 2.4);
    }
}
