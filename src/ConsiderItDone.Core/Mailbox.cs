namespace ConsiderItDone.Core;

/// <summary>
/// What the user writes to a run while it works. The agent at work reads it as soon as it reads
/// again; what no agent read waits for the next one, or for another round of the implementer.
/// </summary>
public sealed class Mailbox
{
    private readonly object _gate = new();
    private readonly List<string> _letters = [];
    private TaskCompletionSource _arrived = New();

    public void Post(string text)
    {
        lock (_gate)
        {
            _letters.Add(text);
            _arrived.TrySetResult();
        }
    }

    public bool HasMail
    {
        get
        {
            lock (_gate) return _letters.Count > 0;
        }
    }

    /// <summary>Completes once there is something to take.</summary>
    public Task Arrival
    {
        get
        {
            lock (_gate) return _letters.Count > 0 ? Task.CompletedTask : _arrived.Task;
        }
    }

    public IReadOnlyList<string> TakeAll()
    {
        lock (_gate)
        {
            var all = _letters.ToList();
            _letters.Clear();
            if (_arrived.Task.IsCompleted) _arrived = New();
            return all;
        }
    }

    /// <summary>Puts back what was taken and could not be handed over, ahead of what came since.</summary>
    public void PutBack(IEnumerable<string> letters)
    {
        lock (_gate)
        {
            var back = letters.ToList();
            if (back.Count == 0) return;
            _letters.InsertRange(0, back);
            _arrived.TrySetResult();
        }
    }

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
