using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;
using Meerkat.Abstractions;
using Meerkat.Abstractions.Notes;

namespace ConsiderItDone.Meerkat.Tests;

internal sealed class FakeOverlayState : IOverlayState
{
    public bool IsVisible => true;
    public bool IsPanelOpen { get; set; }
    public string PanelHotkeyText => "Ctrl+Alt+M";

    public event EventHandler? Changed
    {
        add { }
        remove { }
    }
}

internal sealed class FakeSettingsStore : IWidgetSettingsStore
{
    private readonly Dictionary<string, object> _stored = [];

    public T Load<T>(string widgetId)
        where T : class, new() => _stored.TryGetValue(widgetId, out var value) ? (T)value : new T();

    public void Save<T>(string widgetId, T settings)
        where T : class => _stored[widgetId] = settings;
}

internal sealed class FakeCommands : IOverlayCommands
{
    public List<string> Shown { get; } = [];
    public List<Uri> Opened { get; } = [];
    public int SettingsOpened { get; private set; }

    public void OpenSettings() => SettingsOpened++;

    public void OpenUrl(Uri url) => Opened.Add(url);

    public void ShowWidget(string widgetId) => Shown.Add(widgetId);
}

internal sealed class FakeApp : IMeerkatApp, IMeerkatNotes, IContributions<NoteContext>
{
    public List<Contribution<NoteContext>> Menu { get; } = [];

    public IMeerkatReports Reports => throw new NotSupportedException();

    public IMeerkatNotes Notes => this;

    public IContributions<NoteContext> NoteMenu => this;

    public IReadOnlyList<NoteMenuEntry> NoteMenuFor(NoteContext note) => [];

    public IDisposable Add(Contribution<NoteContext> contribution)
    {
        Menu.Add(contribution);
        return new Removal(() => Menu.Remove(contribution));
    }

    private sealed class Removal(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }
}

/// <summary>
/// Plays the queue of a team: holds tasks, lists those asked for, and takes, gives back, marks
/// done and removes as the queue does. Notes everything it was told.
/// </summary>
internal sealed class FakeQueue : HttpMessageHandler
{
    public List<QueueTask> Tasks { get; } = [];

    /// <summary>What was asked of it, as "POST /tasks/t1/take by Test" or "DELETE /tasks/t1?force=true".</summary>
    /// <remarks>A copy: the queue is told from other threads while a test reads what it was told.</remarks>
    public IReadOnlyList<string> Told
    {
        get
        {
            lock (Tasks) return [.. _told];
        }
    }

    private readonly List<string> _told = [];

    /// <summary>Someone took every task meanwhile, as another developer who was a moment faster: before it is taken, or removed.</summary>
    public string? TakenMeanwhileBy { get; set; }

    /// <summary>Where set, being told that a task is done is answered only once this is through, as by a queue that is slow.</summary>
    public TaskCompletionSource? HoldsDone { get; set; }

    /// <summary>The same for being told that a task is given back: it is given back only once this is through.</summary>
    public TaskCompletionSource? HoldsRelease { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal("Bearer s3cret", request.Headers.Authorization?.ToString());
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken)) as JsonObject;
        var by = body?["by"]?.GetValue<string>();
        var removing = request.Method == HttpMethod.Delete;
        lock (Tasks) _told.Add($"{request.Method} {path}{(removing ? request.RequestUri.Query : "")}{(by is null ? "" : $" by {by}")}");
        if (path.EndsWith("/done", StringComparison.Ordinal) && HoldsDone is { } hold) await hold.Task.WaitAsync(cancellationToken);
        if (path.EndsWith("/release", StringComparison.Ordinal) && HoldsRelease is { } held) await held.Task.WaitAsync(cancellationToken);

        lock (Tasks)
        {
            if (request.Method == HttpMethod.Get)
            {
                var status = request.RequestUri.Query.Contains("status=open", StringComparison.Ordinal) ? QueueTaskStatus.Open : (QueueTaskStatus?)null;
                return Answer(HttpStatusCode.OK, Tasks.Where(task => status is null || task.Status == status).ToList());
            }

            // Removed by its id: an open or a done one, and a taken one only by force.
            if (removing)
            {
                var id = Uri.UnescapeDataString(path["/tasks/".Length..]);
                if (Tasks.SingleOrDefault(task => task.Id == id) is not { } found)
                    return Answer(HttpStatusCode.NotFound, new { Error = $"There is no task {id}." });
                if (TakenMeanwhileBy is { } other && found.Status == QueueTaskStatus.Open)
                {
                    found.Status = QueueTaskStatus.Taken;
                    found.TakenBy = other;
                }

                if (found.Status == QueueTaskStatus.Taken && !request.RequestUri.Query.Contains("force=true", StringComparison.Ordinal))
                    return Answer(HttpStatusCode.Conflict, found);
                Tasks.Remove(found);
                return Answer(HttpStatusCode.OK, found);
            }

            var task = Tasks.Single(task => path.StartsWith($"/tasks/{task.Id}/", StringComparison.Ordinal));
            switch (path[(path.LastIndexOf('/') + 1)..])
            {
                case "take" when TakenMeanwhileBy is { } other:
                    task.Status = QueueTaskStatus.Taken;
                    task.TakenBy = other;
                    return Answer(HttpStatusCode.Conflict, task);
                case "take":
                    task.Status = QueueTaskStatus.Taken;
                    task.TakenBy = by;
                    return Answer(HttpStatusCode.OK, task);
                case "release":
                    task.Status = QueueTaskStatus.Open;
                    task.TakenBy = null;
                    return Answer(HttpStatusCode.OK, task);
                default:
                    task.Status = QueueTaskStatus.Done;
                    task.PrUrl = body?["pr_url"]?.GetValue<string>();
                    return Answer(HttpStatusCode.OK, task);
            }
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, object value) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value, Json.Line)) };
}

/// <summary>
/// Plays gh for the pull requests of the runs: whether they are open and have conflicts, and their
/// new text. The widget of every test has one, so that no test asks GitHub.
/// </summary>
internal sealed class FakeGh
{
    public const string Url = "https://github.com/example/repo/pull/1";

    /// <summary>OPEN, MERGED or CLOSED.</summary>
    public string State { get; set; } = "OPEN";

    /// <summary>MERGEABLE, CONFLICTING or UNKNOWN.</summary>
    public string Mergeable { get; set; } = "MERGEABLE";

    /// <summary>
    /// Where set, what <see cref="Mergeable"/> becomes once the pull request is edited, which cid does
    /// right after it pushed new commits to it: GitHub works out anew whether a pull request can be
    /// merged once it has new commits, and does not go on saying what it said of the old ones.
    /// </summary>
    public string? MergeableOnceEdited { get; set; }

    /// <summary>The first two words of each call, such as "pr list".</summary>
    public List<string> Calls { get; } = [];

    public Task<ProcResult> RunAsync(IReadOnlyList<string> args, string directory, CancellationToken ct)
    {
        lock (Calls) Calls.Add(string.Join(' ', args.Take(2)));
        if (args is ["pr", "edit", ..] && MergeableOnceEdited is { } computed) Mergeable = computed;
        var open = State == "OPEN";
        return Task.FromResult(args switch
        {
            ["pr", "list", ..] => new ProcResult(0, open ? $$"""[{"url":"{{Url}}","mergeable":"{{Mergeable}}"}]""" : "[]", ""),
            ["pr", "view", Url, ..] => new ProcResult(0, $$"""{"state":"{{State}}","mergeable":"{{Mergeable}}"}""", ""),
            ["pr", "edit", Url, ..] => new ProcResult(0, "", ""),
            _ => new ProcResult(1, "", $"unexpected: gh {string.Join(' ', args)}"),
        });
    }
}

/// <summary>
/// Plays glab for the merge requests of one project on GitLab, team/repo on gitlab.example.com:
/// whether they are open and have conflicts, and their new text.
/// </summary>
internal sealed class FakeGlab
{
    public const string Url = "https://gitlab.example.com/team/repo/-/merge_requests/1";

    /// <summary>opened, merged or closed.</summary>
    public string State { get; set; } = "opened";

    public bool HasConflicts { get; set; }

    /// <summary>What GitLab says of its check, such as mergeable, conflict or checking.</summary>
    public string DetailedStatus { get; set; } = "mergeable";

    /// <summary>
    /// Where set, what <see cref="HasConflicts"/> becomes once the merge request is updated, which
    /// cid does right after it pushed new commits to it: GitLab checks anew then.
    /// </summary>
    public bool? ConflictsOnceUpdated { get; set; }

    /// <summary>Each call: its method, where it went, and the host it named.</summary>
    public List<(string Method, string Endpoint, string Hostname)> Calls { get; } = [];

    /// <summary>How often the open merge requests of the project were asked for.</summary>
    public int Lists
    {
        get
        {
            lock (Calls) return Calls.Count(call => call.Endpoint.StartsWith("projects/team%2Frepo/merge_requests?", StringComparison.Ordinal));
        }
    }

    /// <summary>How often a merge request was given a new title and text.</summary>
    public int Updates
    {
        get
        {
            lock (Calls) return Calls.Count(call => call.Method == "PUT");
        }
    }

    public Task<ProcResult> RunAsync(IReadOnlyList<string> args, string directory, CancellationToken ct)
    {
        if (args is not ["api", var endpoint, "--hostname", var hostname, ..])
            return Task.FromResult(new ProcResult(1, "", $"unexpected: glab {string.Join(' ', args)}"));

        var method = args.ToList().IndexOf("--method") is >= 0 and var at ? args[at + 1] : "GET";
        lock (Calls) Calls.Add((method, endpoint, hostname));
        if (method == "PUT" && ConflictsOnceUpdated is { } computed) HasConflicts = computed;
        var request = $$"""{"iid":1,"web_url":"{{Url}}","state":"{{State}}","has_conflicts":{{(HasConflicts ? "true" : "false")}},"detailed_merge_status":"{{DetailedStatus}}"}""";
        return Task.FromResult((method, endpoint) switch
        {
            ("GET", "projects/team%2Frepo") => new ProcResult(0, """{"default_branch":"main"}""", ""),
            ("POST", "projects/team%2Frepo/merge_requests") => new ProcResult(0, request, ""),
            ("PUT", "projects/team%2Frepo/merge_requests/1") => new ProcResult(0, "{}", ""),
            ("GET", "projects/team%2Frepo/merge_requests/1") => new ProcResult(0, request, ""),
            ("GET", "projects/team%2Frepo/merge_requests?state=opened&per_page=100&with_merge_status_recheck=true") =>
                new ProcResult(0, State == "opened" ? $"[{request}]" : "[]", ""),
            _ => new ProcResult(1, "", $"unexpected: glab {string.Join(' ', args)}"),
        });
    }
}

/// <summary>Plays all four agents: asks one question, writes a file, finds nothing, writes a pull request.</summary>
internal sealed class FakeAgent : IAgentRunner
{
    public List<string> Calls { get; } = [];

    /// <summary>What the implementer was told when it asked before a change and before a command.</summary>
    public List<PermissionAnswer> Answers { get; } = [];

    /// <summary>Whether the implementer meets something the settings of Claude Code leave to the user.</summary>
    public bool Asks { get; set; }

    /// <summary>
    /// Where set, the implementer does what the user asks, changing the greeting, and gives this as
    /// the lesson in it. Without it, it only answers.
    /// </summary>
    public string? Lesson { get; set; }

    /// <summary>The patterns the analyst says its plan follows.</summary>
    public List<string> Patterns { get; set; } = ["One file per greeting, as README.md has it: it still fits."];

    /// <summary>Where the analyst says the plan extends code that has outgrown its place.</summary>
    public List<string> Structure { get; set; } = ["README.md lists every file: a task of its own afterwards."];

    /// <summary>What the analyst chose, and its notes for the implementer.</summary>
    public List<string> Decisions { get; set; } = ["One file for the greeting, not a line in README.md."];
    public List<string> Acceptance { get; set; } = ["When the run is done, then greeting.txt says hello."];
    public List<Threat> Threats { get; set; } = [new Threat { Asset = "the machine", Entry = "the greeting", Attack = "A greeting that runs a command", Protection = "written as data", Test = "a hostile greeting runs nothing" }];
    public List<string> Accessibility { get; set; } = ["4.1.2 Name, role, value: the greeting is read out by its text"];
    public List<string> HotPaths { get; set; } = ["Reading the greeting, on every tick"];
    public List<string> Notes { get; set; } = ["Write greeting.txt in the root with File.WriteAllText.", "No test: the file is data."];

    /// <summary>Where set, the implementer runs into the session limit of the plan in its first call, until this time.</summary>
    public DateTimeOffset? LimitUntil { get; set; }
    private bool _limited;

    /// <summary>The implementer looks at a picture of its work and lists it.</summary>
    public bool LooksAtPictures { get; set; }

    /// <summary>Where set, what the reporter returns; without it, a title and one change.</summary>
    public ReportResult? Report { get; set; }

    /// <summary>The prompts of the rounds of what the user asked after the end.</summary>
    public List<string> Asked { get; } = [];

    public async Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct)
    {
        if (request.Name == "implementation" && LimitUntil is { } until && !_limited)
        {
            _limited = true;
            Calls.Add(request.Name);
            const string said = "You've hit your 5-hour limit";
            return new AgentResult(false, null, said, 0.01, said) { Limit = new UsageLimit("session", until) };
        }

        // Where it has someone to ask, the implementer asks before it writes and before it runs the tests.
        if (Asks && request is { Name: "implementation", Permission: { } ask })
        {
            Answers.Add(await ask(new ToolCall("Write", "greeting.txt", "hello"), ct));
            Answers.Add(await ask(new ToolCall("Bash", "Run the tests", "dotnet test tests/Greeting.Tests --no-build"), ct));
        }

        return await Play(request, onActivity);
    }

    private Task<AgentResult> Play(AgentRequest request, Action<string> onActivity)
    {
        Calls.Add(request.Name);
        if (request.Prompt.Contains("## What the user asks")) Asked.Add(request.Prompt);
        if (LooksAtPictures && request.Name == "implementation")
        {
            var folder = request.ExtraDirectories.Last();
            File.WriteAllBytes(Path.Combine(folder, "pill.png"), Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="));
            File.WriteAllText(
                Path.Combine(folder, "pictures.json"),
                """[{"file": "pill.png", "shows": "The pill in the light look", "checked": "the percentage is readable"}]""");
        }

        onActivity($"working on {request.Name}");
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
                    Patterns = Patterns,
                    Structure = Structure,
                    Decisions = Decisions,
                    Acceptance = Acceptance,
                    Threats = Threats,
                    Accessibility = Accessibility,
                    HotPaths = HotPaths,
                    Notes = Notes,
                    Files = Notes.Count > 0 ? ["README.md: says where such files go"] : [],
                };
                break;
            case "implementation":
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "greeting.txt"), "hello\n");
                result = new ImplementationResult { Summary = "Wrote it.", CommitMessage = "Add greeting", Assumptions = ["A trailing newline is wanted"], Verification = "Read it." };
                break;
            case "review-failures":
                result = new ReviewResult { Summary = "Nothing of this kind here." };
                break;
            case "review":
                result = new ReviewResult { Summary = "Fine.", Findings = [new Finding { Severity = "minor", File = "greeting.txt", Title = "No test", Detail = "Nothing checks the file." }] };
                break;
            case "fix" when Lesson is { } lesson && request.Prompt.Contains("## What the user asks"):
                File.AppendAllText(Path.Combine(request.WorkingDirectory, "greeting.txt"), "asked for\n");
                result = new FixResult
                {
                    CommitMessage = "Do what was asked",
                    Responses = Regex.Matches(request.Prompt, @"^- (U\d+):", RegexOptions.Multiline)
                        .Select(match => new FindingResponse { FindingId = match.Groups[1].Value, Action = "fixed", Note = "Fixed it.", Lesson = lesson })
                        .ToList(),
                    Verification = "Read the file.",
                };
                break;
            case "fix":
                result = new FixResult { CommitMessage = "Nothing", Responses = [new FindingResponse { FindingId = "R1-1", Action = "rejected", Note = "A test is outside the requirements." }] };
                break;
            case "report":
                result = Report ?? new ReportResult { Title = "Add greeting", Changes = ["Adds a greeting."] };
                break;
            default:
                throw new InvalidOperationException(request.Name);
        }

        return Task.FromResult(new AgentResult(true, JsonSerializer.SerializeToElement(result, result.GetType(), Json.Indented), "", 0.01, null));
    }
}
