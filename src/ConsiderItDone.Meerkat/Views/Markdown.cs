using System.Text;
using System.Text.RegularExpressions;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>A piece of a line: plain, strong, or code.</summary>
public sealed record Span(string Text, bool IsCode = false, bool IsStrong = false);

public enum BlockKind { Paragraph, Heading, Item, Code }

/// <summary>A paragraph, a heading, an item of a list with its marker, or a block of code.</summary>
public sealed record Block(BlockKind Kind, IReadOnlyList<Span> Spans, string Marker = "", int Depth = 0, string Code = "");

/// <summary>
/// The Markdown the agents write, as far as a chat shows it: paragraphs, headings, lists, code
/// and the emphasis within a line. A line break within a paragraph is kept, as agents mean it.
/// </summary>
public static partial class Markdown
{
    public static IReadOnlyList<Block> Parse(string? text)
    {
        var blocks = new List<Block>();
        var lines = (text ?? "").ReplaceLineEndings("\n").Split('\n');
        var buffer = new StringBuilder();
        BlockKind? open = null;
        var marker = "";
        var depth = 0;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                Flush();
                var code = new List<string>();
                for (i++; i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal); i++) code.Add(lines[i]);
                blocks.Add(new Block(BlockKind.Code, [], Code: string.Join('\n', code).TrimEnd()));
                continue;
            }

            if (trimmed.Length == 0)
            {
                Flush();
                continue;
            }

            if (Heading().Match(trimmed) is { Success: true } heading)
            {
                Flush();
                blocks.Add(new Block(BlockKind.Heading, Spans(heading.Groups[1].Value.Trim())));
                continue;
            }

            if (Item().Match(line) is { Success: true } item)
            {
                Flush();
                open = BlockKind.Item;
                var given = item.Groups[2].Value;
                marker = char.IsDigit(given[0]) ? given.TrimEnd(')', '.') + "." : "•";
                depth = Math.Min(item.Groups[1].Value.Replace("\t", "    ").Length / 2, 3);
                buffer.Append(item.Groups[3].Value.Trim());
                continue;
            }

            if (open is null)
            {
                open = BlockKind.Paragraph;
                marker = "";
                depth = 0;
            }
            else
            {
                buffer.Append('\n');
            }

            buffer.Append(trimmed);
        }

        Flush();
        return blocks;

        void Flush()
        {
            if (open is { } kind && buffer.Length > 0) blocks.Add(new Block(kind, Spans(buffer.ToString()), marker, depth));
            buffer.Clear();
            open = null;
        }
    }

    /// <summary>A line taken apart into plain text, strong text and code. What is not closed stays as it is.</summary>
    public static IReadOnlyList<Span> Spans(string text, bool strong = false)
    {
        var spans = new List<Span>();
        var plain = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                var ticks = 1;
                while (i + ticks < text.Length && text[i + ticks] == '`') ticks++;
                var close = text.IndexOf(new string('`', ticks), i + ticks, StringComparison.Ordinal);
                if (close > i + ticks)
                {
                    Plain();
                    spans.Add(new Span(text[(i + ticks)..close].Trim(), IsCode: true));
                    i = close + ticks;
                    continue;
                }

                plain.Append(text, i, ticks);
                i += ticks;
                continue;
            }

            if (!strong && text[i] == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var close = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    Plain();
                    spans.AddRange(Spans(text[(i + 2)..close], strong: true));
                    i = close + 2;
                    continue;
                }
            }

            if (text[i] == '[' && Link().Match(text, i) is { Success: true } link && link.Index == i)
            {
                plain.Append(link.Groups[1].Value);
                i += link.Length;
                continue;
            }

            plain.Append(text[i]);
            i++;
        }

        Plain();
        return spans;

        void Plain()
        {
            if (plain.Length > 0) spans.Add(new Span(plain.ToString(), IsStrong: strong));
            plain.Clear();
        }
    }

    [GeneratedRegex(@"^#{1,6}\s+(.*)$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^(\s*)([-*•+]|\d+[.)])\s+(.*)$")]
    private static partial Regex Item();

    [GeneratedRegex(@"\[([^\]\n]+)\]\(([^)\s]+)\)")]
    private static partial Regex Link();
}
