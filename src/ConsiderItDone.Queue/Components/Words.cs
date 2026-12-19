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
        var safe = WebUtility.HtmlEncode(text);
        safe = Code().Replace(safe, "<code>$1</code>");
        return Bold().Replace(safe, "<strong>$1</strong>");
    }

    [GeneratedRegex(@"^\s*(?:[-*]|\d+\.)\s+(.*)$")]
    private static partial Regex Item();

    [GeneratedRegex(@"^#{1,6}\s+(.*)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex Code();

    [GeneratedRegex(@"\*\*([^*]+)\*\*")]
    private static partial Regex Bold();
}
