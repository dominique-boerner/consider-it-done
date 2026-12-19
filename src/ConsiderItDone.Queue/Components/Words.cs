using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;

namespace ConsiderItDone.Queue.Components;

/// <summary>
/// What an agent or a person wrote, as markup for a page: everything in it is text, made safe
/// first, and only then the little of Markdown the agents use is given its looks (code, bold,
/// headings, lists). Nothing in a text becomes a link or an element of its own.
/// </summary>
public static partial class Words
{
    public static MarkupString Of(string? text)
    {
        var markup = new StringBuilder();
        var code = false;
        var list = false;
        foreach (var raw in (text ?? "").ReplaceLineEndings("\n").Trim('\n').Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (list) (list, _) = (false, markup.Append("</ul>"));
                markup.Append(code ? "</code></pre>" : "<pre><code>");
                code = !code;
                continue;
            }

            if (code)
            {
                markup.Append(WebUtility.HtmlEncode(raw)).Append('\n');
                continue;
            }

            var item = Item().Match(line);
            if (item.Success != list) markup.Append(item.Success ? "<ul>" : "</ul>");
            list = item.Success;
            if (item.Success) markup.Append("<li>").Append(Inline(item.Groups[1].Value)).Append("</li>");
            else if (Heading().Match(line) is { Success: true } heading) markup.Append("<p class=\"h\">").Append(Inline(heading.Groups[1].Value)).Append("</p>");
            else if (line.Length == 0) markup.Append("<p class=\"gap\"></p>");
            else markup.Append("<p>").Append(Inline(line)).Append("</p>");
        }

        if (code) markup.Append("</code></pre>");
        if (list) markup.Append("</ul>");
        return new MarkupString(markup.ToString());
    }

    private static string Inline(string text)
    {
        // What stands between backticks is code, and stays as written: an address in it is no link.
        var parts = Code().Split(WebUtility.HtmlEncode(text));
        var markup = new StringBuilder();
        for (var at = 0; at < parts.Length; at++)
        {
            if (at % 2 == 1) markup.Append("<code>").Append(parts[at]).Append("</code>");
            else markup.Append(Bold().Replace(Address().Replace(parts[at], Linked), "<strong>$1</strong>"));
        }

        return markup.ToString();
    }

    /// <summary>
    /// An address of the web as a link that opens beside the page. Of a pull or merge request the
    /// repository and its number are enough to read: "shop/pull/53".
    /// </summary>
    private static string Linked(Match address)
    {
        var encoded = address.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')');
        var rest = address.Value[encoded.Length..];
        if (RunLines.Link(WebUtility.HtmlDecode(encoded)) is not { } link) return address.Value;
        var shown = Request().Match(encoded) is { Success: true } request ? $"{request.Groups[1].Value}/{request.Groups[2].Value}/{request.Groups[3].Value}" : Scheme().Replace(encoded, "");
        return $"<a href=\"{WebUtility.HtmlEncode(link)}\" target=\"_blank\" rel=\"noopener noreferrer\">{shown}</a>{rest}";
    }

    [GeneratedRegex(@"https?://[^\s<>]+")]
    private static partial Regex Address();

    [GeneratedRegex(@"^https?://")]
    private static partial Regex Scheme();

    [GeneratedRegex(@"/([^/]+)/(?:-/)?(pull|merge_requests)/(\d+)/?$")]
    private static partial Regex Request();

    [GeneratedRegex(@"^\s*(?:[-*]|\d+\.)\s+(.*)$")]
    private static partial Regex Item();

    [GeneratedRegex(@"^#{1,6}\s+(.*)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex Code();

    [GeneratedRegex(@"\*\*([^*]+)\*\*")]
    private static partial Regex Bold();
}
