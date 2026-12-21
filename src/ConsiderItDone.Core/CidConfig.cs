using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConsiderItDone.Core;

/// <summary>
/// Settings of the pipeline. Read from <c>config.json</c> in the home folder, then from
/// <c>.cid.json</c> in the repository, which wins where both set a value. What only the user can
/// say, such as <see cref="ApproveAllKey"/> and the queue, the repository's file does not.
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
    /// request. What the implementer changes then is reviewed once more, narrowly: only that
    /// diff, against the findings it answers. Blocking findings of that review go back to the
    /// implementer as in any round, and count against <see cref="MaxReviewRounds"/>; its minor
    /// ones go to the pull request.
    /// </summary>
    public bool FixMinorFindings { get; set; } = true;

    /// <summary>
    /// Whether a second reviewer looks at every round of the whole change for failure paths, races
    /// and stale state, beside the general one. Its findings join the round's, each with the
    /// scenario that proves it. A repository whose changes have nothing of the kind can turn it off.
    /// </summary>
    public bool FailureReview { get; set; } = true;

    /// <summary>
    /// The scanners of the repository, such as <c>dotnet list package --vulnerable --include-transitive</c>
    /// or <c>npm audit --omit=dev</c>: run in the worktree before each round of the review of the
    /// whole change, their output goes to the reviewer and what ran to the pull request.
    /// </summary>
    public List<string> SecurityCommands { get; set; } = [];

    /// <summary>
    /// Whether the pictures the agents looked at go into the pull request. Pictures can show what
    /// should not be there, such as data on a screen; Meerkat shows them either way.
    /// </summary>
    public bool PrPictures { get; set; } = true;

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
    /// The command that runs the whole test suite, such as <c>dotnet test -c Release</c>. Where it is
    /// set, cid runs it itself once the review has ended and before the report, with no agent
    /// waiting on it, and a fix round runs only the tests near its fixes. Empty: the implementer
    /// runs the whole suite in every round, as before.
    /// </summary>
    public string TestCommand { get; set; } = "";

    /// <summary>
    /// How the tests that failed are read from what <see cref="TestCommand"/> wrote: a regular
    /// expression whose first group is the name of one. With <see cref="TestAgain"/>, a suite that
    /// failed is not run again as a whole, only what failed in it.
    /// </summary>
    public string TestFailed { get; set; } = "";

    /// <summary>
    /// The command that runs only some tests, for the second try of a suite that failed:
    /// <c>{tests}</c> stands for the names <see cref="TestFailed"/> found, joined by
    /// <see cref="TestAgainJoin"/>. Such as <c>dotnet test --filter "FullyQualifiedName~{tests}"</c>.
    /// </summary>
    public string TestAgain { get; set; } = "";

    /// <summary>What stands between two names in <see cref="TestAgain"/>: a blank where nothing is set.</summary>
    public string TestAgainJoin { get; set; } = " ";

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
    /// The built-in tools the implementer has at all. Claude Code describes every tool it offers
    /// in every step, and its full set costs about twice the context of this one. An empty list
    /// leaves Claude Code's full set, with subagents, the web and the rest.
    /// </summary>
    public List<string> ImplementerTools { get; set; } = OperatingSystem.IsWindows()
        ? ["Read", "Grep", "Glob", "Edit", "Write", "Bash", "PowerShell"]
        : ["Read", "Grep", "Glob", "Edit", "Write", "Bash"];

    /// <summary>
    /// What the implementer may do without asking, on top of what the settings of Claude Code
    /// allow. Empty by default: what runs unasked is for those settings to say, the user's, the
    /// repository's and the organization's, and what they leave open is asked of the user.
    /// </summary>
    public List<string> ImplementerAllowedTools { get; set; } = [];

    /// <summary>
    /// The key that says whether cid answers yes to everything an agent asks leave for, in place of
    /// the user: every command, every file outside the worktree. What is refused stays refused,
    /// such as publishing for the implementer, and the questions of the analyst, the plan and the
    /// pull request are still the user's. Only the configuration of the user can say so, never the
    /// <c>.cid.json</c> of a repository: a repository cannot allow itself everything. It is not part
    /// of a loaded configuration but read anew with every question (<see cref="ApprovesAll"/>), so
    /// turning it on or off holds at once, also for runs at work.
    /// </summary>
    public const string ApproveAllKey = "approve_all";

    /// <summary>What the implementer may never do. Publishing stays with the user.</summary>
    public List<string> ImplementerDeniedTools { get; set; } =
        ["Bash(git push *)", "Bash(gh *)", "Bash(glab *)", "PowerShell(git push *)", "PowerShell(gh *)", "PowerShell(glab *)"];

    /// <summary>
    /// The GitLab servers of one's own, by their host, such as <c>gitlab.example.com</c>: a
    /// repository whose remote is on one of them gets merge requests, through glab. gitlab.com
    /// needs no entry. It only says which tool speaks to the host of the remote, never which host.
    /// </summary>
    public List<string> GitlabHosts { get; set; } = [];

    /// <summary>
    /// Where the repository is hosted, where the address of its remote does not tell: "github" or
    /// "gitlab". Empty goes by the address and <see cref="GitlabHosts"/>.
    /// </summary>
    public string Forge { get; set; } = "";

    /// <summary>
    /// The address of the queue the user takes tasks from, such as <c>https://queue.example.com</c>;
    /// empty for none. Only the configuration of the user can name it, as with
    /// <see cref="QueueToken"/>: a repository that could would have the token sent where it likes.
    /// </summary>
    public string QueueUrl { get; set; } = "";

    /// <summary>The token the queue was started with, sent along with every request to it. Only the configuration of the user can say it.</summary>
    public string QueueToken { get; set; } = "";

    public const string QueueUrlKey = "queue_url";
    public const string QueueTokenKey = "queue_token";

    /// <summary>
    /// What only the configuration of the user can say, and the <c>.cid.json</c> of a repository
    /// never: in any case of its letters, since the keys are read so.
    /// </summary>
    private static readonly HashSet<string> UsersOwn = new(StringComparer.OrdinalIgnoreCase) { ApproveAllKey, QueueUrlKey, QueueTokenKey };

    public string? ModelFor(string stage) =>
        Models.TryGetValue(stage, out var model) ? (model.Length > 0 ? model : null) : DefaultModels.GetValueOrDefault(stage);

    public static CidConfig Load(RunStore store, string? repoRoot)
    {
        var merged = new JsonObject();
        Overlay(merged, store.ConfigPath);
        var users = merged.Deserialize<UsersQueue>(Json.Indented) ?? new UsersQueue();
        if (repoRoot is not null) Overlay(merged, Path.Combine(repoRoot, ".cid.json"), except: UsersOwn);
        var config = merged.Deserialize<CidConfig>(Json.Indented) ?? new CidConfig();

        // A key set to null says nothing, as one that is left out.
        config.Forge ??= "";
        config.GitlabHosts ??= [];

        // From the user's file alone, however a repository writes the keys: where the token goes is the user's to say.
        config.QueueUrl = users.QueueUrl;
        config.QueueToken = users.QueueToken;
        return config;
    }

    /// <summary>The queue as the configuration of the user names it.</summary>
    private sealed class UsersQueue
    {
        public string QueueUrl { get; set; } = "";
        public string QueueToken { get; set; } = "";
    }

    /// <summary>
    /// Whether the user's configuration says to allow everything an agent asks leave for, as it
    /// says right now. A file that cannot be read allows nothing.
    /// </summary>
    public static bool ApprovesAll(RunStore store)
    {
        try
        {
            return Read(store.ConfigPath)?[ApproveAllKey]?.GetValue<bool>() == true;
        }
        catch (Exception e) when (e is PipelineException or InvalidOperationException or FormatException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Sets one key of the user's configuration, such as <see cref="ApproveAllKey"/> or
    /// <see cref="QueueUrlKey"/>, and keeps everything else in it. Null takes the key out.
    /// </summary>
    /// <exception cref="PipelineException">The configuration is there and cannot be read: it is not written over.</exception>
    public static void SetForUser(RunStore store, string key, JsonNode? value)
    {
        var config = Read(store.ConfigPath) ?? new JsonObject();
        if (value is null) config.Remove(key);
        else config[key] = value;
        Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
        File.WriteAllText(store.ConfigPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    /// <summary>The texts a list under one key of the user's configuration holds; none where there is no such list, or where the file cannot be read.</summary>
    public static IReadOnlyList<string> ListForUser(RunStore store, string key)
    {
        try
        {
            return Read(store.ConfigPath)?[key] is JsonArray list
                ? [.. list.OfType<JsonValue>().Select(item => item.TryGetValue<string>(out var text) ? text : null).OfType<string>()]
                : [];
        }
        catch (PipelineException)
        {
            return [];
        }
    }

    /// <summary>The text one key of the user's configuration holds; empty where it holds none, or where the file cannot be read.</summary>
    public static string ForUser(RunStore store, string key)
    {
        try
        {
            return Read(store.ConfigPath)?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        }
        catch (PipelineException)
        {
            return "";
        }
    }

    private static JsonObject? Read(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) as JsonObject ?? throw new JsonException("not an object");
        }
        catch (JsonException e)
        {
            throw new PipelineException($"{path} is not valid JSON: {e.Message}");
        }
    }

    private static void Overlay(JsonObject target, string path, IReadOnlySet<string>? except = null)
    {
        if (Read(path) is not { } source) return;
        foreach (var (key, value) in source)
        {
            if (except?.Contains(key) == true) continue;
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
