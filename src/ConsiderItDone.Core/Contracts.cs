namespace ConsiderItDone.Core;

// What the agents hand back. Each class has a JSON schema below that Claude Code enforces,
// so the pipeline never has to guess a result out of prose.

public sealed class AnalysisQuestion
{
    public string Question { get; set; } = "";
    public string Why { get; set; } = "";
    public List<string> Options { get; set; } = [];
}

/// <summary>
/// What the analyst returns. One part is for the user, who approves it: the understanding, the
/// decisions, the plan and the assumptions that change what they get, a few lines each. The other is
/// for the implementer: the notes and the files, as detailed as the task needs, shown to the user
/// only when they open it.
/// </summary>
public sealed class AnalysisResult
{
    public string Understanding { get; set; } = "";
    public List<AnalysisQuestion> Questions { get; set; } = [];

    /// <summary>
    /// The choices where another way was possible and the user might want it, each with the
    /// alternative, such as "Keeps the tasks in one SQLite file, not one JSON file per task".
    /// Empty in the analysis of an older run.
    /// </summary>
    public List<string> Decisions { get; set; } = [];

    /// <summary>What changes for the user or the system, a sentence a step; the detail is in <see cref="Notes"/>.</summary>
    public List<string> Plan { get; set; } = [];

    /// <summary>
    /// What someone from outside could do with the change, where it touches a boundary of trust: T1,
    /// T2 and so on, in this order, each with the protection and the test that shows it holds.
    /// Empty where the change touches none, and in the analysis of an older run.
    /// </summary>
    public List<Threat> Threats { get; set; } = [];

    /// <summary>
    /// The criteria of WCAG 2.1 AA a change to a user interface affects, each with how it is
    /// checked: W1, W2 and so on, in this order. Empty where the change touches no user interface,
    /// and in the analysis of an older run.
    /// </summary>
    public List<string> Accessibility { get; set; } = [];

    /// <summary>
    /// Code the change touches that runs often or on much data, each with how often or on how
    /// much: H1, H2 and so on, in this order. Empty as a rule, and in the analysis of an older run.
    /// </summary>
    public List<string> HotPaths { get; set; } = [];

    /// <summary>
    /// The requirements as criteria that can be checked from outside, "When …, then …": A1, A2 and so
    /// on, in this order. Each is to be proven by a test through the outermost layer the tests reach.
    /// Empty in the analysis of an older run, and where the task asks for an answer.
    /// </summary>
    public List<string> Acceptance { get; set; } = [];

    /// <summary>What the analyst takes for granted that changes what the user gets; the others are in <see cref="Notes"/>.</summary>
    public List<string> Assumptions { get; set; } = [];
    public List<string> OutOfScope { get; set; } = [];

    /// <summary>
    /// For the implementer: files, types, methods and how to go about each step, and what the analyst
    /// takes for granted beyond <see cref="Assumptions"/>. Empty in the analysis of an older run, whose
    /// plan holds that detail.
    /// </summary>
    public List<string> Notes { get; set; } = [];

    /// <summary>The files the analyst read that the work turns on, each with what is found there, so that the implementer does not search again.</summary>
    public List<string> Files { get; set; } = [];

    /// <summary>
    /// Where this task meets another run at work in the same repository: the run, what both change,
    /// and what follows for the order. Empty as a rule.
    /// </summary>
    public List<string> Overlaps { get; set; } = [];

    /// <summary>
    /// The existing patterns the plan follows: each with where it is taken from and whether it still fits,
    /// so that following one is a decision the user sees and can veto.
    /// </summary>
    public List<string> Patterns { get; set; } = [];

    /// <summary>
    /// Where the plan extends code that has outgrown its place, and what the analyst proposes: a small split
    /// in this change, which is then a step of the plan, or a task of its own afterwards. Empty as a rule.
    /// </summary>
    public List<string> Structure { get; set; } = [];

    /// <summary>Why the task should not be worked in this run at all, such as a checkout that lacks what the task builds on. Empty as a rule.</summary>
    public string Blocker { get; set; } = "";

    /// <summary>
    /// The answer, where the task asks for one rather than for a change: to explain, analyse or
    /// find something out. It is then the result of the run, and nothing is built. Empty as a rule.
    /// </summary>
    public string Answer { get; set; } = "";
}

/// <summary>A threat to a change, as threat modeling asks it: what is worth protecting, and what guards it.</summary>
public sealed class Threat
{
    /// <summary>What is worth protecting: a token, data, the machine the code runs on.</summary>
    public string Asset { get; set; } = "";

    /// <summary>Where something comes in that cannot be trusted: a request, a file, an argument, text others wrote.</summary>
    public string Entry { get; set; } = "";

    /// <summary>What someone could do with it.</summary>
    public string Attack { get; set; } = "";

    public string Protection { get; set; } = "";

    /// <summary>The test that tries the attack and shows that the protection holds.</summary>
    public string Test { get; set; } = "";
}

/// <summary>The test that proves an acceptance criterion or guards against a threat, or why none can.</summary>
public sealed class AcceptanceTest
{
    /// <summary>The criterion, the threat or the hot path by its name in the requirements, such as A1, T1, W1 or H1.</summary>
    public string Criterion { get; set; } = "";

    /// <summary>The test: its file from the root of the repository and its name. Empty where there is none.</summary>
    public string Test { get; set; } = "";

    /// <summary>Why no test can prove it, such as that it needs a real Claude Code. Empty where there is a test.</summary>
    public string Untested { get; set; } = "";
}

/// <summary>A time measured on a hot path, on the base commit of the run and with the change, on the same machine and data.</summary>
public sealed class Measurement
{
    /// <summary>What was measured, such as "listing 1000 tasks".</summary>
    public string What { get; set; } = "";

    public string Before { get; set; } = "";
    public string After { get; set; } = "";

    /// <summary>How it was measured: the command or the test, how often, on what data.</summary>
    public string How { get; set; } = "";
}

public sealed class ImplementationResult
{
    public string Summary { get; set; } = "";
    public string CommitMessage { get; set; } = "";
    public List<string> Assumptions { get; set; } = [];
    public List<string> Decisions { get; set; } = [];
    public List<string> Deviations { get; set; } = [];
    public string Verification { get; set; } = "";

    /// <summary>For each acceptance criterion of the requirements, the test that proves it, or why none can.</summary>
    public List<AcceptanceTest> AcceptanceTests { get; set; } = [];

    /// <summary>For each hot path of the requirements, the time before and after the change.</summary>
    public List<Measurement> Measurements { get; set; } = [];

    /// <summary>
    /// What the implementer tried itself in the worktree as a user of the change would, after building
    /// and testing: a server called over HTTP, a command run, a page rendered and looked at. Each entry
    /// is what it ran and what it saw. Empty where the change cannot be tried that way.
    /// </summary>
    public List<string> Tried { get; set; } = [];

    /// <summary>
    /// The lines of new code of a user interface that the implementer broke by hand, one at a time,
    /// where it was asked to. Each entry is the place, what it changed the line to, and the test that
    /// failed with it or the one added because none did. Empty where it was not asked.
    /// </summary>
    public List<string> BrokenByHand { get; set; } = [];

    /// <summary>
    /// What only a person can try by hand, because the implementer could not: where to go, what to do,
    /// what to see, and why it needs a person. Its name is older than that meaning, which was every way
    /// to try the change, and stays so that the <c>implementation.json</c> of older runs is still read.
    /// </summary>
    public List<string> HowToTest { get; set; } = [];
    public List<string> OpenIssues { get; set; } = [];

    /// <summary>What the implementer stopped to ask the user, where the code contradicts the requirements and nothing settles it. Null as a rule.</summary>
    public AnalysisQuestion? Question { get; set; }
}

public sealed class FindingResponse
{
    public string FindingId { get; set; } = "";

    /// <summary>"fixed" or "rejected".</summary>
    public string Action { get; set; } = "";
    public string Note { get; set; } = "";

    /// <summary>
    /// For what the user asked: "correction" where it fixes what the run did wrong or left out of
    /// what was agreed, "wish" where it asks for more than that. Empty for a finding, and where the
    /// implementer did not say.
    /// </summary>
    public string Kind { get; set; } = "";

    /// <summary>
    /// For a fault from mutation testing answered with "fixed": the tests that fail with it now.
    /// Where the tests are run, the pipeline puts the fault in place again and runs these too.
    /// </summary>
    public List<MutantTest> Tests { get; set; } = [];

    /// <summary>
    /// For a fault the user found after the run had ended, and that this answer fixed: the lesson in
    /// it, in a line or two that hold for other changes too. The user decides whether it is kept as
    /// a rule of the repository. Empty for everything else.
    /// </summary>
    public string Lesson { get; set; } = "";

    /// <summary>
    /// With a <see cref="Lesson"/>: the message of the commit that keeps it in <c>.cid/rules.md</c>,
    /// in the style of the history of the repository, as every other commit of the run is.
    /// </summary>
    public string LessonCommitMessage { get; set; } = "";
}

/// <summary>
/// A lesson that waits for the user's word, as it is kept in <c>lessons.json</c> of the run: its
/// text and the message the implementer gave for the commit that keeps it.
/// </summary>
public sealed class ProposedRule
{
    public string Text { get; set; } = "";
    public string CommitMessage { get; set; } = "";
}

public sealed class FixResult
{
    public string CommitMessage { get; set; } = "";
    public List<FindingResponse> Responses { get; set; } = [];
    public List<string> Assumptions { get; set; } = [];
    public string Verification { get; set; } = "";

    /// <summary>The tests of acceptance criteria that this round added or changed; only those.</summary>
    public List<AcceptanceTest> AcceptanceTests { get; set; } = [];

    /// <summary>Where a fix changed a hot path, the time before and after it.</summary>
    public List<Measurement> Measurements { get; set; } = [];
}

public sealed class Finding
{
    /// <summary>Given by the pipeline, not by the reviewer: R1-1, R1-2, R2-1.</summary>
    public string Id { get; set; } = "";

    /// <summary>The finding of an earlier round that this one repeats, if any.</summary>
    public string? PreviousId { get; set; }

    /// <summary>"blocking" or "minor".</summary>
    public string Severity { get; set; } = "";
    public string File { get; set; } = "";
    public int? Line { get; set; }
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";

    /// <summary>The rule of the repository or of the user that the change breaks, word for word; empty for every other finding.</summary>
    public string Rule { get; set; } = "";

    /// <summary>
    /// What happens, in which order, and what comes out wrong: what the reviewer of failure paths,
    /// races and stale state proves a finding by. Empty for a finding of any other reviewer.
    /// </summary>
    public string Scenario { get; set; } = "";

    public bool IsBlocking => string.Equals(Severity, "blocking", StringComparison.OrdinalIgnoreCase);

    public string Location => string.IsNullOrEmpty(File) ? "" : Line is { } line ? $"{File}:{line}" : File;
}

public sealed class ReviewResult
{
    public string Summary { get; set; } = "";
    public List<Finding> Findings { get; set; } = [];
}

public sealed class PrDraft
{
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";

    /// <summary>How many steps Retest required leaves for a person to try: 0 where there are none.</summary>
    public int RetestSteps { get; set; }
}

/// <summary>
/// What the reporter returns: the parts of the pull request a person reads first, each item a line.
/// The pipeline puts them under its own headings and folds what it counts itself below them.
/// </summary>
public sealed class ReportResult
{
    public string Title { get; set; } = "";

    /// <summary>What changed, one sentence each: what it does for its user first, how it is built after. Six at most are shown.</summary>
    public List<string> Changes { get; set; } = [];

    /// <summary>The steps only a person can try, without numbers; the pipeline numbers and counts them.</summary>
    public List<string> Retest { get; set; } = [];

    /// <summary>Where there are no steps: why nothing is left for a person, in a sentence.</summary>
    public string NoRetest { get; set; } = "";

    /// <summary>What is wrong or not done, one each. The criteria without a test the pipeline names itself.</summary>
    public List<string> KnownIssues { get; set; } = [];

    /// <summary>The result of the last run of the whole suite in numbers, such as "415 tests passed"; empty where nothing says.</summary>
    public string Tests { get; set; } = "";

    /// <summary>What was checked automatically and with what result: the text of its fold.</summary>
    public string Checked { get; set; } = "";

    /// <summary>Lines the task asks to be in the text that fit nowhere else, such as "Closes #76". Empty as a rule.</summary>
    public List<string> Also { get; set; } = [];
}

public static class Schemas
{
    private const string Strings = """{"type":"array","items":{"type":"string"}}""";

    private const string Threats = """
        {"type":"array","items":{"type":"object","properties":{
          "asset":{"type":"string"},"entry":{"type":"string"},"attack":{"type":"string"},
          "protection":{"type":"string"},"test":{"type":"string"}},
          "required":["asset","entry","attack","protection","test"]}}
        """;

    private const string Measurements = """
        {"type":"array","items":{"type":"object","properties":{
          "what":{"type":"string"},"before":{"type":"string"},"after":{"type":"string"},"how":{"type":"string"}},
          "required":["what","before","after","how"]}}
        """;

    private const string AcceptanceTests = """
        {"type":"array","items":{"type":"object","properties":{
          "criterion":{"type":"string"},"test":{"type":"string"},"untested":{"type":"string"}},
          "required":["criterion"]}}
        """;

    public const string Analysis = $$$"""
        {"type":"object","properties":{
          "understanding":{"type":"string"},
          "questions":{"type":"array","items":{"type":"object","properties":{
            "question":{"type":"string"},"why":{"type":"string"},"options":{{{Strings}}} },
            "required":["question","why"]}},
          "blocker":{"type":"string"},
          "answer":{"type":"string"},
          "decisions":{{{Strings}}} ,
          "plan":{{{Strings}}} ,
          "acceptance":{{{Strings}}} ,
          "threats":{{{Threats}}} ,
          "accessibility":{{{Strings}}} ,
          "hot_paths":{{{Strings}}} ,
          "assumptions":{{{Strings}}} ,
          "notes":{{{Strings}}} ,
          "out_of_scope":{{{Strings}}} ,
          "overlaps":{{{Strings}}} ,
          "patterns":{{{Strings}}} ,
          "structure":{{{Strings}}} ,
          "files":{{{Strings}}} },
         "required":["understanding","questions","decisions","plan","acceptance","threats","accessibility","hot_paths","assumptions","notes"]}
        """;

    public const string Implementation = $$$"""
        {"type":"object","properties":{
          "summary":{"type":"string"},
          "commit_message":{"type":"string"},
          "assumptions":{{{Strings}}} ,
          "decisions":{{{Strings}}} ,
          "deviations":{{{Strings}}} ,
          "verification":{"type":"string"},
          "acceptance_tests":{{{AcceptanceTests}}} ,
          "measurements":{{{Measurements}}} ,
          "tried":{{{Strings}}} ,
          "broken_by_hand":{{{Strings}}} ,
          "how_to_test":{{{Strings}}} ,
          "open_issues":{{{Strings}}} ,
          "question":{"type":"object","properties":{
            "question":{"type":"string"},"why":{"type":"string"},"options":{{{Strings}}} },
            "required":["question","why"]}},
         "required":["summary","commit_message","assumptions","decisions","deviations","verification","acceptance_tests","measurements","tried","broken_by_hand","how_to_test"]}
        """;

    public const string Fix = $$$"""
        {"type":"object","properties":{
          "commit_message":{"type":"string"},
          "responses":{"type":"array","items":{"type":"object","properties":{
            "finding_id":{"type":"string"},"action":{"type":"string","enum":["fixed","rejected"]},"note":{"type":"string"},
            "kind":{"type":"string","enum":["correction","wish"]},
            "tests":{"type":"array","items":{"type":"object","properties":{
              "file":{"type":"string"},"selector":{"type":"string"}},"required":["file","selector"]}},
            "lesson":{"type":"string"},"lesson_commit_message":{"type":"string"} },
            "required":["finding_id","action","note"]}},
          "assumptions":{{{Strings}}} ,
          "verification":{"type":"string"},
          "acceptance_tests":{{{AcceptanceTests}}} ,
          "measurements":{{{Measurements}}} },
         "required":["commit_message","responses","verification"]}
        """;

    /// <summary>
    /// What the implementer returns, in every call of its session: the result of the implementation
    /// or that of a round of fixes. One schema for both, because the schema is part of what the agent
    /// is told first, and another one makes it read its whole session anew at full price.
    /// </summary>
    public static readonly string Implementer =
        "{\"type\":\"object\",\"properties\":{\"implementation\":" + Implementation + ",\"fix\":" + Fix + "}}";

    public const string Review = """
        {"type":"object","properties":{
          "summary":{"type":"string"},
          "findings":{"type":"array","items":{"type":"object","properties":{
            "previous_id":{"type":["string","null"]},
            "severity":{"type":"string","enum":["blocking","minor"]},
            "file":{"type":"string"},
            "line":{"type":["integer","null"]},
            "title":{"type":"string"},
            "detail":{"type":"string"},
            "rule":{"type":"string"}},
            "required":["severity","file","title","detail"]}}},
         "required":["summary","findings"]}
        """;

    /// <summary>What the reviewer of failure paths, races and stale state returns: a finding has its scenario.</summary>
    public const string FailureReview = """
        {"type":"object","properties":{
          "summary":{"type":"string"},
          "findings":{"type":"array","items":{"type":"object","properties":{
            "previous_id":{"type":["string","null"]},
            "severity":{"type":"string","enum":["blocking","minor"]},
            "file":{"type":"string"},
            "line":{"type":["integer","null"]},
            "title":{"type":"string"},
            "detail":{"type":"string"},
            "scenario":{"type":"string"}},
            "required":["severity","file","title","detail","scenario"]}}},
         "required":["summary","findings"]}
        """;

    public const string Report = $$$"""
        {"type":"object","properties":{
          "title":{"type":"string"},
          "changes":{"type":"array","items":{"type":"string"},"maxItems":6},
          "retest":{{{Strings}}} ,
          "no_retest":{"type":"string"},
          "known_issues":{{{Strings}}} ,
          "tests":{"type":"string"},
          "checked":{"type":"string"},
          "also":{{{Strings}}} },
         "required":["title","changes","retest","known_issues","tests","checked"]}
        """;
}
