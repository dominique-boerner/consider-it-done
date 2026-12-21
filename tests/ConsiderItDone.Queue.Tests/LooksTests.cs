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

    [Fact]
    public async Task The_changes_of_a_run_show_beside_its_conversation_where_the_page_is_wide_and_in_its_place_where_it_is_narrow()
    {
        var css = (await _server.CreateClient().GetStringAsync("/app.css")).ReplaceLineEndings("\n");

        // Wide: both, unless the changes are folded away.
        Assert.Contains(".run-page[data-changes=\"off\"] .changes { display: none; }", css);
        // Narrow: one of the two, and the button says where it leads.
        var narrow = css[css.IndexOf("@media (max-width: 1199.98px) {\n    /* Narrow: one of the two at a time", StringComparison.Ordinal)..];
        narrow = narrow[..narrow.IndexOf("\n}", StringComparison.Ordinal)];
        Assert.Contains(".run-page[data-changes=\"\"] .changes { display: none; }", narrow);
        Assert.Contains(".run-page[data-changes=\"on\"] .talk-side { display: none; }", narrow);
        Assert.Contains(".run-page[data-changes=\"on\"] #changes-toggle .to-talk { display: inline; }", narrow);
        // Added and removed lines have their ground from the colours of both looks, and nothing wraps.
        Assert.Contains(".changes .lines .l.add { background: color-mix(in srgb, var(--success) 16%, transparent); }", css);
        Assert.Contains(".changes .lines .l.del { background: color-mix(in srgb, var(--danger) 15%, transparent); }", css);
        Assert.Contains("white-space: pre;", css[css.IndexOf(".changes .lines .l {", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task The_lines_added_and_removed_of_the_week_stay_on_one_line_and_shrink_with_their_card()
    {
        var css = (await _server.CreateClient().GetStringAsync("/app.css")).ReplaceLineEndings("\n");

        Assert.Contains(".figures .card { container-type: inline-size; }", css);
        Assert.Contains(".figures #week-lines { white-space: nowrap; font-size: clamp(13px, calc(100cqi / (var(--chars, 11) * 0.58)), 25px);", css);
    }

    [Fact]
    public void No_page_asks_for_a_culture_by_its_name_as_the_server_runs_without_the_cultures_of_the_system()
    {
        // The server and cid are built with InvariantGlobalization: there CultureInfo.GetCultureInfo("en-US") throws, and
        // a page that does it answers 500. The tests run with the cultures of the system and would not see it.
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "ConsiderItDone.slnx"))) folder = Path.GetDirectoryName(folder)!;
        var named = new[] { "ConsiderItDone.Queue", "ConsiderItDone.Cli", "ConsiderItDone.Core" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(folder, "src", project), "*", SearchOption.AllDirectories))
            .Where(file => (file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".razor", StringComparison.Ordinal))
                && !file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(file => File.ReadAllText(file) is var text && (text.Contains("GetCultureInfo(", StringComparison.Ordinal) || text.Contains("new CultureInfo(", StringComparison.Ordinal)))
            .Select(file => Path.GetFileName(file));
        Assert.Empty(named);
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
        var (dark, light) = Looks(sheet);
        Assert.NotEmpty(light);
        Assert.NotEqual(dark["--page"], light["--page"]);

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
    public async Task The_list_of_runs_is_320_wide_moves_to_its_folded_width_in_200_ms_and_is_then_out_of_reach()
    {
        var sheet = await _server.CreateClient().GetStringAsync("/app.css");
        string Block(string start) => sheet.IndexOf(start, StringComparison.Ordinal) is >= 0 and var at
            ? sheet[at..sheet.IndexOf("\n}", at, StringComparison.Ordinal)]
            : throw new InvalidOperationException($"The style sheet has no '{start}'.");
        var wide = Block("@media (min-width: 861px) {");
        var still = Block("@media (min-width: 861px) and (prefers-reduced-motion: reduce) {");

        Assert.Matches(@"(?m)^\.shell \{[^}]*grid-template-columns: 320px minmax\(0, 1fr\)", sheet);
        Assert.Matches(@"\.shell \{ transition: grid-template-columns 0\.2s ease-out; \}", wide);
        Assert.Matches(@"\.shell\.folded \{ grid-template-columns: 53px minmax\(0, 1fr\); \}", wide);
        // Nothing in it is squeezed while it moves: it keeps its width and is cut off by the edge.
        Assert.Matches(@"\.side \{ overflow: hidden; \}", wide);
        Assert.Matches(@"\.side \.runs, \.side \.me \{ width: 319px; \}", wide);
        // Folded, the rows and the search are out of sight, and with that out of reach of Tab and of a screen reader, once the move ended.
        var folded = Regex.Match(wide, @"(?m)^\s*(?<for>\.shell\.folded [^{]*)\{(?<in>[^}]*visibility: hidden[^}]*)\}");
        Assert.True(folded.Success, "The folded list hides nothing.");
        Assert.Contains(".shell.folded .side .runs", folded.Groups["for"].Value);
        Assert.Contains(".shell.folded .side .finder", folded.Groups["for"].Value);
        // The search field opens to its height in 150 ms, and at once for who asked for less motion.
        Assert.Matches(@"(?m)^\.finder \{[^}]*height: 0;[^}]*transition: height 0\.15s ease-out; \}", sheet);
        Assert.Matches(@"@media \(prefers-reduced-motion: reduce\) \{ \.finder \{ transition: none; \} \}", sheet);
        Assert.Contains("visibility 0s 0.2s", folded.Groups["in"].Value);
        Assert.DoesNotMatch(@"\.(runs|finder|search|me)\b[^{}]*\{[^}]*display: none", wide);
        // Who asked for less motion gets the change at once.
        Assert.Matches(@"\.shell, [^{]*\.shell\.folded \.side \.runs[^{]*\{ transition: none; \}", still);
        Assert.Matches(@"@media \(prefers-reduced-motion: reduce\) \{ \.group h2 \.chevron::before \{ transition: none; \} \}", sheet);
    }

    [Fact]
    public async Task The_dot_of_the_machine_stays_in_its_row_and_only_the_dots_of_the_statistics_are_placed_by_hand()
    {
        var sheet = await _server.CreateClient().GetStringAsync("/app.css");
        var wide = sheet[..sheet.IndexOf("@media (max-width: 860px) {", StringComparison.Ordinal)];

        // A rule for every dot that takes it out of its row would move the dot of the machine to a corner of the list.
        foreach (Match rule in Regex.Matches(wide, @"(?m)^\.dot(\.\w+)?\s*\{(?<in>[^}]*)\}"))
        {
            Assert.DoesNotMatch(@"position:\s*(absolute|fixed)", rule.Groups["in"].Value);
        }

        Assert.Matches(@"(?m)^\.rows \.dot\s*\{[^}]*position:\s*absolute", wide);
    }

    [Fact]
    public async Task On_a_narrow_screen_the_opened_list_is_shown_above_what_dims_the_page_and_fields_have_text_a_phone_does_not_zoom_into()
    {
        var sheet = await _server.CreateClient().GetStringAsync("/app.css");
        var narrow = sheet[sheet.IndexOf("@media (max-width: 860px) {", StringComparison.Ordinal)..];
        string Rule(string selector) => Regex.Match(narrow, @"(?m)^\s*" + Regex.Escape(selector) + @"\s*\{(?<in>[^}]*)\}") is { Success: true } rule
            ? rule.Groups["in"].Value
            : throw new InvalidOperationException($"The narrow layout has no rule for '{selector}'.");
        int Layer(string selector) => int.Parse(Regex.Match(Rule(selector), @"z-index:\s*(?<at>\d+)").Groups["at"].Value, CultureInfo.InvariantCulture);

        // Closed, the list is out of sight and out of reach of Tab; opened, it is shown.
        Assert.Matches(@"visibility:\s*hidden;", Rule(".side"));
        Assert.Matches(@"visibility:\s*visible;", Rule(".shell.listing .side"));
        // From the back to the front: the bar, what dims the page behind the list, the list.
        Assert.True(Layer(".topbar") < Layer(".shell.listing .backdrop"), "What dims the page lies over the bar.");
        Assert.True(Layer(".shell.listing .backdrop") < Layer(".side"), "The list lies over what dims the page.");
        // Beside a popover of the bar the backdrop lies under the bar, so the bar's buttons stay to press.
        Assert.True(Layer(".backdrop") < Layer(".topbar"), "The bar lies over what closes a popover.");

        // 16 px and no less, for every field, also those that set a size of their own elsewhere.
        var fields = Regex.Match(narrow, @"(?m)^\s*(?<for>input, select, textarea[^{]*)\{\s*font-size:\s*(?<size>[\d.]+)px;");
        Assert.True(fields.Success);
        Assert.True(double.Parse(fields.Groups["size"].Value, CultureInfo.InvariantCulture) >= 16, $"Fields have text of {fields.Groups["size"].Value} px on a phone.");
        Assert.Equal(
            ["input", "select", "textarea", ".search input", ".choice .find input", ".prompt textarea", ".prompt input[type=text]"],
            fields.Groups["for"].Value.Split(',').Select(selector => selector.Trim()));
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
    /// <summary>
    /// The colours of the dark look and of the light one, as the look chosen on /machine gives them and
    /// as the system does: each is written once, as light-dark(light, dark), or as one colour for both.
    /// </summary>
    private static (Dictionary<string, (int R, int G, int B)> Dark, Dictionary<string, (int R, int G, int B)> Light) Looks(string sheet)
    {
        var root = Regex.Match(sheet, @"(?m)^:root\s*\{(?<in>[^}]*)\}").Groups["in"].Value;
        var both = Regex.Replace(root, @"light-dark\(\s*(#[0-9a-fA-F]{6})\s*,\s*(#[0-9a-fA-F]{6})\s*\)", "$1|$2");
        string One(int which) => Regex.Replace(both, @"(#[0-9a-fA-F]{6})\|(#[0-9a-fA-F]{6})", match => match.Groups[which].Value);
        return (Colours(One(2)), Colours(One(1)));
    }

    [Fact]
    public async Task The_rows_of_a_choice_keep_their_contrast_in_both_looks_and_are_a_finger_high_on_a_narrow_screen()
    {
        var sheet = await _server.CreateClient().GetStringAsync("/app.css");
        var (dark, light) = Looks(sheet);

        // The popover and its rows are drawn with these, and nothing else.
        Assert.Matches(@"\.choice \.pop \{[^}]*background: var\(--card\);[^}]*border: 1px solid var\(--border\);[^}]*color: var\(--text\);", sheet);
        Assert.Matches(@"\.choice li\[role=option\]:hover, \.choice li\.marked \{ background: var\(--hover\); \}", sheet);
        Assert.Matches(@"\.choice li small \{[^}]*color: var\(--muted\);", sheet);
        Assert.Matches(@"\.choice li \.mark \{[^}]*color: var\(--accent\);", sheet);

        foreach (var (look, colours) in new[] { ("dark", dark), ("light", light) })
        {
            foreach (var ground in new[] { "--card", "--hover" })
            {
                // 1.4.3: the name of a row and the line under it are text; the check is a picture (1.4.11).
                Assert.True(Contrast(colours["--text"], colours[ground]) >= 4.5, $"The name of a row on {ground} in the {look} look.");
                Assert.True(Contrast(colours["--muted"], colours[ground]) >= 4.5, $"The line under a row has {Contrast(colours["--muted"], colours[ground]):0.00}:1 on {ground} in the {look} look, and needs 4.5:1.");
                Assert.True(Contrast(colours["--accent"], colours[ground]) >= 3, $"The check of a row on {ground} in the {look} look.");
            }
        }

        var narrow = sheet[sheet.IndexOf("@media (max-width: 860px) {", StringComparison.Ordinal)..];
        Assert.Matches(@"\.choice \.pop \{ width: calc\(100vw - 16px\); \}", narrow);
        Assert.Matches(@"\.choice li\[role=option\] \{ min-height: 44px; \}", narrow);
    }

    [Fact]
    public async Task The_rows_of_the_projects_and_the_link_to_them_keep_their_contrast_in_both_looks_and_stand_in_one_column_on_a_narrow_screen()
    {
        var sheet = await _server.CreateClient().GetStringAsync("/app.css");
        var (dark, light) = Looks(sheet);

        // A row is drawn on its card with these, and nothing else: it has no ground of its own, and none on hover.
        Assert.Matches(@"(?m)^\.card \{ background: var\(--card\);", sheet);
        Assert.Matches(@"(?m)^\.project \.name \{ font: 600 15px/1\.3 var\(--mono\); color: var\(--text\);", sheet);
        Assert.Matches(@"(?m)^\.project \.from \{ color: var\(--muted\);[^}]*overflow-wrap: anywhere;", sheet);
        Assert.Matches(@"(?m)^\.project \.confirm p \{[^}]*color: var\(--soft\);", sheet);
        Assert.Matches(@"(?m)^\.add-project label \{[^}]*color: var\(--soft\);", sheet);
        Assert.DoesNotMatch(@"\.project(:hover)?\s*\{[^}]*background", sheet);
        Assert.DoesNotMatch(@"\.project[^{]*\{[^}]*(text-overflow|white-space: nowrap)", sheet);
        // The link of the frame: its picture in the colour of those beside it, on the ground of the list.
        Assert.Matches(@"(?m)^\.side \.top a \{[^}]*color: var\(--muted\);", sheet);
        Assert.Matches(@"(?m)^\.side \.top a:hover, \.side \.top a\[aria-current\] \{ color: var\(--text\); \}", sheet);
        Assert.Matches(@"(?m)^\.side \{ background: var\(--side\);", sheet);
        Assert.Matches(@"(?m)^\.side svg \{ width: 16px; height: 16px;", sheet);

        foreach (var (look, colours) in new[] { ("dark", dark), ("light", light) })
        {
            // 1.4.3: the name, the line under it, the question of a row and the labels of the form are text.
            foreach (var text in new[] { "--text", "--muted", "--soft" })
            {
                var has = Contrast(colours[text], colours["--card"]);
                Assert.True(has >= 4.5, $"{text} on a card has {has:0.00}:1 in the {look} look, and needs 4.5:1.");
            }

            // What happened is said under the list, on the page: muted, or as a fault.
            foreach (var said in new[] { "--muted", "--danger" })
            {
                var has = Contrast(colours[said], colours["--page"]);
                Assert.True(has >= 4.5, $"{said} on the page has {has:0.00}:1 in the {look} look, and needs 4.5:1.");
            }

            // 1.4.11: the picture of the link is what one sees of it.
            var picture = Contrast(colours["--muted"], colours["--side"]);
            Assert.True(picture >= 3, $"The picture of the link to the projects has {picture:0.00}:1 in the {look} look, and needs 3:1.");
            // 1.4.11: the outline of what has the focus, on the card and on the list.
            Assert.True(Contrast(colours["--accent"], colours["--card"]) >= 3 && Contrast(colours["--accent"], colours["--side"]) >= 3, $"The outline of the focus in the {look} look.");
        }

        Assert.Matches(@"a:focus-visible, input:focus-visible[^{]*\{\s*outline: 2px solid var\(--accent\);", sheet);

        // 1.4.10: on a narrow screen the buttons stand under the name and the fields below one another, and the link is a finger wide.
        var wide = sheet[..sheet.IndexOf("@media (max-width: 860px) {", StringComparison.Ordinal)];
        var narrow = sheet[sheet.IndexOf("@media (max-width: 860px) {", StringComparison.Ordinal)..];
        Assert.Matches(@"(?m)^\.project \{ display: grid; grid-template-columns: minmax\(0, 1fr\) auto;", wide);
        Assert.Matches(@"(?m)^\.add-project \.fields \{ display: grid; grid-template-columns: minmax\(0, 200px\) minmax\(0, 1fr\) auto;", wide);
        Assert.Matches(@"(?m)^\s+\.project \{ grid-template-columns: minmax\(0, 1fr\); \}", narrow);
        Assert.Matches(@"(?m)^\s+\.add-project \.fields \{ grid-template-columns: minmax\(0, 1fr\); \}", narrow);
        Assert.Matches(@"(?m)^\s+\.side \.top \.bare, \.side \.top a \{ width: 40px; height: 40px;", narrow);
    }

    [Fact]
    public async Task The_mark_of_a_joined_project_the_sentence_of_a_task_not_on_ones_machine_and_the_link_of_the_queue_keep_their_contrast_the_link_is_underlined_and_the_heading_wraps_on_a_narrow_screen()
    {
        var sheet = await _server.CreateClient().GetStringAsync("/app.css");
        var (dark, light) = Looks(sheet);

        // Drawn on their card with these, and nothing else.
        Assert.Matches(@"(?m)^\.project \.joined \{[^}]*border: 1px solid var\(--line\);[^}]*color: var\(--soft\);", sheet);
        Assert.Matches(@"(?m)^\.task \.not-here \{[^}]*color: var\(--muted\);", sheet);
        Assert.Matches(@"(?m)^\.queue h2 \{[^}]*color: var\(--soft\);", sheet);
        Assert.Matches(@"(?m)^\.queue h2 a:hover \{ color: var\(--text\); \}", sheet);
        Assert.DoesNotMatch(@"(?m)^\.(project \.joined|task \.not-here|queue h2 a)[^{]*\{[^}]*background", sheet);
        // 1.4.1: the link is told from the heading by its line, not by its colour alone; it has the outline of the focus of every link.
        Assert.Matches(@"(?m)^\.queue h2 a \{ color: inherit; text-decoration: underline;", sheet);
        Assert.Matches(@"a:focus-visible, input:focus-visible[^{]*\{\s*outline: 2px solid var\(--accent\);", sheet);
        // 1.4.10: on a narrow screen the heading with the names wraps inside its card, a long name without a space too, and the page is not moved sideways.
        var narrow = sheet[sheet.IndexOf("@media (max-width: 860px) {", StringComparison.Ordinal)..];
        Assert.Matches(@"(?m)^\s+\.queue h2 \{ flex: 1 1 auto; min-width: 0; \}", narrow);
        Assert.Matches(@"(?m)^\s+\.queue > header \{ flex-wrap: wrap; \}", narrow);
        Assert.Matches(@"(?m)^\.queue h2 a \{[^}]*overflow-wrap: anywhere;", sheet);

        foreach (var (look, colours) in new[] { ("dark", dark), ("light", light) })
        {
            // 1.4.3: the word "Joined", the heading with its link and the link under the pointer, and the muted sentence are text.
            foreach (var text in new[] { "--soft", "--text", "--muted" })
            {
                var has = Contrast(colours[text], colours["--card"]);
                Assert.True(has >= 4.5, $"{text} on a card has {has:0.00}:1 in the {look} look, and needs 4.5:1.");
            }

            Assert.True(Contrast(colours["--accent"], colours["--card"]) >= 3, $"The outline of the focus on a card in the {look} look.");
        }
    }

    [Fact]
    public async Task The_look_follows_the_system_unless_one_is_chosen_and_the_choice_is_on_the_page_before_its_sheet()
    {
        var http = _server.CreateClient();
        var sheet = await http.GetStringAsync("/app.css");

        // The system decides, and a look chosen overrules it; fields and scrollbars follow with it.
        Assert.Matches(@"(?m)^:root\s*\{\s*color-scheme: light dark;", sheet);
        Assert.Matches(@"(?m)^:root\[data-theme=""light""\] \{ color-scheme: light; \}", sheet);
        Assert.Matches(@"(?m)^:root\[data-theme=""dark""\] \{ color-scheme: dark; \}", sheet);
        // The light colours are written once: no second set of them for the system's light look.
        Assert.DoesNotContain("prefers-color-scheme", sheet);
        var (dark, light) = Looks(sheet);
        Assert.Equal(dark.Keys.Order(), light.Keys.Order());
        Assert.True(Contrast(dark["--text"], dark["--page"]) >= 7 && Contrast(light["--text"], light["--page"]) >= 7);
        // The light page is light, if not white: #f2f2f2 has 0.89.
        Assert.True(Luminance(dark["--page"]) < 0.05 && Luminance(light["--page"]) > 0.85);

        // What writes the choice to the page: one key of the browser, anything else counts as the system, and another tab follows.
        var script = await http.GetStringAsync("/theme.js");
        Assert.Contains("'cid.theme'", script);
        Assert.Contains("value === 'light' || value === 'dark' ? value : 'system'", script);
        Assert.Contains("setAttribute('data-theme'", script);
        Assert.Contains("removeAttribute('data-theme')", script);
        Assert.Contains("addEventListener('storage'", script);

        // It stands in the head before the sheet and blocks: no page paints the other look first.
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "ConsiderItDone.slnx"))) folder = Path.GetDirectoryName(folder) ?? throw new InvalidOperationException("The tests do not run from within the repository.");
        var frame = await File.ReadAllTextAsync(Path.Combine(folder, "src", "ConsiderItDone.Queue", "Components", "App.razor"));
        var head = frame[..frame.IndexOf("</head>", StringComparison.Ordinal)];
        var loaded = Regex.Match(head, @"<script src=""@Assets\[""theme\.js""\]""></script>");
        Assert.True(loaded.Success, "The head does not load theme.js as a script that blocks.");
        Assert.True(loaded.Index < head.IndexOf("rel=\"stylesheet\"", StringComparison.Ordinal), "theme.js comes after the sheet.");
    }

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
