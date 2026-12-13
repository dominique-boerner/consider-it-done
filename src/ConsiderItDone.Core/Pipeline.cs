using System.Text;
using System.Text.Json;

namespace ConsiderItDone.Core;

/// <summary>
/// Works one task from the requirements to the pull request: analysis, implementation, review
/// (back to the implementer while something blocks), report, publish. Every agent is a process
/// of its own with a fresh context; what one hands to the next is a document, never a memory.
/// </summary>
public sealed class Pipeline
{
    private const int MaxQuestionRounds = 3;
    private static readonly string[] ReadOnlyTools = ["Read", "Grep", "Glob"];

    private readonly RunStore _store;
    private readonly CidConfig _config;
    private readonly IAgentRunner _agent;
    private readonly IRunInteraction _ui;
    private readonly RunState _state;
    private readonly Prompts _prompts;
    private readonly Git _git;
    private readonly ShellRunner _shell;
    private DateTimeOffset _lastSave;

    /// <param name="shell">Runs the commands of the configuration; the shell of the system where none is given.</param>
    public Pipeline(RunStore store, CidConfig config, IAgentRunner agent, IRunInteraction ui, RunState state, ShellRunner? shell = null)
    {
        _shell = shell ?? Shell.RunAsync;
        _store = store;
        _config = config;
        _agent = agent;
        _ui = ui;
        _state = state;
        _prompts = new Prompts(store, state.RepoPath);
        _git = new Git(state.WorktreePath);
    }

    /// <summary>Raised on every change of the run, on whatever thread the change happened.</summary>
    public event Action<RunState>? Changed;

    /// <summary>
    /// Sets a run up: a branch in a worktree outside the repository, so the user's checkout stays
    /// as it is. The branch begins at <paramref name="from"/>, or where the checkout stands.
    /// Uncommitted changes are not part of the run.
    /// </summary>
    public static async Task<RunState> CreateRunAsync(
        RunStore store, CidConfig config, string directory, string task, CancellationToken ct, StartPoint? from = null)
    {
        // Said before anything is set up, and not as the end of a run that worked for an hour.
        var mutation = config.Mutation.Trim().ToLowerInvariant();
        if (!MutationMode.IsKnown(mutation))
            throw new PipelineException($"\"mutation\" is \"{config.Mutation}\" in the configuration; it is \"off\", \"estimated\" or \"measured\".");
        if (mutation == MutationMode.Measured && config.MutationTest.Trim().Length == 0)
            throw new PipelineException(
                "\"mutation\" is \"measured\", which runs the tests, and \"mutation_test\" does not say how. "
                + "Set it to the command that runs one test, such as \"dotnet test {module} --filter {test}\", or set \"mutation\" to \"estimated\".");

        var here = new Git(directory);
        var root = Path.GetFullPath(await here.LineAsync(ct, "rev-parse", "--show-toplevel"));
        var git = new Git(root);
        var slug = Slug(task);
        var id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{slug}";

        // The same task twice within a second, as a retry can be, would otherwise write over the first run.
        for (var again = 2; Directory.Exists(Path.Combine(store.RunsDir, id)); again++)
            id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{slug}-{again}";

        var state = new RunState
        {
            Id = id,
            Task = task.Trim(),
            RepoPath = root,
            WorktreePath = Path.Combine(store.WorktreesDir, id),
            Branch = $"{config.BranchPrefix}{slug}-{Guid.NewGuid().ToString("N")[..4]}",
            BaseBranch = from?.BaseBranch ?? await git.LineAsync(ct, "branch", "--show-current"),
            BaseCommit = from?.Commit ?? await git.LineAsync(ct, "rev-parse", "HEAD"),
            Status = RunStatus.Running,
            OwnerPid = Environment.ProcessId,
            CreatedAt = DateTimeOffset.Now,
            Stages = Enum.GetValues<StageId>()
                .Where(stage => stage != StageId.Mutation || mutation != MutationMode.Off)
                .Select(stage => new StageState { Id = stage })
                .ToList(),
        };

        Directory.CreateDirectory(store.WorktreesDir);
        await git.RunAsync(ct, "worktree", "add", "--no-track", "-b", state.Branch, state.WorktreePath, state.BaseCommit);
        store.Write(id, "task.md", state.Task + "\n");
        store.Save(state);
        return state;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            _subjects = (await _git.RunAsync(ct, "log", "-8", "--format=%s", _state.BaseCommit))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var requirements = await AnalyseAsync(ct);
            var implementer = await ImplementAsync(requirements, ct);
            var unnoticed = await MutateAsync(requirements, ct);
            await ReviewAsync(requirements, implementer, unnoticed, ct);
            var draft = await ReportAsync(requirements, ct);
            await PublishAsync(draft, ct);
            _state.Status = RunStatus.Done;
        }
        catch (Exception e) when (e is OperationCanceledException or RunAbortedException)
        {
            Stop(RunStatus.Aborted, null);
        }
        catch (Exception e)
        {
            Stop(RunStatus.Failed, e is PipelineException ? e.Message : $"{e.GetType().Name}: {e.Message}");
        }
        finally
        {
            Publish();
        }
    }

    // ---- Analysis ---------------------------------------------------------------------------

    private async Task<string> AnalyseAsync(CancellationToken ct)
    {
        Begin(StageId.Analysis);
        var session = Guid.NewGuid().ToString();
        var analysis = await CallAsync<AnalysisResult>(
            StageId.Analysis,
            ReadOnly("analysis", "analysis", _prompts.Fill("analysis", ("task", _state.Task)), Schemas.Analysis, session),
            ct);

        var clarifications = new List<(string Question, string Answer)>();
        var questionRounds = 0;
        string requirements;
        while (true)
        {
            if (analysis.Questions.Count > 0 && questionRounds < MaxQuestionRounds)
            {
                questionRounds++;
                var questions = analysis.Questions;
                var answers = await AskAsync(
                    StageId.Analysis,
                    questions.Count == 1 ? "1 question for you" : $"{questions.Count} questions for you",
                    () => _ui.AnswerQuestionsAsync(questions, ct));
                if (answers.Count != questions.Count)
                    throw new PipelineException("The number of answers does not match the number of questions.");

                for (var i = 0; i < questions.Count; i++)
                {
                    Journal(StageId.Analysis, JournalKind.Question, questions[i].Question);
                    Journal(StageId.Analysis, JournalKind.Answer, answers[i]);
                    clarifications.Add((questions[i].Question, answers[i]));
                }

                analysis = await CallAsync<AnalysisResult>(
                    StageId.Analysis,
                    ReadOnly("analysis", "analysis", Texts.Answers(questions, answers), Schemas.Analysis, session, resume: true),
                    ct);
                continue;
            }

            // Questions left after the last round are not asked again; the implementer decides them.
            requirements = Texts.Requirements(_state.Task, analysis, clarifications, analysis.Questions);
            _store.Write(_state.Id, "requirements.md", requirements);

            var shown = analysis;
            var decision = await AskAsync(
                StageId.Analysis, "the plan is ready for you", () => _ui.ReviewPlanAsync(shown, ct));
            if (decision.Choice == PlanChoice.Abort) throw new RunAbortedException();
            if (decision.Choice == PlanChoice.Approve) break;

            var feedback = decision.Feedback?.Trim() ?? "";
            Journal(StageId.Analysis, JournalKind.Human, $"Asked for a change to the plan: {feedback}");
            analysis = await CallAsync<AnalysisResult>(
                StageId.Analysis,
                ReadOnly("analysis", "analysis", Texts.PlanFeedback(feedback), Schemas.Analysis, session, resume: true),
                ct);
        }

        if (analysis.Blocker.Trim().Length > 0)
            Journal(StageId.Analysis, JournalKind.Open, $"The analyst saw a reason not to go on: {analysis.Blocker.Trim()}");
        JournalAll(StageId.Analysis, JournalKind.Assumption, analysis.Assumptions);
        foreach (var question in analysis.Questions)
            Journal(StageId.Analysis, JournalKind.Open, $"Not clarified, left to the implementer: {question.Question}");
        Journal(StageId.Analysis, JournalKind.Human, "Approved the plan.");
        End(StageId.Analysis, StageStatus.Done, Count(analysis.Plan.Count, "step"));
        return requirements;
    }

    // ---- Implementation ---------------------------------------------------------------------

    /// <returns>The session of the implementer, which the review loop continues.</returns>
    private async Task<string> ImplementAsync(string requirements, CancellationToken ct)
    {
        Begin(StageId.Implementation);
        var session = Guid.NewGuid().ToString();
        var result = await CallAsync<ImplementationResult>(
            StageId.Implementation,
            Writing("implementation", _prompts.Fill("implementation", ("requirements", requirements)), "implementation", session),
            ct);

        _implementationSummary = result.Summary.Trim();
        _howToTest = result.HowToTest;
        JournalAll(StageId.Implementation, JournalKind.Assumption, result.Assumptions);
        JournalAll(StageId.Implementation, JournalKind.Decision, result.Decisions);
        JournalAll(StageId.Implementation, JournalKind.Deviation, result.Deviations);
        JournalAll(StageId.Implementation, JournalKind.Open, result.OpenIssues);
        if (result.Verification.Trim().Length > 0)
            Journal(StageId.Implementation, JournalKind.Note, $"Verification: {result.Verification.Trim()}");

        await _git.CommitAllAsync(Message(result.CommitMessage, "Implement the task"), ct);
        await MeasureAsync(ct);
        if (await _git.LineAsync(ct, "rev-parse", "HEAD") == _state.BaseCommit)
        {
            // Its reason is worth more than the fact: it usually found that the task cannot be done here.
            var reason = result.OpenIssues.FirstOrDefault() ?? result.Summary.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            throw new PipelineException(
                string.IsNullOrWhiteSpace(reason) ? "The implementer changed nothing." : $"The implementer changed nothing. It says: {reason.Trim()}");
        }

        End(StageId.Implementation, StageStatus.Done);
        return session;
    }

    // ---- Mutation ---------------------------------------------------------------------------

    private static readonly HashSet<string> NotCode = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".md", ".txt", ".rst", ".adoc", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".ico", ".pdf", ".lock",
        ".json", ".yml", ".yaml", ".toml", ".xml", ".csv", ".gitignore", ".editorconfig",
    };

    /// <summary>
    /// Looks for faults in the changed code that the tests would not notice. An agent proposes them;
    /// whether the tests notice is its estimate or, where the configuration says how to run a test,
    /// measured: the pipeline puts each fault in place and runs the tests named for it.
    /// </summary>
    /// <returns>What the tests did not notice, as findings for the implementer.</returns>
    private async Task<List<Finding>> MutateAsync(string requirements, CancellationToken ct)
    {
        var mode = _config.Mutation.Trim().ToLowerInvariant();
        if (mode == MutationMode.Off || _state.Stages.All(stage => stage.Id != StageId.Mutation)) return [];

        Begin(StageId.Mutation);
        var changed = (await _git.RunAsync(ct, "diff", "--name-only", _state.BaseCommit, "HEAD"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!changed.Any(file => !NotCode.Contains(Path.GetExtension(file))))
        {
            Journal(StageId.Mutation, JournalKind.Note, "No mutation testing: the run changed no code.");
            End(StageId.Mutation, StageStatus.Skipped, "no code changed");
            return [];
        }

        var measured = _measured = mode == MutationMode.Measured;
        var limit = Math.Max(1, _config.MutationLimit);
        _store.Write(_state.Id, "mutation.diff", await _git.RunAsync(ct, "diff", _state.BaseCommit, "HEAD"));
        var prompt = _prompts.Fill(
            "mutation",
            ("requirements", requirements),
            ("diff_path", _store.FilePath(_state.Id, "mutation.diff")),
            ("limit", limit),
            ("selector", measured
                ? $"The tests are run with this command, in which {{test}} is replaced by the selector, {{file}} by the file and {{module}} by the folder of its module: `{_config.MutationTest.Trim()}`. Give the selector so that the command runs the tests of that class or file and no others."
                : "The selector is the name by which the test runner of this repository runs that test alone, such as the full name of its class."),
            ("judgement", measured
                ? "your estimate of whether one of these tests fails with the fault in place, and in `reason` the test that would, or what no test looks at. The pipeline runs the tests after you and goes by what they say."
                : "whether one of these tests fails with the fault in place. Nothing is run after you, so your word is the result: read each test you name down to what it asserts before you say `caught`. In `reason` name the test and what in it fails, or say what no test looks at. Where you are not sure, it is not caught."));

        var request = ReadOnly("mutation", "mutation", prompt, MutationSchema.Proposal, Guid.NewGuid().ToString()) with
        {
            ExtraDirectories = [_store.RunDir(_state.Id)],
        };
        var mutants = (await CallAsync<MutationProposal>(StageId.Mutation, request, ct)).Mutants.Take(limit).ToList();
        for (var i = 0; i < mutants.Count; i++) mutants[i].Id = $"M{i + 1}";
        if (mutants.Count == 0)
        {
            Journal(StageId.Mutation, JournalKind.Note, "Mutation testing: the agent proposed no fault worth trying.");
            End(StageId.Mutation, StageStatus.Done, "nothing to try");
            return [];
        }

        if (measured)
        {
            var logs = Path.GetDirectoryName(_store.FilePath(_state.Id, Path.Combine("logs", "mutation.jsonl")))!;
            Directory.CreateDirectory(logs);
            var runner = new MutationRunner(
                _state.WorktreePath,
                _config,
                _shell,
                line => Activity(StageId.Mutation, line),
                (id, text) => File.AppendAllText(Path.Combine(logs, $"mutation-{id}.log"), text));
            await runner.RunAsync(mutants, ct);
        }
        else
        {
            foreach (var mutant in mutants)
            {
                mutant.Outcome = mutant.Caught ? MutantOutcome.Killed : MutantOutcome.Survived;
                mutant.OutcomeNote = mutant.Reason.Trim();
            }
        }

        _store.Write(_state.Id, "mutation.json", JsonSerializer.Serialize(mutants, Json.Indented));
        _mutants = mutants;
        var survived = mutants.Where(mutant => mutant.Survived).ToList();
        var invalid = mutants.Count(mutant => mutant.Outcome == MutantOutcome.Invalid);
        var killed = mutants.Count - survived.Count - invalid;
        var basis = measured ? "measured: the tests were run with each in place" : "estimated by an agent that read the tests; nothing was run";
        Journal(
            StageId.Mutation,
            JournalKind.Note,
            $"Mutation testing ({basis}): {Count(mutants.Count, "fault")} tried, {killed} noticed by the tests, {survived.Count} not noticed"
            + (invalid > 0 ? $", {invalid} told nothing" : "") + ".");
        foreach (var mutant in mutants.Where(mutant => mutant.Outcome == MutantOutcome.Invalid))
            Journal(StageId.Mutation, JournalKind.Note, $"Told nothing: {Texts.Mutant(mutant)} {mutant.OutcomeNote}", mutant.Id);

        var findings = survived.Select(mutant => Texts.Unnoticed(mutant, measured)).ToList();
        foreach (var finding in findings)
            Journal(StageId.Mutation, JournalKind.Finding, Texts.Finding(finding), finding.Id);

        var tried = mutants.Count - invalid;
        End(
            StageId.Mutation,
            StageStatus.Done,
            survived.Count == 0
                ? $"{killed} of {tried} noticed" + (measured ? "" : ", estimated")
                : $"{survived.Count} of {tried} not noticed" + (measured ? "" : ", estimated"));
        return findings;
    }

    /// <summary>Whether the implementer refused a finding. Every other answer counts as fixed, in the journal and for trying a fault again.</summary>
    private static bool Rejected(FindingResponse response) => response.Action.Trim().Equals("rejected", StringComparison.OrdinalIgnoreCase);

    /// <summary>The faults of this run as they were first judged, and whether the tests were run for that.</summary>
    private List<Mutant> _mutants = [];
    private bool _measured;

    /// <summary>
    /// Checks what the implementer answered to the faults the tests did not notice. Where the tests are
    /// run, every fault it says it fixed is put in place again, on the code as it stands now, and run
    /// against the tests named for it before and those the implementer names. A fault it rejected or
    /// did not answer is not tried again. Whatever comes out, nothing goes to the implementer again.
    /// </summary>
    /// <param name="faults">The findings of mutation testing that were handed to the implementer in this round.</param>
    private async Task CheckAnswersAsync(FixResult fix, IReadOnlyList<Finding> faults, CancellationToken ct)
    {
        var again = new List<Mutant>();
        var named = new Dictionary<string, List<string>>();
        foreach (var fault in faults)
        {
            var response = fix.Responses.FirstOrDefault(r => r.FindingId == fault.Id);
            var mutant = _mutants.FirstOrDefault(m => m.Id == fault.Id);
            if (response is null || mutant is null || Rejected(response)) continue;

            // A copy: what the first measurement said stays as it was.
            var added = (response.Tests ?? []).Where(test => test.File.Trim().Length > 0 && test.Selector.Trim().Length > 0).ToList();
            named[mutant.Id] = added.Select(test => test.Selector.Trim()).Distinct().ToList();
            again.Add(new Mutant
            {
                Id = mutant.Id,
                File = mutant.File,
                Line = mutant.Line,
                Original = mutant.Original,
                Replacement = mutant.Replacement,
                Breaks = mutant.Breaks,
                Caught = mutant.Caught,
                Reason = mutant.Reason,
                Tests = mutant.Tests.Concat(added)
                    .Select(test => new MutantTest { File = test.File.Trim(), Selector = test.Selector.Trim() })
                    .DistinctBy(test => (test.File.Replace('\\', '/'), test.Selector))
                    .ToList(),
            });
        }

        if (again.Count == 0) return;
        if (!_measured)
        {
            foreach (var mutant in again)
            {
                Journal(
                    StageId.Mutation,
                    JournalKind.Note,
                    "Mutation testing: the implementer's answer to this fault was not checked; with \"estimated\" nothing is run, "
                    + "so whether a test notices it now is not known.",
                    mutant.Id);
            }

            return;
        }

        var stage = _state.Stage(StageId.Mutation);
        var (status, detail) = (stage.Status, stage.Detail);
        Begin(StageId.Mutation, "trying the answers again");
        var logs = Path.GetDirectoryName(_store.FilePath(_state.Id, Path.Combine("logs", "mutation.jsonl")))!;
        Directory.CreateDirectory(logs);

        // A runner of its own: the tests are run with nothing changed once more, on the code as it is now.
        var runner = new MutationRunner(
            _state.WorktreePath,
            _config,
            _shell,
            line => Activity(StageId.Mutation, line),
            (id, text) => File.AppendAllText(Path.Combine(logs, $"mutation-retry-{id}.log"), text));
        await runner.RunAsync(again, ct);
        _store.Write(_state.Id, "mutation-retry.json", JsonSerializer.Serialize(again, Json.Indented));

        foreach (var mutant in again)
        {
            switch (mutant.Outcome)
            {
                case MutantOutcome.Killed:
                    Journal(
                        StageId.Mutation,
                        JournalKind.Note,
                        $"Tried again after the implementer's fix: the tests notice it now. {mutant.OutcomeNote}",
                        mutant.Id);
                    break;
                case MutantOutcome.Survived:
                    // One the implementer named and that did not run says nothing about its fix.
                    var notRun = mutant.NotRun.Select(test => test.Selector).Where(named[mutant.Id].Contains).Distinct().ToList();
                    Journal(
                        StageId.Mutation,
                        JournalKind.Open,
                        $"Tried again after the implementer's fix: the tests still do not notice it. {Texts.Mutant(mutant)} {mutant.OutcomeNote}"
                        + (notRun.Count > 0
                            ? $" Named by the implementer and not run: {string.Join(", ", notRun)} (does not pass with nothing changed, or is not there)."
                            : ""),
                        mutant.Id);
                    break;
                default:
                    Journal(
                        StageId.Mutation,
                        JournalKind.Open,
                        $"Could not be tried again after the implementer's fix: {mutant.OutcomeNote} {Texts.Mutant(mutant)}",
                        mutant.Id);
                    break;
            }
        }

        var noticed = again.Count(mutant => mutant.Outcome == MutantOutcome.Killed);
        var tried = $"tried again: {noticed} of {again.Count} noticed now";
        End(StageId.Mutation, status, string.IsNullOrEmpty(detail) ? tried : $"{detail}; {tried}");
    }

    // ---- Review -----------------------------------------------------------------------------

    /// <param name="unnoticed">What mutation testing found the tests to miss. It goes to the implementer with the first findings that do.</param>
    private async Task ReviewAsync(string requirements, string implementer, List<Finding> unnoticed, CancellationToken ct)
    {
        var history = new StringBuilder();
        var maxRounds = Math.Max(1, _config.MaxReviewRounds);

        for (var round = 1; ; round++)
        {
            Begin(StageId.Review);
            var diffName = $"review-{round}.diff";
            _store.Write(_state.Id, diffName, await _git.RunAsync(ct, "diff", _state.BaseCommit, "HEAD"));

            var previous = round == 1
                ? ""
                : _prompts.Fill("review-previous", ("round", round), ("history", history.ToString().TrimEnd()));

            // The reviewer judges the tests too, so it reads what they were found to miss. It is not its
            // finding to make again: these go to the implementer either way.
            if (unnoticed.Count > 0)
            {
                previous = (previous + "\n\n## Faults the tests do not notice\n\n"
                    + "Mutation testing came before you. These faults in the changed code would pass the tests. They go to "
                    + "the implementer after your review, so do not report them again; weigh what they say about the tests.\n\n"
                    + Texts.Findings(unnoticed)).Trim();
            }
            var prompt = _prompts.Fill(
                "review",
                ("requirements", requirements),
                ("diff_path", _store.FilePath(_state.Id, diffName)),
                ("previous", previous));

            // A new session every round: the reviewer must not inherit a view of the change.
            var request = ReadOnly("review", "review", prompt, Schemas.Review, Guid.NewGuid().ToString()) with
            {
                ExtraDirectories = [_store.RunDir(_state.Id)],
                LogPath = _store.FilePath(_state.Id, Path.Combine("logs", $"review-{round}.jsonl")),
            };
            var review = await CallAsync<ReviewResult>(StageId.Review, request, ct);

            for (var i = 0; i < review.Findings.Count; i++) review.Findings[i].Id = $"R{round}-{i + 1}";
            _store.Write(_state.Id, $"review-{round}.json", JsonSerializer.Serialize(review, Json.Indented));
            foreach (var finding in review.Findings)
                Journal(StageId.Review, JournalKind.Finding, Texts.Finding(finding), finding.Id);

            var blocking = review.Findings.Where(f => f.IsBlocking).ToList();
            if (blocking.Count == 0)
            {
                Journal(
                    StageId.Review,
                    JournalKind.Note,
                    $"Review passed in round {round} with no blocking findings. {review.Summary.Trim()}".TrimEnd());
                var minor = review.Findings.Count;
                List<Finding> handed = [.. _config.FixMinorFindings ? review.Findings : [], .. unnoticed];
                var said = minor == 0 ? "no findings" : Count(minor, "minor finding");
                if (handed.Count == 0)
                {
                    End(StageId.Review, StageStatus.Done, said);
                    return;
                }

                // Nothing blocks, but what was found has a remedy: better fixed now than handed on.
                // Once, and without another review, which a few small fixes are not worth.
                End(StageId.Review, StageStatus.Done, $"{said}, to the implementer");
                var faults = unnoticed;
                var withFaults = faults.Count > 0;
                unnoticed = [];
                var answers = await FixAsync(round, handed, implementer, history, afterLastReview: true, ct);
                if (withFaults) await CheckAnswersAsync(answers, faults, ct);
                Journal(
                    StageId.Review,
                    JournalKind.Note,
                    withFaults
                        ? "The minor findings and the faults the tests did not notice went to the implementer after the review had passed. What it changed for them was not reviewed again."
                        : "The minor findings went to the implementer after the review had passed. What it changed for them was not reviewed again.");
                return;
            }

            if (round >= maxRounds)
            {
                var asked = round;
                var choice = await AskAsync(
                    StageId.Review,
                    $"{Count(blocking.Count, "blocking finding")} after {Count(round, "round")}",
                    () => _ui.ResolveEscalationAsync(blocking, asked, ct));
                if (choice == EscalationChoice.Abort) throw new RunAbortedException();
                if (choice == EscalationChoice.Accept)
                {
                    Journal(
                        StageId.Review,
                        JournalKind.Human,
                        $"Accepted the change with blocking findings open: {string.Join(", ", blocking.Select(f => f.Id))}.");
                    if (unnoticed.Count > 0)
                    {
                        Journal(
                            StageId.Review,
                            JournalKind.Open,
                            $"The faults the tests did not notice were not handed to the implementer: {string.Join(", ", unnoticed.Select(f => f.Id))}.");
                    }

                    End(StageId.Review, StageStatus.Done, $"{Count(blocking.Count, "finding")} left open");
                    return;
                }

                Journal(StageId.Review, JournalKind.Human, "Allowed another review round.");
                maxRounds = round + 1;
            }

            End(StageId.Review, StageStatus.Pending, $"{Count(blocking.Count, "blocking finding")}, back to the implementer");
            List<Finding> all = [.. review.Findings, .. unnoticed];
            var handedFaults = unnoticed;
            unnoticed = [];
            var fixes = await FixAsync(round, all, implementer, history, afterLastReview: false, ct);

            // Once, right after the answer and before the next review. What comes out is for the report:
            // the faults do not go to the implementer a second time.
            if (handedFaults.Count > 0) await CheckAnswersAsync(fixes, handedFaults, ct);
        }
    }

    /// <summary>Hands the findings of a round to the implementer, in its own session, and commits what it did about them.</summary>
    /// <returns>What the implementer answered.</returns>
    private async Task<FixResult> FixAsync(int round, IReadOnlyList<Finding> findings, string implementer, StringBuilder history, bool afterLastReview, CancellationToken ct)
    {
        {
            Begin(StageId.Implementation, afterLastReview ? "fixing minor findings" : $"fixing findings of review round {round}");
            var after = afterLastReview
                ? "Nobody reviews your change again after this: the pull request tells the user what you fixed and what you refused. Keep each fix as small as the finding, and leave alone what no finding names."
                : "The reviewer reads your reason in the next round and decides whether it holds.";
            var again = _measured && findings.Any(finding => _mutants.Any(mutant => mutant.Id == finding.Id))
                ? "\n\n" + Texts.TriedAgain(_config.MutationTest.Trim())
                : "";
            var fix = await CallAsync<FixResult>(
                StageId.Implementation,
                Writing(
                    "fix",
                    _prompts.Fill("fix", ("round", round), ("findings", Texts.Findings(findings) + again), ("after", after)),
                    "fix",
                    implementer,
                    resume: true),
                ct);

            history.AppendLine($"Round {round}:");
            foreach (var finding in findings)
            {
                var response = fix.Responses.FirstOrDefault(r => r.FindingId == finding.Id);
                history.AppendLine(Texts.Findings([finding]));
                if (response is null)
                {
                    Journal(StageId.Implementation, JournalKind.Open, "The implementer gave no answer to this finding.", finding.Id);
                    history.AppendLine("  Implementer: no answer.");
                    continue;
                }

                var rejected = Rejected(response);
                Journal(StageId.Implementation, rejected ? JournalKind.Rejected : JournalKind.Fixed, response.Note, finding.Id);
                history.AppendLine($"  Implementer ({(rejected ? "rejected" : "fixed")}): {response.Note.ReplaceLineEndings(" ")}");
            }

            history.AppendLine();
            JournalAll(StageId.Implementation, JournalKind.Assumption, fix.Assumptions);
            if (fix.Verification.Trim().Length > 0)
                Journal(StageId.Implementation, JournalKind.Note, $"Verification after round {round}: {fix.Verification.Trim()}");
            await _git.CommitAllAsync(Message(fix.CommitMessage, $"Address findings of review round {round}"), ct);
            await MeasureAsync(ct);
            End(StageId.Implementation, StageStatus.Done);
            return fix;
        }
    }

    // ---- Report -----------------------------------------------------------------------------

    private async Task<PrDraft> ReportAsync(string requirements, CancellationToken ct)
    {
        Begin(StageId.Report);
        var prompt = _prompts.Fill(
            "report",
            ("task", _state.Task),
            ("requirements", requirements),
            ("journal", Texts.Journal(_store.ReadJournal(_state.Id))),
            ("summary", _implementationSummary.Length > 0 ? _implementationSummary : "(nothing)"),
            ("how_to_test", _howToTest.Count > 0 ? string.Join('\n', _howToTest.Select((step, i) => $"{i + 1}. {step.ReplaceLineEndings(" ")}")) : "(nothing)"),
            ("commits", Head((await _git.RunAsync(ct, "log", "--oneline", $"{_state.BaseCommit}..HEAD")).Trim(), 40)),
            ("stat", Head((await _git.RunAsync(ct, "diff", "--stat", _state.BaseCommit, "HEAD")).Trim(), 120)));

        var draft = await CallAsync<PrDraft>(
            StageId.Report,
            ReadOnly("report", "report", prompt, Schemas.Report, Guid.NewGuid().ToString()),
            ct);
        if (draft.Title.Trim().Length == 0 || draft.Body.Trim().Length == 0)
            throw new PipelineException("The reporter returned an empty pull request text.");

        // The report is short on purpose. How the result came to be goes below it, folded away
        // and word for word from the journal: there for whoever reviews, and no agent had to retell it.
        draft.Title = draft.Title.Trim();
        draft.Body = draft.Body.Trim() + "\n\n" + Texts.RunDetails(_store.ReadJournal(_state.Id));
        _state.PrTitle = draft.Title;
        _store.Write(_state.Id, "pr.md", draft.Body);
        End(StageId.Report, StageStatus.Done);
        return draft;
    }

    // ---- Publish ----------------------------------------------------------------------------

    private async Task PublishAsync(PrDraft draft, CancellationToken ct)
    {
        Begin(StageId.Publish);
        var choice = await AskAsync(
            StageId.Publish, "push and open the pull request?", () => _ui.ConfirmPublishAsync(draft, ct));
        if (choice == PublishChoice.KeepLocal)
        {
            Journal(StageId.Publish, JournalKind.Human, "Kept the result local; nothing was pushed.");
            End(StageId.Publish, StageStatus.Skipped, "kept local");
            return;
        }

        _state.PrUrl = await Publisher.PublishAsync(_store, _config, _state, line => Activity(StageId.Publish, line), ct);
        Journal(StageId.Publish, JournalKind.Human, $"Pushed and opened {_state.PrUrl}.");
        End(StageId.Publish, StageStatus.Done, _state.PrUrl);
    }

    // ---- Agents -----------------------------------------------------------------------------

    /// <summary>The subjects of the newest commits the run starts from: what language the repository is written in.</summary>
    private string[] _subjects = [];

    /// <summary>
    /// A prompt with the language to write in, said last so that it holds against what the prompt says
    /// about language. The language the user set, and without one that of the repository: what a run
    /// writes should fit where it ends up, whatever language the task or the user's Claude Code is in.
    /// </summary>
    private string InLanguage(string prompt)
    {
        var language = _config.Language.Trim();
        if (language.Length == 0 && _subjects.Length == 0) return prompt;
        var which = language.Length > 0
            ? language
            : "the language this repository is written in, which its newest commits show:\n\n"
              + string.Join('\n', _subjects.Select(subject => $"    {subject}")) + "\n\nIn that language";
        return prompt.TrimEnd() + $"""


            ## Language

            Write everything a person reads in {which}: questions and their choices, the plan,
            assumptions, findings, notes, and the pull request with its title and its headings.
            This holds against anything said about language above, against the language of the
            task, and against the language you are set to answer in. Two things stay as they are:
            commit messages, which follow the commit history of this repository, and code,
            identifiers, file names and quoted text.
            """.ReplaceLineEndings("\n") + "\n";
    }

    private AgentRequest ReadOnly(string name, string modelKey, string prompt, string schema, string session, bool resume = false) => new()
    {
        Name = name,
        Prompt = InLanguage(prompt),
        WorkingDirectory = _state.WorktreePath,
        JsonSchema = schema,
        SessionId = session,
        Resume = resume,
        Tools = ReadOnlyTools,
        Permission = Asking(name),
        Model = _config.ModelFor(modelKey),
        LogPath = _store.FilePath(_state.Id, Path.Combine("logs", name + ".jsonl")),
    };

    private string _implementationSummary = "";
    private IReadOnlyList<string> _howToTest = [];

    /// <summary>The first lines of a list and its last, which for git is the line that sums it up. A list can be far longer than it is worth.</summary>
    private static string Head(string text, int lines)
    {
        var all = text.Split('\n');
        return all.Length <= lines + 1
            ? text
            : string.Join('\n', all.Take(lines).Append($"… ({all.Length - lines - 1} more)").Append(all[^1]));
    }

    /// <param name="result">Which of the two results of the implementer this call returns: "implementation" or "fix".</param>
    private AgentRequest Writing(string name, string prompt, string result, string session, bool resume = false) => new()
    {
        Name = name,
        Prompt = InLanguage(
            prompt
            + $"\n\n## Where the result goes\n\nThe structured output has two objects, `implementation` and `fix`. "
            + $"Return what is described above as `{result}`, and leave the other one out."),
        WorkingDirectory = _state.WorktreePath,
        JsonSchema = Schemas.Implementer,
        ResultProperty = result,
        SessionId = session,
        Resume = resume,
        // No permission mode is set here: which edits and commands run unasked is for the settings
        // of Claude Code to say, and what they leave open is asked of the user.
        Tools = _config.ImplementerTools.Count > 0 ? [.. _config.ImplementerTools] : null,
        AllowedTools = [.. _config.ImplementerAllowedTools],
        Permission = Asking(name),
        DeniedTools = [.. _config.ImplementerDeniedTools],
        Model = _config.ModelFor("implementation"),
        LogPath = _store.FilePath(_state.Id, Path.Combine("logs", "implementation.jsonl")),
    };

    /// <summary>Every agent has the user to ask, for what the settings of Claude Code do not let it do unasked.</summary>
    private Func<ToolCall, CancellationToken, Task<PermissionAnswer>> Asking(string agent) =>
        (call, ct) => PermitAsync(agent, call, ct);

    /// <summary>
    /// Asks the user whether the agent may do what it needs leave for. The stage waits meanwhile,
    /// as it does for every answer. What was refused is kept in the journal, with what the user said.
    /// </summary>
    private async Task<PermissionAnswer> PermitAsync(string agent, ToolCall call, CancellationToken ct)
    {
        var stage = _state.Stages.FirstOrDefault(s => s.Status == StageStatus.Running) ?? _state.Stage(StageId.Implementation);
        var before = stage.Detail;
        var question = new PermissionQuestion(stage.Id, agent, call.Tool, call.Subject, call.Detail);
        var answer = await AskAsync(stage.Id, $"may it use {call.Tool}: {call.Subject}", () => _ui.AllowAsync(question, ct));
        stage.Detail = before;
        Publish();

        if (!answer.Allowed)
        {
            var reason = answer.Reason.Trim();
            Journal(
                stage.Id,
                JournalKind.Human,
                $"Did not allow the {agent} agent to use {call.Tool}: {call.Subject}." + (reason.Length > 0 ? $" Said why: {reason}" : ""));
        }

        return answer;
    }

    /// <summary>
    /// Takes the result of the call out of an output that has room for more than one. An output
    /// that holds only the other result is none; one that is the result itself is taken as it is.
    /// </summary>
    private static AgentResult Picked(AgentResult result, AgentRequest request)
    {
        if (request.ResultProperty is not { } property || result.Structured is not { ValueKind: JsonValueKind.Object } output) return result;
        if (output.TryGetProperty(property, out var picked) && picked.ValueKind == JsonValueKind.Object)
            return result with { Structured = picked.Clone() };

        var other = property == "fix" ? "implementation" : "fix";
        return output.TryGetProperty(other, out _) ? result with { Structured = null } : result;
    }

    private async Task<T> CallAsync<T>(StageId stage, AgentRequest request, CancellationToken ct) where T : class
    {
        var result = Picked(await _agent.RunAsync(request, line => Activity(stage, line), ct), request);
        _state.CostUsd += result.CostUsd;

        if (result is { Ok: true, Structured: null })
        {
            // The agent did its work and stopped without the result. Its session still has it.
            Activity(stage, "asking again for the result");
            var again = request with
            {
                Resume = true,
                Prompt = request.ResultProperty is { } property
                    ? $"You ended without the structured result. Return it now, as `{property}`; do no further work."
                    : "You ended without the structured result. Return it now; do no further work.",
            };
            result = Picked(await _agent.RunAsync(again, line => Activity(stage, line), ct), request);
            _state.CostUsd += result.CostUsd;
        }

        if (!result.Ok) throw new PipelineException($"The {request.Name} agent failed: {result.Error}");
        if (result.Structured is not { } json) throw new PipelineException($"The {request.Name} agent returned no result.");
        try
        {
            return json.Deserialize<T>(Json.Indented)
                ?? throw new PipelineException($"The {request.Name} agent returned an empty result.");
        }
        catch (JsonException e)
        {
            throw new PipelineException($"The result of the {request.Name} agent could not be read: {e.Message}");
        }
    }

    // ---- State ------------------------------------------------------------------------------

    /// <summary>Notes how large the work on the branch is, for whoever shows the run.</summary>
    private async Task MeasureAsync(CancellationToken ct)
    {
        _state.Commits = int.TryParse(await _git.LineAsync(ct, "rev-list", "--count", $"{_state.BaseCommit}..HEAD"), out var commits) ? commits : 0;
        _state.HeadCommit = await _git.LineAsync(ct, "rev-parse", "--short", "HEAD");
        _state.FilesChanged = (await _git.RunAsync(ct, "diff", "--name-only", _state.BaseCommit, "HEAD"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
    }

    private void Begin(StageId id, string? detail = null)
    {
        var stage = _state.Stage(id);
        stage.Status = StageStatus.Running;
        stage.ActiveSince = DateTimeOffset.UtcNow;
        stage.Round++;
        stage.Detail = detail;
        stage.Activity = [];
        _state.Status = RunStatus.Running;
        Publish();
    }

    private void End(StageId id, StageStatus status, string? detail = null)
    {
        var stage = _state.Stage(id);
        StopClock(stage);
        stage.Status = status;
        stage.Detail = detail;
        Publish();
    }

    /// <summary>Hands the run to the user and takes it back. The clock of the stage does not run meanwhile.</summary>
    private async Task<T> AskAsync<T>(StageId id, string detail, Func<Task<T>> ask)
    {
        var stage = _state.Stage(id);
        StopClock(stage);
        stage.Status = StageStatus.Waiting;
        stage.Detail = detail;
        _state.Status = RunStatus.Waiting;
        Publish();

        var answer = await ask();

        stage.Status = StageStatus.Running;
        stage.ActiveSince = DateTimeOffset.UtcNow;
        stage.Detail = null;
        _state.Status = RunStatus.Running;
        Publish();
        return answer;
    }

    private void Stop(RunStatus status, string? error)
    {
        foreach (var stage in _state.Stages.Where(s => s.Status is StageStatus.Running or StageStatus.Waiting))
        {
            StopClock(stage);
            stage.Status = StageStatus.Failed;
            stage.Detail = status == RunStatus.Aborted ? "aborted" : error;
        }

        _state.Status = status;
        _state.Error = error;
    }

    private static void StopClock(StageState stage)
    {
        if (stage.ActiveSince is not { } since) return;
        stage.Seconds += (DateTimeOffset.UtcNow - since).TotalSeconds;
        stage.ActiveSince = null;
    }

    private void Activity(StageId id, string line)
    {
        var stage = _state.Stage(id);
        stage.Activity = [.. stage.Activity.TakeLast(7), line];
        Publish(throttled: true);
    }

    private void Publish(bool throttled = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (!throttled || now - _lastSave > TimeSpan.FromSeconds(1))
        {
            _store.Save(_state);
            _lastSave = now;
        }

        Changed?.Invoke(_state);
    }

    private void Journal(StageId stage, JournalKind kind, string text, string? reference = null)
    {
        if (text.Trim().Length == 0) return;
        _store.AppendJournal(
            _state.Id,
            new JournalEntry { Time = DateTimeOffset.Now, Stage = stage, Kind = kind, Text = text.Trim(), Ref = reference });
    }

    private void JournalAll(StageId stage, JournalKind kind, IEnumerable<string> texts)
    {
        foreach (var text in texts) Journal(stage, kind, text);
    }

    private static string Message(string proposed, string fallback) =>
        proposed.Trim().Length > 0 ? proposed.Trim() : fallback;

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    /// <summary>A short name for the branch and the folder of a run, from the first words of the task.</summary>
    public static string Slug(string task)
    {
        var slug = new StringBuilder();
        var cutShort = false;
        foreach (var raw in task.Trim().ToLowerInvariant())
        {
            if (slug.Length >= 32)
            {
                cutShort = true;
                break;
            }

            var replacement = raw switch
            {
                'ä' => "ae",
                'ö' => "oe",
                'ü' => "ue",
                'ß' => "ss",
                >= 'a' and <= 'z' or >= '0' and <= '9' => raw.ToString(),
                _ => "-",
            };
            if (replacement == "-" && (slug.Length == 0 || slug[^1] == '-')) continue;
            slug.Append(replacement);
        }

        // Cut short in the middle of a word: end at the word before it.
        var result = slug.ToString();
        if (cutShort && !result.EndsWith('-') && result.LastIndexOf('-') is > 12 and var cut) result = result[..cut];
        result = result.Trim('-');
        return result.Length == 0 ? "task" : result;
    }
}

/// <summary>Pushes the branch of a run and opens its pull request. Only ever called on the user's word.</summary>
public static class Publisher
{
    /// <summary>Publishes a run that was kept local when it ended, and writes down that it happened.</summary>
    public static async Task<string> PublishLaterAsync(
        RunStore store, CidConfig config, RunState state, Action<string> onActivity, CancellationToken ct)
    {
        state.PrUrl = await PublishAsync(store, config, state, onActivity, ct);
        var stage = state.Stage(StageId.Publish);
        stage.Status = StageStatus.Done;
        stage.Detail = state.PrUrl;
        store.Save(state);
        store.AppendJournal(state.Id, new JournalEntry
        {
            Time = DateTimeOffset.Now,
            Stage = StageId.Publish,
            Kind = JournalKind.Human,
            Text = $"Pushed and opened {state.PrUrl}.",
        });
        return state.PrUrl;
    }

    /// <returns>The address of the pull request.</returns>
    public static async Task<string> PublishAsync(
        RunStore store, CidConfig config, RunState state, Action<string> onActivity, CancellationToken ct)
    {
        var bodyPath = store.FilePath(state.Id, "pr.md");
        if (state.PrTitle is null || !File.Exists(bodyPath))
            throw new PipelineException("This run has no pull request text yet.");

        var directory = Directory.Exists(state.WorktreePath) ? state.WorktreePath : state.RepoPath;
        var git = new Git(directory);

        onActivity($"git push {config.Remote} {state.Branch}");
        await git.RunAsync(ct, "push", "-u", config.Remote, state.Branch);

        List<string> args = ["pr", "create", "--head", state.Branch, "--title", state.PrTitle, "--body-file", bodyPath];
        if (state.BaseBranch.Length > 0
            && (await git.LineAsync(ct, "ls-remote", "--heads", config.Remote, state.BaseBranch)).Length > 0)
        {
            args.AddRange(["--base", state.BaseBranch]);
        }

        onActivity("gh pr create");
        var result = await Proc.RunAsync("gh", args, directory, ct);
        if (result.Code != 0)
            throw new PipelineException($"The branch is pushed, but gh pr create failed: {result.Err.Trim()}");

        var url = result.Out
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.StartsWith("http", StringComparison.Ordinal)) ?? result.Out.Trim();

        await Worktrees.RemoveAsync(state, ct);
        return url;
    }
}

public static class Worktrees
{
    /// <summary>Removes the worktree of a run. Its branch and its record stay.</summary>
    public static async Task<bool> RemoveAsync(RunState state, CancellationToken ct)
    {
        if (!Directory.Exists(state.WorktreePath)) return false;
        try
        {
            await new Git(state.RepoPath).RunAsync(ct, "worktree", "remove", "--force", state.WorktreePath);
            return true;
        }
        catch (PipelineException)
        {
            return false;
        }
    }
}
