using System.Text.Json;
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

    /// <summary>The first two words of each call, such as "pr list".</summary>
    public List<string> Calls { get; } = [];

    public Task<ProcResult> RunAsync(IReadOnlyList<string> args, string directory, CancellationToken ct)
    {
        lock (Calls) Calls.Add(string.Join(' ', args.Take(2)));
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

/// <summary>Plays all four agents: asks one question, writes a file, finds nothing, writes a pull request.</summary>
internal sealed class FakeAgent : IAgentRunner
{
    public List<string> Calls { get; } = [];

    /// <summary>What the implementer was told when it asked before a change and before a command.</summary>
    public List<PermissionAnswer> Answers { get; } = [];

    /// <summary>Whether the implementer meets something the settings of Claude Code leave to the user.</summary>
    public bool Asks { get; set; }

    public async Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct)
    {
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
                };
                break;
            case "implementation":
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "greeting.txt"), "hello\n");
                result = new ImplementationResult { Summary = "Wrote it.", CommitMessage = "Add greeting", Assumptions = ["A trailing newline is wanted"], Verification = "Read it." };
                break;
            case "review":
                result = new ReviewResult { Summary = "Fine.", Findings = [new Finding { Severity = "minor", File = "greeting.txt", Title = "No test", Detail = "Nothing checks the file." }] };
                break;
            case "fix":
                result = new FixResult { CommitMessage = "Nothing", Responses = [new FindingResponse { FindingId = "R1-1", Action = "rejected", Note = "A test is outside the requirements." }] };
                break;
            case "report":
                result = new PrDraft { Title = "Add greeting", Body = "## Summary\n\nAdds a greeting." };
                break;
            default:
                throw new InvalidOperationException(request.Name);
        }

        return Task.FromResult(new AgentResult(true, JsonSerializer.SerializeToElement(result, result.GetType(), Json.Indented), "", 0.01, null));
    }
}
