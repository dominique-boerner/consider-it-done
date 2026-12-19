using System.Text;
using System.Text.Json.Nodes;

namespace ConsiderItDone.Queue;

/// <summary>An issue of JIRA, as much of it as a task needs.</summary>
/// <param name="Link">Where the issue is read in JIRA; null where the body does not say where JIRA is.</param>
public sealed record JiraIssue(string Key, string Title, string Text, string? Link);

/// <summary>
/// Reads the issue out of what JIRA sends: the body of a webhook, which holds it under "issue", or
/// what a rule of JIRA's automation sends with "Send web request", which holds it there or is the
/// issue itself. Nothing is ever sent back to JIRA.
/// </summary>
public static class Jira
{
    /// <summary>The issue in the body; null where it holds none with a key.</summary>
    public static JiraIssue? Read(JsonNode? body)
    {
        var issue = body?["issue"] as JsonObject ?? (body is JsonObject { } top && top["key"] is not null ? top : null);
        if (issue is null || Text(issue["key"]) is not { Length: > 0 } key) return null;

        var fields = issue["fields"] as JsonObject;
        var title = Text(fields?["summary"]) is { Length: > 0 } summary ? summary : key;
        return new JiraIssue(key, title, Description(fields?["description"]), Browse(Text(issue["self"]), key));
    }

    /// <summary>
    /// The description as text: wiki markup as it comes, where JIRA sends a string, and the text of
    /// a document in the Atlassian Document Format, block by block, where it sends one.
    /// </summary>
    public static string Description(JsonNode? description)
    {
        if (description is JsonValue) return Text(description) ?? "";
        if (description is not JsonObject document) return "";

        var blocks = new List<string>();
        Blocks(document, blocks, "");
        return string.Join("\n\n", blocks.Where(block => block.Trim().Length > 0)).Trim();
    }

    /// <summary>Where a person reads the issue: the address of JIRA, from the address of the issue in its API, and the key.</summary>
    private static string? Browse(string? self, string key) =>
        Uri.TryCreate(self, UriKind.Absolute, out var api) && api.Scheme is "http" or "https"
            ? $"{api.GetLeftPart(UriPartial.Authority)}/browse/{key}"
            : null;

    private static void Blocks(JsonObject node, List<string> blocks, string marker)
    {
        switch (Text(node["type"]))
        {
            case "paragraph" or "heading" or "codeBlock":
                blocks.Add(marker + Inline(node));
                return;
            case "bulletList":
                foreach (var item in Children(node)) Blocks(item, blocks, "- ");
                return;
            case "orderedList":
                var number = 1;
                foreach (var item in Children(node)) Blocks(item, blocks, $"{number++}. ");
                return;
            case "listItem":
                // The marker goes to the first block of the item; what follows in it belongs to it.
                foreach (var child in Children(node))
                {
                    Blocks(child, blocks, marker);
                    marker = "";
                }

                return;
            case "rule":
                blocks.Add("---");
                return;
            default:
                foreach (var child in Children(node)) Blocks(child, blocks, marker);
                return;
        }
    }

    /// <summary>The text of a block: its text nodes, and what stands for text, such as a mention or a link card.</summary>
    private static string Inline(JsonObject node)
    {
        var text = new StringBuilder();
        Walk(node);
        return text.ToString();

        void Walk(JsonObject current)
        {
            switch (Text(current["type"]))
            {
                case "text":
                    // As it stands: the space before a word in bold is in the text before it.
                    text.Append(current["text"] is JsonValue value && value.TryGetValue<string>(out var words) ? words : "");
                    return;
                case "hardBreak":
                    text.Append('\n');
                    return;
                case "mention" or "emoji" or "status" or "date":
                    text.Append(Text(current["attrs"]?["text"]) ?? Text(current["attrs"]?["shortName"]));
                    return;
                case "inlineCard" or "blockCard":
                    text.Append(Text(current["attrs"]?["url"]));
                    return;
            }

            foreach (var child in Children(current)) Walk(child);
        }
    }

    private static IEnumerable<JsonObject> Children(JsonObject node) =>
        (node["content"] as JsonArray ?? new JsonArray()).OfType<JsonObject>();

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text.Trim() : null;
}
