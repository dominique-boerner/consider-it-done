using ConsiderItDone.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ConsiderItDone.Cli;

/// <summary>
/// The terminal surface of a run: the pipeline and the stage at work, redrawn while the agents
/// run, and the prompts at the points where the run needs its user.
/// </summary>
public sealed class Tui : IRunInteraction
{
    private const string Spinner = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏";

    // A prompt the pipeline is waiting on. The pipeline runs on another thread; prompts are
    // shown by the loop that owns the terminal, between two stretches of live drawing.
    private volatile Action? _pending;

    /// <param name="work">What to do with the run: <see cref="Pipeline.RunAsync"/> or <see cref="Pipeline.ResumeAsync"/>.</param>
    public async Task<int> RunAsync(Pipeline pipeline, RunState state, Func<CancellationToken, Task> work)
    {
        using var cancel = new CancellationTokenSource();
        ConsoleCancelEventHandler onCtrlC = (_, e) =>
        {
            if (cancel.IsCancellationRequested) return; // a second Ctrl+C ends the process
            e.Cancel = true;

            // Ctrl+C stops for now: the run is interrupted and goes on with 'cid resume'. Only x aborts it.
            pipeline.Interrupt();
            cancel.Cancel();
        };
        Console.CancelKeyPress += onCtrlC;

        try
        {
            var run = Task.Run(() => work(cancel.Token));
            while (!run.IsCompleted)
            {
                Action? prompt = null;
                var abortAsked = false;

                AnsiConsole.Clear();
                await AnsiConsole.Live(Views.Run(state, SpinnerFrame())).StartAsync(async live =>
                {
                    while (!run.IsCompleted)
                    {
                        prompt = Interlocked.Exchange(ref _pending, null);
                        if (prompt is not null) break;
                        if (KeyPressed('x') && !cancel.IsCancellationRequested)
                        {
                            abortAsked = true;
                            break;
                        }

                        live.UpdateTarget(Views.Run(state, SpinnerFrame()));
                        await Task.Delay(100);
                    }

                    live.UpdateTarget(Views.Run(state, SpinnerFrame()));
                });

                if (prompt is not null)
                {
                    // Keys typed or pasted while the agents worked must not answer a question nobody has read yet.
                    KeyPressed('\0');
                    AnsiConsole.WriteLine();
                    prompt();
                }
                else if (abortAsked && AnsiConsole.Confirm("Abort this run?", defaultValue: false))
                {
                    cancel.Cancel();
                }
            }

            await run;
        }
        finally
        {
            Console.CancelKeyPress -= onCtrlC;
        }

        AnsiConsole.WriteLine();
        Views.Outcome(state, pipeline.QueueTold);
        return state.Status == RunStatus.Done ? 0 : 1;
    }

    public Task<IReadOnlyList<string>> AnswerQuestionsAsync(IReadOnlyList<AnalysisQuestion> questions, CancellationToken ct) =>
        Ask<IReadOnlyList<string>>(() =>
        {
            AnsiConsole.Write(new Rule("[yellow]The analyst needs you[/]").LeftJustified());
            var answers = new List<string>();
            for (var i = 0; i < questions.Count; i++)
            {
                var question = questions[i];
                AnsiConsole.WriteLine();
                AnsiConsole.MarkupLine($"[bold]{i + 1}/{questions.Count}  {Markup.Escape(question.Question)}[/]");
                if (question.Why.Trim().Length > 0) AnsiConsole.MarkupLine($"[grey]{Markup.Escape(question.Why.Trim())}[/]");

                const string other = "Something else…";
                var options = question.Options.Where(o => o.Trim().Length > 0).Distinct().ToList();
                var answer = options.Count == 0
                    ? other
                    : AnsiConsole.Prompt(new SelectionPrompt<string>().AddChoices([.. options, other]).UseConverter(Markup.Escape));
                if (answer == other) answer = AnsiConsole.Prompt(new TextPrompt<string>("[aqua]>[/]"));
                else AnsiConsole.MarkupLine($"[aqua]>[/] {Markup.Escape(answer)}");
                answers.Add(answer);
            }

            return answers;
        });

    public Task<PlanDecision> ReviewPlanAsync(AnalysisResult analysis, CancellationToken ct) => Ask(() => ChoosePlan(analysis));

    /// <summary>Shows the plan and asks what becomes of it; the notes for the implementer are shown on request.</summary>
    public static PlanDecision ChoosePlan(AnalysisResult analysis)
    {
        AnsiConsole.Write(new Rule("[yellow]This is what would be done[/]").LeftJustified());
        AnsiConsole.WriteLine();
        AnsiConsole.Write(Views.Plan(analysis));
        AnsiConsole.WriteLine();

        const string approve = "Approve: start implementing";
        const string revise = "Change: tell the analyst what to do differently";
        const string abort = "Abort the run";

        // The notes are for the implementer: there to read, not in the way.
        var details = $"Show the details for the implementer ({analysis.Notes.Count} note{(analysis.Notes.Count == 1 ? "" : "s")})";
        while (true)
        {
            var choices = analysis.Notes.Count > 0 ? new[] { approve, revise, details, abort } : [approve, revise, abort];
            var choice = AnsiConsole.Prompt(new SelectionPrompt<string>().AddChoices(choices));
            if (choice == details)
            {
                AnsiConsole.Write(Views.Details(analysis));
                AnsiConsole.WriteLine();
                continue;
            }

            return choice switch
            {
                approve => new PlanDecision(PlanChoice.Approve),
                revise => new PlanDecision(PlanChoice.Revise, AnsiConsole.Prompt(new TextPrompt<string>("[aqua]What should change?[/]"))),
                _ => new PlanDecision(PlanChoice.Abort),
            };
        }
    }

    public Task<EscalationChoice> ResolveEscalationAsync(IReadOnlyList<Finding> open, int rounds, CancellationToken ct) =>
        Ask(() =>
        {
            AnsiConsole.Write(new Rule($"[yellow]Still blocking after {rounds} review round{(rounds == 1 ? "" : "s")}[/]").LeftJustified());
            AnsiConsole.WriteLine();
            foreach (var finding in open) AnsiConsole.Write(Views.Finding(finding));
            AnsiConsole.WriteLine();

            const string another = "Give the implementer another round";
            const string accept = "Go on with these open (the pull request will say so)";
            const string abort = "Abort the run";
            return AnsiConsole.Prompt(new SelectionPrompt<string>().AddChoices(another, accept, abort)) switch
            {
                another => EscalationChoice.AnotherRound,
                accept => EscalationChoice.Accept,
                _ => EscalationChoice.Abort,
            };
        });

    public Task<PublishChoice> ConfirmPublishAsync(PrDraft draft, CancellationToken ct) =>
        Ask(() =>
        {
            AnsiConsole.Write(new Rule("[yellow]The pull request is written[/]").LeftJustified());
            AnsiConsole.WriteLine();
            AnsiConsole.Write(Views.PullRequest(draft.Title, draft.Body));
            AnsiConsole.WriteLine();

            const string publish = "Push the branch and open the pull request";
            const string keep = "Keep it local";
            return AnsiConsole.Prompt(new SelectionPrompt<string>().AddChoices(publish, keep)) == publish
                ? PublishChoice.Publish
                : PublishChoice.KeepLocal;
        });

    public Task<RuleDecision> ConfirmRuleAsync(string rule, CancellationToken ct) =>
        Ask(() =>
        {
            AnsiConsole.Write(new Rule("[yellow]A rule for this repository?[/]").LeftJustified());
            AnsiConsole.MarkupLine(
                "[grey]The implementer fixed what you found after the end, and proposes the lesson in it. Kept, it goes into "
                + ".cid/rules.md on the branch of this run and comes with its pull request; later runs follow it.[/]");
            AnsiConsole.WriteLine();
            AnsiConsole.Write(Views.Proposal(rule));
            AnsiConsole.WriteLine();

            const string keep = "Keep it as a rule for this repository";
            const string reword = "Keep it in other words";
            const string decline = "Do not keep it";
            switch (AnsiConsole.Prompt(new SelectionPrompt<string>().Title(Texts.RuleQuestion).AddChoices(keep, reword, decline)))
            {
                case keep:
                    return new RuleDecision(true, rule);
                case reword:
                    var words = AnsiConsole.Prompt(
                        new TextPrompt<string>("[aqua]The rule:[/]").Validate(text => text.Trim().Length > 0 ? ValidationResult.Success() : ValidationResult.Error("A rule needs words.")));
                    return new RuleDecision(true, words.Trim());
                default:
                    return new RuleDecision(false);
            }
        });

    public Task<PermissionAnswer> AllowAsync(PermissionQuestion question, CancellationToken ct) =>
        Ask(() =>
        {
            AnsiConsole.Write(new Rule($"[yellow]The {Markup.Escape(question.Agent)} agent asks[/]").LeftJustified());
            AnsiConsole.MarkupLine($"[bold]{Markup.Escape(question.Tool)}[/]  {Markup.Escape(question.Subject)}");
            if (question.Detail.Length > 0) AnsiConsole.Write(new Panel(new Text(question.Detail)) { Border = BoxBorder.Rounded, Expand = true });
            AnsiConsole.WriteLine();

            const string allow = "Allow";
            const string edits = "Allow, and every further change of a file in this run";
            const string deny = "Deny";
            const string why = "Deny and say why";

            // A change of the worktree can be allowed for the rest of the run: the agent works on a branch of its own.
            string[] choices = question.ChangesTheWorktree ? [allow, edits, deny, why] : [allow, deny, why];
            return AnsiConsole.Prompt(new SelectionPrompt<string>().AddChoices(choices)) switch
            {
                allow => new PermissionAnswer(true),
                edits => new PermissionAnswer(true, ForTheRun: true),
                why => new PermissionAnswer(false, AnsiConsole.Prompt(new TextPrompt<string>("[aqua]Why not?[/]"))),
                _ => new PermissionAnswer(false),
            };
        });

    private Task<T> Ask<T>(Func<T> prompt)
    {
        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = () =>
        {
            try
            {
                answer.SetResult(prompt());
            }
            catch (Exception e)
            {
                answer.SetException(e);
            }
        };
        return answer.Task;
    }

    private static int SpinnerFrame() => (int)(Environment.TickCount64 / 100 % Spinner.Length);

    private static bool KeyPressed(char key)
    {
        try
        {
            while (Console.KeyAvailable)
            {
                if (char.ToLowerInvariant(Console.ReadKey(intercept: true).KeyChar) == key) return true;
            }
        }
        catch (InvalidOperationException)
        {
            // No keyboard: the run can still be ended with Ctrl+C.
        }

        return false;
    }

    public static char SpinnerChar(int frame) => Spinner[frame % Spinner.Length];
}

/// <summary>What the terminal shows. Everything here only draws.</summary>
public static class Views
{
    private static readonly Style Frame = new(Color.Grey35);

    public static IRenderable Run(RunState state, int spinnerFrame)
    {
        var stages = new Grid { Expand = true }
            .AddColumn(new GridColumn().NoWrap())
            .AddColumn(new GridColumn().RightAligned().NoWrap());
        stages.AddRow(new Markup($"[grey]{Markup.Escape(state.Branch)}[/]"), new Markup(Status(state)));
        stages.AddEmptyRow();
        foreach (var stage in state.Stages) stages.AddRow(new Markup(StageLine(stage, spinnerFrame)), Text.Empty);

        var current = state.Current;
        var detail = new List<IRenderable>();
        if (current.Round > 1) detail.Add(new Markup($"[grey]round {current.Round}[/]"));
        if (state.Limit is { } waits) detail.Add(new Markup($"[yellow]{Markup.Escape(Texts.WaitsForLimit(waits))}[/]"));
        if (current.Detail is { Length: > 0 } text)
        {
            var colour = current.Status switch
            {
                StageStatus.Waiting => "yellow",
                StageStatus.Failed => "red",
                _ => "grey",
            };
            detail.Add(new Markup($"[{colour}]{Markup.Escape(text)}[/]"));
        }

        for (var i = 0; i < current.Activity.Length; i++)
        {
            var line = Markup.Escape(current.Activity[i]);
            var latest = i == current.Activity.Length - 1 && current.Status == StageStatus.Running;
            detail.Add(new Markup(latest ? $"[green]●[/] {line}" : $"[grey]  {line}[/]") { Overflow = Overflow.Ellipsis });
        }

        if (detail.Count == 0) detail.Add(new Markup("[grey]starting…[/]"));

        var footer = new Grid { Expand = true }
            .AddColumn(new GridColumn().NoWrap())
            .AddColumn(new GridColumn().RightAligned().NoWrap());
        footer.AddRow(
            new Markup(" [bold]x[/] [grey]abort[/]   [bold]ctrl+c[/] [grey]interrupt[/]"),
            new Markup($"[grey]{(state.CostUsd > 0 ? $"${state.CostUsd:0.00}  " : "")}{Markup.Escape(state.Id)}[/] "));

        return new Rows(Box("Pipeline", stages), Box(Label(current.Id), new Rows(detail)), footer);
    }

    public static IRenderable Plan(AnalysisResult analysis)
    {
        var rows = new List<IRenderable>();
        if (analysis.Blocker.Trim().Length > 0)
        {
            rows.Add(new Markup("[bold red]The analyst sees a reason not to go on[/]"));
            rows.Add(new Markup($"[red]{Markup.Escape(analysis.Blocker.Trim())}[/]"));
            rows.Add(Text.Empty);
        }

        rows.Add(new Text(analysis.Understanding.Trim()));
        Bullets(rows, "Decisions", analysis.Decisions);
        rows.Add(Text.Empty);
        rows.Add(new Markup("[bold]Plan[/]"));
        for (var i = 0; i < analysis.Plan.Count; i++) rows.Add(new Markup($"[aqua]{i + 1}.[/] {Markup.Escape(analysis.Plan[i])}"));
        if (analysis.Acceptance.Count > 0)
        {
            rows.Add(Text.Empty);
            rows.Add(new Markup("[bold]Acceptance criteria[/]"));
            foreach (var criterion in Texts.Criteria(analysis)) rows.Add(new Text(criterion));
        }

        if (analysis.Threats.Count > 0)
        {
            rows.Add(Text.Empty);
            rows.Add(new Markup("[bold]Threats[/]"));
            foreach (var threat in Texts.Threats(analysis)) rows.Add(new Text(threat));
        }

        if (Texts.HotPaths(analysis) is { Count: > 0 } hot)
        {
            rows.Add(Text.Empty);
            rows.Add(new Markup("[bold]Hot paths[/]"));
            foreach (var path in hot) rows.Add(new Text(path));
        }

        if (Texts.Accessibility(analysis) is { Count: > 0 } accessibility)
        {
            rows.Add(Text.Empty);
            rows.Add(new Markup("[bold]Accessibility[/]"));
            foreach (var criterion in accessibility) rows.Add(new Text(criterion));
        }

        Bullets(rows, "Patterns it follows", analysis.Patterns);
        Bullets(rows, "Code that has outgrown its place", analysis.Structure);
        Bullets(rows, "Meets other runs at work", analysis.Overlaps);
        Bullets(rows, "Assumptions", analysis.Assumptions);
        Bullets(rows, "Out of scope", analysis.OutOfScope);
        Bullets(rows, "Still unclear (the implementer will decide and say so)", analysis.Questions.Select(q => q.Question).ToList());
        if (analysis.Notes.Count > 0)
        {
            rows.Add(Text.Empty);
            rows.Add(new Markup($"[grey]Details for the implementer: {analysis.Notes.Count} note{(analysis.Notes.Count == 1 ? "" : "s")}, shown on request.[/]"));
        }

        return Box("Analysis", new Rows(rows));
    }

    /// <summary>The analyst's notes for the implementer, and the files it named: what the plan leaves out for the user.</summary>
    public static IRenderable Details(AnalysisResult analysis)
    {
        var rows = new List<IRenderable>();
        for (var i = 0; i < analysis.Notes.Count; i++) rows.Add(new Markup($"[grey]{i + 1}.[/] {Markup.Escape(analysis.Notes[i])}"));
        Bullets(rows, "Files", analysis.Files);
        return Box("Details for the implementer", new Rows(rows));
    }

    public static IRenderable Finding(Finding finding)
    {
        var colour = finding.IsBlocking ? "red" : "yellow";
        var location = finding.Location.Length > 0 ? $"  [grey]{Markup.Escape(finding.Location)}[/]" : "";
        var heading = new Markup($"[{colour}]{Markup.Escape(finding.Id)} {Markup.Escape(finding.Severity)}[/]  [bold]{Markup.Escape(finding.Title)}[/]{location}");
        if (Texts.BrokenRule(finding) is not { Length: > 0 } rule)
            return new Rows(heading, new Padder(new Text(finding.Detail.Trim()), new Padding(2, 0, 0, 1)));

        // The rule it breaks, as the team kept it: that is what the finding stands on.
        return new Rows(
            heading,
            new Padder(new Text(finding.Detail.Trim()), new Padding(2, 0, 0, 0)),
            new Padder(new Markup($"[{colour}]{Markup.Escape(rule)}[/]"), new Padding(2, 0, 0, 1)));
    }

    /// <summary>A rule the implementer proposes, in a box of its own: what would go into <c>.cid/rules.md</c>.</summary>
    public static IRenderable Proposal(string rule) => Box("Rule", new Text(rule.Trim()));

    /// <param name="images">The images that come with the task: their names stand below it.</param>
    public static IRenderable Task(string task, IReadOnlyList<string> images) =>
        images.Count == 0
            ? Box("Task", new Text(task.Trim()))
            : Box(
                "Task",
                new Rows(
                    new Text(task.Trim()),
                    Text.Empty,
                    new Markup(
                        $"[grey]{(images.Count == 1 ? "1 image" : $"{images.Count} images")}:[/] "
                        + Markup.Escape(string.Join(", ", images.Select(Path.GetFileName))))));

    public static IRenderable PullRequest(string title, string body) =>
        Box("Pull request", new Rows(new Markup($"[bold]{Markup.Escape(title)}[/]"), Text.Empty, new Text(body.Trim())));

    /// <param name="queueTold">What the run wrote of telling the queue at its end, where it is of a task of the queue.</param>
    public static void Outcome(RunState state, string? queueTold = null)
    {
        switch (state.Status)
        {
            case RunStatus.Done when state.PrUrl is not null:
                AnsiConsole.MarkupLine($"[green]Done.[/] {Markup.Escape(state.PrUrl)}");
                break;
            case RunStatus.Done when state.IsAnswer:
                AnsiConsole.Write(Box("Answer", new Text(state.Answer!.Trim())));
                AnsiConsole.MarkupLine("[green]Answered.[/] Nothing was changed.");
                break;
            case RunStatus.Done:
                AnsiConsole.MarkupLine("[green]Done.[/] Nothing was pushed.");
                AnsiConsole.MarkupLine($"  [grey]branch[/]    {Markup.Escape(state.Branch)}");
                AnsiConsole.MarkupLine($"  [grey]worktree[/]  {Markup.Escape(state.WorktreePath)}");
                AnsiConsole.MarkupLine($"  [grey]publish[/]   cid publish {Markup.Escape(state.Id)}");
                break;
            case RunStatus.Aborted:
                AnsiConsole.MarkupLine("[yellow]Aborted.[/]");
                AnsiConsole.MarkupLine($"  [grey]clean up[/]  cid clean {Markup.Escape(state.Id)}");
                break;
            case RunStatus.Interrupted:
                AnsiConsole.MarkupLine($"[yellow]Interrupted[/] at {Markup.Escape(Texts.StageName(state.Current.Id))}. It goes on there when it is resumed.");
                AnsiConsole.MarkupLine($"  [grey]resume[/]    cid resume {Markup.Escape(state.Id)}");
                AnsiConsole.MarkupLine($"  [grey]worktree[/]  {Markup.Escape(state.WorktreePath)}");
                break;
            default:
                AnsiConsole.MarkupLine($"[red]Failed.[/] {Markup.Escape(state.Error ?? "")}");
                AnsiConsole.MarkupLine($"  [grey]resume[/]    cid resume {Markup.Escape(state.Id)} [grey](tries it again where it failed)[/]");
                AnsiConsole.MarkupLine($"  [grey]worktree[/]  {Markup.Escape(state.WorktreePath)}");
                break;
        }

        QueueTold(queueTold);
        AnsiConsole.MarkupLine($"  [grey]journal[/]   cid show {Markup.Escape(state.Id)}");
    }

    /// <summary>
    /// What the queue was told at the end of a run of one of its tasks, or why it was left as it
    /// is: nobody at a terminal reads the conversation, where the run wrote it.
    /// </summary>
    public static void QueueTold(string? told)
    {
        if (told is not null) AnsiConsole.MarkupLine($"  [grey]queue[/]     {Markup.Escape(told)}");
    }

    public static void Journal(IReadOnlyList<JournalEntry> entries)
    {
        if (entries.Count == 0)
        {
            AnsiConsole.MarkupLine("[grey]The journal is empty.[/]");
            return;
        }

        foreach (var group in entries.GroupBy(e => e.Stage))
        {
            AnsiConsole.MarkupLine($"[bold aqua]{Label(group.Key)}[/]");
            foreach (var entry in group)
            {
                var colour = entry.Kind switch
                {
                    JournalKind.Finding or JournalKind.Rejected => "red",
                    JournalKind.Fixed => "green",
                    JournalKind.Assumption or JournalKind.Deviation or JournalKind.Open or JournalKind.Correction => "yellow",
                    JournalKind.Human or JournalKind.Answer or JournalKind.Wish => "aqua",
                    _ => "grey",
                };
                var kind = entry.Kind.ToString().ToLowerInvariant();
                var reference = entry.Ref is null ? "" : $" {entry.Ref}";
                AnsiConsole.Write(new Padder(
                    new Markup($"[{colour}]{kind}{Markup.Escape(reference)}[/]  {Markup.Escape(entry.Text)}"),
                    new Padding(2, 0, 0, 0)));
            }

            AnsiConsole.WriteLine();
        }
    }

    public static string Label(StageId id) => id == StageId.Publish ? "PR" : id.ToString();

    public static string Status(RunState state) => state.Status switch
    {
        // It goes on by itself: here, or where it is taken up again after its program ended.
        _ when state is { Limit: { } pause, IsActive: true } && !state.IsInterrupted() =>
            $"[bold yellow]waiting for the usage limit[/] [grey]· goes on at {Texts.At(pause.GoesOnAt, DateTimeOffset.Now)}[/]",
        _ when state is { Limit: { } pause } =>
            $"[bold yellow]interrupted[/] [grey]· waits for the usage limit until {Texts.At(pause.GoesOnAt, DateTimeOffset.Now)}, once taken up[/]",
        RunStatus.Running => "[bold blue]running[/]",
        RunStatus.Waiting => "[bold yellow]waiting for you[/]",
        RunStatus.Done => "[bold green]done[/]",
        RunStatus.Aborted => "[bold yellow]aborted[/]",
        RunStatus.Interrupted => "[bold yellow]interrupted[/]",
        _ => "[bold red]failed[/]",
    };

    public static string Duration(double seconds) => seconds switch
    {
        < 0.05 => "",
        < 60 => $"{seconds:0.0}s",
        _ => $"{(int)(seconds / 60)}m {(int)(seconds % 60):00}s",
    };

    private static string StageLine(StageState stage, int spinnerFrame)
    {
        var icon = stage.Status switch
        {
            StageStatus.Done => "[green]✓[/]",
            StageStatus.Running => $"[blue]{Tui.SpinnerChar(spinnerFrame)}[/]",
            StageStatus.Waiting => "[yellow]?[/]",
            StageStatus.Failed => "[red]✗[/]",
            StageStatus.Skipped => "[grey]–[/]",
            _ => "[grey]·[/]",
        };
        var untouched = stage.Status == StageStatus.Pending && stage.Round == 0;
        var name = untouched ? $"[grey]{Label(stage.Id)}[/]" : Label(stage.Id);
        var line = $"{icon} {name}";
        if (Duration(stage.Elapsed) is { Length: > 0 } duration) line += $"  [grey]{duration}[/]";
        if (stage.Round > 1) line += $"  [grey]×{stage.Round}[/]";
        if (stage.Status is not (StageStatus.Running or StageStatus.Waiting) && stage.Detail is { Length: > 0 } detail)
            line += $"  [grey]{Markup.Escape(detail.Length > 60 ? detail[..59] + "…" : detail)}[/]";
        return line;
    }

    private static void Bullets(List<IRenderable> rows, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        rows.Add(Text.Empty);
        rows.Add(new Markup($"[bold]{Markup.Escape(title)}[/]"));
        foreach (var item in items) rows.Add(new Markup($"[grey]-[/] {Markup.Escape(item)}"));
    }

    private static Panel Box(string title, IRenderable content) => new(content)
    {
        Header = new PanelHeader($"[bold aqua] {Markup.Escape(title)} [/]"),
        Border = BoxBorder.Rounded,
        BorderStyle = Frame,
        Padding = new Padding(1, 0, 1, 0),
        Expand = true,
    };
}
