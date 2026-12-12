using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConsiderItDone.Core;

/// <summary>
/// Settings of the pipeline. Read from <c>config.json</c> in the home folder, then from
/// <c>.cid.json</c> in the repository, which wins where both set a value.
/// </summary>
public sealed class CidConfig
{
    /// <summary>The Claude Code executable.</summary>
    public string ClaudePath { get; set; } = "claude";

    /// <summary>Model per stage ("analysis", "implementation", "review", "report"); a stage without one uses Claude Code's default.</summary>
    public Dictionary<string, string> Models { get; set; } = [];

    /// <summary>How often the reviewer may send the change back before the user is asked.</summary>
    public int MaxReviewRounds { get; set; } = 3;

    public string BranchPrefix { get; set; } = "cid/";
    public string Remote { get; set; } = "origin";
    public int AgentTimeoutMinutes { get; set; } = 60;

    /// <summary>
    /// What the implementer may do without anyone to ask, on top of editing files. The default
    /// lets it run any command, which it needs to build and test.
    /// </summary>
    public List<string> ImplementerAllowedTools { get; set; } = ["Bash", "PowerShell"];

    /// <summary>What the implementer may never do. Publishing stays with the user.</summary>
    public List<string> ImplementerDeniedTools { get; set; } =
        ["Bash(git push *)", "Bash(gh *)", "PowerShell(git push *)", "PowerShell(gh *)"];

    public string? ModelFor(string stage) => Models.TryGetValue(stage, out var model) && model.Length > 0 ? model : null;

    public static CidConfig Load(RunStore store, string? repoRoot)
    {
        var merged = new JsonObject();
        Overlay(merged, store.ConfigPath);
        if (repoRoot is not null) Overlay(merged, Path.Combine(repoRoot, ".cid.json"));
        return merged.Deserialize<CidConfig>(Json.Indented) ?? new CidConfig();
    }

    private static void Overlay(JsonObject target, string path)
    {
        if (!File.Exists(path)) return;
        JsonObject source;
        try
        {
            source = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject ?? throw new JsonException("not an object");
        }
        catch (JsonException e)
        {
            throw new PipelineException($"{path} is not valid JSON: {e.Message}");
        }

        foreach (var (key, value) in source)
        {
            // Models merge per stage; everything else is replaced as a whole.
            if (value is JsonObject inner && target[key] is JsonObject existing)
            {
                foreach (var (innerKey, innerValue) in inner) existing[innerKey] = innerValue?.DeepClone();
            }
            else
            {
                target[key] = value?.DeepClone();
            }
        }
    }
}
