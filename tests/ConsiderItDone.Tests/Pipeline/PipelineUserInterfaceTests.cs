using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;
using CsCheck;

namespace ConsiderItDone.Tests;

/// <summary>
/// The part on tests of a user interface: which runs give it to the implementer, and where the lines it
/// broke by hand go.
/// </summary>
public sealed class PipelineUserInterfaceTests : PipelineTestBase
{
    private const string Opening = "This change touches a user interface: a page, a component, a window or view of a desktop app, a terminal screen.";
    private const string ActsAsAUser = "1. A test acts as a user does (a click, a key, typed text) and then checks what the user gets";
    private const string BreaksByHand = "4. Before you run the whole test suite at the end, break three lines of the new interface code by hand, one at a time";
    private const string NamedNone = "The implementer was asked to break three lines of the new interface code by hand, and named none.";

    private static string Flat(string text) => Regex.Replace(text, @"\s+", " ");

    private static string FirstImplementation(FakeAgent agent) => agent.Calls.First(call => call.Name == "implementation").Prompt;

    /// <summary>What the pull request says below the report: the journal of the run, folded away.</summary>
    private string Details(RunState state)
    {
        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md")).ReplaceLineEndings("\n");
        var start = text.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal);
        Assert.True(start >= 0, "The pull request has no folded details.");
        return text[start..];
    }

    [Theory]
    [InlineData("src/Web/Components/Bell.razor: the bell of the narrow bar")]
    [InlineData("src/App/Views/Bell.axaml: the bell")]
    [InlineData("web/src/Bell.TSX: the bell, in React")]
    public async Task A_run_whose_analysis_names_a_file_of_a_user_interface_gives_the_implementer_the_part_on_its_tests(string file)
    {
        var agent = new FakeAgent { Files = ["README.md: says where such files go", file] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a bell", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var prompt = FirstImplementation(agent);
        var flat = Flat(prompt);
        Assert.Contains(Opening, flat);
        Assert.Contains(ActsAsAUser, flat);
        Assert.Contains("2. For each control the change adds: what it shows at its boundaries", flat);
        Assert.Contains("3. For each state shown by its look alone (open, selected, needs you)", flat);
        Assert.Contains(BreaksByHand, flat);

        // In the list of rules, without its markers and without a gap before or after it.
        var lines = prompt.ReplaceLineEndings("\n");
        Assert.DoesNotContain("{{#interface}}", lines);
        Assert.DoesNotContain("{{/interface}}", lines);
        Assert.Contains("where it is missing.\n- This change touches a user interface", lines);
        Assert.Contains("which three you tried.\n- While you work,", lines);
    }

    [Fact]
    public async Task A_run_whose_analysis_names_no_file_of_a_user_interface_and_no_criterion_of_accessibility_gives_the_implementer_neither_the_part_nor_its_markers()
    {
        // Files of code and of text are no files of a user interface.
        var agent = new FakeAgent { Files = ["README.md: says where such files go", "src/Core/Bell.cs: counts what the bell shows", "docs/pages.md: how the pages are laid out"] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Count the bell", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var prompt = FirstImplementation(agent);
        Assert.DoesNotContain("This change touches a user interface", prompt);
        Assert.DoesNotContain("break three lines", Flat(prompt));
        Assert.DoesNotContain("{{#interface}}", prompt);
        Assert.DoesNotContain("{{/interface}}", prompt);
        Assert.Contains("where it is missing.\n- While you work,", prompt.ReplaceLineEndings("\n"));

        // It asks for the field all the same, and the pull request says nothing of lines broken by hand.
        Assert.Contains("- `broken_by_hand`:", prompt);
        var details = Details(state);
        Assert.DoesNotContain("Broken by hand", details);
        Assert.DoesNotContain(NamedNone, details);
    }

    [Fact]
    public async Task A_run_whose_analysis_names_no_file_of_a_user_interface_at_all_gives_the_implementer_no_part()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var prompt = FirstImplementation(agent);
        Assert.DoesNotContain(Opening, Flat(prompt));
        Assert.DoesNotContain("{{#interface}}", prompt);
        Assert.DoesNotContain("{{/interface}}", prompt);
        Assert.DoesNotContain(NamedNone, Details(state));
    }

    [Fact]
    public async Task A_run_whose_analysis_lists_criteria_of_accessibility_gives_the_implementer_the_part_though_it_names_no_file_of_a_user_interface()
    {
        // A terminal screen has no file type of its own; its criteria of accessibility say it.
        var agent = new FakeAgent { Accessibility = ["4.1.2 Name, role, value: the screen of the queue says which line has the focus"] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Show the queue in the terminal", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var flat = Flat(FirstImplementation(agent));
        Assert.Contains(Opening, flat);
        Assert.Contains(ActsAsAUser, flat);
        Assert.Contains(BreaksByHand, flat);
    }

    [Fact]
    public async Task A_new_session_of_an_implementation_that_was_interrupted_is_given_the_part_again()
    {
        var agent = new FakeAgent { Files = ["src/Web/Components/Bell.razor: the bell of the narrow bar"] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a bell", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        agent.During = request =>
        {
            if (request.Name == "implementation") throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        agent.Forgotten.Add(agent.Calls.Single(call => call.Name == "implementation").SessionId);
        agent.During = null;
        var before = agent.Calls.Count;
        var saved = _store.Load(state.Id)!;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, saved.Status);
        var fresh = agent.Calls.Skip(before).First(call => call is { Name: "implementation", Resume: false }).Prompt;
        Assert.Contains("## An earlier attempt", fresh);
        Assert.Contains(Opening, Flat(fresh));
        Assert.Contains(BreaksByHand, Flat(fresh));
        Assert.DoesNotContain("{{#interface}}", fresh);
    }

    [Fact]
    public async Task The_lines_the_implementer_broke_by_hand_are_kept_in_its_result_and_each_is_named_in_the_folded_details_of_the_pull_request()
    {
        string[] broken =
        [
            "src/Web/Components/Bell.razor:12, `> 99` to `>= 99`: noticed by BellTests.Shows_99_plus_above_99",
            "src/Web/Components/Bell.razor:30, `if (open)` to `if (!open)`: noticed by BellTests.A_second_panel_closes_the_first",
            "src/Web/Components/Bell.razor:41, focus on the list to focus on the bell: none noticed, added BellTests.Opening_the_list_moves_the_focus_into_it",
        ];
        var agent = new FakeAgent { Files = ["src/Web/Components/Bell.razor: the bell of the narrow bar"], BrokenByHand = [.. broken, "  "] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a bell", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);

        // The result keeps them as the implementer returned them, under their name in the schema.
        var result = JsonNode.Parse(File.ReadAllText(_store.FilePath(state.Id, "implementation.json")))!;
        var kept = result["broken_by_hand"]!.AsArray().Select(line => line!.GetValue<string>()).ToList();
        Assert.Equal([.. broken, "  "], kept);

        // The journal has one note each, the blank left out, and the folded details of the pull request list them.
        var notes = _store.ReadJournal(state.Id).Where(entry => entry.Text.StartsWith("Broken by hand:", StringComparison.Ordinal)).ToList();
        Assert.All(notes, entry => Assert.Equal((StageId.Implementation, JournalKind.Note), (entry.Stage, entry.Kind)));
        Assert.Equal(broken.Select(line => $"Broken by hand: {line}"), notes.Select(entry => entry.Text));
        var details = Details(state);
        foreach (var line in broken) Assert.Contains($"- *note:* Broken by hand: {line}", details);
        Assert.DoesNotContain(NamedNone, details);
    }

    [Fact]
    public async Task Where_the_implementer_was_given_the_part_and_names_no_line_it_broke_by_hand_the_folded_details_of_the_pull_request_say_so()
    {
        var agent = new FakeAgent { Files = ["src/App/Views/Bell.axaml: the bell"], BrokenByHand = [" "] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a bell", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Contains($"- *note:* {NamedNone}", Details(state));
        Assert.Single(_store.ReadJournal(state.Id), entry => entry is { Stage: StageId.Implementation, Kind: JournalKind.Note, Text: NamedNone });
    }

    [Fact]
    public async Task An_implementer_that_names_one_line_it_broke_by_hand_is_not_said_to_have_named_none()
    {
        const string line = "src/Web/Components/Bell.razor:12, `> 99` to `>= 99`: noticed by BellTests.Shows_99_plus_above_99";
        var agent = new FakeAgent { Files = ["src/Web/Components/Bell.razor: the bell"], BrokenByHand = [line] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a bell", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var details = Details(state);
        Assert.Contains($"- *note:* Broken by hand: {line}", details);
        Assert.DoesNotContain(NamedNone, details);
    }

    [Fact]
    public async Task A_run_whose_own_text_for_the_implementer_has_no_part_is_not_said_to_have_asked_for_lines_broken_by_hand()
    {
        // A copy of one's own made before the part, or with its lines taken out, as the README says one may.
        var own = Prompts.HomePath(_store, "implementation");
        Directory.CreateDirectory(Path.GetDirectoryName(own)!);
        File.WriteAllText(own, Regex.Replace(Prompts.BuiltIn("implementation"), @"\{\{#interface\}\}.*?\{\{/interface\}\}\r?\n", "", RegexOptions.Singleline));
        var agent = new FakeAgent { Files = ["src/Web/Components/Bell.razor: the bell"] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a bell", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.DoesNotContain(Opening, Flat(FirstImplementation(agent)));
        Assert.False(_store.Load(state.Id)!.InterfacePartGiven);
        Assert.DoesNotContain(NamedNone, Details(state));
    }

    [Fact]
    public async Task An_implementation_begun_without_the_part_and_taken_up_in_its_session_is_not_said_to_have_asked_for_lines_broken_by_hand()
    {
        var agent = new FakeAgent { Files = ["src/App/Views/Bell.axaml: the bell"] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a bell", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        agent.During = request =>
        {
            if (request.Name == "implementation") throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        // Its session began under a version of cid that had no part, which kept nothing of it with the run.
        var saved = _store.Load(state.Id)!;
        saved.InterfacePartGiven = false;
        _store.Save(saved);
        agent.During = null;
        var before = agent.Calls.Count;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        // The session goes on where it was, and what it was told first decides, not the analysis.
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(("implementation", true), (agent.Calls[before].Name, agent.Calls[before].Resume));
        Assert.DoesNotContain(NamedNone, Details(saved));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_first_implementation_taken_up_again_after_its_commit_failed_names_each_line_broken_by_hand_once_and_not_that_it_named_none(bool namesFirst, bool namesAgain)
    {
        string[] broken =
        [
            "src/Web/Components/Bell.razor:12, `> 99` to `>= 99`: noticed by BellTests.Shows_99_plus_above_99",
            "src/Web/Components/Bell.razor:30, `if (open)` to `if (!open)`: noticed by BellTests.A_second_panel_closes_the_first",
        ];
        var agent = new FakeAgent { Files = ["src/Web/Components/Bell.razor: the bell"], BrokenByHand = namesFirst ? [.. broken] : [] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a bell", _ct);

        // A hook of the repository refuses the commit, after the implementer's result is in the journal.
        var hook = Path.Combine(_repo, ".git", "hooks", "pre-commit");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\necho 'the linter found a fault' >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Failed, saved.Status);
        Assert.Equal(StageStatus.Failed, saved.Stage(StageId.Implementation).Status);

        // Taken up again in the same session, the implementer names the lines again, names them now, or names none this time.
        File.Delete(hook);
        agent.BrokenByHand = namesAgain ? [.. broken] : [];
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, saved.Status);
        var details = Details(saved);
        foreach (var line in broken) Assert.Single(Regex.Matches(details, Regex.Escape($"- *note:* Broken by hand: {line}")));
        Assert.DoesNotContain(NamedNone, details);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void A_text_of_ones_own_keeps_a_part_where_it_is_given_true_and_drops_it_with_its_markers_otherwise(string end)
    {
        Directory.CreateDirectory(Path.Combine(_repo, ".cid", "prompts"));
        File.WriteAllText(
            Path.Combine(_repo, ".cid", "prompts", "implementation.md"),
            string.Join(end, "- Build it.", "{{#interface}}", "- Test it as a user, from {{base}}.", "{{/interface}}", "- Run the tests.", ""));
        var prompts = new Prompts(_store, _repo);

        Assert.Equal(string.Join(end, "- Build it.", "- Test it as a user, from abc.", "- Run the tests."), prompts.Fill("implementation", ("base", "abc"), ("interface", true)));
        Assert.Equal(string.Join(end, "- Build it.", "- Run the tests."), prompts.Fill("implementation", ("base", "abc"), ("interface", false)));
        Assert.Equal(string.Join(end, "- Build it.", "- Run the tests."), prompts.Fill("implementation", ("base", "abc")));

        // A text that ends with the closing marker, with no line break after it.
        File.WriteAllText(Path.Combine(_repo, ".cid", "prompts", "implementation.md"), string.Join(end, "- Build it.", "{{#interface}}", "- Test it as a user.", "{{/interface}}"));
        Assert.Equal(string.Join(end, "- Build it.", "- Test it as a user."), prompts.Fill("implementation", ("interface", true)));
        Assert.Equal("- Build it.", prompts.Fill("implementation", ("interface", false)));
        Assert.True(prompts.HasSection("implementation", "interface"));

        // A text without the markers has no part to keep.
        File.WriteAllText(Path.Combine(_repo, ".cid", "prompts", "implementation.md"), string.Join(end, "- Build it.", "- Run the tests.", ""));
        Assert.Equal(string.Join(end, "- Build it.", "- Run the tests."), prompts.Fill("implementation", ("interface", true)));
        Assert.False(prompts.HasSection("implementation", "interface"));
    }

    [Fact]
    public void Whatever_the_requirements_quote_of_the_markers_they_come_through_as_written_and_the_part_is_there_only_where_it_is_given()
    {
        // Texts made of the markers' own characters, line breaks among them, as a task on cid itself writes them.
        var quotes = Gen.Select(
            Gen.String[Gen.OneOf(Gen.Char["{}#/interface x"], Gen.Const('\n'), Gen.Const('\r')), 0, 60],
            Gen.Int[0, 4],
            (text, at) => text.Insert(Math.Min(at * 7, text.Length), at % 2 == 0 ? "\n{{#interface}}\n" : "\n{{/interface}}\n"));
        var prompts = new Prompts(_store, _repo);

        Gen.Select(quotes, Gen.Bool).Sample((quoted, given) =>
        {
            var filled = prompts.Fill("implementation", ("requirements", quoted), ("interface", given));
            Assert.Contains(quoted, filled);
            Assert.Equal(Count(quoted, "{{#interface}}"), Count(filled, "{{#interface}}"));
            Assert.Equal(Count(quoted, "{{/interface}}"), Count(filled, "{{/interface}}"));
            Assert.Equal(given, Flat(filled).Contains(Opening, StringComparison.Ordinal));
        }, iter: 300);
    }

    private static int Count(string text, string part) => Regex.Matches(text, Regex.Escape(part)).Count;

    [Theory]
    [InlineData("src/Web/Pages/Index.cshtml: the start page", true)]
    [InlineData("src/App/MainWindow.xaml: the window", true)]
    [InlineData("web/index.html: the page", true)]
    [InlineData("web/old/index.htm: the page", true)]
    [InlineData("web/src/Bell.jsx: the bell", true)]
    [InlineData("web/src/Bell.vue: the bell", true)]
    [InlineData("web/src/Bell.svelte: the bell", true)]
    [InlineData(@"src\Web\Components\Bell.razor.cs: the code behind the bell", true)]
    [InlineData("src/Core/Bell.cs: counts what the bell shows", false)]
    [InlineData("tools/html5lib.py: parses pages", false)]
    [InlineData("docs/*.razor: none there yet", false)]
    [InlineData("src/Payments/Gateway.Razorpay.cs: pays the bill", false)]
    [InlineData("docs/.vuepress/config.js: the site of the docs", false)]
    public void A_file_of_the_analysis_is_one_of_a_user_interface_by_its_type(string file, bool touched) =>
        Assert.Equal(touched, UserInterface.Touched(new AnalysisResult { Files = [file] }));

    [Fact]
    public void Only_the_files_and_the_criteria_of_accessibility_of_the_analysis_say_that_a_user_interface_is_touched()
    {
        Assert.False(UserInterface.Touched(null));
        Assert.False(UserInterface.Touched(new AnalysisResult { Plan = ["Change src/Web/Bell.razor"], Notes = ["Bell.razor shows the count"], Files = ["src/Core/Bell.cs: the count"] }));
        Assert.False(UserInterface.Touched(new AnalysisResult { Accessibility = [" ", ""] }));
        Assert.True(UserInterface.Touched(new AnalysisResult { Accessibility = ["2.4.3 Focus order: the list takes the focus when it opens"] }));
    }
}
