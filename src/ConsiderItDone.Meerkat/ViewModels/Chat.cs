using System.Collections.ObjectModel;
using System.Globalization;
using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.ViewModels;

/// <summary>What the conversation of a run shows: all of it, only what was decided, or only what is left open.</summary>
public enum ChatFilter { All, Decisions, Open }

/// <summary>One thing said in the conversation of a run.</summary>
public abstract class ChatItem(DateTimeOffset time) : Observable
{
    private bool _isShown = true;

    public string Time { get; } = time.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Whether the filter of the conversation lets it show.</summary>
    public bool IsShown
    {
        get => _isShown;
        set => Set(ref _isShown, value);
    }

    /// <summary>A decision, of the user or of an agent: it stands out, and the filter for decisions keeps it.</summary>
    public virtual bool IsDecision => false;
}

/// <summary>What one agent said in one stretch of its work, and what it handed back at the end of it.</summary>
public sealed class AgentMessage : ChatItem
{
    private readonly List<string> _said = [];
    private string _result = "";
    private string _step = "";
    private bool _working;
    private bool _earlierOpen;

    public AgentMessage(string agent, DateTimeOffset time) : base(time)
    {
        Agent = agent;
        Name = NameOf(agent);
        Mark = agent switch
        {
            "analysis" => StageMark.Search,
            "implementation" or "fix" => StageMark.Code,
            "mutation" => StageMark.Flask,
            "review" or "review-failures" => StageMark.Bubble,
            "report" => StageMark.Doc,
            _ => StageMark.Dot,
        };
        ToggleEarlier = new Command(() => IsEarlierOpen = !IsEarlierOpen);
    }

    public string Agent { get; }

    /// <summary>"Analyst", "Implementer" and so on: who speaks, as opposed to the name of its call.</summary>
    public string Name { get; }

    public StageMark Mark { get; }
    public bool IsAnalyst => Agent == "analysis";
    public bool IsImplementer => Agent is "implementation" or "fix";
    public bool IsMutation => Agent == "mutation";
    public bool IsReviewer => Agent == "review";
    public bool IsReporter => Agent == "report";

    /// <summary>What stands in the bubble: what the agent handed back, else the last thing it said.</summary>
    public string Text => _result.Length > 0 ? _result : _said.LastOrDefault() ?? "";

    public bool HasText => Text.Length > 0;

    /// <summary>What it said before that, folded away: it is on the way, not the point.</summary>
    public IReadOnlyList<string> Earlier => _result.Length > 0 ? [.. _said] : [.. _said.SkipLast(1)];

    public bool HasEarlier => _result.Length > 0 ? _said.Count > 0 : _said.Count > 1;

    public string EarlierLabel => IsEarlierOpen
        ? "Hide what it said on the way"
        : Earlier.Count == 1 ? "1 more thing it said on the way" : $"{Earlier.Count} more things it said on the way";

    public bool IsEarlierOpen
    {
        get => _earlierOpen;
        private set
        {
            if (Set(ref _earlierOpen, value)) Raise(nameof(EarlierLabel), nameof(ShowsEarlier));
        }
    }

    public bool ShowsEarlier => IsEarlierOpen && HasEarlier;
    public Command ToggleEarlier { get; }

    /// <summary>True while the agent of this bubble works: it shows what it does at this moment.</summary>
    public bool IsWorking
    {
        get => _working;
        set
        {
            if (Set(ref _working, value)) Raise(nameof(HasStep), nameof(IsQuiet));
        }
    }

    /// <summary>A bubble of an agent at work that has said nothing yet: there is only its step to show.</summary>
    public bool IsQuiet => IsWorking && !HasText;

    /// <summary>What the agent does at this moment: "Grep PluginAbilities".</summary>
    public string Step
    {
        get => _step;
        set
        {
            if (Set(ref _step, value)) Raise(nameof(HasStep));
        }
    }

    public bool HasStep => IsWorking && Step.Length > 0;

    /// <summary>A stretch of work ends with what the agent hands back; what it says after that is a new one.</summary>
    public bool TakesMore => _result.Length == 0;

    /// <summary>What the agent wrote besides, below what it said: the text of the pull request, for the reporter.</summary>
    public string Attachment { get; private set; } = "";

    public bool HasAttachment => Attachment.Length > 0;

    /// <summary>What the pull request closes and how large it is, above its text.</summary>
    public string AttachmentMeta { get; private set; } = "";

    public bool HasAttachmentMeta => AttachmentMeta.Length > 0;

    /// <summary>The attachment as it is taken along: title and text, as Markdown.</summary>
    public string AttachmentCopy { get; private set; } = "";

    public void Attach(string text, string meta, string copy)
    {
        if ((Attachment, AttachmentMeta, AttachmentCopy) == (text, meta, copy)) return;
        (Attachment, AttachmentMeta, AttachmentCopy) = (text, meta, copy);
        Raise(nameof(Attachment), nameof(HasAttachment), nameof(AttachmentMeta), nameof(HasAttachmentMeta), nameof(AttachmentCopy));
    }

    public void Add(ChatKind kind, string text)
    {
        if (kind == ChatKind.Result) _result = text;
        else _said.Add(text);
        Raise(nameof(Text), nameof(HasText), nameof(IsQuiet), nameof(Earlier), nameof(HasEarlier), nameof(EarlierLabel), nameof(ShowsEarlier));
    }

    /// <summary>
    /// The pictures the agent looked at to check its work, below what it said, each with what it
    /// shows: the user sees what it saw, and can answer to one.
    /// </summary>
    public ObservableCollection<ImageFile> Pictures { get; } = [];

    public bool HasPictures => Pictures.Count > 0;

    public void Show(IReadOnlyList<string> pictures, IReadOnlyList<string>? captions)
    {
        for (var i = 0; i < pictures.Count; i++)
        {
            if (Pictures.Any(picture => picture.Path == pictures[i])) continue;
            Pictures.Add(new ImageFile(pictures[i], captions is not null && i < captions.Count ? captions[i] : ""));
        }

        Raise(nameof(HasPictures));
    }

    public static string NameOf(string agent) => agent switch
    {
        "analysis" => "Analyst",
        "implementation" or "fix" => "Implementer",
        "mutation" => "Mutation",
        "review" => "Reviewer",
        "review-failures" => "Reviewer of failure paths",
        "report" => "Reporter",
        _ => agent,
    };

    /// <summary>The agent that works a stage, by the name of its first call; null for publishing, which no agent does.</summary>
    public static string? AgentOf(StageId stage) => stage switch
    {
        StageId.Analysis => "analysis",
        StageId.Implementation => "implementation",
        StageId.Mutation => "mutation",
        StageId.Review => "review",
        StageId.Report => "report",
        _ => null,
    };
}

/// <summary>What the user wrote or answered; the task with the images that came with it.</summary>
public sealed class YourMessage(DateTimeOffset time, string text, IReadOnlyList<string>? images = null) : ChatItem(time)
{
    public string Text { get; } = text;

    /// <summary>The images that came with it, below the text, each opened with a click.</summary>
    public IReadOnlyList<ImageFile> Images { get; } = (images ?? []).Select(path => new ImageFile(path)).ToList();

    public bool HasImages => Images.Count > 0;
}

/// <summary>An image of a run, as the conversation shows it: a thumbnail with its name as a tooltip.</summary>
/// <param name="caption">For a picture an agent looked at, what it shows and what was checked on it.</param>
public sealed class ImageFile(string path, string caption = "")
{
    public string Path { get; } = path;
    public string Name { get; } = System.IO.Path.GetFileName(path);
    public string Caption { get; } = caption;
    public bool HasCaption => Caption.Length > 0;
}

/// <summary>
/// A decision, where it was taken: the user's at a card, or an agent's on its way, such as where it
/// left the plan or why it did not fix a finding. These are what the user reads before taking the result.
/// </summary>
public sealed class DecisionMessage : ChatItem
{
    /// <param name="agent">The agent that decided, by the name of its call; null for the user.</param>
    public DecisionMessage(DateTimeOffset time, string label, string text, string? agent) : base(time)
    {
        Label = label;
        Text = text;
        IsYours = agent is null;
        Who = agent is null ? "You" : AgentMessage.NameOf(agent);
    }

    /// <summary>"DECISION", "DEVIATION FROM THE PLAN", "FINDING R1-2 NOT FIXED".</summary>
    public string Label { get; }

    public string Text { get; }
    public string Who { get; }
    public bool IsYours { get; }
    public bool IsAgents => !IsYours;
    public override bool IsDecision => true;
}

/// <summary>Entries of one kind an agent wrote down one after the other, such as its assumptions: folded to a line.</summary>
public sealed class GroupMessage : ChatItem
{
    private readonly List<string> _items = [];
    private bool _isOpen;

    public GroupMessage(DateTimeOffset time, JournalKind kind, StageId stage) : base(time)
    {
        Kind = kind;
        Stage = stage;
        Who = AgentMessage.NameOf(AgentMessage.AgentOf(stage) ?? "");
        Toggle = new Command(() => IsOpen = !IsOpen);
    }

    public JournalKind Kind { get; }
    public StageId Stage { get; }
    public string Who { get; }
    public IReadOnlyList<string> Items => _items.ToArray();
    public Command Toggle { get; }

    /// <summary>"3 assumptions of the implementer".</summary>
    public string Heading
    {
        get
        {
            var word = Kind == JournalKind.Assumption ? "assumption" : "note";
            var of = Stage == StageId.Mutation ? " of mutation testing" : Who.Length > 0 ? $" of the {Who.ToLowerInvariant()}" : "";
            return $"{_items.Count} {word}{(_items.Count == 1 ? "" : "s")}{of}";
        }
    }

    public bool IsOpen
    {
        get => _isOpen;
        private set
        {
            if (Set(ref _isOpen, value)) Raise(nameof(Arrow));
        }
    }

    public string Arrow => IsOpen ? Icons.ChevronDown : Icons.ChevronRight;

    public void Add(string text)
    {
        _items.Add(text);
        Raise(nameof(Items), nameof(Heading));
    }
}

/// <summary>A finding of the review or of mutation testing, and what the implementer did about it.</summary>
public sealed class FoundRow(string id, string text) : Observable
{
    private string _outcome = "";
    private string _note = "";

    public string Id { get; } = id;
    public string Text { get; } = text;

    /// <summary>"fixed", "not fixed", or nothing while nobody answered it.</summary>
    public string Outcome
    {
        get => _outcome;
        private set => Set(ref _outcome, value);
    }

    public string Note
    {
        get => _note;
        private set => Set(ref _note, value);
    }

    public bool IsFixed => Outcome == "fixed";
    public bool IsRejected => Outcome == "not fixed";
    public bool HasOutcome => Outcome.Length > 0;
    public bool HasNote => Note.Length > 0;

    public void Answer(bool fixedIt, string note)
    {
        Outcome = fixedIt ? "fixed" : "not fixed";
        Note = note;
        Raise(nameof(IsFixed), nameof(IsRejected), nameof(HasOutcome), nameof(HasNote));
    }
}

/// <summary>What a round of the review or mutation testing found, folded to a line that counts it.</summary>
public sealed class FindingsMessage : ChatItem
{
    private readonly List<FoundRow> _rows = [];
    private bool _isOpen;

    public FindingsMessage(DateTimeOffset time, StageId stage, string round) : base(time)
    {
        Stage = stage;
        Round = round;
        Toggle = new Command(() => IsOpen = !IsOpen);
    }

    public StageId Stage { get; }

    /// <summary>What the ids of one round begin with: "R1" for R1-1, R1-2; "M" for the faults of mutation testing.</summary>
    public string Round { get; }

    public IReadOnlyList<FoundRow> Rows => _rows.ToArray();
    public Command Toggle { get; }

    /// <summary>"Review · 3 findings · 2 fixed · 1 not fixed".</summary>
    public string Heading
    {
        get
        {
            var what = Stage == StageId.Mutation
                ? $"Mutation testing · {_rows.Count} fault{(_rows.Count == 1 ? "" : "s")} the tests did not notice"
                : $"Review · {_rows.Count} finding{(_rows.Count == 1 ? "" : "s")}";
            var fixedCount = _rows.Count(row => row.IsFixed);
            var rejected = _rows.Count(row => row.IsRejected);
            return what + (fixedCount > 0 ? $" · {fixedCount} fixed" : "") + (rejected > 0 ? $" · {rejected} not fixed" : "");
        }
    }

    public bool IsOpen
    {
        get => _isOpen;
        private set
        {
            if (Set(ref _isOpen, value)) Raise(nameof(Arrow));
        }
    }

    public string Arrow => IsOpen ? Icons.ChevronDown : Icons.ChevronRight;

    public void Add(string id, string text)
    {
        _rows.Add(new FoundRow(id, text));
        Raise(nameof(Rows), nameof(Heading));
    }

    public bool Answer(string id, bool fixedIt, string note)
    {
        if (_rows.LastOrDefault(row => row.Id == id) is not { } row) return false;
        row.Answer(fixedIt, note);
        Raise(nameof(Heading));
        return true;
    }

    /// <summary>"R1" of "R1-2"; the faults of mutation testing are one group, whatever their number.</summary>
    public static string RoundOf(StageId stage, string? id)
    {
        if (stage == StageId.Mutation || id is null) return stage == StageId.Mutation ? "M" : "";
        var dash = id.IndexOf('-');
        return dash > 0 ? id[..dash] : id;
    }
}

/// <summary>A question an agent asked, once it was answered: the answer is the message after it.</summary>
public sealed class QuestionMessage : ChatItem
{
    public QuestionMessage(ChatEntry entry) : base(entry.Time)
    {
        var agent = entry.Agent ?? AgentMessage.AgentOf(entry.Stage) ?? "analysis";
        IsImplementer = agent is "implementation" or "fix";

        // The implementer asks for one of two things: where the code and the task disagree, and whether a lesson is kept as a rule.
        Heading = entry.Text.StartsWith(Texts.RuleQuestion, StringComparison.Ordinal) ? "Question · a rule for this repository"
            : IsImplementer ? "Question · the code and the task disagree"
            : $"Question of the {AgentMessage.NameOf(agent).ToLowerInvariant()}";
        var parts = entry.Text.Split("\n\n", 2, StringSplitOptions.TrimEntries);
        Question = parts[0];
        Why = parts.Length > 1 ? parts[1] : "";
        Options = entry.Options ?? [];
    }

    public bool IsImplementer { get; }
    public string Heading { get; }
    public string Question { get; }
    public string Why { get; }
    public bool HasWhy => Why.Length > 0;
    public IReadOnlyList<string> Options { get; }
    public bool HasOptions => Options.Count > 0;
}

/// <summary>
/// What the pipeline did by itself, such as pushing; a step the user allowed or refused an agent;
/// or a remark on the conversation.
/// </summary>
public sealed class NoteMessage(DateTimeOffset time, string text) : ChatItem(time)
{
    public string Text { get; } = text;
}


/// <summary>
/// The conversation of a run, built up as it is written: what was said, and where it happened what
/// the agents wrote down on the way, such as their decisions. What is there stays, and only the
/// last bubble of an agent at work changes.
/// </summary>
public sealed class Conversation
{
    /// <summary>
    /// What an agent writes down and what it says of it come a moment apart: within this, an entry
    /// of the journal stands after what was said, as the reviewer's findings after its words.
    /// </summary>
    private static readonly TimeSpan Together = TimeSpan.FromSeconds(2);

    private readonly List<ChatEntry> _said = [];
    private readonly List<JournalEntry> _written = [];
    private AgentMessage? _waiting;
    private ChatFilter _filter;

    public ObservableCollection<ChatItem> Items { get; } = [];

    /// <summary>How many decisions there are in it, the user's and the agents'.</summary>
    public int Decisions => Items.Count(item => item.IsDecision);

    /// <summary>
    /// Takes what was written since the last look. The entries are all there are, oldest first. What
    /// was taken keeps its place: only what is new is merged, among itself, and put after it.
    /// </summary>
    public void Take(IReadOnlyList<ChatEntry> entries, IReadOnlyList<JournalEntry>? journal = null)
    {
        var written = Written(journal ?? []);
        if (!Continues(_said, entries) || !Continues(_written, written))
        {
            // Not what was taken before, as with a run read again from the start.
            Items.Clear();
            _said.Clear();
            _written.Clear();
            _waiting = null;
        }

        var newSaid = entries.Skip(_said.Count).ToList();
        var newWritten = written.Skip(_written.Count).ToList();
        if (newSaid.Count == 0 && newWritten.Count == 0) return;

        // A bubble for an agent at work that had not said anything gives way to what was said
        // meanwhile; it comes back after it if the agent still works.
        if (_waiting is { HasText: false } empty) Items.Remove(empty);
        _waiting = null;
        foreach (var entry in Merge(newSaid, newWritten))
        {
            if (entry is ChatEntry said) Add(said);
            else Add((JournalEntry)entry);
        }

        _said.AddRange(newSaid);
        _written.AddRange(newWritten);
    }

    /// <summary>Shows all of it, only the decisions, or nothing of it: what is left open stands on the last card.</summary>
    public void Show(ChatFilter filter)
    {
        _filter = filter;
        foreach (var item in Items) item.IsShown = Shows(item);
    }

    /// <summary>Puts the text of the pull request below the last words of the reporter.</summary>
    public void Attach(string text, string meta, string copy)
    {
        if (Items.OfType<AgentMessage>().LastOrDefault(message => message.IsReporter) is { } reporter) reporter.Attach(text, meta, copy);
    }

    /// <summary>Shows which agent works right now and what it does; null where none does.</summary>
    public void Working(string? agent, string step)
    {
        var target = agent is null
            ? null
            : Items.LastOrDefault() is AgentMessage last && last.Name == AgentMessage.NameOf(agent) && last.TakesMore ? last : null;

        // A bubble put up for an agent that said nothing goes once another one works, or none.
        if (_waiting is { HasText: false } empty && empty != target)
        {
            Items.Remove(empty);
            _waiting = null;
            target = agent is not null && Items.LastOrDefault() is AgentMessage before && before.Name == AgentMessage.NameOf(agent) && before.TakesMore ? before : null;
        }

        if (agent is not null && target is null)
        {
            target = new AgentMessage(agent, DateTimeOffset.Now);
            Put(target);
            _waiting = target;
        }

        foreach (var message in Items.OfType<AgentMessage>())
        {
            message.IsWorking = message == target;
            if (message == target) message.Step = step;
        }
    }

    /// <summary>
    /// The entries of the journal that are not in the chat already: questions, answers and the user's
    /// decisions are said there, and what is left open stands on the last card.
    /// </summary>
    private static List<JournalEntry> Written(IReadOnlyList<JournalEntry> journal) =>
        journal
            .Where(entry => entry.Kind is JournalKind.Decision or JournalKind.Deviation or JournalKind.Rejected or JournalKind.Fixed
                or JournalKind.Assumption or JournalKind.Finding or JournalKind.Note)

            // The analyst's decisions are part of the plan the user approved, and stand there.
            .Where(entry => !(entry.Kind == JournalKind.Decision && entry.Stage == StageId.Analysis))
            .ToList();

    /// <summary>Whether what is read now goes on from what was taken: as long or longer, and the same up to there.</summary>
    private static bool Continues<T>(List<T> taken, IReadOnlyList<T> now) where T : class =>
        taken.Count <= now.Count && (taken.Count == 0 || Same.Instance.Equals(taken[^1], now[taken.Count - 1]));

    /// <summary>The entries of the journal among what was said, each after what was said up to its time.</summary>
    private static List<object> Merge(IReadOnlyList<ChatEntry> chat, IReadOnlyList<JournalEntry> written)
    {
        var merged = new List<object>(chat.Count + written.Count);
        var next = 0;
        foreach (var said in chat)
        {
            while (next < written.Count && written[next].Time + Together < said.Time) merged.Add(written[next++]);
            merged.Add(said);
        }

        merged.AddRange(written.Skip(next));
        return merged;
    }

    private void Add(ChatEntry entry)
    {
        switch (entry.Kind)
        {
            case ChatKind.Said or ChatKind.Result:
                var agent = entry.Agent ?? AgentMessage.AgentOf(entry.Stage) ?? "";
                var message = Items.LastOrDefault() is AgentMessage last && last.Name == AgentMessage.NameOf(agent) && last.TakesMore
                    ? last
                    : null;
                if (message is null)
                {
                    message = new AgentMessage(agent, entry.Time);
                    Put(message);
                }

                message.Add(entry.Kind, entry.Text);
                if (entry.Images is { Count: > 0 } pictures) message.Show(pictures, entry.Captions);
                break;
            case ChatKind.Question:
                Put(new QuestionMessage(entry));
                break;
            case ChatKind.You:
                Put(new YourMessage(entry.Time, entry.Text, entry.Images));
                break;
            case ChatKind.Permission or ChatKind.Decided when IsPermission(entry):
                // A step allowed or refused is part of the history of the run, as a line, and no decision.
                Put(new NoteMessage(entry.Time, entry.Text));
                break;
            case ChatKind.Decided:
                Put(new DecisionMessage(entry.Time, "DECISION", entry.Text, agent: null));
                break;
            default:
                Put(new NoteMessage(entry.Time, entry.Text));
                break;
        }
    }

    /// <summary>
    /// Whether an entry is the user's answer to a step an agent asked leave for, which is no decision.
    /// Runs written before <see cref="ChatKind.Permission"/> kept such an answer as decided, in their
    /// chat and, as the journal turns into a conversation, from <see cref="JournalKind.Human"/>; only
    /// the text the pipeline wrote tells it apart there. No other answer begins like this: "Allowed
    /// another review round." does not.
    /// </summary>
    private static bool IsPermission(ChatEntry entry) =>
        entry.Kind == ChatKind.Permission
        || entry.Kind == ChatKind.Decided
           && (entry.Text.StartsWith("Allowed the ", StringComparison.Ordinal) || entry.Text.StartsWith("Did not allow the ", StringComparison.Ordinal));

    private void Add(JournalEntry entry)
    {
        var agent = AgentMessage.AgentOf(entry.Stage) ?? "implementation";
        switch (entry.Kind)
        {
            case JournalKind.Decision:
                Put(new DecisionMessage(entry.Time, "DECISION", entry.Text, agent));
                break;
            case JournalKind.Deviation:
                Put(new DecisionMessage(entry.Time, "DEVIATION FROM THE PLAN", entry.Text, agent));
                break;
            case JournalKind.Rejected:
                Answer(entry, fixedIt: false);
                Put(new DecisionMessage(entry.Time, entry.Ref is { } id ? $"FINDING {id} NOT FIXED" : "FINDING NOT FIXED", entry.Text, agent));
                break;
            case JournalKind.Fixed:
                Answer(entry, fixedIt: true);
                break;
            case JournalKind.Finding:
                var round = FindingsMessage.RoundOf(entry.Stage, entry.Ref);
                if (Items.LastOrDefault() is not FindingsMessage findings || findings.Stage != entry.Stage || findings.Round != round)
                {
                    findings = new FindingsMessage(entry.Time, entry.Stage, round);
                    Put(findings);
                }

                findings.Add(entry.Ref ?? "", entry.Text);
                break;
            default:
                if (Items.LastOrDefault() is not GroupMessage group || group.Kind != entry.Kind || group.Stage != entry.Stage)
                {
                    group = new GroupMessage(entry.Time, entry.Kind, entry.Stage);
                    Put(group);
                }

                group.Add(entry.Text);
                break;
        }
    }

    /// <summary>Marks a finding with what the implementer did about it, where it is in the conversation.</summary>
    private void Answer(JournalEntry entry, bool fixedIt)
    {
        if (entry.Ref is not { } id) return;
        foreach (var findings in Items.OfType<FindingsMessage>().Reverse())
        {
            if (findings.Answer(id, fixedIt, entry.Text)) return;
        }
    }

    private void Put(ChatItem item)
    {
        item.IsShown = Shows(item);
        Items.Add(item);
    }

    private bool Shows(ChatItem item) => _filter switch
    {
        ChatFilter.Decisions => item.IsDecision,
        ChatFilter.Open => false,
        _ => true,
    };

    /// <summary>
    /// The conversation of a run older than the chat, from its journal: what was asked and what the
    /// user said and decided. What the agents said on the way was not kept; what they wrote down is
    /// merged in as for any run.
    /// </summary>
    public static IReadOnlyList<ChatEntry> FromJournal(IReadOnlyList<JournalEntry> journal)
    {
        List<ChatEntry> entries = [];
        if (journal.Count == 0) return entries;
        entries.Add(new ChatEntry
        {
            Time = journal[0].Time,
            Kind = ChatKind.Note,
            Text = "This run is older than the chat: what the agents said on the way was not kept.",
        });
        foreach (var entry in journal)
        {
            var kind = entry.Kind switch
            {
                JournalKind.Question => ChatKind.Question,
                JournalKind.Answer => ChatKind.You,
                JournalKind.Human => ChatKind.Decided,
                _ => (ChatKind?)null,
            };
            if (kind is { } chat) entries.Add(new ChatEntry { Time = entry.Time, Stage = entry.Stage, Kind = chat, Text = entry.Text });
        }

        return entries;
    }

    /// <summary>Tells apart what was taken: the same entry read again from disk is the same.</summary>
    private sealed class Same : IEqualityComparer<object>
    {
        public static readonly Same Instance = new();

        public new bool Equals(object? x, object? y) => (x, y) switch
        {
            (ChatEntry a, ChatEntry b) => (a.Time, a.Kind, a.Agent, a.Text) == (b.Time, b.Kind, b.Agent, b.Text),
            (JournalEntry a, JournalEntry b) => (a.Time, a.Kind, a.Ref, a.Text) == (b.Time, b.Kind, b.Ref, b.Text),
            _ => false,
        };

        public int GetHashCode(object obj) => obj switch
        {
            ChatEntry a => HashCode.Combine(a.Time, a.Kind, a.Text),
            JournalEntry a => HashCode.Combine(a.Time, a.Kind, a.Text),
            _ => 0,
        };
    }
}
