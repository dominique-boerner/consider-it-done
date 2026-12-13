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

    /// <summary>
    /// Model per stage ("analysis", "implementation", "mutation", "review", "report"). A stage that is not
    /// named here gets its entry of <see cref="DefaultModels"/>, or else the default of Claude
    /// Code; an empty name asks for the default of Claude Code outright.
    /// </summary>
    public Dictionary<string, string> Models { get; set; } = [];

    /// <summary>
    /// What a stage runs on when the user did not say. The reporter sums up
    /// what the journal holds, for which a small model does. The analyst reads much and decides what
    /// everybody after it builds on: a model below the largest, but not a small one. Both are where much of the cost
    /// of a run went. Writing the code and judging it stay with the model the user works with.
    /// </summary>
    public static IReadOnlyDictionary<string, string> DefaultModels { get; } = new Dictionary<string, string>
    {
        ["analysis"] = "opus",
        ["mutation"] = "opus",
        ["report"] = "sonnet",
    };

    /// <summary>How often the reviewer may send the change back before the user is asked.</summary>
    public int MaxReviewRounds { get; set; } = 3;

    /// <summary>
    /// Whether findings that do not block still go to the implementer, once, when the review has
    /// passed. A finding with a remedy is cheaper fixed than handed to the user in the pull
    /// request. What the implementer changes then is not reviewed again, and the report says so.
    /// </summary>
    public bool FixMinorFindings { get; set; } = true;

    /// <summary>
    /// The language the agents write in for the user: questions, the plan, what goes into the
    /// journal, and the pull request text. A name such as "German" or "Deutsch". Empty leaves it
    /// to the settings of Claude Code and, for the pull request, to the commit history. Commit
    /// messages follow the commit history either way.
    /// </summary>
    public string Language { get; set; } = "";

    /// <summary>
    /// Whether a run looks for faults its tests would not notice, and how: "off", "estimated" (an
    /// agent reads the tests and says; nothing is run) or "measured" (each fault is put in place
    /// and its tests are run, which needs <see cref="MutationTest"/>). What the tests miss goes to
    /// the implementer with the findings of the review.
    /// </summary>
    public string Mutation { get; set; } = MutationMode.Off;

    /// <summary>How many faults are tried at most in a run.</summary>
    public int MutationLimit { get; set; } = 10;

    /// <summary>
    /// The command that runs one test, for "measured": a line for the shell, run in the root of the
    /// repository, that ends with 0 where the test passes. <c>{test}</c> stands for what selects
    /// the test, <c>{file}</c> for its file, <c>{module}</c> for the folder of the module it lies
    /// in. Such as <c>./gradlew -p {module} test --tests {test}</c>.
    /// </summary>
    public string MutationTest { get; set; } = "";

    /// <summary>
    /// A command run before <see cref="MutationTest"/>, with the same placeholders. A fault with
    /// which it fails does not build and counts for nothing; without it, such a fault looks like
    /// one the tests noticed.
    /// </summary>
    public string MutationBuild { get; set; } = "";

    /// <summary>How long one such command may take. A test that does not end with a fault in place has noticed it.</summary>
    public int MutationTimeoutMinutes { get; set; } = 10;

    public string BranchPrefix { get; set; } = "cid/";
    public string Remote { get; set; } = "origin";
    public int AgentTimeoutMinutes { get; set; } = 60;

    /// <summary>
    /// Whether the agents get the connectors (MCP servers) of the user's Claude Code. Off, because
    /// no stage needs one and they cost: they connect while the agent already works, which makes it
    /// read its whole session anew at full price, with every call.
    /// </summary>
    public bool AgentConnectors { get; set; }

    /// <summary>
    /// Whether the user is asked before an agent changes a file or runs a command, as Claude Code
    /// asks at a terminal. Off, the implementer edits and runs what it is allowed to and is refused
    /// the rest. For where nothing may be allowed in advance.
    /// </summary>
    public bool AskPermission { get; set; }

    /// <summary>
    /// The built-in tools the implementer has at all. Claude Code describes every tool it offers
    /// in every step, and its full set costs about twice the context of this one. An empty list
    /// leaves Claude Code's full set, with subagents, the web and the rest.
    /// </summary>
    public List<string> ImplementerTools { get; set; } = OperatingSystem.IsWindows()
        ? ["Read", "Grep", "Glob", "Edit", "Write", "Bash", "PowerShell"]
        : ["Read", "Grep", "Glob", "Edit", "Write", "Bash"];

    /// <summary>
    /// What the implementer may do without anyone to ask, on top of editing files. The default
    /// lets it run any command, which it needs to build and test.
    /// </summary>
    public List<string> ImplementerAllowedTools { get; set; } = ["Bash", "PowerShell"];

    /// <summary>What the implementer may never do. Publishing stays with the user.</summary>
    public List<string> ImplementerDeniedTools { get; set; } =
        ["Bash(git push *)", "Bash(gh *)", "PowerShell(git push *)", "PowerShell(gh *)"];

    public string? ModelFor(string stage) =>
        Models.TryGetValue(stage, out var model) ? (model.Length > 0 ? model : null) : DefaultModels.GetValueOrDefault(stage);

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
