using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>
/// What the tests of the pipeline share: a repository of their own for each test, and the fakes of the
/// agents, the user, gh and the queue. The tests are split by topic into classes of their own, as xUnit
/// runs the classes side by side and the tests of one class one after the other.
/// </summary>
public abstract class PipelineTestBase : IDisposable
{
    protected readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    protected readonly string _repo;
    protected readonly RunStore _store;
    protected readonly CancellationToken _ct = CancellationToken.None;

    protected PipelineTestBase()
    {
        _repo = Path.Combine(_root, "repo");
        _store = new RunStore(Path.Combine(_root, "home"));
        Copy(Template.Value, _repo);
    }

    /// <summary>
    /// The repository every test starts from, made once for all of them: each test gets a copy, as git is a
    /// process of its own for every command, and the tests run side by side. Git leaves out the upkeep it
    /// starts after a commit, which none of them needs.
    /// </summary>
    private static readonly Lazy<string> Template = new(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), "cid-tests", "template-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        var git = new Git(path);
        var ct = CancellationToken.None;
        git.RunAsync(ct, "init", "-q", "-b", "main").Wait();
        git.RunAsync(ct, "config", "user.name", "Test").Wait();
        git.RunAsync(ct, "config", "user.email", "test@example.invalid").Wait();
        git.RunAsync(ct, "config", "commit.gpgsign", "false").Wait();
        git.RunAsync(ct, "config", "maintenance.auto", "false").Wait();
        git.RunAsync(ct, "config", "gc.auto", "0").Wait();
        File.WriteAllText(Path.Combine(path, "README.md"), "# Test\n");
        git.CommitAllAsync("Initial commit", ct).Wait();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Delete(path);
        return path;
    });

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var folder in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, folder)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
    }

    public void Dispose()
    {
        Delete(_root);
        GC.SuppressFinalize(this);
    }

    private static void Delete(string path)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>What a schema an agent was given requires of its result: of the object named, where the result is inside one.</summary>
    protected static List<string?> Required(string schema, string? property)
    {
        var root = JsonDocument.Parse(schema).RootElement;
        var result = property is null ? root : root.GetProperty("properties").GetProperty(property);
        return result.GetProperty("required").EnumerateArray().Select(name => name.GetString()).ToList();
    }

    /// <summary>Gives the repository a remote with its main branch, as GitHub would be.</summary>
    protected async Task<Git> WithRemoteAsync()
    {
        var git = new Git(_repo);
        await git.RunAsync(_ct, "clone", "-q", "--bare", _repo, Path.Combine(_root, "remote.git"));
        await git.RunAsync(_ct, "remote", "add", "origin", Path.Combine(_root, "remote.git"));
        await git.RunAsync(_ct, "fetch", "-q", "origin");
        return git;
    }

    /// <summary>What another run or a colleague pushes to the main branch meanwhile.</summary>
    protected async Task<string> PushToMainAsync(Git git, string file, string content, string subject)
    {
        File.WriteAllText(Path.Combine(_repo, file), content);
        await git.CommitAllAsync(subject, _ct);
        await git.RunAsync(_ct, "push", "-q", "origin", "main");
        return await git.LineAsync(_ct, "rev-parse", "HEAD");
    }

    /// <summary>
    /// Gives the repository a remote on a server, as a clone from GitLab or GitHub has it: git is told
    /// where it really is, a folder beside the repository.
    /// </summary>
    protected async Task<Git> WithGitLabRemoteAsync(string address = "https://gitlab.example.com/team/repo.git")
    {
        var git = new Git(_repo);
        var bare = Path.Combine(_root, "remote.git");
        await git.RunAsync(_ct, "clone", "-q", "--bare", _repo, bare);
        await git.RunAsync(_ct, "remote", "add", "origin", address);
        await git.RunAsync(_ct, "config", $"url.{bare.Replace('\\', '/')}.insteadOf", address);
        await git.RunAsync(_ct, "fetch", "-q", "origin");
        return git;
    }

    protected const string PrUrl = "https://github.com/example/repo/pull/1";

    /// <summary>A run that is done, whose branch was pushed and its pull request opened, as on the user's word.</summary>
    protected async Task<RunState> PublishedAsync(Git git, FakeAgent agent)
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);
        Assert.Equal(RunStatus.Done, state.Status);
        await git.RunAsync(_ct, "push", "-q", "origin", state.Branch);
        await Worktrees.RemoveAsync(state, _ct);
        state.PrUrl = PrUrl;
        state.Stage(StageId.Publish).Status = StageStatus.Done;
        state.Stage(StageId.Publish).Detail = PrUrl;
        _store.Save(state);
        return state;
    }

    /// <summary>The branch of a run as the remote has it, which is what the pull request shows.</summary>
    protected Git Remote() => new(Path.Combine(_root, "remote.git"));

    protected void WriteLines(string name, int count) =>
        File.WriteAllText(Path.Combine(_repo, name), string.Concat(Enumerable.Range(1, count).Select(i => $"line {i}\n")));

    /// <summary>Commits everything at the given time. <see cref="Git"/> cannot date a commit, and git log --since goes by that date.</summary>
    protected void CommitAt(DateTimeOffset when, string message)
    {
        new Git(_repo).RunAsync(_ct, "add", "-A").Wait();
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repo,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "commit", "-q", "-m", message }) info.ArgumentList.Add(arg);
        info.Environment["GIT_AUTHOR_DATE"] = info.Environment["GIT_COMMITTER_DATE"] = $"{when.ToUnixTimeSeconds()} +0000";
        using var process = Process.Start(info)!;
        var said = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, said.Result);
    }

    // ---- Mutation testing -------------------------------------------------------------------

    protected static List<Mutant> TwoMutants() =>
    [
        new()
        {
            File = "greeting.cs", Line = 1, Original = "\"helo\"", Replacement = "\"bye\"", Breaks = "It says goodbye.",
            Tests = [new MutantTest { File = "tests/GreetingTests.cs", Selector = "GreetingTests" }],
            Caught = true, Reason = "GreetingTests.Says_hello compares the word.",
        },
        new()
        {
            File = "greeting.cs", Line = 2, Original = "Trim()", Replacement = "TrimEnd()", Breaks = "A space in front stays.",
            Tests = [new MutantTest { File = "tests/GreetingTests.cs", Selector = "GreetingTests" }],
            Caught = false, Reason = "No test has a space in front.",
        },
    ];

    // ---- The implementer's answer to a fault, tried again ---------------------------------------

    protected static CidConfig Measuring() => new()
    {
        Mutation = "measured",
        MutationBuild = "build {module}",
        MutationTest = "test {module} --only {test} ({file})",
    };

    protected const string GreetingRun = "test tests --only GreetingTests (tests/GreetingTests.cs)";
    protected const string SpaceRun = "test tests --only SpaceTests (tests/SpaceTests.cs)";
    protected const string CodeAsWritten = "return \"helo\";\nreturn word.Trim();\n";

    /// <summary>
    /// Test runs in which GreetingTests notices a wrong word, and SpaceTests, where there is one, a space
    /// left in front, wherever the trimming is.
    /// </summary>
    protected static ShellRunner TestRuns(List<string> commands) => (line, directory, _) =>
    {
        commands.Add(line);
        var code = File.ReadAllText(Path.Combine(directory, "greeting.cs"));
        var fails = line.StartsWith("test", StringComparison.Ordinal)
            && (!code.Contains("\"helo\"") || (line.Contains("--only SpaceTests") && code.Contains("TrimEnd(")));
        return Task.FromResult(new ProcResult(fails ? 1 : 0, "ran", ""));
    };

    /// <summary>What the journal says about a fault after the implementer answered: all but the finding itself and that answer.</summary>
    protected List<JournalEntry> SaidAfterTheAnswer(RunState state, string id) =>
        _store.ReadJournal(state.Id).Where(e => e.Stage == StageId.Mutation && e.Ref == id && e.Kind != JournalKind.Finding).ToList();

    /// <param name="code">What greeting.cs holds after the run: as the implementer wrote it, where no fix changed it.</param>
    protected async Task AssertNoFaultStayedAsync(RunState state, string code = CodeAsWritten)
    {
        Assert.Equal(code, await new Git(_repo).RunAsync(_ct, "show", $"{state.Branch}:greeting.cs"));
        Assert.Equal(code, File.ReadAllText(Path.Combine(state.WorktreePath, "greeting.cs")));
        Assert.Equal("", (await new Git(state.WorktreePath).RunAsync(_ct, "status", "--porcelain")).Trim());
    }

    // ---- Rules from what the user finds after the end -------------------------------------------

    protected const string Lesson = "Decide on the state on disk, not on what a list still shows.";

    // ---- Taking a run up again where it stopped -------------------------------------------------

    /// <summary>What the end of the process that works a run does to it, as when Meerkat exits: it is interrupted, not aborted.</summary>
    protected static void Interrupt(Pipeline pipeline, CancellationTokenSource cancel)
    {
        pipeline.Interrupt();
        cancel.Cancel();
    }

    /// <summary>The same, while an agent is at work: its process is killed, and the call ends with the cancellation.</summary>
    protected static Exception Killed(Pipeline pipeline, CancellationTokenSource cancel)
    {
        Interrupt(pipeline, cancel);
        return new OperationCanceledException(cancel.Token);
    }

    // ---- The queue ---------------------------------------------------------------------------

    protected const string QueueAddress = "https://queue.example.invalid";

    /// <summary>A run of a task of the queue, taken by Alex, as cid take and Take in Meerkat set it up.</summary>
    protected async Task<RunState> QueuedAsync()
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "# SHOP-1: Add a greeting", _ct);
        state.Queue = new QueueLink { Server = QueueAddress, TaskId = "t1", Key = "SHOP-1", TakenBy = "Alex" };
        _store.Save(state);
        return state;
    }

    protected static QueueClient Client(FakeQueue queue) => new(new HttpClient(queue), QueueAddress, "s3cret");

    protected static string? Text(JsonObject? body, string key) => body?[key] is JsonValue value ? value.GetValue<string>() : null;

    /// <summary>Plays the queue: notes what it was told, and answers as the queue does.</summary>
    protected sealed class FakeQueue : HttpMessageHandler
    {
        public List<(string Method, string Path, JsonObject? Body)> Told { get; } = [];

        /// <summary>No queue answers at the address, as when it is down or the network is.</summary>
        public bool Unreachable { get; init; }

        /// <summary>The task as it is now, no longer the run's: given back by hand, and maybe taken by someone else.</summary>
        public QueueTask? Meanwhile { get; init; }

        /// <summary>Where set, it answers only once this is through, as a queue that is slow.</summary>
        public TaskCompletionSource? Holds { get; init; }

        /// <summary>The task is no longer in the queue: it was removed meanwhile.</summary>
        public bool Gone { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Unreachable) throw new HttpRequestException("No such host is known.");
            Assert.Equal("Bearer s3cret", request.Headers.Authorization?.ToString());
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) as JsonObject;
            var path = request.RequestUri!.AbsolutePath;
            lock (Told) Told.Add((request.Method.Method, path, body));
            if (Holds is { } held) await held.Task.WaitAsync(ct);
            if (Gone)
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error": "There is no task t1."}""") };
            if (Meanwhile is not null)
                return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(JsonSerializer.Serialize(Meanwhile, Json.Line)) };

            var task = new QueueTask
            {
                Id = "t1",
                Key = "SHOP-1",
                Status = path.EndsWith("/done", StringComparison.Ordinal) ? QueueTaskStatus.Done : QueueTaskStatus.Open,
                PrUrl = Text(body, "pr_url"),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(task, Json.Line)) };
        }
    }

    /// <summary>A small PNG, written where a user keeps a mockup. The pipeline copies it and never decodes it.</summary>
    protected string Image(string name, string folder = "pictures", byte mark = 0)
    {
        var directory = Path.Combine(_root, folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, [.. Convert.FromBase64String(OnePixel), mark]);
        return path;
    }

    protected const string OnePixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    // ---- The pictures the agents looked at ------------------------------------------------------

    protected const string Light = "The pill in the light look. Checked: the percentage is readable.";

    /// <summary>The implementer, as it saves what it looked at: two pictures, and some that cannot be kept.</summary>
    protected void LooksAtThePill(AgentRequest request)
    {
        if (request.Name != "implementation") return;
        var folder = request.ExtraDirectories.Last();
        File.Copy(Image("pill-light.png"), Path.Combine(folder, "pill-light.png"), overwrite: true);
        File.Copy(Image("pill-dark.png", mark: 1), Path.Combine(folder, "pill-dark.png"), overwrite: true);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "not a picture");
        File.WriteAllText(
            Path.Combine(folder, Pictures.ListName),
            JsonSerializer.Serialize(new object[]
            {
                new { file = "pill-light.png", shows = "The pill in the light look", @checked = "the percentage is readable" },
                new { file = "pill-dark.png", shows = "The pill in the dark look.", @checked = "" },
                new { file = "notes.txt", shows = "Notes", @checked = "" },
                new { file = "../escape.png", shows = "Elsewhere", @checked = "" },
                new { file = "missing.png", shows = "Nothing", @checked = "" },
            }));
    }

    protected sealed class ScriptedUser : IRunInteraction
    {
        public List<string> Asked { get; } = [];
        public PlanDecision Plan { get; init; } = new(PlanChoice.Approve);
        public EscalationChoice Escalation { get; init; } = EscalationChoice.Abort;
        public int Escalations { get; private set; }
        public int Plans { get; private set; }

        /// <summary>Done instead of answering, once, when the run asks this: the question waits until it is taken back.</summary>
        public Dictionary<AskKind, Action> Instead { get; } = [];

        private bool Waits<T>(AskKind kind, CancellationToken ct, out Task<T> waiting)
        {
            waiting = Task.FromResult(default(T)!);
            if (!Instead.Remove(kind, out var act)) return false;
            var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => source.TrySetCanceled(ct));
            act();
            waiting = source.Task;
            return true;
        }

        public Task<IReadOnlyList<string>> AnswerQuestionsAsync(IReadOnlyList<AnalysisQuestion> questions, CancellationToken ct)
        {
            Asked.AddRange(questions.Select(q => q.Question));
            if (Waits<IReadOnlyList<string>>(AskKind.Questions, ct, out var waiting)) return waiting;
            return Task.FromResult<IReadOnlyList<string>>(questions.Select(_ => "hello").ToList());
        }

        public Task<PlanDecision> ReviewPlanAsync(AnalysisResult analysis, CancellationToken ct)
        {
            Plans++;
            return Waits<PlanDecision>(AskKind.Plan, ct, out var waiting) ? waiting : Task.FromResult(Plan);
        }

        public Task<EscalationChoice> ResolveEscalationAsync(IReadOnlyList<Finding> open, int rounds, CancellationToken ct)
        {
            Escalations++;
            return Waits<EscalationChoice>(AskKind.Escalation, ct, out var waiting) ? waiting : Task.FromResult(Escalation);
        }

        /// <summary>Done instead of deciding, once, when the pull request is asked about: the question waits until it is taken back.</summary>
        public Action? AtPublish { get; set; }
        public int Publishes { get; private set; }

        /// <summary>What is decided when the pull request is asked about.</summary>
        public PublishChoice Publishing { get; init; } = PublishChoice.KeepLocal;

        public Task<PublishChoice> ConfirmPublishAsync(PrDraft draft, CancellationToken ct)
        {
            Publishes++;
            if (AtPublish is not { } act) return Task.FromResult(Publishing);
            AtPublish = null;
            var waiting = new TaskCompletionSource<PublishChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => waiting.TrySetCanceled(ct));
            act();
            return waiting.Task;
        }

        public List<PermissionQuestion> Permissions { get; } = [];
        public Func<PermissionQuestion, PermissionAnswer> Permit { get; init; } = _ => new PermissionAnswer(true);

        public Task<PermissionAnswer> AllowAsync(PermissionQuestion question, CancellationToken ct)
        {
            Permissions.Add(question);
            return Task.FromResult(Permit(question));
        }

        /// <summary>The rules proposed to the user, in the order they were asked about.</summary>
        public List<string> Proposed { get; } = [];

        /// <summary>What the user decides on a proposed rule; without it, they decline.</summary>
        public Func<string, RuleDecision> Rule { get; init; } = _ => new RuleDecision(false);

        public Task<RuleDecision> ConfirmRuleAsync(string rule, CancellationToken ct)
        {
            Proposed.Add(rule);
            return Waits<RuleDecision>(AskKind.Rule, ct, out var waiting) ? waiting : Task.FromResult(Rule(rule));
        }
    }

    /// <summary>Plays gh for a pull request: opens it, says how it stands, and takes its new text.</summary>
    protected sealed class FakeGh
    {
        public string State { get; init; } = "OPEN";

        /// <summary>The first two words of each call, such as "pr view".</summary>
        public List<string> Calls { get; } = [];

        /// <summary>The arguments of each call that opened a pull request.</summary>
        public List<IReadOnlyList<string>> Created { get; } = [];

        public Task<ProcResult> RunAsync(IReadOnlyList<string> args, string directory, CancellationToken ct)
        {
            Calls.Add(string.Join(' ', args.Take(2)));
            if (args is ["pr", "create", ..]) Created.Add(args);
            return Task.FromResult(args switch
            {
                ["pr", "view", PrUrl, ..] => new ProcResult(0, $$"""{"state":"{{State}}","mergeable":"CONFLICTING"}""", ""),
                ["pr", "edit", PrUrl, ..] => new ProcResult(0, "", ""),
                ["pr", "create", ..] => new ProcResult(0, "https://github.com/example/repo/pull/2\n", ""),
                _ => new ProcResult(1, "", $"unexpected: gh {string.Join(' ', args)}"),
            });
        }
    }

    /// <summary>Plays glab for one project on GitLab, team/repo: opens its merge request, says how it stands, and takes its new text.</summary>
    protected sealed class FakeGlab
    {
        /// <summary>The merge request it opens on gitlab.example.com; on another host, the same on that host.</summary>
        public const string Url = "https://gitlab.example.com/team/repo/-/merge_requests/1";

        public string State { get; set; } = "opened";
        public bool HasConflicts { get; set; }
        public string DetailedStatus { get; set; } = "mergeable";

        /// <summary>What it answers as the address of the merge request it opened, where that is not its own: what a server one cannot trust would say.</summary>
        public string? WebUrl { get; set; }

        /// <summary>Whether the branch has its merge request open already, as after an attempt that was cut off: GitLab then refuses to open another.</summary>
        public bool OpenAlready { get; set; }

        /// <summary>Whether giving a merge request a new title and text fails, as with a network that drops.</summary>
        public bool UpdateFails { get; set; }

        /// <summary>Each call: its method, where it went, and what it sent, read while the call ran.</summary>
        public List<(string Method, string Endpoint, string Hostname, string Body)> Calls { get; } = [];

        public Task<ProcResult> RunAsync(IReadOnlyList<string> args, string directory, CancellationToken ct)
        {
            if (args is not ["api", var endpoint, "--hostname", var hostname, ..])
                return Task.FromResult(new ProcResult(1, "", $"unexpected: glab {string.Join(' ', args)}"));

            string? After(string flag) => args.ToList().IndexOf(flag) is >= 0 and var at && at + 1 < args.Count ? args[at + 1] : null;
            var method = After("--method") ?? "GET";
            var body = After("--input") is { } input ? File.ReadAllText(input) : "";
            lock (Calls) Calls.Add((method, endpoint, hostname, body));

            var url = $"https://{hostname}/team/repo/-/merge_requests/1";
            var request = $$"""{"iid":1,"web_url":"{{url}}","state":"{{State}}","has_conflicts":{{(HasConflicts ? "true" : "false")}},"detailed_merge_status":"{{DetailedStatus}}"}""";
            return Task.FromResult((method, endpoint) switch
            {
                ("GET", "projects/team%2Frepo") => new ProcResult(0, """{"default_branch":"main"}""", ""),
                ("POST", "projects/team%2Frepo/merge_requests") when OpenAlready => new ProcResult(
                    1, """{"message":["Another open merge request already exists for this source branch: !1"]}""", "glab: 409 Conflict (HTTP 409)"),
                ("GET", _) when endpoint.StartsWith("projects/team%2Frepo/merge_requests?state=opened&source_branch=", StringComparison.Ordinal) =>
                    new ProcResult(0, OpenAlready ? $$"""[{"iid":1,"web_url":"{{WebUrl ?? url}}","state":"opened"}]""" : "[]", ""),
                ("POST", "projects/team%2Frepo/merge_requests") => new ProcResult(0, JsonSerializer.Serialize(new Dictionary<string, object> { ["iid"] = 1, ["web_url"] = WebUrl ?? url }), ""),
                ("PUT", "projects/team%2Frepo/merge_requests/1") when UpdateFails => new ProcResult(1, "", "glab: 502 Bad Gateway (HTTP 502)"),
                ("PUT", "projects/team%2Frepo/merge_requests/1") => new ProcResult(0, "{}", ""),
                ("GET", "projects/team%2Frepo/merge_requests/1") => new ProcResult(0, request, ""),
                ("GET", "projects/team%2Frepo/merge_requests?state=opened&per_page=100&with_merge_status_recheck=true") =>
                    new ProcResult(0, State == "opened" ? $"[{request}]" : "[]", ""),
                _ => new ProcResult(1, "", $"unexpected: glab {string.Join(' ', args)}"),
            });
        }
    }

    /// <summary>Plays all four agents: asks one question, writes a typo, finds it, fixes it.</summary>
    protected sealed class FakeAgent : IAgentRunner
    {
        public const string Reasoning = "I-thought-helo-was-fine";
        private int _reviews;

        public List<AgentRequest> Calls { get; } = [];
        public List<PermissionAnswer> Answers { get; } = [];

        /// <summary>Called as each call begins: where a test has the user write while an agent works.</summary>
        public Action<AgentRequest>? During { get; set; }

        /// <summary>What the agents took from their mailbox, as a real one reads what comes in while it works.</summary>
        public List<string> Read { get; } = [];

        /// <summary>The implementer stops once to ask how to go on.</summary>
        public bool StopsToAsk { get; init; }

        /// <summary>What the implementer does when it is told what came in on the main branch, given its worktree.</summary>
        public Action<string>? CatchesUp { get; init; }

        /// <summary>Where the analyst says the task meets another run at work.</summary>
        public List<string> Overlaps { get; init; } = [];

        /// <summary>The patterns the analyst says the plan follows.</summary>
        public List<string> Patterns { get; init; } = [];

        /// <summary>Where the analyst says the plan extends code that has outgrown its place.</summary>
        public List<string> Structure { get; init; } = [];

        /// <summary>What the implementer changes besides greeting.txt, given its worktree.</summary>
        public Action<string>? AlsoChanges { get; init; }

        /// <summary>Whether the implementer changes something for what the user asks, or only answers.</summary>
        public bool DoesWhatIsAsked { get; init; } = true;

        /// <summary>What the implementer says each request of the user was: "correction", "wish", or nothing, as an own copy of the prompt would leave it.</summary>
        public string RequestKind { get; init; } = "wish";

        /// <summary>Taken up again in the round of what the user asked, the implementer answers none of the requests.</summary>
        public bool GoesOnWithoutAnswers { get; init; }
        public bool AlwaysBlocking { get; init; }
        public string? FailOn { get; init; }

        /// <summary>The agent named in <see cref="FailOn"/> fails its first call only, as one does that ran into its time or the usage limit.</summary>
        public bool FailsOnce { get; init; }

        private bool _failed;

        /// <summary>The agent of this name runs into the limit of the plan in its first calls, as Claude Code reports it.</summary>
        public string? LimitOn { get; init; }
        public UsageLimit LimitHit { get; init; } = new("session", null);

        /// <summary>In how many calls the agent of <see cref="LimitOn"/> is refused.</summary>
        public int Limits { get; init; } = 1;
        private int _limited;

        /// <summary>Sessions Claude Code no longer has: a call that takes one up again fails, as it does there.</summary>
        public HashSet<string> Forgotten { get; } = [];
        public bool ImplementsNothing { get; init; }

        /// <summary>The implementer returns its result inside the object it was asked for, as a real one does.</summary>
        public bool Wraps { get; init; }

        /// <summary>Whether the implementer meets something the settings of Claude Code leave to the user.</summary>
        public bool Asks { get; init; }

        /// <summary>The analyst answers the task instead of planning a change.</summary>
        public string? Answer { get; init; }

        /// <summary>What the implementer asks leave for besides, one after the other.</summary>
        public List<ToolCall> AsksFor { get; init; } = [];

        /// <summary>The implementer also writes a file of code, with a test project beside it.</summary>
        public bool WritesCode { get; init; }

        /// <summary>What the mutation tester proposes.</summary>
        public List<Mutant> Mutants { get; init; } = [];

        /// <summary>What the implementer answers to a fault the tests did not notice: "fixed" or "rejected".</summary>
        public string MutantAction { get; init; } = "fixed";

        private bool Fixes => !MutantAction.Trim().Equals("rejected", StringComparison.OrdinalIgnoreCase);

        /// <summary>The first review finds nothing that blocks, so what there is goes to the implementer after it.</summary>
        public bool PassesAtOnce { get; init; }

        /// <summary>How the prompt of the review of the fixes after the review is told from that of a whole round.</summary>
        public const string ReviewOfTheFixes = "## What they answer";

        /// <summary>The first review of the fixes after the review finds that one of them breaks something; the implementer mends it.</summary>
        public bool FixBreaksOnce { get; init; }

        private int _reviewsOfTheFixes;

        /// <summary>How the prompt of the review of what bringing the branch up to date changed is told from the others.</summary>
        public const string ReviewOfTheMerge = "## What bringing the branch up to date changed";

        /// <summary>The first review of what bringing the branch up to date changed finds that it drops what came in; the implementer mends it.</summary>
        public bool MergeBreaksOnce { get; init; }

        private int _reviewsOfTheMerge;

        /// <summary>The tests the implementer names in that answer. It writes the file of each, as one that added a test does.</summary>
        public List<MutantTest> MutantTests { get; init; } = [];

        /// <summary>What else the implementer changes where it answers that it fixed a fault, given its worktree: such as moving the code of the fault.</summary>
        public Action<string>? FixMoves { get; init; }

        /// <summary>How the prompt that asks the mutation tester to place a fault anew is told from its first one.</summary>
        public const string PlacingAnew = "## The fault to place anew";

        /// <summary>Where the mutation tester places a fault anew whose code the fix moved; asked without one, it fails the test.</summary>
        public MutantPlacement? Placement { get; init; }

        /// <summary>The call that asks the mutation tester to place a fault anew fails, as one does that ran into its time.</summary>
        public bool PlacingFails { get; init; }

        /// <summary>In how many calls to place a fault anew the mutation tester runs into the limit of the plan, as <see cref="LimitHit"/>.</summary>
        public int PlacingLimits { get; init; }
        private int _placingLimited;

        /// <summary>The lesson the implementer gives with each answer to what the user asks, asked for or not.</summary>
        public string Lesson { get; init; } = "";

        /// <summary>Where set, the lesson it gives with the answer to the request of that id, in place of <see cref="Lesson"/>.</summary>
        public Func<string, string>? LessonFor { get; init; }

        /// <summary>Where set, the message it gives for the commit that keeps a lesson, made from the lesson.</summary>
        public Func<string, string>? LessonMessage { get; init; }

        /// <summary>What the reviewer of failure paths finds in its first round; nothing in later ones.</summary>
        public List<Finding> FailureFindings { get; init; } = [];

        /// <summary>The acceptance criteria of the analysis, the tests the implementer names for them, and those the first fix round adds.</summary>
        public List<string> Acceptance { get; init; } = [];
        public List<Threat> Threats { get; init; } = [];
        public List<string> Accessibility { get; init; } = [];
        public List<string> HotPaths { get; init; } = [];
        public List<Measurement> Measurements { get; init; } = [];
        public List<AcceptanceTest> AcceptanceTests { get; init; } = [];
        public List<AcceptanceTest> FixedAcceptanceTests { get; init; } = [];

        /// <summary>The files the analyst names for the implementer, each with what is found there.</summary>
        public List<string> Files { get; init; } = ["README.md: says where such files go"];

        /// <summary>The lines of a user interface the implementer says it broke by hand, and what noticed each; set between runs to have a later answer name others.</summary>
        public List<string> BrokenByHand { get; set; } = [];

        /// <summary>What the implementer leaves open in its first answer.</summary>
        public List<string> LeavesOpen { get; init; } = [];

        /// <summary>What it leaves open once it is asked to settle what it left open without a reason.</summary>
        public List<string> StillOpen { get; init; } = [];

        /// <summary>How the prompt that asks the implementer to settle what it left open is told apart.</summary>
        public const string LeftOpenWithoutReason = "You left these points open without saying why";

        /// <summary>The ids of what the user asks that the implementer does not do: it answers them with "rejected".</summary>
        public HashSet<string> Rejects { get; init; } = [];

        /// <summary>The rule the first review finds the change to break; that finding blocks.</summary>
        public string? BreaksRule { get; init; }

        /// <summary>How many steps the reporter leaves for a person, none below one; set between runs to have a report written again count otherwise.</summary>
        public int RetestSteps { get; set; } = 1;

        /// <summary>What the reporter returns, where a test needs particular parts; without it, one change and <see cref="RetestSteps"/> steps.</summary>
        public ReportResult? Report { get; set; }

        public Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct)
        {
            // Under the lock a test takes that counts the calls while the run goes on, on a thread of its own.
            lock (Calls) Calls.Add(request);
            onActivity($"working on {request.Name}");
            request.Said?.Invoke($"Looking at {request.Name}.");
            During?.Invoke(request);
            if (request.Inbox is { } inbox) Read.AddRange(inbox.TakeAll());

            // Where it has someone to ask, the implementer asks before it runs the tests.
            if (Asks && request is { Name: "implementation", Permission: { } ask })
                Answers.Add(ask(new ToolCall("Bash", "Run the tests", "dotnet test"), ct).GetAwaiter().GetResult());
            if (request is { Name: "implementation", Permission: { } leave })
                foreach (var call in AsksFor) Answers.Add(leave(call, ct).GetAwaiter().GetResult());
            if (request.Resume && Forgotten.Contains(request.SessionId))
                return Task.FromResult(new AgentResult(false, null, "", 0, $"No conversation found with session ID: {request.SessionId}"));
            const string said = "You've hit your 5-hour limit · resets 3:50pm (Europe/Berlin)";
            if (request.Name == LimitOn && _limited < Limits)
            {
                _limited++;
                return Task.FromResult(new AgentResult(false, null, said, 0.5, said) { Limit = LimitHit });
            }

            if (request.Name == "mutation" && request.Prompt.Contains(PlacingAnew) && _placingLimited < PlacingLimits)
            {
                _placingLimited++;
                return Task.FromResult(new AgentResult(false, null, said, 0.5, said) { Limit = LimitHit });
            }

            if (request.Name == FailOn && !(FailsOnce && _failed))
            {
                _failed = true;
                return Task.FromResult(new AgentResult(false, null, "", 0, "boom"));
            }

            var greeting = Path.Combine(request.WorkingDirectory, "greeting.txt");
            object result;
            switch (request.Name)
            {
                case "analysis" when Answer is not null:
                    result = new AnalysisResult { Understanding = "An analysis is wanted.", Answer = Answer };
                    break;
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
                        Decisions = ["One file for the greeting, not a line in README.md"],
                        Plan = ["Write greeting.txt with the word hello"],
                        Assumptions = ["Lower case"],
                        Notes = ["Write greeting.txt in the root with File.WriteAllText", "No test: the file is data"],
                        Acceptance = Acceptance,
                        Threats = Threats,
                        Accessibility = Accessibility,
                        HotPaths = HotPaths,
                        Files = Files,
                        Overlaps = Overlaps,
                        Patterns = Patterns,
                        Structure = Structure,
                    };
                    break;
                case "implementation" when StopsToAsk && !request.Resume:
                    result = new ImplementationResult
                    {
                        Summary = "Stopped before writing.",
                        Question = new AnalysisQuestion { Question = "Bytes or lines?", Why = "The code cuts by bytes; the task says lines.", Options = ["Lines", "Bytes"] },
                    };
                    break;
                case "implementation" when ImplementsNothing:
                    result = new ImplementationResult { Summary = "Nothing done: the code this builds on is not here.\n\nRead the places again.", OpenIssues = ["Finding 4 needs more care."] };
                    break;
                case "mutation" when request.Prompt.Contains(PlacingAnew) && PlacingFails:
                    return Task.FromResult(new AgentResult(false, null, "", 0.01, "it ran out of time"));
                case "mutation" when request.Prompt.Contains(PlacingAnew):
                    result = Placement ?? throw new InvalidOperationException("The mutation tester was asked to place a fault anew.");
                    break;
                case "mutation":
                    result = new MutationProposal { Mutants = Mutants };
                    break;
                case "implementation" when request.Prompt.Contains(LeftOpenWithoutReason):
                    File.WriteAllText(greeting, "hello\n");
                    result = new ImplementationResult { Summary = "Settled what was left open.", OpenIssues = StillOpen };
                    break;
                case "implementation":
                    File.WriteAllText(greeting, "helo\n");
                    AlsoChanges?.Invoke(request.WorkingDirectory);
                    if (WritesCode)
                    {
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "greeting.cs"), "return \"helo\";\nreturn word.Trim();\n");
                        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "Tests.csproj"), "<Project />\n");
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "GreetingTests.cs"), "// tests\n");
                    }

                    result = new ImplementationResult
                    {
                        Summary = Reasoning,
                        CommitMessage = "Add greeting",
                        Assumptions = ["A trailing newline is wanted"],
                        Verification = "Nothing to build.",
                        Tried = ["Ran greeting.txt through cat: it says helo.", " ", "Ran wc -l on greeting.txt: 1 line."],
                        HowToTest = ["Open greeting.txt in the editor you use: it says hello. Needs a person: an app on a display."],
                        AcceptanceTests = AcceptanceTests,
                        Measurements = Measurements,
                        BrokenByHand = BrokenByHand,
                        OpenIssues = LeavesOpen,
                    };
                    break;
                case "review" when BreaksRule is not null && _reviews == 0:
                    _reviews++;
                    result = new ReviewResult
                    {
                        Summary = "Read it.",
                        Findings = [new Finding { Severity = "blocking", File = "greeting.txt", Line = 1, Title = "Written before it is checked", Detail = "It writes the file and checks the word after.", Rule = BreaksRule }],
                    };
                    break;
                case "review-failures":
                    result = new ReviewResult
                    {
                        Summary = FailureFindings.Count > 0 ? "A write that fails half way." : "Nothing of this kind here.",
                        Findings = Calls.Count(call => call.Name == "review-failures") == 1 ? FailureFindings : [],
                    };
                    break;
                case "review" when request.Prompt.Contains(ReviewOfTheMerge):
                    _reviews++;
                    result = new ReviewResult
                    {
                        Summary = "Read the merge.",
                        Findings = ++_reviewsOfTheMerge == 1 && MergeBreaksOnce
                            ? [new Finding { Severity = "blocking", File = "greeting.txt", Line = 1, Title = "Drops what came in", Detail = "The resolution lost the greeting of the other change." }]
                            : [new Finding { Severity = "minor", File = "greeting.txt", Title = "Says not which it keeps", Detail = "Nothing says why this greeting won." }],
                    };
                    break;
                case "review" when request.Prompt.Contains(ReviewOfTheFixes):
                    _reviews++;
                    result = new ReviewResult
                    {
                        Summary = "Read the fixes.",
                        Findings = ++_reviewsOfTheFixes == 1 && FixBreaksOnce
                            ? [new Finding { Severity = "blocking", File = "greeting.txt", Line = 1, Title = "Breaks the greeting", Detail = "The fix lost the last line." }]
                            : [new Finding { Severity = "minor", File = "greeting.txt", Title = "Short of its finding", Detail = "The test checks only the first line." }],
                    };
                    break;
                case "review":
                    _reviews++;
                    result = new ReviewResult
                    {
                        Summary = "Read it.",
                        Findings = (_reviews == 1 && !PassesAtOnce) || AlwaysBlocking
                            ? [new Finding { Severity = "blocking", File = "greeting.txt", Line = 1, Title = "Typo", Detail = "It says helo." }]
                            : [new Finding { Severity = "minor", File = "greeting.txt", Title = "No test", Detail = "Nothing checks the file." }],
                    };
                    break;
                case "fix" when request.Prompt.Contains("## What came in on"):
                    CatchesUp?.Invoke(request.WorkingDirectory);
                    result = new FixResult { CommitMessage = "", Verification = "Built it and ran the tests: they pass." };
                    break;
                case "fix" when request.Prompt.Contains("## What the user asks"):
                    result = Requests(request.Prompt, greeting);
                    break;
                case "fix" when request.Resume && request.Prompt.Contains("Your work stopped") && CutOff() is { } cut:
                    // Taken up again in the round of what the user asked, it goes on with those requests.
                    result = GoesOnWithoutAnswers ? new FixResult { CommitMessage = "" } : Requests(cut.Prompt, greeting);
                    break;
                case "fix" when request.Prompt.Contains("The whole test suite fails"):
                    File.AppendAllText(greeting, "mended\n");
                    result = new FixResult
                    {
                        CommitMessage = "Mend what the suite found",
                        Responses = Regex.Matches(request.Prompt, @"^- (R\d+-\d+) \[", RegexOptions.Multiline)
                            .Select(match => new FindingResponse { FindingId = match.Groups[1].Value, Action = "fixed", Note = "Mended the test that failed." })
                            .ToList(),
                        Verification = "Ran the tests near the fix: they pass.",
                    };
                    break;
                case "fix" when request.Prompt.Contains("Drops what came in"):
                    File.AppendAllText(greeting, "hallo\n");
                    result = new FixResult
                    {
                        CommitMessage = "Keep the greeting that came in",
                        Responses = Regex.Matches(request.Prompt, @"^- (R\d+-\d+) \[", RegexOptions.Multiline)
                            .Select(match => new FindingResponse { FindingId = match.Groups[1].Value, Action = "fixed", Note = "Put the greeting that came in back." })
                            .ToList(),
                        Verification = "Ran the whole test suite: it passes.",
                    };
                    break;
                case "fix" when request.Prompt.Contains("Breaks the greeting"):
                    File.AppendAllText(greeting, "and welcome\n");
                    result = new FixResult
                    {
                        CommitMessage = "Keep the last line of the greeting",
                        Responses = Regex.Matches(request.Prompt, @"^- (R\d+-\d+) \[", RegexOptions.Multiline)
                            .Select(match => new FindingResponse { FindingId = match.Groups[1].Value, Action = "fixed", Note = "Put the last line back." })
                            .ToList(),
                        Verification = "Ran the whole test suite: it passes.",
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
                    var faults = Mutants.Select((_, i) => $"M{i + 1}").Where(id => request.Prompt.Contains($"- {id} [")).ToList();
                    if (faults.Count > 0 && Fixes)
                    {
                        foreach (var test in MutantTests)
                            File.WriteAllText(Path.Combine(request.WorkingDirectory, test.File), "// tests\n");
                        FixMoves?.Invoke(request.WorkingDirectory);
                    }

                    result = new FixResult
                    {
                        CommitMessage = "Fix typo in greeting",
                        Responses =
                        [
                            new FindingResponse { FindingId = "R1-1", Action = "fixed", Note = "Spelled it right." },
                            .. faults.Select(id => new FindingResponse
                            {
                                FindingId = id,
                                Action = MutantAction,
                                Note = Fixes ? "Added a test for it." : "No caller passes a space in front.",
                                Tests = Fixes ? MutantTests : [],
                            }),
                        ],
                        Verification = "Read the file.",
                        AcceptanceTests = FixedAcceptanceTests,
                    };
                    break;
                case "report":
                    result = Report ?? new ReportResult
                    {
                        Title = " Add greeting ",
                        Changes = ["Adds a greeting."],
                        Retest = Enumerable.Range(1, Math.Max(0, RetestSteps)).Select(i => $"Open greeting.txt in the editor you use, {i}: it says hello.").ToList(),
                        Tests = "",
                        Checked = "Read the file.",
                    };
                    break;
                default:
                    throw new InvalidOperationException(request.Name);
            }

            var json = JsonSerializer.SerializeToElement(result, result.GetType(), Json.Indented);
            if (Wraps && request.ResultProperty is { } property)
                json = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [property] = json });
            return Task.FromResult(new AgentResult(true, json, "", 0.01, null));
        }

        /// <summary>What the implementer answers to the requests of the user in a prompt: each done, or answered.</summary>
        private FixResult Requests(string prompt, string greeting)
        {
            if (DoesWhatIsAsked) File.AppendAllText(greeting, "asked for\n");
            return new FixResult
            {
                CommitMessage = DoesWhatIsAsked ? "Do what was asked" : "",
                Responses = Regex.Matches(prompt, @"^- (U\d+):", RegexOptions.Multiline)
                    .Select(match => new FindingResponse
                    {
                        FindingId = match.Groups[1].Value,
                        Action = Rejects.Contains(match.Groups[1].Value) ? "rejected" : "fixed",
                        Kind = RequestKind,
                        Note = DoesWhatIsAsked ? "Trimmed the empty lines." : "It trims them already, in Tail().",
                        Lesson = LessonFor?.Invoke(match.Groups[1].Value) ?? Lesson,
                        LessonCommitMessage = LessonMessage?.Invoke(LessonFor?.Invoke(match.Groups[1].Value) ?? Lesson) ?? "",
                    })
                    .ToList(),
                Verification = DoesWhatIsAsked ? "Read the file." : "",
            };
        }

        /// <summary>The call before this one of the implementer in a round of fixes, where it worked what the user asked.</summary>
        private AgentRequest? CutOff() =>
            Calls.Take(Calls.Count - 1).LastOrDefault(call => call.Name == "fix") is { } before && before.Prompt.Contains("## What the user asks")
                ? before
                : null;
    }
}

internal static class AgentCalls
{
    /// <summary>
    /// The names of the calls, in order, without the reviewer of failure paths: it goes along with
    /// every round of the review of the whole change, and the tests of the review follow it on their own.
    /// </summary>
    public static IEnumerable<string> Names(this IEnumerable<AgentRequest> calls) =>
        calls.Where(call => call.Name != "review-failures").Select(call => call.Name);
}
