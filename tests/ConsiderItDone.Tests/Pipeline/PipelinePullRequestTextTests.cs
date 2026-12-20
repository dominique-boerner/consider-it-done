using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;
using CsCheck;

namespace ConsiderItDone.Tests;

/// <summary>
/// The text of the pull request: visible only what changed, what a person still has to try and what is
/// wrong; below it, folded, what cid counts itself, each fold with its result in numbers.
/// </summary>
public sealed class PipelinePullRequestTextTests : PipelineTestBase
{
    private const string Criterion1 = "When the run is done, then greeting.txt says hello";
    private const string Criterion2 = "When greeting.txt is opened in an editor, then it shows one line";
    private const string HotPath = "Greeting, on every request";

    /// <summary>The scanners of the repository: the audit finds a package it reports with the exit code given, the other nothing.</summary>
    private static readonly List<string> Scanners = ["audit --vulnerable", "secrets --scan"];

    private static ShellRunner Scanning(int audit, ShellRunner? tests = null) => (line, directory, ct) =>
        line.StartsWith("audit", StringComparison.Ordinal) ? Task.FromResult(new ProcResult(audit, "Json.Old 1.0.0 High", ""))
        : line.StartsWith("secrets", StringComparison.Ordinal) ? Task.FromResult(new ProcResult(0, "", ""))
        : tests?.Invoke(line, directory, ct) ?? Task.FromResult(new ProcResult(0, "", ""));

    /// <summary>The pull request as written for the run, without the journal that follows it.</summary>
    private string Above(RunState state)
    {
        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md")).ReplaceLineEndings("\n");
        return text[..text.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal)];
    }

    private static string[] Lines(string text) => text.Split('\n');

    /// <summary>The lines of a section of the visible part, from its heading to the next blank line.</summary>
    private static List<string> Section(string visible, string heading) =>
        Lines(visible).SkipWhile(line => line != heading).Skip(2).TakeWhile(line => line.Length > 0).ToList();

    [Fact]
    public async Task The_text_shows_changes_retest_and_known_issues_in_this_order_and_folds_criteria_performance_checks_and_pictures_with_their_numbers()
    {
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [new MutantTest { File = "tests/GreetingTests.cs", Selector = "GreetingTests" }],
            Acceptance = [Criterion1, Criterion2],
            HotPaths = [HotPath],
            AcceptanceTests =
            [
                new AcceptanceTest { Criterion = "A1", Test = "tests/GreetingTests.cs: Says_hello" },
                new AcceptanceTest { Criterion = "A2", Test = "tests/GreetingTests.cs: One_line" },
                new AcceptanceTest { Criterion = "H1", Test = "tests/GreetingTests.cs: Greets_with_one_read" },
            ],
            Measurements = [new Measurement { What = "greeting 1000 times", Before = "40 ms", After = "38 ms", How = "the median of 20 runs" }],
            During = LooksAtThePill,
            Report = new ReportResult
            {
                Title = "Greet",
                Changes = ["The greeting says hello.", "It is read once per request."],
                Retest = ["Open greeting.txt in the editor you use: it shows one line. Needs a person: an app on a display."],
                KnownIssues = ["No test notices a space in front of the word (M2), so a greeting with one would pass."],
                Tests = "12 tests passed",
                Checked = "Built it and ran the 12 tests: they pass. The audit reports Json.Old, which this change does not touch.",
            },
        };
        var config = Measuring();
        config.SecurityCommands = [.. Scanners];
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Scanning(1, TestRuns([]))).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var above = Above(state);
        var visible = PullRequestText.Visible(above);

        // Visible: the three sections in this order, and no line of a table.
        var changes = visible.IndexOf("## Changes", StringComparison.Ordinal);
        var retest = visible.IndexOf("## Retest required", StringComparison.Ordinal);
        var issues = visible.IndexOf("## Known issues", StringComparison.Ordinal);
        Assert.True(changes == 0 && changes < retest && retest < issues, visible);
        Assert.DoesNotContain(Lines(visible), line => line.TrimStart().StartsWith('|'));
        Assert.Equal(["- The greeting says hello.", "- It is read once per request."], Section(visible, "## Changes"));
        Assert.Equal(["1. Open greeting.txt in the editor you use: it shows one line. Needs a person: an app on a display."], Section(visible, "## Retest required"));
        Assert.Equal(["- No test notices a space in front of the word (M2), so a greeting with one would pass."], Section(visible, "## Known issues"));

        // Folded below them, in this order: each fold begins a line with its result in numbers, and the journal comes last.
        string[] folds =
        [
            "<details><summary>Acceptance criteria: 2 of 2 tested</summary>",
            "<details><summary>Performance: 1 hot path, counted by a test</summary>",
            "<details><summary>Checked automatically: 12 tests passed, 1 of 2 faults noticed, 1 of 2 scanners reported something</summary>",
            "<details><summary>What the agents looked at: 2 pictures</summary>",
        ];
        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md")).ReplaceLineEndings("\n");
        Assert.Equal([.. folds, Texts.RunDetailsStart], Lines(text).Where(line => line.StartsWith("<details>", StringComparison.Ordinal)));
        Assert.True(above.IndexOf(folds[0], StringComparison.Ordinal) > issues);

        // What they hold is not visible; their summary lines are, each a paragraph of its own.
        Assert.Contains("Acceptance criteria: 2 of 2 tested\n\nPerformance: 1 hot path, counted by a test\n\n", visible);
        Assert.DoesNotContain("<details>", visible);
        Assert.DoesNotContain("tested by", visible);
        Assert.DoesNotContain("pill-light.png", visible);
        Assert.DoesNotContain("Built it and ran", visible);
        Assert.Contains(
            "<summary>Checked automatically: 12 tests passed, 1 of 2 faults noticed, 1 of 2 scanners reported something</summary>\n\n"
            + "Built it and ran the 12 tests: they pass. The audit reports Json.Old, which this change does not touch.\n\n</details>",
            above);
        Assert.Contains($"- H1. {HotPath}: tested by tests/GreetingTests.cs: Greets_with_one_read\n- Measured greeting 1000 times: 40 ms before, 38 ms after (the median of 20 runs)\n\n</details>", above);

        // The steps are counted from what the reporter returned.
        Assert.Equal(1, _store.Load(state.Id)!.RetestSteps);
    }

    [Fact]
    public async Task An_acceptance_criterion_without_a_test_is_named_under_known_issues_and_counted_as_not_tested()
    {
        var agent = new FakeAgent
        {
            Acceptance = [Criterion1, Criterion2],
            AcceptanceTests = [new AcceptanceTest { Criterion = "A1", Test = "tests/GreetingTests.cs: Says_hello" }],
            FixedAcceptanceTests = [new AcceptanceTest { Criterion = "A2", Untested = "needs an editor on a display" }],
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var visible = PullRequestText.Visible(Above(state));
        Assert.Equal([$"- A2 has no test (needs an editor on a display): {Criterion2}"], Section(visible, "## Known issues"));
        Assert.True(visible.IndexOf("## Known issues", StringComparison.Ordinal) < visible.IndexOf("Acceptance criteria: 1 of 2 tested", StringComparison.Ordinal));
        Assert.Contains("<details><summary>Acceptance criteria: 1 of 2 tested</summary>", Above(state));
        Assert.Contains($"- A2. {Criterion2}: no test, needs an editor on a display", Above(state));
    }

    [Fact]
    public async Task A_threat_a_criterion_of_accessibility_and_a_hot_path_without_a_test_are_named_under_known_issues_too()
    {
        var agent = new FakeAgent
        {
            Acceptance = [Criterion1],
            Threats = [new Threat { Asset = "the machine", Entry = "the greeting", Attack = "A greeting with $(rm -rf ~) runs it", Protection = "written as data", Test = "a hostile greeting runs nothing" }],
            Accessibility = ["1.4.3 Contrast: the greeting keeps 4.5:1"],
            HotPaths = [HotPath],
            AcceptanceTests =
            [
                new AcceptanceTest { Criterion = "A1", Test = "tests/GreetingTests.cs: Says_hello" },
                new AcceptanceTest { Criterion = "W1", Untested = "only a person judges the look" },
            ],
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var visible = PullRequestText.Visible(Above(state));
        Assert.Equal(
            [
                $"- T1 has no test ({PullRequestText.NoTestNamed}): A greeting with $(rm -rf ~) runs it",
                "- W1 has no test (only a person judges the look): 1.4.3 Contrast: the greeting keeps 4.5:1",
                $"- H1 has no test ({PullRequestText.NoTestNamed}): {HotPath}",
            ],
            Section(visible, "## Known issues"));
        Assert.Contains("Acceptance criteria: 1 of 3 tested\n\nPerformance: 1 hot path, none counted by a test", visible);
    }

    [Fact]
    public async Task The_visible_part_of_a_run_like_the_three_measured_ones_has_fewer_than_350_words()
    {
        // Eight criteria and a hot path, each with its test; sixteen pictures; ten faults tried, seven noticed.
        static string Words(int count, string word) => string.Join(' ', Enumerable.Repeat(word, count));
        var agent = new FakeAgent
        {
            WritesCode = true,
            Acceptance = Enumerable.Range(1, 8).Select(i => $"When the user opens page {i} of the settings and changes the greeting there, then the greeting shows the new word at once").ToList(),
            HotPaths = ["Drawing the list of greetings, on every tick of the page, over up to 200 greetings"],
            AcceptanceTests =
            [
                .. Enumerable.Range(1, 8).Select(i => new AcceptanceTest { Criterion = $"A{i}", Test = $"tests/GreetingTests.cs: Page_{i}_shows_the_new_word" }),
                new AcceptanceTest { Criterion = "H1", Test = "tests/GreetingTests.cs: A_tick_reads_no_greeting_that_did_not_change" },
            ],
            Mutants = Enumerable.Range(1, 10).Select(i => new Mutant
            {
                File = "greeting.cs", Line = 1, Original = "\"helo\"", Replacement = $"\"bye{i}\"", Breaks = "It says goodbye.",
                Tests = [new MutantTest { File = "tests/GreetingTests.cs", Selector = "GreetingTests" }],
                Caught = i <= 7, Reason = "GreetingTests compares the word.",
            }).ToList(),
            MutantAction = "rejected",
            During = SixteenPictures,
            Report = new ReportResult
            {
                Title = "Greet on every page",
                Changes = Enumerable.Range(1, 6).Select(i => $"Change {i}: " + Words(18, "word") + ".").ToList(),
                Retest = Enumerable.Range(1, 3).Select(i => $"Step {i}: " + Words(33, "word") + ".").ToList(),
                KnownIssues = ["Issue: " + Words(24, "word") + "."],
                Tests = "415 tests passed",
                Checked = Words(150, "folded"),
                Also = ["Closes #76"],
            },
        };
        var config = new CidConfig { Mutation = "estimated" };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Greet on every page", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Scanning(0)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var visible = PullRequestText.Visible(Above(state));
        Assert.Contains("Acceptance criteria: 8 of 8 tested", visible);
        Assert.Contains("Checked automatically: 415 tests passed, 7 of 10 faults noticed, estimated", visible);
        Assert.Contains("What the agents looked at: 16 pictures", visible);
        Assert.DoesNotContain("folded", visible);

        // The one line the task asks for stands between Known issues and the folds.
        Assert.Contains("\n\nCloses #76\n\nAcceptance criteria: 8 of 8 tested", visible);
        var words = visible.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        Assert.True(words < 350, $"{words} words:\n{visible}");
    }

    /// <summary>The implementer, as it saves sixteen pictures of pages it looked at.</summary>
    private void SixteenPictures(AgentRequest request)
    {
        if (request.Name != "implementation") return;
        var folder = request.ExtraDirectories.Last();
        var named = new List<object>();
        for (var i = 1; i <= 16; i++)
        {
            File.Copy(Image($"page-{i}.png", mark: (byte)i), Path.Combine(folder, $"page-{i}.png"), overwrite: true);
            named.Add(new { file = $"page-{i}.png", shows = $"Page {i} of the settings in the light look", @checked = "the new word shows at once" });
        }

        File.WriteAllText(Path.Combine(folder, Pictures.ListName), JsonSerializer.Serialize(named));
    }

    [Theory]
    [InlineData("measured", "GreetingTests", 1, "Checked automatically: 1 of 2 faults noticed, 1 of 2 scanners reported something")]
    [InlineData("measured", "SpaceTests", 0, "Checked automatically: 2 of 2 faults noticed, 2 scanners found nothing")]
    [InlineData("estimated", "SpaceTests", 1, "Checked automatically: 1 of 2 faults noticed, estimated, 1 of 2 scanners reported something")]
    public async Task The_summary_line_of_what_was_checked_automatically_says_what_the_tests_do_not_notice_and_what_a_scanner_reported(
        string mode, string selector, int audit, string summary)
    {
        // The implementer answers the fault the tests missed with a test; measured, it is tried again with it.
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants(), MutantTests = [new MutantTest { File = $"tests/{selector}.cs", Selector = selector }] };
        var config = mode == "measured" ? Measuring() : new CidConfig { Mutation = mode };
        config.SecurityCommands = [.. Scanners];
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Scanning(audit, TestRuns([]))).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Contains($"<details><summary>{summary}</summary>\n\nRead the file.\n\n</details>", Above(state));
        Assert.Contains(summary, PullRequestText.Visible(Above(state)));
    }

    [Fact]
    public async Task A_scanner_that_could_not_be_started_counts_as_one_that_did_not_finish_and_not_as_one_that_reported_something()
    {
        ShellRunner shell = (line, _, _) => line.StartsWith("audit", StringComparison.Ordinal)
            ? throw new Win32Exception(2, "The system cannot find the file specified.")
            : Task.FromResult(new ProcResult(0, "", ""));
        var config = new CidConfig { SecurityCommands = [.. Scanners] };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, new FakeAgent(), new ScriptedUser(), state, shell).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Contains(
            "Security scan `audit --vulnerable` ran before review round 2: exit code -1; It could not be run: The system cannot find the file specified.",
            _store.ReadJournal(state.Id).Select(entry => entry.Text));
        Assert.Contains("<details><summary>Checked automatically: 1 of 2 scanners did not finish</summary>", Above(state));
    }

    [Fact]
    public async Task A_scanner_the_repository_no_longer_names_when_the_run_is_taken_up_again_is_not_counted()
    {
        // The audit cannot be started in the first rounds, so it did not finish.
        ShellRunner failing = (line, _, _) => line.StartsWith("audit", StringComparison.Ordinal)
            ? throw new Win32Exception(2, "The system cannot find the file specified.")
            : Task.FromResult(new ProcResult(0, "", ""));
        var agent = new FakeAgent { PassesAtOnce = true };
        var before = new CidConfig { SecurityCommands = [.. Scanners] };
        var state = await Pipeline.CreateRunAsync(_store, before, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, before, agent, new ScriptedUser(), state, failing).RunAsync(_ct);
        Assert.Contains("<details><summary>Checked automatically: 1 of 2 scanners did not finish</summary>", Above(state));

        // Then the user names the audit anew, with a space to trim, and takes the run up again: both finish and find nothing.
        var after = new CidConfig { SecurityCommands = [" audit --vulnerable --source feed ", "secrets --scan", " "] };
        var again = new Pipeline(_store, after, agent, new ScriptedUser(), _store.Load(state.Id)!, Scanning(0));
        again.Say("Run the scans again and update the pull request.");
        await again.ContinueAsync(_ct);

        Assert.Contains(
            "Security scan `audit --vulnerable --source feed` ran before review round",
            string.Join('\n', _store.ReadJournal(state.Id).Select(entry => entry.Text)));
        Assert.Contains("<details><summary>Checked automatically: 2 scanners found nothing</summary>", Above(_store.Load(state.Id)!));
    }

    [Fact]
    public async Task A_run_taken_up_in_its_report_counts_the_scanners_its_last_review_round_ran_whatever_the_repository_names_now()
    {
        // The audit reports a package, and then the reporter fails.
        var agent = new FakeAgent { FailOn = "report", FailsOnce = true };
        var before = new CidConfig { SecurityCommands = [.. Scanners] };
        var state = await Pipeline.CreateRunAsync(_store, before, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, before, agent, new ScriptedUser(), state, Scanning(1)).RunAsync(_ct);
        var saved = _store.Load(state.Id)!;
        Assert.Equal((RunStatus.Failed, StageStatus.Failed), (saved.Status, saved.Stage(StageId.Report).Status));

        // Meanwhile the repository no longer names the audit; taken up, the run writes its report without scanning again.
        var after = new CidConfig { SecurityCommands = ["secrets --scan"] };
        var scanned = _store.ReadJournal(state.Id).Count(entry => entry.Text.StartsWith(Texts.ScanPrefix, StringComparison.Ordinal));
        await new Pipeline(_store, after, agent, new ScriptedUser(), saved, Scanning(1)).ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(scanned, _store.ReadJournal(state.Id).Count(entry => entry.Text.StartsWith(Texts.ScanPrefix, StringComparison.Ordinal)));
        Assert.Contains("<details><summary>Checked automatically: 1 of 2 scanners reported something</summary>", Above(saved));
    }

    [Fact]
    public async Task A_tag_of_a_fold_or_a_comment_in_what_the_reporter_writes_opens_closes_and_hides_none_of_cids_folds()
    {
        var agent = new FakeAgent
        {
            Acceptance = [Criterion1],
            HotPaths = [HotPath],
            AcceptanceTests =
            [
                new AcceptanceTest { Criterion = "A1", Test = "tests/GreetingTests.cs: Says_hello" },
                new AcceptanceTest { Criterion = "H1", Test = "tests/GreetingTests.cs: Greets_with_one_read" },
            ],
            During = LooksAtThePill,
            Report = new ReportResult
            {
                Title = "Greet",
                Changes = ["Adds a greeting."],
                Retest = [],
                NoRetest = "</details> The agents tried it all. <!-- what stands in for the steps",
                KnownIssues = [],
                Tests = "12 tests passed",
                Checked = "Built it and ran a `List<string>` of tests.\n</details>\n\n| Test | Result |\n|---|---|\n| Says_hello | passed |\n\nThen <DETAILS><Summary>more</Summary> follows.",
                Also = ["<details><summary>Screenshots</summary>", "Closes #76"],
            },
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // Only cid's folds open and close, each at the start of a line, in their order; nothing hides what follows.
        var above = Above(state);
        string[] folds =
        [
            "<details><summary>Acceptance criteria: 1 of 1 tested</summary>",
            "<details><summary>Performance: 1 hot path, counted by a test</summary>",
            "<details><summary>Checked automatically: 12 tests passed</summary>",
            "<details><summary>What the agents looked at: 2 pictures</summary>",
        ];
        Assert.Equal(folds, Lines(above).Where(line => line.StartsWith("<details>", StringComparison.Ordinal)));
        Assert.Equal(4, Regex.Count(above, "<details", RegexOptions.IgnoreCase));
        Assert.Equal(4, Regex.Count(above, "</details", RegexOptions.IgnoreCase));
        Assert.DoesNotContain("<!--", above);
        Assert.Contains("Built it and ran a `List<string>` of tests.\n&lt;/details>\n\n| Test | Result |", above);

        // The four summary lines stay at the top level, after what the reporter wrote, which stays as text.
        var visible = PullRequestText.Visible(above);
        Assert.Equal(["&lt;/details> The agents tried it all. &lt;!-- what stands in for the steps"], Section(visible, PullRequestText.RetestHeading));
        Assert.EndsWith(
            "\n\n&lt;details>&lt;summary>Screenshots&lt;/summary> Closes #76\n\n"
            + "Acceptance criteria: 1 of 1 tested\n\nPerformance: 1 hot path, counted by a test\n\n"
            + "Checked automatically: 12 tests passed\n\nWhat the agents looked at: 2 pictures",
            visible.TrimEnd());
        Assert.DoesNotContain("| Test |", visible);
    }

    /// <summary>The first sentence of an entry of a long run, some 150 characters, as a finding's is.</summary>
    private static string FirstOf(int i) =>
        $"Entry {i} says what it found in the code that the change touched, and which line of it the reviewer would read first, before the rest of what it found.";

    /// <summary>What a long run says, entry by entry: a first sentence, then some 500 characters more, some not in ASCII.</summary>
    private static string Said(int i) => $"{FirstOf(i)} " + string.Concat(Enumerable.Repeat("Grün und lang. ", 33));

    /// <summary>A run with two hundred long entries in its journal, as findings and their answers are, that ended done.</summary>
    private async Task<RunState> LongRunAsync()
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        for (var i = 1; i <= 200; i++)
            _store.AppendJournal(state.Id, new JournalEntry { Time = DateTimeOffset.Now, Stage = StageId.Review, Kind = JournalKind.Note, Ref = $"R{i}", Text = Said(i) });
        await new Pipeline(_store, new CidConfig(), new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);
        Assert.Equal(RunStatus.Done, state.Status);
        return state;
    }

    /// <summary>How many entries the journal had when the pull request was written, those that go into it: what the user is asked after it comes later.</summary>
    private int WrittenBeforeTheReport(RunState state) =>
        _store.ReadJournal(state.Id).Count(entry => entry.Kind is not (JournalKind.Correction or JournalKind.Wish) && entry.Stage != StageId.Publish);

    [Fact]
    public async Task The_folded_journal_shows_each_entry_as_its_first_sentence_stays_under_20000_characters_and_says_where_the_rest_is()
    {
        var state = await LongRunAsync();

        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md"));
        var details = text[text.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal)..];
        Assert.True(details.Length <= Texts.MostRunDetails, $"{details.Length} characters");

        // Each entry is one line, its first sentence, in the order of the journal, as many as fit; the rest are left out at the end, which its last sentence says.
        var shown = details.Split('\n').Where(line => line.StartsWith("- *note R", StringComparison.Ordinal)).ToList();
        Assert.InRange(shown.Count, 100, 199);
        Assert.Equal(Enumerable.Range(1, shown.Count).Select(i => $"- *note R{i}:* {FirstOf(i)}"), shown);
        var left = WrittenBeforeTheReport(state) - details.Split('\n').Count(line => line.StartsWith("- *", StringComparison.Ordinal));
        Assert.EndsWith(
            $"\n\n*Each entry stands here with its first sentence, and the last {left} are left out to keep this short. "
            + $"The whole journal is in `cid show {state.Id}` and in journal.jsonl in the folder of the run.*\n\n</details>\n",
            details);
        Assert.DoesNotContain("Grün und lang", details);

        // The run keeps every entry whole.
        Assert.All(Enumerable.Range(1, 200), i => Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text == Said(i)));
    }

    [Fact]
    public async Task The_folded_journal_of_a_short_run_shows_every_entry_and_says_where_each_is_whole()
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);

        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md"));
        var details = text[text.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal)..];
        Assert.Equal(WrittenBeforeTheReport(state), details.Split('\n').Count(line => line.StartsWith("- *", StringComparison.Ordinal)));
        Assert.EndsWith(
            $"\n\n*Each entry stands here with its first sentence. The whole journal is in `cid show {state.Id}` and in journal.jsonl in the folder of the run.*\n\n</details>\n",
            details);
    }

    [Fact]
    public async Task A_text_longer_than_GitHub_takes_goes_to_it_with_its_journal_shortened_and_all_above_it_as_written()
    {
        await WithGitLabRemoteAsync("https://github.com/example/repo.git");
        var state = await LongRunAsync();

        // Its text, as cid wrote it before the journal was folded short: with every entry whole.
        var whole = File.ReadAllText(_store.FilePath(state.Id, "pr.md"));
        whole = whole[..whole.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal)] + Texts.RunDetailsStart + "\n\n**Review**\n\n"
                + string.Concat(Enumerable.Range(1, 200).Select(i => $"- *note R{i}:* {Said(i)}\n")) + "\n</details>\n";
        _store.Write(state.Id, "pr.md", whole);
        var written = File.ReadAllText(_store.FilePath(state.Id, "pr.md"));
        Assert.True(Encoding.UTF8.GetByteCount(written) > GitHubForge.MostText);

        var sent = new List<string>();
        GhRunner gh = (args, _, _) =>
        {
            var file = args.ToList().IndexOf("--body-file");
            if (file >= 0) sent.Add(File.ReadAllText(args[file + 1]));
            return Task.FromResult(args is ["pr", "create", ..] ? new ProcResult(0, "https://github.com/example/repo/pull/2\n", "") : new ProcResult(0, "", ""));
        };

        // Opened, and given its text again after more commits.
        state.PrUrl = await Publisher.PublishAsync(_store, new CidConfig(), state, _ => { }, _ct, new Forges(gh));
        await Publisher.UpdateAsync(_store, new CidConfig(), state, _ => { }, _ct, new Forges(gh));

        Assert.Equal(2, sent.Count);
        var normal = written.ReplaceLineEndings("\n");
        var above = normal[..normal.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal)];
        foreach (var body in sent)
        {
            Assert.True(Encoding.UTF8.GetByteCount(body) <= GitHubForge.MostText, $"{Encoding.UTF8.GetByteCount(body)} bytes");
            Assert.StartsWith($"{above}{Texts.RunDetailsStart}\n\n*Shortened to what a pull request takes: each entry to at most ", body);
            Assert.EndsWith("</details>", body.TrimEnd());

            // Every entry is still there, cut short, and nothing is left out.
            Assert.All(Enumerable.Range(1, 200), i => Assert.Contains($"- *note R{i}:* Entry {i} says what it found in the code", body));
            Assert.DoesNotContain(Said(200), body);
        }

        // The text in the folder of the run stays as written.
        Assert.Equal(written, File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
        Assert.Contains(Said(200), written);
    }

    // ---- What cid counts, without a run ----------------------------------------------------------

    /// <summary>The visible part of the text cid builds of a report with one change, and of what else is given.</summary>
    private static string Built(ReportResult? report = null, AnalysisResult? analysis = null, IReadOnlyList<JournalEntry>? journal = null, IReadOnlyList<Mutant>? mutants = null) =>
        PullRequestText.Visible(PullRequestText.Build(report ?? new ReportResult { Title = "Greet", Changes = ["Adds a greeting."] }, analysis, journal ?? [], mutants ?? [], []));

    private static JournalEntry Note(StageId stage, string text) => new() { Stage = stage, Kind = JournalKind.Note, Text = text, Time = DateTimeOffset.Now };

    [Fact]
    public void An_entry_of_the_folded_journal_is_its_first_sentence_on_one_line_and_at_most_300_characters_of_it()
    {
        var journal = new List<JournalEntry>
        {
            Note(StageId.Review, "Does it greet?\nYes, it does. Twice."),
            Note(StageId.Review, "It ends at version 1.2.3 of greeting.cs, not before. Then more."),
            Note(StageId.Review, new string('a', 299) + "😀" + new string('b', 400)),
        };

        var details = Texts.RunDetails(journal, "20261220-run");

        Assert.Contains("- *note:* Does it greet?\n", details);
        Assert.Contains("- *note:* It ends at version 1.2.3 of greeting.cs, not before.\n", details);
        Assert.Contains($"- *note:* {new string('a', 299)}…\n", details);
        Assert.EndsWith("The whole journal is in `cid show 20261220-run` and in journal.jsonl in the folder of the run.*\n\n</details>\n", details);
    }

    [Fact]
    public void Without_steps_Retest_required_says_the_reporters_sentence_on_why_nothing_is_left_for_a_person()
    {
        var report = new ReportResult { Title = "Greet", Changes = ["Adds a greeting."], NoRetest = "The agents tried every step:\nthe tests stand in for them." };

        Assert.Equal(["The agents tried every step: the tests stand in for them."], Section(Built(report), PullRequestText.RetestHeading));
    }

    [Theory]
    [InlineData(0, "Performance: 3 hot paths, none counted by a test")]
    [InlineData(1, "Performance: 3 hot paths, 1 counted by a test")]
    [InlineData(2, "Performance: 3 hot paths, 2 counted by a test")]
    [InlineData(3, "Performance: 3 hot paths, each counted by a test")]
    public void The_performance_line_says_how_many_of_several_hot_paths_a_test_counts(int tested, string summary)
    {
        var analysis = new AnalysisResult { HotPaths = ["Listing, on every request", "Drawing, on every tick", "Saving, on every change"] };
        var journal = Enumerable.Range(1, tested)
            .Select(i => Note(StageId.Implementation, Texts.AcceptanceNote(new AcceptanceTest { Criterion = $"H{i}", Test = $"tests/HotTests.cs: Counts_H{i}" })))
            .ToList();

        Assert.EndsWith($"\n\n{summary}", Built(analysis: analysis, journal: journal));
    }

    [Fact]
    public void A_fault_that_told_nothing_is_not_counted_among_those_tried()
    {
        static Mutant Fault(string id, string outcome) => new() { Id = id, Outcome = outcome };
        List<Mutant> mutants = [Fault("M1", MutantOutcome.Killed), Fault("M2", MutantOutcome.Survived), Fault("M3", MutantOutcome.Invalid)];

        Assert.EndsWith("\n\nChecked automatically: 1 of 2 faults noticed", Built(mutants: mutants));
    }

    [Fact]
    public void Each_scanner_counts_by_its_latest_round_and_one_cid_stopped_counts_as_one_that_did_not_finish()
    {
        static JournalEntry Scan(string command, int code, string said, int round) => Note(StageId.Review, Texts.Scanned(command, new ProcResult(code, said, ""), round));
        var journal = new List<JournalEntry>
        {
            Scan("audit --vulnerable", 1, "Json.Old 1.0.0 High", 1),
            Scan("secrets --scan", 0, "", 1),
            Scan("audit --vulnerable", 0, "", 2),
            Scan("secrets --scan", 0, "", 2),
        };

        // The audit found a package before the fix, and nothing after it.
        Assert.EndsWith("\n\nChecked automatically: 2 scanners found nothing", Built(journal: journal));

        // In the next round the audit hangs and cid stops it, and the other finds a key.
        journal.Add(Scan("audit --vulnerable", Texts.ScanUnfinished, Texts.ScanStopped, 3));
        journal.Add(Scan("secrets --scan", 1, "A key in config.json", 3));
        Assert.EndsWith("\n\nChecked automatically: 1 of 2 scanners reported something, 1 of 2 scanners did not finish", Built(journal: journal));

        // A round cut off is done again under its number: what each scanner said last in it counts.
        journal.Add(Scan("audit --vulnerable", 0, "", 3));
        Assert.EndsWith("\n\nChecked automatically: 1 of 2 scanners reported something", Built(journal: journal));

        // A scanner of its own that ends with the same code and says something else did finish.
        journal.Add(Scan("audit --vulnerable", Texts.ScanUnfinished, "Json.Old 1.0.0 High", 4));
        journal.Add(Scan("secrets --scan", 0, "", 4));
        Assert.EndsWith("\n\nChecked automatically: 1 of 2 scanners reported something", Built(journal: journal));

        // Taken out before the next round, a scanner is not in it, and no longer counts, whatever it said last.
        journal.Add(Scan("secrets --scan", 0, "", 5));
        Assert.EndsWith("\n\nChecked automatically: 1 scanner found nothing", Built(journal: journal));
    }

    [Fact]
    public async Task More_than_six_changes_a_change_over_several_lines_and_a_table_are_shown_as_six_lines_and_no_table()
    {
        var agent = new FakeAgent
        {
            Report = new ReportResult
            {
                Title = "Greet",
                Changes = [.. Enumerable.Range(1, 8).Select(i => i == 2 ? "Change 2 goes\non over\r\nthree lines." : $"Change {i}."), "  "],
                Retest = [],
                NoRetest = "",
                KnownIssues =
                [
                    "The greeting is not translated:\n\n| Language | Greeting |\n|---|---|\n| de | Hallo |",
                    "A quoted <details><summary>fold</summary> inside an item stays as it is.",
                ],
                Tests = "12 <b>tests</b> passed & 3 grün, the UI tests weren't run",
                Checked = "",
            },
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var above = Above(state);
        var visible = PullRequestText.Visible(above);
        Assert.Equal(
            ["- Change 1.", "- Change 2 goes on over three lines.", "- Change 3.", "- Change 4.", "- Change 5.", "- Change 6."],
            Section(visible, "## Changes"));
        Assert.DoesNotContain("Change 7.", visible);
        Assert.Equal([PullRequestText.NothingToRetest], Section(visible, "## Retest required"));
        Assert.Equal(
            [
                "- The greeting is not translated: | Language | Greeting | |---|---| | de | Hallo |",
                "- A quoted <details><summary>fold</summary> inside an item stays as it is.",
            ],
            Section(visible, "## Known issues"));
        Assert.DoesNotContain(Lines(visible), line => line.TrimStart().StartsWith('|'));

        // What the reporter writes stands on a summary line as text, not as markup that could end the fold;
        // only what could do that is escaped, so that the text stays readable where it is shown raw.
        Assert.Contains("<details><summary>Checked automatically: 12 &lt;b&gt;tests&lt;/b&gt; passed &amp; 3 grün, the UI tests weren't run</summary>", above);
        Assert.Contains("\n\nChecked automatically: 12 <b>tests</b> passed & 3 grün, the UI tests weren't run", visible);
        Assert.Equal(0, _store.Load(state.Id)!.RetestSteps);
    }

    [Fact]
    public async Task A_run_without_criteria_hot_paths_pictures_or_known_issues_has_none_of_their_folds_and_no_known_issues()
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), state).RunAsync(_ct);

        var above = Above(state);
        Assert.DoesNotContain("## Known issues", above);
        Assert.DoesNotContain("Acceptance criteria", above);
        Assert.DoesNotContain("Performance", above);
        Assert.DoesNotContain("What the agents looked at", above);
        Assert.Equal(
            "## Changes\n\n- Adds a greeting.\n\n## Retest required\n\n1. Open greeting.txt in the editor you use, 1: it says hello.\n\n"
            + "<details><summary>Checked automatically</summary>\n\nRead the file.\n\n</details>\n\n",
            above);
    }

    // ---- The text as a conversion: what is folded is read back as its summary line -------------

    private static readonly Gen<string> Item = Gen.String[
        Gen.OneOf(
            Gen.Char['a', 'z'], Gen.Const(' '), Gen.Const('\n'), Gen.Const('|'), Gen.Const('-'), Gen.Const('#'), Gen.Const('<'), Gen.Const('>'), Gen.Const('1'), Gen.Const('.'),
            Gen.Const('&'), Gen.Const(';'), Gen.Const('\''), Gen.Const('ü')),
        0,
        24];

    [Fact]
    public void Whatever_the_reporter_returns_the_visible_part_has_at_most_six_changes_each_item_on_a_line_of_its_own_and_no_table()
    {
        Gen.Select(Item.List[0, 9], Item.List[0, 4], Item.List[0, 4], Gen.Select(Item, Item, Item, Item.List[0, 3])).Sample(made =>
        {
            var (changes, retest, issues, (noRetest, tests, @checked, also)) = made;
            var report = new ReportResult { Title = "t", Changes = changes, Retest = retest, NoRetest = noRetest, KnownIssues = issues, Tests = tests, Checked = @checked, Also = also };
            var visible = PullRequestText.Visible(PullRequestText.Build(report, null, [], [], []));
            var lines = Lines(visible);

            // Each item is a line of its own, and a line of the reporter's that is not an item stands alone:
            // a table needs two lines one after the other, and there are none.
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var item = line.StartsWith("## ", StringComparison.Ordinal) || line.StartsWith("- ", StringComparison.Ordinal) || Regex.IsMatch(line, @"^\d+[.)]\s");
                var alone = (i == 0 || lines[i - 1].Length == 0) && (i == lines.Length - 1 || lines[i + 1].Length == 0);
                Assert.True(line.Length == 0 || item || alone, $"line {i} of:\n{visible}");
            }

            var shown = Section(visible, PullRequestText.ChangesHeading);
            Assert.Equal(Math.Min(6, changes.Count(change => change.Trim().Length > 0)), shown.Count);
            Assert.Equal(retest.Count(step => step.Trim().Length > 0), PullRequestText.Steps(report));
            Assert.DoesNotContain(lines, line => line.StartsWith("<details>", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Whatever_the_journal_holds_the_text_fitted_to_a_host_is_no_longer_than_it_takes_and_keeps_all_above_the_journal_and_its_last_entries()
    {
        var words = Gen.OneOf(Gen.Const("word "), Gen.Const("grün "), Gen.Const("😀"), Gen.Const("x")).Array[0, 60].Select(parts => string.Concat(parts));
        var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
        Gen.Select(words, words.Array[0, 30], Gen.Int[300, 6000]).Sample(made =>
        {
            var (change, said, most) = made;
            var entries = said.Select((text, i) => $"- *note R{i}:* {text}").ToList();
            var above = $"## Changes\n\n- {change}\n\n";
            var text = $"{above}{Texts.RunDetailsStart}\n\n**Review**\n\n{string.Join('\n', entries)}\n\n</details>\n";

            var fitted = PullRequestText.Fit(text, most);

            // Short enough, it is sent as it is; else it is no longer than the host takes, and no character is cut in half.
            if (strict.GetByteCount(text) <= most)
            {
                Assert.Equal(text, fitted);
                return;
            }

            Assert.True(strict.GetByteCount(fitted) <= most, $"{strict.GetByteCount(fitted)} of {most}:\n{fitted}");
            if (!fitted.Contains("*Shortened to what a pull request takes", StringComparison.Ordinal))
            {
                Assert.EndsWith("*Cut to what a pull request takes. The whole text stays with the run.*", fitted);
                return;
            }

            // Shortened, all above the journal stays, and the entries kept are the last ones, each whole or cut short.
            Assert.StartsWith($"{above}{Texts.RunDetailsStart}\n\n*Shortened", fitted);
            Assert.EndsWith("\n\n</details>\n", fitted);
            var kept = fitted.Split('\n').Where(line => line.StartsWith("- *", StringComparison.Ordinal)).ToList();
            var last = entries.TakeLast(kept.Count).ToList();
            for (var i = 0; i < kept.Count; i++)
                Assert.True(kept[i] == last[i] || (kept[i].EndsWith('…') && last[i].StartsWith(kept[i][..^1], StringComparison.Ordinal)), $"{kept[i]}\nof\n{last[i]}");
        });
    }

    [Fact]
    public void Whatever_a_fold_holds_the_visible_text_shows_its_summary_line_in_its_place()
    {
        Gen.Select(Item, Item, Item, Item).Sample(made =>
        {
            var (before, summary, body, after) = made;
            var text = $"{before}\n\n{PullRequestText.Fold(summary, body)}\n\n{after}";
            Assert.Equal($"{before}\n\n{summary}\n\n{after}", PullRequestText.Visible(text));
        });
    }
}
