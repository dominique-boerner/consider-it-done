using System.Text.RegularExpressions;

namespace ConsiderItDone.Tests;

/// <summary>
/// The documentation of this repository keeps its shape: a short README that leads to one document per
/// reader under docs/, and no relative link among them, or from CLAUDE.md, that leads nowhere. The check
/// is also run on a made-up folder with each fault in it, so that it is known to find them.
/// </summary>
public sealed class DocumentationTests : IDisposable
{
    private const int LongestReadme = 150;

    private static readonly string[] Documents =
    [
        "docs/pipeline.md", "docs/commands.md", "docs/configuration.md", "docs/web.md",
        "docs/server.md", "docs/meerkat.md", "docs/contributing.md",
    ];

    private static readonly Regex CodeSpan = new("`[^`]*`");
    private static readonly Regex InlineLink = new("""!?\[[^\]]*\]\(\s*<?([^)\s>]+)>?(\s+"[^"]*")?\s*\)""");
    private static readonly Regex ReferenceDefinition = new(@"^\s{0,3}\[[^\]]+\]:\s*(\S+)");
    private static readonly Regex Scheme = new("^[A-Za-z][A-Za-z0-9+.-]*:");
    private static readonly Regex Heading = new(@"^ {0,3}(#{1,6})\s+(.+?)\s*#*\s*$");
    private static readonly Regex NotOfASlug = new(@"[^\p{L}\p{Nd}\p{Mn}_\- ]");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void The_readme_is_short_links_to_every_document_and_no_link_of_the_documentation_leads_nowhere()
    {
        var faults = Faults(Repository());

        Assert.True(faults.Count == 0, string.Join('\n', faults));
    }

    [Fact]
    public void Every_document_begins_with_its_title_and_a_sentence_on_whom_it_is_for()
    {
        var root = Repository();

        foreach (var document in Documents)
        {
            var lines = File.ReadAllLines(Path.Combine(root, document)).Where(line => line.Trim().Length > 0).Take(2).ToArray();

            Assert.True(lines.Length == 2 && lines[0].StartsWith("# ", StringComparison.Ordinal) && lines[1].StartsWith("For ", StringComparison.Ordinal),
                $"{document} begins with neither a title nor, after it, a sentence that starts with \"For\"");
        }
    }

    [Fact]
    public void A_long_readme_a_missing_document_a_broken_link_and_a_missing_heading_are_each_named()
    {
        // Every document but docs/web.md. What must not be reported is in it too: a link to a heading that is
        // there twice, to the same file, to a folder and to the web, and broken links that are only code. A file
        // has more than one fault, a link is a reference, one is in a folder below docs/, one is in the wrong case.
        var readme = new List<string>
        {
            "# Made up",
            "",
            "[a](docs/pipeline.md) [b](docs/commands.md#commands) [c](docs/configuration.md) [d](docs/server.md) [e](docs/meerkat.md) [f](docs/contributing.md)",
            "[gone](docs/gone.md) and [the folder](docs) and [the web](https://example.invalid/nowhere.md) and [here](#made-up)",
            "[not on this page](#not-here)",
        };
        while (readme.Count < LongestReadme + 1) readme.Add("A line.");
        Write("README.md", [.. readme]);
        Write("CLAUDE.md", "See [what is lost](docs/lost.md) and [what is kept][kept] and [this too][lost].", "", "[kept]: docs/pipeline.md", "[lost]: docs/lost-too.md");
        Write("docs/pipeline.md", "# Pipeline", "", "## Same", "", "## Same", "", "## With `code`, and more");
        Write("docs/commands.md", "[x](pipeline.md#no-such-heading)", "", "## Commands");
        Write("docs/configuration.md", "[the second of two](pipeline.md#same-1) and [one with code](pipeline.md#with-code-and-more) and [up](../README.md#made-up)");
        Write("docs/server.md", "1. A step:", "", "   ```", "   [x](nowhere.md)", "   ```", "", "And `[y](nowhere.md)` as code.");
        Write("docs/meerkat.md", "# Meerkat", "", "[in the wrong case](Pipeline.md)");
        Write("docs/mockups/note.md", "[up](../pipeline.md) and [nowhere](../nowhere.md)");
        Write("docs/contributing.md", "# Contributing");

        var faults = Faults(_root);

        Assert.Equal(
            [
                "README.md has 151 lines, more than 150",
                "docs/web.md is missing",
                "README.md does not link to docs/web.md",
                "README.md:4 links to docs/gone.md, which is not there",
                "README.md:5 links to #not-here, which has no heading #not-here",
                "CLAUDE.md:1 links to docs/lost.md, which is not there",
                "CLAUDE.md:4 links to docs/lost-too.md, which is not there",
                "docs/commands.md:1 links to pipeline.md#no-such-heading, which has no heading #no-such-heading",
                "docs/meerkat.md:3 links to Pipeline.md, which is not there",
                "docs/mockups/note.md:1 links to ../nowhere.md, which is not there",
            ],
            faults);
    }

    [Fact]
    public void A_readme_of_150_lines_that_links_to_every_document_has_no_fault()
    {
        Complete(readmeLines: LongestReadme, without: null);

        Assert.Empty(Faults(_root));
    }

    [Theory]
    [InlineData("docs/pipeline.md")]
    [InlineData("docs/commands.md")]
    [InlineData("docs/configuration.md")]
    [InlineData("docs/web.md")]
    [InlineData("docs/server.md")]
    [InlineData("docs/meerkat.md")]
    [InlineData("docs/contributing.md")]
    public void Each_of_the_seven_documents_is_missed_where_it_is_not_there_and_the_readme_does_not_link_to_it(string document)
    {
        Complete(readmeLines: 10, without: document);

        Assert.Equal([$"{document} is missing", $"README.md does not link to {document}"], Faults(_root));
    }

    /// <summary>
    /// What is wrong with the documentation in a folder, one sentence each: a README that is too long or
    /// leaves a document out, a document that is missing, and every relative link in README.md, CLAUDE.md
    /// and the Markdown files under docs/ whose file or heading is not there. Links in code are no links.
    /// </summary>
    private static List<string> Faults(string root)
    {
        var faults = new List<string>();
        var readme = Path.Combine(root, "README.md");

        var length = File.ReadAllLines(readme).Length;
        if (length > LongestReadme) faults.Add($"README.md has {length} lines, more than {LongestReadme}");

        foreach (var document in Documents)
        {
            if (!Exists(root, Path.Combine(root, document))) faults.Add($"{document} is missing");
        }

        var linked = Links(readme).Select(link => Target(root, readme, link.Target).Path).ToHashSet(StringComparer.Ordinal);
        foreach (var document in Documents)
        {
            if (!linked.Contains(Path.GetFullPath(Path.Combine(root, document)))) faults.Add($"README.md does not link to {document}");
        }

        var files = new List<string> { readme };
        if (File.Exists(Path.Combine(root, "CLAUDE.md"))) files.Add(Path.Combine(root, "CLAUDE.md"));
        if (Directory.Exists(Path.Combine(root, "docs")))
        {
            files.AddRange(Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
        }

        var slugs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var name = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (var (line, link) in Links(file))
            {
                var (path, fragment) = Target(root, file, link);
                if (!Exists(root, path))
                {
                    faults.Add($"{name}:{line} links to {link}, which is not there");
                    continue;
                }

                if (fragment.Length == 0 || !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) continue;
                if (!slugs.TryGetValue(path, out var known)) slugs[path] = known = Slugs(path);
                if (!known.Contains(fragment)) faults.Add($"{name}:{line} links to {link}, which has no heading #{fragment}");
            }
        }

        return faults;
    }

    /// <summary>The relative links of a Markdown file with the line each is on. Links with a scheme lead out of the repository and are left out.</summary>
    private static List<(int Line, string Target)> Links(string file)
    {
        var links = new List<(int, string)>();
        foreach (var (number, text) in Prose(file))
        {
            var line = CodeSpan.Replace(text, "");
            var targets = InlineLink.Matches(line).Select(match => match.Groups[1].Value).ToList();
            if (ReferenceDefinition.Match(line) is { Success: true } definition) targets.Add(definition.Groups[1].Value);

            foreach (var target in targets)
            {
                if (Scheme.IsMatch(target) || target.StartsWith("//", StringComparison.Ordinal)) continue;
                links.Add((number, target));
            }
        }

        return links;
    }

    /// <summary>The lines of a Markdown file outside its fenced code blocks, numbered from 1.</summary>
    private static IEnumerable<(int Number, string Text)> Prose(string file)
    {
        var fenced = false;
        var number = 0;
        foreach (var text in File.ReadAllLines(file))
        {
            number++;
            var start = text.TrimStart();
            if (start.StartsWith("```", StringComparison.Ordinal) || start.StartsWith("~~~", StringComparison.Ordinal))
            {
                fenced = !fenced;
                continue;
            }

            if (!fenced) yield return (number, text);
        }
    }

    /// <summary>The full path a link in a file leads to, and the heading it names there, empty where it names none.</summary>
    private static (string Path, string Fragment) Target(string root, string file, string link)
    {
        var hash = link.IndexOf('#');
        var path = Uri.UnescapeDataString(hash < 0 ? link : link[..hash]);
        var fragment = hash < 0 ? "" : link[(hash + 1)..];

        if (path.Length == 0) return (Path.GetFullPath(file), fragment);
        var from = path.StartsWith('/') ? root : Path.GetDirectoryName(file)!;
        return (Path.GetFullPath(Path.Combine(from, path.TrimStart('/'))), fragment);
    }

    /// <summary>
    /// Whether a file or folder is there under the root, spelled as it is on disk: the tests run on Windows
    /// too, where a name in the wrong case is found, and the same link is broken where the page is read.
    /// </summary>
    private static bool Exists(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".") return true;
        if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar)[0] == "..") return File.Exists(path) || Directory.Exists(path);

        var folder = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Directory.Exists(folder)) return false;
            if (!Directory.EnumerateFileSystemEntries(folder).Any(entry => Path.GetFileName(entry) == segment)) return false;
            folder = Path.Combine(folder, segment);
        }

        return true;
    }

    /// <summary>The anchors of the headings of a Markdown file, as GitHub makes them: a heading that is there again gets -1, -2 and so on.</summary>
    private static HashSet<string> Slugs(string file)
    {
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (_, text) in Prose(file))
        {
            if (Heading.Match(text) is not { Success: true } heading) continue;

            var slug = NotOfASlug.Replace(heading.Groups[2].Value.Replace("`", "").ToLowerInvariant(), "").Replace(' ', '-');
            var times = seen.GetValueOrDefault(slug);
            seen[slug] = times + 1;
            slugs.Add(times == 0 ? slug : $"{slug}-{times}");
        }

        return slugs;
    }

    private static string Repository()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "ConsiderItDone.slnx"))) folder = Path.GetDirectoryName(folder)!;
        return folder;
    }

    /// <summary>A made-up folder with nothing wrong in it: a README of so many lines that links to every document, and the documents, but for the one named.</summary>
    private void Complete(int readmeLines, string? without)
    {
        string[] documents =
        [
            "docs/pipeline.md", "docs/commands.md", "docs/configuration.md", "docs/web.md",
            "docs/server.md", "docs/meerkat.md", "docs/contributing.md",
        ];
        var readme = new List<string> { "# Made up", "" };
        foreach (var document in documents.Where(document => document != without))
        {
            readme.Add($"[{document}]({document})");
            Write(document, "# A document");
        }

        while (readme.Count < readmeLines) readme.Add("A line.");
        Write("README.md", [.. readme]);
    }

    private void Write(string name, params string[] lines)
    {
        var file = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, string.Join('\n', lines));
    }
}
