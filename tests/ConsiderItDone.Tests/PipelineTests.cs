using System.Text.Json;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

public sealed class PipelineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly string _repo;
    private readonly RunStore _store;
    private readonly CancellationToken _ct = CancellationToken.None;

    public PipelineTests()
    {
        _repo = Path.Combine(_root, "repo");
        _store = new RunStore(Path.Combine(_root, "home"));
        Directory.CreateDirectory(_repo);
        var git = new Git(_repo);
        git.RunAsync(_ct, "init", "-q", "-b", "main").Wait();
        git.RunAsync(_ct, "config", "user.name", "Test").Wait();
        git.RunAsync(_ct, "config", "user.email", "test@example.invalid").Wait();
        git.RunAsync(_ct, "config", "commit.gpgsign", "false").Wait();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Test\n");
        git.CommitAllAsync("Initial commit", _ct).Wait();
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task A_run_goes_from_the_question_to_the_pull_request_text()
    {
        var agent = new FakeAgent();
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);

        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(StageStatus.Skipped, state.Stage(StageId.Publish).Status);
        Assert.All(state.Stages.Take(4), stage => Assert.Equal(StageStatus.Done, stage.Status));

        // The user was asked, and the plan was only approved after the answer.
        Assert.Equal(["Which greeting?"], ui.Asked);

        // The reviewer sent the change back once; the implementer fixed it in its own session.
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Select(c => c.Name));
        var implementation = agent.Calls.Single(c => c.Name == "implementation");
        var fix = agent.Calls.First(c => c.Name == "fix");

        // What does not block goes to the implementer once the review has passed, and is not
        // reviewed again: the implementer is told so, and the journal says it for the report.
        var afterwards = agent.Calls.Last(c => c.Name == "fix");
        Assert.Contains("R2-1", afterwards.Prompt);
        Assert.Contains("Nobody reviews your change again", afterwards.Prompt);
        Assert.Contains("The reviewer reads your reason in the next round", fix.Prompt);
        Assert.True(fix.Resume);
        Assert.Equal(implementation.SessionId, fix.SessionId);
        Assert.Contains("R1-1", fix.Prompt);

        // The implementer starts from what the analyst read, with a short list of tools: every
        // tool is described anew in every step it takes.
        Assert.Contains("README.md: says where such files go", implementation.Prompt);
        Assert.Contains("Edit", implementation.Tools!);
        Assert.DoesNotContain("Agent", implementation.Tools!);
        Assert.Equal(implementation.Tools!, fix.Tools!);

        // Reviewers start fresh, read only, and never see how the implementer reasoned.
        var reviews = agent.Calls.Where(c => c.Name == "review").ToList();
        Assert.NotEqual(reviews[0].SessionId, reviews[1].SessionId);
        Assert.All(reviews, review =>
        {
            Assert.False(review.Resume);
            Assert.Equal(["Read", "Grep", "Glob"], review.Tools!);
            Assert.DoesNotContain(FakeAgent.Reasoning, review.Prompt);
            Assert.Contains("hello", review.Prompt); // the answer of the user is part of the requirements
        });
        Assert.Contains("R1-1", reviews[1].Prompt);
        Assert.Contains("Implementer (fixed)", reviews[1].Prompt);

        // The journal holds what a human should know, and the reporter gets it.
        var journal = _store.ReadJournal(state.Id);
        Assert.Contains(journal, e => e is { Kind: JournalKind.Question, Text: "Which greeting?" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Answer, Text: "hello" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Assumption, Stage: StageId.Implementation });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Finding, Ref: "R1-1" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Fixed, Ref: "R1-1" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Finding, Ref: "R2-1" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Rejected, Ref: "R2-1" });
        Assert.Contains(journal, e => e.Kind == JournalKind.Note && e.Text.Contains("was not reviewed again"));
        var report = agent.Calls.Single(c => c.Name == "report");
        Assert.Contains("Implementation / Fixed (R1-1)", report.Prompt);

        // It writes from that and from what the implementer said it did, not from reading the change.
        Assert.Contains(FakeAgent.Reasoning, report.Prompt);

        // The steps for a retest come from the one who built it. The report itself stays short:
        // the pipeline folds the journal in below it, word for word.
        Assert.Contains("1. Open greeting.txt: it says hello.", report.Prompt);
        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md"));
        Assert.StartsWith("## Summary", text);
        Assert.Contains(Texts.RunDetailsStart, text);
        Assert.Contains("- *fixed R1-1:* Spelled it right.", text);
        Assert.EndsWith("</details>\n", text.ReplaceLineEndings("\n"));

        // The result is a branch with two commits and a pull request text; nothing was pushed,
        // and the checkout of the user is as it was.
        Assert.Equal("Add greeting", state.PrTitle);
        Assert.True(File.Exists(_store.FilePath(state.Id, "pr.md")));
        var git = new Git(_repo);
        var commits = await git.LineAsync(_ct, "rev-list", "--count", $"{state.BaseCommit}..{state.Branch}");
        Assert.Equal("2", commits);
        Assert.Equal("hello\n", await git.RunAsync(_ct, "show", $"{state.Branch}:greeting.txt"));
        Assert.False(File.Exists(Path.Combine(_repo, "greeting.txt")));
        Assert.Equal("main", await git.LineAsync(_ct, "branch", "--show-current"));

        // What is on disk is what another surface would read.
        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(2, saved.Stage(StageId.Review).Round);
    }

    [Fact]
    public async Task Findings_that_stay_go_to_the_user_and_can_be_accepted()
    {
        var agent = new FakeAgent { AlwaysBlocking = true };
        var ui = new ScriptedUser { Escalation = EscalationChoice.Accept };
        var config = new CidConfig { MaxReviewRounds = 1 };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, ui, state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(1, ui.Escalations);
        Assert.DoesNotContain(agent.Calls, c => c.Name == "fix");
        Assert.Contains(
            _store.ReadJournal(state.Id),
            e => e.Kind == JournalKind.Human && e.Text.Contains("R1-1"));
    }

    [Fact]
    public async Task Nothing_is_implemented_when_the_user_turns_the_plan_down()
    {
        var agent = new FakeAgent();
        var ui = new ScriptedUser { Plan = new PlanDecision(PlanChoice.Abort) };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);

        Assert.Equal(RunStatus.Aborted, state.Status);
        Assert.DoesNotContain(agent.Calls, c => c.Name == "implementation");
    }

    [Fact]
    public async Task A_failing_agent_fails_the_run_with_its_reason()
    {
        var agent = new FakeAgent { FailOn = "implementation" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Contains("boom", state.Error);
        Assert.Equal(StageStatus.Failed, state.Stage(StageId.Implementation).Status);
    }

    [Fact]
    public async Task A_checkout_that_is_behind_can_start_from_the_main_branch_of_the_remote()
    {
        // A remote whose main branch has a commit this checkout lacks, as after a colleague pushed.
        var remote = Path.Combine(_root, "remote.git");
        var git = new Git(_repo);
        await git.RunAsync(_ct, "clone", "-q", "--bare", _repo, remote);
        await git.RunAsync(_ct, "remote", "add", "origin", remote);
        await git.RunAsync(_ct, "fetch", "-q", "origin");
        File.WriteAllText(Path.Combine(_repo, "newer.txt"), "newer\n");
        await git.CommitAllAsync("Newer work", _ct);
        await git.RunAsync(_ct, "push", "-q", "origin", "main");
        await git.RunAsync(_ct, "reset", "-q", "--hard", "HEAD~1");
        await git.RunAsync(_ct, "switch", "-q", "-c", "old-branch");

        var points = await StartPoints.FindAsync(_repo, new CidConfig(), _ct);

        Assert.False(points.Agree);
        Assert.Equal(1, points.Behind);
        Assert.Equal("old-branch", points.Here.BaseBranch);
        Assert.Equal("origin/main", points.Remote!.Ref);
        Assert.Equal("main", points.Remote.BaseBranch);

        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, points.Remote);

        Assert.Equal("main", state.BaseBranch);
        Assert.True(File.Exists(Path.Combine(state.WorktreePath, "newer.txt")));
        Assert.False(File.Exists(Path.Combine(_repo, "newer.txt")));
    }

    [Fact]
    public async Task Without_a_remote_a_run_starts_where_the_checkout_stands()
    {
        var points = await StartPoints.FindAsync(_repo, new CidConfig(), _ct);

        Assert.True(points.Agree);
        Assert.Null(points.Remote);
        Assert.Equal("main", points.Here.BaseBranch);
    }

    [Fact]
    public async Task An_implementer_that_changes_nothing_fails_the_run_with_its_reason()
    {
        var agent = new FakeAgent { ImplementsNothing = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Contains("The code this builds on is not here.", state.Error);
    }

    [Fact]
    public void The_terminal_can_be_pointed_to_the_cid_a_plugin_brought()
    {
        // A cid of its own in the bin folder, as install.ps1 leaves it, and one that came with a plugin.
        var bin = Terminal.BinDirectory(_store);
        var cli = Path.Combine(_root, "plugin", "cli");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(cli);
        File.WriteAllText(Terminal.ProgramIn(bin), "old");
        File.WriteAllText(Path.Combine(bin, "consider-it-done.dll"), "old");
        File.WriteAllText(Terminal.ProgramIn(cli), "new");
        Assert.Equal(TerminalLink.Elsewhere, Terminal.State(_store, cli));

        Terminal.Link(_store, cli, addToPath: false);

        // Only the two starters are left, and they start the copy of the plugin.
        Assert.Equal(TerminalLink.Here, Terminal.State(_store, cli));
        var left = Directory.EnumerateFiles(bin).Select(Path.GetFileNameWithoutExtension).Order().ToList();
        Assert.Equal(["cid", "consider-it-done"], left);
        Assert.All(Directory.EnumerateFiles(bin), starter => Assert.Contains(Terminal.ProgramIn(cli), File.ReadAllText(starter)));
        Assert.Equal(TerminalLink.Elsewhere, Terminal.State(_store, Path.Combine(_root, "another", "cli")));

        // A release of the plugin brings a cid without a program file, for every system: dotnet starts it.
        var portable = Path.Combine(_root, "released", "cli");
        Directory.CreateDirectory(portable);
        File.WriteAllText(Path.Combine(portable, "consider-it-done.dll"), "new");
        Terminal.Link(_store, portable, addToPath: false);
        Assert.Equal(TerminalLink.Here, Terminal.State(_store, portable));
        Assert.All(
            Directory.EnumerateFiles(bin),
            starter => Assert.Contains($"dotnet \"{Path.Combine(portable, "consider-it-done.dll")}\"", File.ReadAllText(starter)));

        // Nothing to point to, and the bin folder itself, are refused.
        Assert.Throws<PipelineException>(() => Terminal.Link(_store, Path.Combine(_root, "nothing"), addToPath: false));
        File.WriteAllText(Terminal.ProgramIn(bin), "own");
        Assert.Throws<PipelineException>(() => Terminal.Link(_store, bin, addToPath: false));
    }

    [Fact]
    public void A_stage_nobody_named_runs_on_its_default_model()
    {
        var untouched = new CidConfig();
        Assert.Equal("opus", untouched.ModelFor("analysis"));
        Assert.Equal("sonnet", untouched.ModelFor("report"));
        Assert.Null(untouched.ModelFor("implementation"));
        Assert.Null(untouched.ModelFor("review"));

        // Naming one stage leaves the others as they were; an empty name asks for Claude Code's own default.
        Directory.CreateDirectory(Path.GetDirectoryName(_store.ConfigPath)!);
        File.WriteAllText(_store.ConfigPath, """{ "models": { "review": "opus", "analysis": "" } }""");
        var set = CidConfig.Load(_store, null);
        Assert.Equal("opus", set.ModelFor("review"));
        Assert.Null(set.ModelFor("analysis"));
        Assert.Equal("sonnet", set.ModelFor("report"));
    }

    [Fact]
    public async Task Every_agent_is_told_the_language_the_user_set()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_store.ConfigPath)!);
        File.WriteAllText(_store.ConfigPath, """{ "language": "German" }""");
        var config = CidConfig.Load(_store, null);
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state).RunAsync(_ct);

        // Said last, so that it holds against what a prompt says about language itself.
        Assert.All(agent.Calls, call => Assert.Contains("Write everything a person reads in German", call.Prompt[call.Prompt.LastIndexOf("\n## ", StringComparison.Ordinal)..]));
    }

    [Fact]
    public async Task Without_a_language_no_agent_is_told_one()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.All(agent.Calls, call => Assert.DoesNotContain("## Language", call.Prompt));
    }

    [Theory]
    [InlineData("Add a dark theme to the settings", "add-a-dark-theme-to-the-settings")]
    [InlineData("Größe ändern!", "groesse-aendern")]
    [InlineData("???", "task")]
    [InlineData("Refactor the notification pipeline so plugins can hook in", "refactor-the-notification")]
    public void A_task_becomes_a_short_branch_name(string task, string expected) =>
        Assert.Equal(expected, Pipeline.Slug(task));

    private sealed class ScriptedUser : IRunInteraction
    {
        public List<string> Asked { get; } = [];
        public PlanDecision Plan { get; init; } = new(PlanChoice.Approve);
        public EscalationChoice Escalation { get; init; } = EscalationChoice.Abort;
        public int Escalations { get; private set; }

        public Task<IReadOnlyList<string>> AnswerQuestionsAsync(IReadOnlyList<AnalysisQuestion> questions, CancellationToken ct)
        {
            Asked.AddRange(questions.Select(q => q.Question));
            return Task.FromResult<IReadOnlyList<string>>(questions.Select(_ => "hello").ToList());
        }

        public Task<PlanDecision> ReviewPlanAsync(AnalysisResult analysis, CancellationToken ct) => Task.FromResult(Plan);

        public Task<EscalationChoice> ResolveEscalationAsync(IReadOnlyList<Finding> open, int rounds, CancellationToken ct)
        {
            Escalations++;
            return Task.FromResult(Escalation);
        }

        public Task<PublishChoice> ConfirmPublishAsync(PrDraft draft, CancellationToken ct) =>
            Task.FromResult(PublishChoice.KeepLocal);
    }

    /// <summary>Plays all four agents: asks one question, writes a typo, finds it, fixes it.</summary>
    private sealed class FakeAgent : IAgentRunner
    {
        public const string Reasoning = "I-thought-helo-was-fine";
        private int _reviews;

        public List<AgentRequest> Calls { get; } = [];
        public bool AlwaysBlocking { get; init; }
        public string? FailOn { get; init; }
        public bool ImplementsNothing { get; init; }

        public Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct)
        {
            Calls.Add(request);
            onActivity($"working on {request.Name}");
            if (request.Name == FailOn) return Task.FromResult(new AgentResult(false, null, "", 0, "boom"));

            var greeting = Path.Combine(request.WorkingDirectory, "greeting.txt");
            object result;
            switch (request.Name)
            {
                case "analysis" when !request.Resume:
                    result = new AnalysisResult
                    {
                        Understanding = "A greeting file is wanted.",
                        Questions = [new AnalysisQuestion { Question = "Which greeting?", Why = "It is the content.", Options = ["hello", "hi"] }],
                        Plan = ["Write greeting.txt"],
                    };
                    break;
                case "analysis":
                    result = new AnalysisResult
                    {
                        Understanding = "A file greeting.txt that says hello.",
                        Plan = ["Write greeting.txt with the word hello"],
                        Assumptions = ["Lower case"],
                        Files = ["README.md: says where such files go"],
                    };
                    break;
                case "implementation" when ImplementsNothing:
                    result = new ImplementationResult { Summary = "Nothing done.", OpenIssues = ["The code this builds on is not here."] };
                    break;
                case "implementation":
                    File.WriteAllText(greeting, "helo\n");
                    result = new ImplementationResult
                    {
                        Summary = Reasoning,
                        CommitMessage = "Add greeting",
                        Assumptions = ["A trailing newline is wanted"],
                        Verification = "Nothing to build.",
                        HowToTest = ["Open greeting.txt: it says hello."],
                    };
                    break;
                case "review":
                    _reviews++;
                    result = new ReviewResult
                    {
                        Summary = "Read it.",
                        Findings = _reviews == 1 || AlwaysBlocking
                            ? [new Finding { Severity = "blocking", File = "greeting.txt", Line = 1, Title = "Typo", Detail = "It says helo." }]
                            : [new Finding { Severity = "minor", File = "greeting.txt", Title = "No test", Detail = "Nothing checks the file." }],
                    };
                    break;
                case "fix" when request.Prompt.Contains("R2-1"):
                    result = new FixResult
                    {
                        CommitMessage = "Nothing",
                        Responses = [new FindingResponse { FindingId = "R2-1", Action = "rejected", Note = "A test is outside the requirements." }],
                    };
                    break;
                case "fix":
                    File.WriteAllText(greeting, "hello\n");
                    result = new FixResult
                    {
                        CommitMessage = "Fix typo in greeting",
                        Responses = [new FindingResponse { FindingId = "R1-1", Action = "fixed", Note = "Spelled it right." }],
                        Verification = "Read the file.",
                    };
                    break;
                case "report":
                    result = new PrDraft { Title = " Add greeting ", Body = "## Summary\n\nAdds a greeting." };
                    break;
                default:
                    throw new InvalidOperationException(request.Name);
            }

            var json = JsonSerializer.SerializeToElement(result, result.GetType(), Json.Indented);
            return Task.FromResult(new AgentResult(true, json, "", 0.01, null));
        }
    }
}
