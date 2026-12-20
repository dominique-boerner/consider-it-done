using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>What the analyst is given and what its plan says: the other runs at work, how the files grew, the rules that hold everywhere.</summary>
public sealed class PipelineAnalysisTests : PipelineTestBase
{
    [Fact]
    public async Task The_analyst_compares_with_the_other_runs_at_work_in_the_repository()
    {
        // A run at work beside this one, its analysis written and a file changed on its branch.
        var other = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Say farewell", _ct);
        _store.Write(other.Id, "analysis.json", JsonSerializer.Serialize(
            new AnalysisResult { Understanding = "A farewell.", Plan = ["Write farewell.txt"], Files = ["greeting.txt: where the words are"] }, Json.Indented));
        File.WriteAllText(Path.Combine(other.WorktreePath, "farewell.txt"), "bye\n");
        await new Git(other.WorktreePath).CommitAllAsync("Say farewell", _ct);

        // One that ended is no longer at work.
        var ended = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Say thanks", _ct);
        ended.Status = RunStatus.Done;
        _store.Save(ended);

        var agent = new FakeAgent { Overlaps = ["Say farewell: both change greeting.txt; merge that one first."] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var analysis = agent.Calls.First(c => c.Name == "analysis").Prompt;
        Assert.Contains("## Other runs at work in this repository", analysis);
        Assert.Contains("### Say farewell", analysis);
        Assert.Contains("- Write farewell.txt", analysis);
        Assert.Contains("- greeting.txt: where the words are", analysis);
        Assert.Contains("The files it changed so far:\n- farewell.txt", analysis);
        Assert.DoesNotContain("Say thanks", analysis);

        // What the analyst saw goes into the requirements, the plan in the conversation and the journal.
        Assert.Contains("### Other runs at work that change the same code", File.ReadAllText(_store.FilePath(state.Id, "requirements.md")));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result && entry.Text.Contains("Meets other runs at work:\n- Say farewell"));
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text == "Meets another run at work: Say farewell: both change greeting.txt; merge that one first.");

        // Without others at work, the analyst is told nothing about them.
        var alone = new FakeAgent();
        other.Status = RunStatus.Done;
        _store.Save(other);
        var second = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), alone, new ScriptedUser(), second).RunAsync(_ct);
        Assert.DoesNotContain("Other runs at work", alone.Calls.First(c => c.Name == "analysis").Prompt);
    }

    [Fact]
    public async Task Growth_names_the_files_that_grew_most_in_the_30_days_before_a_commit()
    {
        // Later than the first commit, which git dated now; git keeps whole seconds.
        var t0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        // Before the window: what the window starts from.
        string[] locks = ["yarn.lock", "package-lock.json", "packages.lock.json", "pnpm-lock.yaml"];
        WriteLines("old.cs", 10);
        WriteLines("shrinks.cs", 20);
        WriteLines("gone.cs", 5);
        WriteLines("a-once.cs", 10);
        WriteLines("z-often.cs", 10);
        File.WriteAllBytes(Path.Combine(_repo, "picture.png"), [0, 1, 2, 0]);
        CommitAt(t0.AddDays(1), "Before the window");

        // Within it: one file grows, one is added and grows, one shrinks, one goes, two grow alike in one
        // commit and in two, one is added, deleted and added again, and a binary and lock files change.
        WriteLines("old.cs", 25);
        WriteLines("new.cs", 5);
        WriteLines("shrinks.cs", 12);
        WriteLines("a-once.cs", 30);
        WriteLines("z-often.cs", 20);
        WriteLines("back.cs", 5);
        foreach (var name in locks) WriteLines(name, 10);
        File.WriteAllBytes(Path.Combine(_repo, "picture.png"), [0, 1, 2, 3, 4, 0]);
        CommitAt(t0.AddDays(35), "Add new.cs");
        WriteLines("old.cs", 40);
        WriteLines("new.cs", 30);
        WriteLines("z-often.cs", 30);
        foreach (var name in locks) WriteLines(name, 100);
        File.Delete(Path.Combine(_repo, "gone.cs"));
        File.Delete(Path.Combine(_repo, "back.cs"));
        CommitAt(t0.AddDays(40), "Grow both");
        WriteLines("new.cs", 50);
        WriteLines("back.cs", 20);
        CommitAt(t0.AddDays(45), "Grow new.cs");

        var git = new Git(_repo);
        var head = await git.LineAsync(_ct, "rev-parse", "HEAD");
        var most = await Growth.MostAsync(git, head, 10, _ct);

        // Most growth first, and of two that grew alike the one with more commits. Only what grew: neither the
        // binary file, the lock files, what shrank, nor what is gone. A file added again counts from its first addition.
        Assert.Equal(
            [
                new FileGrowth("new.cs", 50, 5, t0.AddDays(35), 3),
                new FileGrowth("old.cs", 40, 10, null, 2),
                new FileGrowth("z-often.cs", 30, 10, null, 2),
                new FileGrowth("a-once.cs", 30, 10, null, 1),
                new FileGrowth("back.cs", 20, 5, t0.AddDays(35), 3),
            ],
            most);
        Assert.Equal(["new.cs"], (await Growth.MostAsync(git, head, 1, _ct)).Select(file => file.Path));
        Assert.All(locks, name => Assert.True(Growth.IsLock("web/" + name), name));
        Assert.False(Growth.IsLock("src/Locks.cs"));

        // Given files keep their order; one not there or binary is left out, and one the window did not touch has no commits in it.
        Assert.Equal(
            [new FileGrowth("old.cs", 40, 10, null, 2), new FileGrowth("README.md", 1, 1, null, 0)],
            await Growth.OfAsync(git, head, ["old.cs", "README.md", "picture.png", "gone.cs", "missing.cs", "old.cs"], _ct));
        var lines = await Growth.LinesAsync(git, head, ["new.cs", "picture.png", "gone.cs"], _ct);
        Assert.Equal(["new.cs"], lines.Keys);
        Assert.Equal(50, lines["new.cs"]);

        // As the analyst reads it.
        var text = Texts.Grown(most);
        Assert.StartsWith("## The files that grew most in the last 30 days\n", text);
        Assert.Contains($"- new.cs: 50 lines; 5 lines when it was added on {t0.AddDays(35):yyyy-MM-dd}; 3 commits since\n", text);
        Assert.Contains("- old.cs: 40 lines; 10 lines 30 days ago; 2 commits in those 30 days\n", text);
        Assert.Equal("", Texts.Grown([]));
        Assert.Equal("", Texts.Grown([], new Dictionary<string, int>()));

        // In a shallow clone nobody can tell what came within the window, or what was there before a change:
        // nothing is said, rather than every file of a change being called new.
        var shallow = Path.Combine(_root, "shallow");
        await git.RunAsync(_ct, "clone", "-q", "--depth", "1", new Uri(_repo).AbsoluteUri, shallow);
        Assert.Empty(await Growth.MostAsync(new Git(shallow), "HEAD", 10, _ct));
        Assert.Null(await Growth.OfAsync(new Git(shallow), "HEAD", ["new.cs", "old.cs"], _ct));
        Assert.Equal("", Texts.Grown(null, new Dictionary<string, int> { ["new.cs"] = 51, ["old.cs"] = 40 }));
    }

    [Fact]
    public async Task The_analyst_and_the_reviewer_see_how_the_files_grew_and_the_plan_says_which_patterns_it_follows()
    {
        // The README grew after it was added, as did ten files more, each by less; and a file is there for the change to delete.
        var git = new Git(_repo);
        var grew = Enumerable.Range(1, 10).Select(i => Path.Combine(_repo, $"grew-{i:00}.txt")).ToList();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Test\n\nGreetings go into greeting.txt.\n");
        File.WriteAllText(Path.Combine(_repo, "old.txt"), "old\n");
        grew.ForEach(file => File.WriteAllText(file, "one\n"));
        await git.CommitAllAsync("Say where greetings go", _ct);
        grew.ForEach(file => File.AppendAllText(file, "two\n"));
        await git.CommitAllAsync("Grow them", _ct);

        var agent = new FakeAgent
        {
            Patterns = ["One file per greeting, as README.md says: it still fits."],
            Structure = ["README.md lists every file: a task of its own to stop that."],
            AlsoChanges = worktree =>
            {
                File.AppendAllText(Path.Combine(worktree, "README.md"), "Farewells too.\n");
                File.Delete(Path.Combine(worktree, "old.txt"));
            },
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Null(state.Error);

        // The analyst sees the files that grew most when it starts; what it is told later in its session adds none.
        var analyses = agent.Calls.Where(c => c.Name == "analysis").ToList();
        Assert.Contains("## The files that grew most in the last 30 days", analyses[0].Prompt);
        Assert.Matches(@"\n- README\.md: 3 lines; 1 line when it was added on \d{4}-\d{2}-\d{2}; 2 commits since\n", analyses[0].Prompt);
        Assert.Matches(@"\n- grew-09\.txt: 2 lines; 1 line when it was added on \d{4}-\d{2}-\d{2}; 2 commits since\n", analyses[0].Prompt);
        Assert.DoesNotContain("old.txt", analyses[0].Prompt);

        // Ten of them: the eleventh file that grew is left out.
        Assert.DoesNotContain("grew-10.txt", analyses[0].Prompt);
        Assert.All(analyses.Skip(1), call => Assert.DoesNotContain("## The files that grew most", call.Prompt));

        // The reviewer sees every file of the diff: one that grew before and with the change, one it adds, one it deletes.
        var review = agent.Calls.First(c => c.Name == "review").Prompt;
        Assert.Contains("## How the files of the change grew", review);
        Assert.Matches(@"\n- README\.md: 4 lines with the change, 3 before it; 1 line when it was added on \d{4}-\d{2}-\d{2}; 2 commits since\n", review);
        Assert.Contains("\n- greeting.txt: new in this change, 1 line\n", review);
        Assert.Contains("\n- old.txt: deleted by this change", review);

        // What the analyst says of patterns and structure goes into the requirements, the plan in the conversation and the journal.
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md")).ReplaceLineEndings("\n");
        Assert.Contains("### Patterns the plan follows, as the analyst judged them\n\n- One file per greeting, as README.md says: it still fits.", requirements);
        Assert.Contains("### Code that has outgrown its place, and what the analyst proposes\n\n- README.md lists every file: a task of its own to stop that.", requirements);
        Assert.Contains(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result
            && entry.Text.Contains("Follows these patterns:\n- One file per greeting")
            && entry.Text.Contains("Code that has outgrown its place:\n- README.md lists every file"));
        var journal = _store.ReadJournal(state.Id);
        Assert.Contains(journal, entry => entry is { Kind: JournalKind.Note, Text: "Follows a pattern: One file per greeting, as README.md says: it still fits." });
        Assert.Contains(journal, entry => entry is { Kind: JournalKind.Note, Text: "Code that has outgrown its place: README.md lists every file: a task of its own to stop that." });

        // In the plan they stand after the steps and before the other runs at work.
        Assert.Equal(
            "A file.\n\n1. Read\n\nFollows these patterns:\n- P\n\nCode that has outgrown its place:\n- S\n\nMeets other runs at work:\n- O",
            Texts.Plan(new AnalysisResult { Understanding = "A file.", Plan = ["Read"], Patterns = ["P"], Structure = ["S"], Overlaps = ["O"] }));
    }

    [Fact]
    public async Task In_a_shallow_clone_the_reviewer_is_told_nothing_of_how_the_files_grew_rather_than_that_they_are_new()
    {
        // A clone with one commit, whose README grew before: nobody can tell from it what was there before.
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Test\n\nGreetings go into greeting.txt.\n");
        await new Git(_repo).CommitAllAsync("Say where greetings go", _ct);
        var shallow = Path.Combine(_root, "shallow");
        await new Git(_root).RunAsync(_ct, "clone", "-q", "--depth", "1", new Uri(_repo).AbsoluteUri, shallow);
        var clone = new Git(shallow);
        await clone.RunAsync(_ct, "remote", "remove", "origin");
        await clone.RunAsync(_ct, "config", "user.name", "Test");
        await clone.RunAsync(_ct, "config", "user.email", "test@example.invalid");
        await clone.RunAsync(_ct, "config", "commit.gpgsign", "false");

        var agent = new FakeAgent { AlsoChanges = worktree => File.AppendAllText(Path.Combine(worktree, "README.md"), "Farewells too.\n") };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), shallow, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // The run goes on; neither the analyst nor the reviewer gets numbers, and no file the change only changed is called new.
        Assert.Null(state.Error);
        Assert.DoesNotContain("## The files that grew most", agent.Calls.First(c => c.Name == "analysis").Prompt);
        var review = agent.Calls.First(c => c.Name == "review").Prompt;
        Assert.DoesNotContain("## How the files of the change grew", review);
        Assert.DoesNotContain("new in this change", review);
    }

    [Fact]
    public void The_implementer_and_the_reviewer_are_given_the_same_rules_that_hold_in_every_codebase()
    {
        static string Rules(string prompt)
        {
            var start = prompt.IndexOf("## Rules that hold in every codebase", StringComparison.Ordinal);
            Assert.True(start >= 0, "The rules are missing.");
            return Regex.Replace(prompt[start..prompt.IndexOf("Do not copy it.", start, StringComparison.Ordinal)], @"\s+", " ");
        }

        var implementation = Rules(Prompts.BuiltIn("implementation"));
        Assert.Contains(
            "A summary or doc comment says what something is for and what its callers must know. It does not list everything the thing does. "
            + "Adding a feature adds no line to a summary unless the purpose of the thing changed.",
            implementation);
        Assert.Contains("Code marked as a workaround (a `HACK`, a `WORKAROUND`, a \"temporary\", a `TODO` with a reason) is no model.", implementation);
        Assert.Equal(implementation, Rules(Prompts.BuiltIn("review")));
    }

    [Fact]
    public void A_step_of_the_plan_is_numbered_once()
    {
        Assert.Equal("1. Read the code", Texts.Step(0, " Read the code "));
        Assert.Equal("0. Nothing is changed", Texts.Step(0, "0. Nothing is changed"));
        Assert.Equal("3) Write it", Texts.Step(4, "3) Write it"));
        Assert.Equal("A file.\n\n0. Nothing\n1. Read", Texts.Plan(new AnalysisResult { Understanding = "A file.", Plan = ["0. Nothing", "1. Read"] }));
    }

    [Fact]
    public async Task The_user_approves_the_understanding_the_decisions_and_the_plan_and_the_implementer_gets_the_notes_as_well()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // The plan in the conversation has the decisions, and not the notes.
        var plan = Assert.Single(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result && entry.Stage == StageId.Analysis).Text;
        Assert.Contains("Decisions:\n- One file for the greeting, not a line in README.md\n\n1. Write greeting.txt with the word hello", plan);
        Assert.DoesNotContain("File.WriteAllText", plan);

        // The implementer and the reviewer work from both.
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md")).ReplaceLineEndings("\n");
        Assert.Contains("### Decisions the user approved\n\n- One file for the greeting, not a line in README.md\n", requirements);
        Assert.Contains("### How to go about it (the analyst's notes for you)\n\n- Write greeting.txt in the root with File.WriteAllText\n- No test: the file is data\n", requirements);
        Assert.Contains("Write greeting.txt in the root with File.WriteAllText", agent.Calls.First(call => call.Name == "implementation").Prompt);

        // The journal keeps the decisions, for the pull request.
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry is { Kind: JournalKind.Decision, Stage: StageId.Analysis, Text: "One file for the greeting, not a line in README.md" });
    }

    [Fact]
    public void The_analysis_of_an_older_run_without_decisions_and_notes_is_read_and_shown_as_before()
    {
        const string older = """
            {
              "understanding": "A file.",
              "questions": [],
              "plan": ["Read the code in src/Greeting.cs", "Write greeting.txt"],
              "assumptions": ["Lower case"],
              "files": ["src/Greeting.cs: the greeting"]
            }
            """;
        var analysis = JsonSerializer.Deserialize<AnalysisResult>(older, Json.Indented)!;

        Assert.Empty(analysis.Decisions);
        Assert.Empty(analysis.Notes);
        Assert.Equal("A file.\n\n1. Read the code in src/Greeting.cs\n2. Write greeting.txt", Texts.Plan(analysis));
        var requirements = Texts.Requirements("Add a greeting", analysis, [], []);
        Assert.DoesNotContain("### Decisions", requirements);
        Assert.DoesNotContain("### How to go about it", requirements);
        Assert.Contains("### Plan\n\n1. Read the code in src/Greeting.cs\n2. Write greeting.txt\n", requirements.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void The_analyst_is_asked_for_a_short_part_for_the_user_and_the_detail_in_its_notes()
    {
        var prompt = Regex.Replace(Prompts.BuiltIn("analysis"), @"\s+", " ");
        Assert.Contains("about 200 words for a task of about 100 words", prompt);
        Assert.Contains("`understanding`: the task in your own words, precise enough that the user notices a misunderstanding. At most three sentences.", prompt);
        Assert.Contains("`plan`: three to seven steps, one sentence each", prompt);
        Assert.Contains("`notes`: for the implementer, how to go about each step", prompt);
        Assert.Contains("`decisions`: the three to five choices where another way was possible", prompt);
        Assert.DoesNotContain("in concrete steps that name files and types", prompt);

        // Both parts are written anew when the user asks for a change.
        Assert.Contains("both parts: what the user approves and your notes for the implementer", Texts.PlanFeedback("Smaller steps."));
        Assert.Contains("\"decisions\"", Schemas.Analysis);
        Assert.Contains("\"notes\"", Schemas.Analysis);
    }

    [Fact]
    public async Task Each_acceptance_criterion_goes_to_the_user_the_implementer_and_the_reviewer_with_the_test_that_proves_it()
    {
        var agent = new FakeAgent
        {
            Acceptance = ["When the run is done, then greeting.txt says hello", "When greeting.txt is opened in an editor, then it shows one line"],
            AcceptanceTests = [new AcceptanceTest { Criterion = "A1", Test = "tests/GreetingTests.cs: Says_hello" }],
            FixedAcceptanceTests = [new AcceptanceTest { Criterion = "A2", Untested = "needs an editor on a display" }],
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // Named A1 and A2: in the plan the user approves, and in the requirements.
        var plan = Assert.Single(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result && entry.Stage == StageId.Analysis).Text;
        Assert.Contains("Acceptance criteria:\nA1. When the run is done, then greeting.txt says hello\nA2. When greeting.txt is opened in an editor, then it shows one line", plan);
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md")).ReplaceLineEndings("\n");
        Assert.Contains("### Acceptance criteria\n\nA1. When the run is done, then greeting.txt says hello\nA2. When greeting.txt is opened", requirements);

        // The first reviewer reads which test proves which, and that one has none; the second reads what the fix round said of it.
        var reviews = agent.Calls.Where(call => call.Name == "review").Select(call => call.Prompt.ReplaceLineEndings("\n")).ToList();
        Assert.Contains("## How the implementer says each acceptance criterion is tested\n\n- A1 is tested by tests/GreetingTests.cs: Says_hello\n- A2: the implementer named no test, and gave no reason.", reviews[0]);
        Assert.Contains("- A1 is tested by tests/GreetingTests.cs: Says_hello\n- A2 has no test: needs an editor on a display", reviews[1]);
        Assert.Contains("An acceptance criterion of the requirements without a test that would fail without the", reviews[0]);

        // The journal keeps both, for the pull request.
        var journal = _store.ReadJournal(state.Id).Select(entry => entry.Text).ToList();
        Assert.Contains("Acceptance criterion A1 is tested by tests/GreetingTests.cs: Says_hello", journal);
        Assert.Contains("Acceptance criterion A2 has no test: needs an editor on a display", journal);
        Assert.Contains("Acceptance criterion A2 has no test: needs an editor on a display", agent.Calls.Single(call => call.Name == "report").Prompt);

        // The pull request folds them, each with the latest word of the journal on it.
        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md")).ReplaceLineEndings("\n");
        Assert.Contains(
            "<details><summary>Acceptance criteria: 1 of 2 tested</summary>\n\n"
            + "- A1. When the run is done, then greeting.txt says hello: tested by tests/GreetingTests.cs: Says_hello\n"
            + "- A2. When greeting.txt is opened in an editor, then it shows one line: no test, needs an editor on a display\n\n</details>",
            text);
    }

    [Fact]
    public async Task Without_acceptance_criteria_the_reviewer_is_told_nothing_of_them()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.All(agent.Calls.Where(call => call.Name == "review"), call => Assert.DoesNotContain("## How the implementer says each acceptance criterion is tested", call.Prompt));
        Assert.DoesNotContain("{{acceptance_tests}}", agent.Calls.First(call => call.Name == "review").Prompt);
        Assert.DoesNotContain("### Acceptance criteria", File.ReadAllText(_store.FilePath(state.Id, "requirements.md")));
    }

    [Fact]
    public void The_agents_are_asked_to_prove_each_criterion_through_the_outermost_layer_and_to_report_only_the_untested_ones_for_a_person()
    {
        static string Flat(string name) => Regex.Replace(Prompts.BuiltIn(name), @"\s+", " ");
        Assert.Contains("`acceptance`: the requirements as criteria that can be checked from outside, one line each: \"When …, then …\"", Flat("analysis"));
        var implementation = Flat("implementation");
        Assert.Contains("Prove each acceptance criterion of the requirements (A1, A2, …) with a test through the outermost layer", implementation);
        Assert.Contains("add a property-based test", implementation);
        Assert.Contains("In .NET use CsCheck, or FsCheck where the repository has it", implementation);
        Assert.Contains("`acceptance_tests`: one per acceptance criterion", implementation);
        Assert.Contains("`acceptance_tests`: where you added or changed the test that proves an acceptance criterion", Flat("fix"));
        Assert.Contains("Such a finding is `blocking`, and names the criterion.", Flat("review"));
        var report = Flat("report");
        Assert.Contains("It also names each criterion, threat, criterion of accessibility and hot path without a test under Known issues itself. Do not list any of these again.", report);
        Assert.Contains("Where the requirements have acceptance criteria, that is the criteria without a test, each with why it needs a person, and nothing else.", report);
        Assert.Contains("\"acceptance\"", Schemas.Analysis);
        Assert.Contains("\"acceptance_tests\"", Schemas.Implementation);
        Assert.Contains("\"acceptance_tests\"", Schemas.Fix);
    }

    private static Threat HostileGreeting => new()
    {
        Asset = "the machine the greeting is shown on",
        Entry = "the text of the greeting, written by anyone",
        Attack = "A greeting with $(rm -rf ~) runs it",
        Protection = "the text is written to the file as data, never through a shell",
        Test = "a greeting with $(touch pwned) leaves no file pwned",
    };

    [Fact]
    public async Task Each_threat_goes_to_the_user_the_implementer_and_the_reviewer_with_the_test_that_tries_the_attack()
    {
        var agent = new FakeAgent
        {
            Threats = [HostileGreeting],
            AcceptanceTests = [new AcceptanceTest { Criterion = "T1", Test = "tests/GreetingTests.cs: A_hostile_greeting_runs_nothing" }],
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        const string threat = "T1. A greeting with $(rm -rf ~) runs it, through the text of the greeting, written by anyone, against the machine the greeting is shown on. "
            + "Protection: the text is written to the file as data, never through a shell. Test: a greeting with $(touch pwned) leaves no file pwned";
        var plan = Assert.Single(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result && entry.Stage == StageId.Analysis).Text;
        Assert.Contains("Threats:\n" + threat, plan);
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md")).ReplaceLineEndings("\n");
        Assert.Contains("### Threats, each with its protection and the test that shows it holds\n\n" + threat, requirements);
        var review = agent.Calls.First(call => call.Name == "review").Prompt.ReplaceLineEndings("\n");
        Assert.Contains("## How the implementer says each acceptance criterion and each threat is tested\n\n- T1 is tested by tests/GreetingTests.cs: A_hostile_greeting_runs_nothing", review);
        Assert.Contains("Threat T1 is tested by tests/GreetingTests.cs: A_hostile_greeting_runs_nothing", _store.ReadJournal(state.Id).Select(entry => entry.Text));
    }

    [Fact]
    public async Task Each_criterion_of_accessibility_goes_to_the_user_the_implementer_and_the_reviewer_with_the_test_that_checks_it()
    {
        var agent = new FakeAgent
        {
            Acceptance = ["When the run is done, then the page greets"],
            Accessibility = ["1.4.3 Contrast: the greeting keeps 4.5:1 in the light and the dark look, computed in a test", "  ", "4.1.2 Name, role, value: the button that closes the greeting is named"],
            AcceptanceTests =
            [
                new AcceptanceTest { Criterion = "A1", Test = "tests/GreetingTests.cs: The_page_greets" },
                new AcceptanceTest { Criterion = "W1", Test = "tests/GreetingTests.cs: The_greeting_keeps_its_contrast" },
                new AcceptanceTest { Criterion = "W2", Untested = "only a screen reader tells whether the name is read" },
            ],
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        const string first = "W1. 1.4.3 Contrast: the greeting keeps 4.5:1 in the light and the dark look, computed in a test";
        const string second = "W2. 4.1.2 Name, role, value: the button that closes the greeting is named";
        var plan = Assert.Single(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result && entry.Stage == StageId.Analysis).Text;
        Assert.Contains($"Accessibility:\n{first}\n{second}", plan);
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md")).ReplaceLineEndings("\n");
        Assert.Contains($"### Accessibility (WCAG 2.1 AA), each criterion with how it is checked\n\n{first}\n{second}", requirements);
        var review = agent.Calls.First(call => call.Name == "review").Prompt.ReplaceLineEndings("\n");
        Assert.Contains(
            "## How the implementer says each acceptance criterion and each criterion of accessibility is tested\n\n"
            + "- A1 is tested by tests/GreetingTests.cs: The_page_greets\n"
            + "- W1 is tested by tests/GreetingTests.cs: The_greeting_keeps_its_contrast\n"
            + "- W2 has no test: only a screen reader tells whether the name is read",
            review);
        var journal = _store.ReadJournal(state.Id).Select(entry => entry.Text).ToList();
        Assert.Contains("Accessibility criterion W1 is tested by tests/GreetingTests.cs: The_greeting_keeps_its_contrast", journal);
        Assert.Contains("Accessibility criterion W2 has no test: only a screen reader tells whether the name is read", journal);
    }

    [Fact]
    public async Task Each_hot_path_goes_to_the_user_the_implementer_and_the_reviewer_and_its_times_to_the_journal_and_the_reporter()
    {
        var agent = new FakeAgent
        {
            HotPaths = ["Listing the greetings, on every request, over all greetings"],
            AcceptanceTests = [new AcceptanceTest { Criterion = "H1", Test = "tests/GreetingTests.cs: Listing_1000_greetings_reads_the_folder_once" }],
            Measurements = [new Measurement { What = "listing 1000 greetings", Before = "120 ms", After = "8 ms", How = "the median of 20 calls of greet --list on 1000 files" }],
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        const string hot = "H1. Listing the greetings, on every request, over all greetings";
        var plan = Assert.Single(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result && entry.Stage == StageId.Analysis).Text;
        Assert.Contains("Hot paths:\n" + hot, plan);
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md")).ReplaceLineEndings("\n");
        Assert.Contains("### Hot paths, each with what its work grows with\n\n" + hot, requirements);

        // The implementer is told the base commit to measure before on, beside its worktree.
        var implementation = Regex.Replace(agent.Calls.First(call => call.Name == "implementation").Prompt, @"\s+", " ");
        Assert.Contains($"check out the base commit {state.BaseCommit} beside the worktree with `git worktree add --detach <folder> {state.BaseCommit}`", implementation);

        // The reviewer reads the test that counts the work; the journal and the reporter the times.
        var review = agent.Calls.First(call => call.Name == "review").Prompt.ReplaceLineEndings("\n");
        Assert.Contains("## How the implementer says each acceptance criterion and each hot path is tested\n\n- H1 is tested by tests/GreetingTests.cs: Listing_1000_greetings_reads_the_folder_once", review);
        const string measured = "Measured listing 1000 greetings: 120 ms before, 8 ms after (the median of 20 calls of greet --list on 1000 files)";
        Assert.Contains(measured, _store.ReadJournal(state.Id).Select(entry => entry.Text));
        Assert.Contains("Hot path H1 is tested by tests/GreetingTests.cs: Listing_1000_greetings_reads_the_folder_once", _store.ReadJournal(state.Id).Select(entry => entry.Text));
        Assert.Contains(": " + measured, agent.Calls.Single(call => call.Name == "report").Prompt);

        // The pull request folds the hot path with its test and the times, without a table.
        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md")).ReplaceLineEndings("\n");
        Assert.Contains(
            "<details><summary>Performance: 1 hot path, counted by a test</summary>\n\n"
            + "- H1. Listing the greetings, on every request, over all greetings: tested by tests/GreetingTests.cs: Listing_1000_greetings_reads_the_folder_once\n"
            + $"- {measured}\n\n</details>",
            text);
    }

    [Fact]
    public async Task A_hot_path_whose_time_was_not_measured_goes_to_the_reporter_as_its_test_alone_and_a_run_without_one_as_nothing()
    {
        const string counted = "Hot path H1 is tested by tests/GreetingTests.cs: Listing_1000_greetings_reads_the_folder_once";
        var agent = new FakeAgent
        {
            HotPaths = ["Listing the greetings, on every request, over all greetings"],
            AcceptanceTests = [new AcceptanceTest { Criterion = "H1", Test = "tests/GreetingTests.cs: Listing_1000_greetings_reads_the_folder_once" }],
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // One line for the hot path, and no time: nothing was measured, so there is nothing for a table.
        Assert.Equal(RunStatus.Done, state.Status);
        var journal = _store.ReadJournal(state.Id).Select(entry => entry.Text).ToList();
        Assert.Single(journal, text => text == counted);
        Assert.DoesNotContain(journal, text => text.StartsWith(Texts.MeasuredPrefix, StringComparison.Ordinal));
        var report = agent.Calls.Single(call => call.Name == "report").Prompt;
        Assert.Contains(counted, report);
        Assert.DoesNotContain(": " + Texts.MeasuredPrefix, report);

        // Without a hot path the reporter is given none, and so writes no section on performance.
        var none = new FakeAgent();
        var plain = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), none, new ScriptedUser(), plain).RunAsync(_ct);
        Assert.Equal(RunStatus.Done, plain.Status);
        Assert.DoesNotContain("Hot path H", none.Calls.Single(call => call.Name == "report").Prompt);
        Assert.DoesNotContain(_store.ReadJournal(plain.Id), entry => entry.Text.StartsWith(Texts.MeasuredPrefix, StringComparison.Ordinal));

        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md")).ReplaceLineEndings("\n");
        Assert.Contains(
            "<details><summary>Performance: 1 hot path, counted by a test</summary>\n\n"
            + "- H1. Listing the greetings, on every request, over all greetings: tested by tests/GreetingTests.cs: Listing_1000_greetings_reads_the_folder_once\n\n</details>",
            text);
        Assert.DoesNotContain("Performance:", File.ReadAllText(_store.FilePath(plain.Id, "pr.md")));
    }

    [Fact]
    public void The_agents_are_asked_for_the_hot_paths_a_test_that_counts_the_work_the_times_and_a_look_at_cost()
    {
        static string Flat(string name) => Regex.Replace(Prompts.BuiltIn(name), @"\s+", " ");
        var analysis = Flat("analysis");
        Assert.Contains("`hot_paths`: empty as a rule, and \"none\" is a good answer. A hot path is code whose work grows with the amount of data (rows, runs, files, requests at once), or that runs per item inside a loop or per request of many.", analysis);
        Assert.Contains("Code that runs once per action of a user, or once a minute over a handful of items, is not a hot path", analysis);
        var implementation = Flat("implementation");
        Assert.Contains("For each hot path of the requirements (H1, H2, …), write a test that counts the work", implementation);
        Assert.Contains("No test with a limit on the time", implementation);
        Assert.Contains("Add no counter to the code of the product only so that a test can read it.", implementation);
        Assert.Contains("Measure the time before and after your change only where the hot path says \"measure the time\", or where the count of the work went up with your change", implementation);
        Assert.Contains("`measurements`: only for a hot path whose time you measured", implementation);
        var review = Flat("review");
        Assert.Contains("a hot path without a test that counts its work.", review);
        Assert.Contains("Such a finding names the size at which it hurts", review);
        Assert.Contains("A counter, a flag or a hook added to the code of the product only so that a test can read it is a finding too", review);
        Assert.Contains("the hot paths with the test that counts their work and the times measured", Flat("report"));
        Assert.Contains("\"hot_paths\"", Schemas.Analysis);
        Assert.Contains("\"measurements\"", Schemas.Implementation);
    }

    [Fact]
    public void The_agents_are_asked_for_the_criteria_of_accessibility_a_test_for_each_and_a_look_for_controls_without_a_name()
    {
        static string Flat(string name) => Regex.Replace(Prompts.BuiltIn(name), @"\s+", " ");
        var analysis = Flat("analysis");
        Assert.Contains("`accessibility`: empty unless the change touches a user interface", analysis);
        Assert.Contains("A change to a command line, a server or a library has none.", analysis);
        var implementation = Flat("implementation");
        Assert.Contains("For each criterion of accessibility of the requirements (W1, W2, …)", implementation);
        Assert.Contains("axe-core through Playwright (`@axe-core/playwright`) or `jest-axe`", implementation);
        Assert.Contains("computed from the colours, not judged from a picture", implementation);
        var review = Flat("review");
        Assert.Contains("a control without a name for screen readers (a button that shows only an icon), colour as the only signal, a keyboard trap", review);
        Assert.Contains("and a criterion of accessibility without a test, unless the implementer says why only a person can check it,", review);
        Assert.Contains("Of accessibility, only a test with a real screen reader is a step (NVDA or Narrator on Windows, VoiceOver on macOS)", Flat("report"));
        Assert.Contains("\"accessibility\"", Schemas.Analysis);
    }

    [Fact]
    public void The_implementer_is_asked_for_tests_that_act_as_a_user_and_lines_broken_by_hand_and_the_reviewer_for_tests_that_pass_with_the_handler_emptied()
    {
        static string Flat(string name) => Regex.Replace(Prompts.BuiltIn(name), @"\s+", " ");
        var implementation = Flat("implementation");
        Assert.Contains("{{#interface}} - This change touches a user interface: a page, a component, a window or view of a desktop app, a terminal screen.", implementation);
        Assert.Contains("1. A test acts as a user does (a click, a key, typed text) and then checks what the user gets: the text, the state, where the focus is, and what a screen reader is told. "
            + "A test that only checks that an element exists is not enough.", implementation);
        Assert.Contains("2. For each control the change adds: what it shows at its boundaries (0, 1, many, and the largest number it words differently), "
            + "what opens it and what closes it, and what else closes when it opens.", implementation);
        Assert.Contains("3. For each state shown by its look alone (open, selected, needs you): the attribute or name that says it, such as `aria-expanded`", implementation);
        Assert.Contains("4. Before you run the whole test suite at the end, break three lines of the new interface code by hand, one at a time: "
            + "a boundary (such as `>= 99` for `> 99`), a condition, and a target of focus. After each, run the tests near it and put the line back;", implementation);
        Assert.Contains("A fault no test notices gets a test. Say in `broken_by_hand` which three you tried. {{/interface}}", implementation);
        Assert.Contains("- `broken_by_hand`: where the rules above ask you to break lines of a user interface by hand, one entry for each: "
            + "the file and line, what you changed it to, and the test that failed with it, or the test you added because none did. Empty otherwise.", implementation);
        Assert.Contains("A test of new code of a user interface that would still pass with the handler of its control emptied, so that the click, the key or the typed text does nothing: "
            + "one that only checks that an element exists, or checks no text, state, focus or name after the user acts.", Flat("review"));
        Assert.Contains("Such a finding is `minor`, unless the test is the one named for an acceptance criterion, which is then not proven: then it is `blocking`.", Flat("review"));
        Assert.Contains("broken_by_hand", Required(Schemas.Implementation, null));
    }

    [Fact]
    public async Task The_scanners_of_the_repository_run_in_the_worktree_before_each_review_and_their_output_reaches_the_reviewer_and_the_report()
    {
        var ran = new List<(string Line, string Directory)>();
        ShellRunner shell = (line, directory, _) =>
        {
            ran.Add((line, directory));
            return Task.FromResult(line.StartsWith("audit", StringComparison.Ordinal)
                ? new ProcResult(1, "Project greeting has the following vulnerable packages\n> Json.Old 1.0.0 High https://example.invalid/advisory", "")
                : new ProcResult(0, "", ""));
        };
        var config = new CidConfig { SecurityCommands = ["audit --vulnerable", " ", "secrets --scan"] };
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, shell).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);

        // Both, in the worktree, before each of the two rounds of the whole change; the empty one is no command.
        Assert.Equal(["audit --vulnerable", "secrets --scan", "audit --vulnerable", "secrets --scan"], ran.Select(run => run.Line));
        Assert.All(ran, run => Assert.Equal(state.WorktreePath, run.Directory));
        var review = agent.Calls.First(call => call.Name == "review").Prompt.ReplaceLineEndings("\n");
        Assert.Contains("## What the scanners of the repository say", review);
        Assert.Contains("### `audit --vulnerable` (exit code 1)\n\n```\nProject greeting has the following vulnerable packages\n> Json.Old 1.0.0 High https://example.invalid/advisory\n```", review);
        Assert.Contains("### `secrets --scan` (exit code 0)\n\n```\n(nothing)\n```", review);
        Assert.Contains("- Security, wherever the change takes something from outside", review);

        // The journal keeps what ran, and the reporter reads it there.
        const string note = "Security scan `audit --vulnerable` ran before review round 1: exit code 1; Project greeting has the following vulnerable packages / > Json.Old 1.0.0 High https://example.invalid/advisory";
        Assert.Contains(note, _store.ReadJournal(state.Id).Select(entry => entry.Text));
        Assert.Contains(note, agent.Calls.Single(call => call.Name == "report").Prompt);
    }

    [Fact]
    public async Task Without_scanners_or_threats_the_reviewer_is_told_nothing_of_them()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var review = agent.Calls.First(call => call.Name == "review").Prompt;
        Assert.DoesNotContain("## What the scanners of the repository say", review);
        Assert.DoesNotContain("{{security}}", review);
        Assert.DoesNotContain("each threat is tested", review);
        Assert.DoesNotContain("Threats", File.ReadAllText(_store.FilePath(state.Id, "requirements.md")));
        Assert.DoesNotContain("Accessibility", File.ReadAllText(_store.FilePath(state.Id, "requirements.md")));
        Assert.DoesNotContain("Hot paths", File.ReadAllText(_store.FilePath(state.Id, "requirements.md")));
        Assert.DoesNotContain("each hot path is tested", review);
        Assert.DoesNotContain(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith(Texts.MeasuredPrefix, StringComparison.Ordinal));
        Assert.DoesNotContain("criterion of accessibility is tested", review);
        Assert.DoesNotContain("Accessibility:", Assert.Single(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result && entry.Stage == StageId.Analysis).Text);
        Assert.DoesNotContain(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith(Texts.ScanPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public void The_agents_are_asked_for_a_threat_model_a_test_per_protection_and_a_security_look()
    {
        static string Flat(string name) => Regex.Replace(Prompts.BuiltIn(name), @"\s+", " ");
        var analysis = Flat("analysis");
        Assert.Contains("`threats`: empty as a rule. Only where the change touches a boundary of trust", analysis);
        Assert.Contains("do not invent one", analysis);
        Assert.Contains("For each threat of the requirements (T1, T2, …), write the test that tries the attack", Flat("implementation"));
        var review = Flat("review");
        Assert.Contains("injection (into a shell, SQL, a script, a page or the prompt of an agent)", review);
        Assert.Contains("Such a finding names the concrete input that does harm, and is `blocking`.", review);
        Assert.Contains("So is a threat of the requirements without a test that tries the attack,", review);
        Assert.Contains("Where the journal has `Security scan` notes, it also says which scanners ran and what they found.", Flat("report"));
        Assert.Contains("\"threats\"", Schemas.Analysis);
    }
}
