using System.Text.Json;
using System.Text.Json.Serialization;

namespace ConsiderItDone.Core;

/// <summary>The steps of a run, in their order. A run without mutation testing has no <see cref="Mutation"/>.</summary>
public enum StageId { Analysis, Implementation, Mutation, Review, Report, Publish }

public enum StageStatus { Pending, Running, Waiting, Done, Failed, Skipped }

public enum RunStatus { Running, Waiting, Done, Failed, Aborted }

/// <summary>One step of the pipeline, as every surface (TUI, plugin) shows it.</summary>
public sealed class StageState
{
    public StageId Id { get; set; }
    public StageStatus Status { get; set; }

    /// <summary>Time the stage has worked, without the time it waited for the user.</summary>
    public double Seconds { get; set; }

    /// <summary>Set while the stage works; the time since then is not yet in <see cref="Seconds"/>.</summary>
    public DateTimeOffset? ActiveSince { get; set; }

    /// <summary>How often the stage has run. Implementation and review count up in the review loop.</summary>
    public int Round { get; set; }

    /// <summary>One line on where the stage stands: "waiting for your answers", "2 blocking findings".</summary>
    public string? Detail { get; set; }

    /// <summary>The last things the agent did, oldest first. Replaced as a whole, never changed in place.</summary>
    public string[] Activity { get; set; } = [];

    [JsonIgnore]
    public double Elapsed => Seconds + (ActiveSince is { } since ? (DateTimeOffset.UtcNow - since).TotalSeconds : 0);
}

/// <summary>The state of a run. Written to <c>run.json</c> on every change, so other surfaces can follow it.</summary>
public sealed class RunState
{
    public string Id { get; set; } = "";
    public string Task { get; set; } = "";
    public string RepoPath { get; set; } = "";
    public string WorktreePath { get; set; } = "";
    public string Branch { get; set; } = "";

    /// <summary>The branch the run started from; empty when HEAD was detached.</summary>
    public string BaseBranch { get; set; } = "";
    public string BaseCommit { get; set; } = "";
    public RunStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<StageState> Stages { get; set; } = [];
    public string? Error { get; set; }
    public string? PrTitle { get; set; }
    public string? PrUrl { get; set; }
    public double CostUsd { get; set; }

    /// <summary>How many commits the run has made on its branch, the last of them, and how many files they change.</summary>
    public int Commits { get; set; }
    public string HeadCommit { get; set; } = "";
    public int FilesChanged { get; set; }

    /// <summary>The process that works the run. A run that is not finished and whose process is gone was interrupted.</summary>
    public int OwnerPid { get; set; }

    [JsonIgnore]
    public bool IsActive => Status is RunStatus.Running or RunStatus.Waiting;

    /// <summary>True for a run that says it is at work while nobody works it any more.</summary>
    public bool IsInterrupted()
    {
        if (!IsActive || OwnerPid == 0 || OwnerPid == Environment.ProcessId) return false;
        try
        {
            using var owner = System.Diagnostics.Process.GetProcessById(OwnerPid);
            return owner.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    public StageState Stage(StageId id) => Stages.First(s => s.Id == id);

    /// <summary>The stage to show in detail: the one working or waiting, else the last one that did anything.</summary>
    [JsonIgnore]
    public StageState Current =>
        Stages.FirstOrDefault(s => s.Status is StageStatus.Running or StageStatus.Waiting)
        ?? Stages.LastOrDefault(s => s.Status != StageStatus.Pending)
        ?? Stages[0];
}

public enum JournalKind
{
    /// <summary>Something an agent took for granted because the requirements did not say.</summary>
    Assumption,
    /// <summary>A choice an agent made between alternatives.</summary>
    Decision,
    /// <summary>Where the implementation left the agreed plan, and why.</summary>
    Deviation,
    Question,
    Answer,
    /// <summary>Something the reviewer found.</summary>
    Finding,
    /// <summary>The implementer fixed a finding.</summary>
    Fixed,
    /// <summary>The implementer refused a finding, with a reason.</summary>
    Rejected,
    /// <summary>Something the user decided during the run.</summary>
    Human,
    /// <summary>What an agent could not do or left open.</summary>
    Open,
    Note,
}

/// <summary>One line of <c>journal.jsonl</c>: what a human should know about how the result came to be.</summary>
public sealed class JournalEntry
{
    public DateTimeOffset Time { get; set; }
    public StageId Stage { get; set; }
    public JournalKind Kind { get; set; }
    public string Text { get; set; } = "";

    /// <summary>The finding an entry belongs to, where it has one.</summary>
    public string? Ref { get; set; }
}

public static class Json
{
    public static readonly JsonSerializerOptions Indented = Create(indented: true);
    public static readonly JsonSerializerOptions Line = Create(indented: false);

    private static JsonSerializerOptions Create(bool indented) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = indented,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };
}

/// <summary>The user ended the run.</summary>
public sealed class RunAbortedException() : Exception("The run was aborted.");

/// <summary>The run cannot go on: an agent failed, git refused, a result was unusable.</summary>
public sealed class PipelineException(string message) : Exception(message);
