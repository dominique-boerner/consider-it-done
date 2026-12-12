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
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "report"], agent.Calls.Select(c => c.Name));
        var implementation = agent.Calls.Single(c => c.Name == "implementation");
        var fix = agent.Calls.Single(c => c.Name == "fix");
        Assert.True(fix.Resume);
        Assert.Equal(implementation.SessionId, fix.SessionId);
        Assert.Contains("R1-1", fix.Prompt);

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
        var report = agent.Calls.Single(c => c.Name == "report");
        Assert.Contains("Implementation / Fixed (R1-1)", report.Prompt);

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
