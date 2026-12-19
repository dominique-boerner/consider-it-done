using Microsoft.AspNetCore.Components;

namespace ConsiderItDone.Queue.Components;

/// <summary>
/// A page that shows what changes while it is open: the runs of the machine of whoever is signed
/// in, and the queue. It is drawn anew whenever their runner says something or a task changes, and
/// twice a minute for the times it shows.
/// </summary>
public abstract class LivePage : PersonPage, IDisposable
{
    [Inject] protected Runners Runners { get; set; } = default!;
    [Inject] protected QueueStore Store { get; set; } = default!;
    [Inject] protected TimeProvider Time { get; set; } = default!;

    /// <summary>What the server knows of the machine of whoever is signed in.</summary>
    protected RunnerView View { get; private set; } = RunnerView.None;

    private ITimer? _tick;

    protected override Task OnSignedInAsync()
    {
        Read();
        Runners.Changed += OnRunner;
        Store.Changed += Changed;
        _tick = Time.CreateTimer(_ => Changed(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        return Task.CompletedTask;
    }

    private void OnRunner(string person)
    {
        if (person == Me?.Id) Changed();
    }

    private void Changed() => _ = InvokeAsync(() =>
    {
        Read();
        StateHasChanged();
    });

    /// <summary>Reads what the page shows; a page that shows more reads it here as well.</summary>
    protected virtual void Read()
    {
        if (Me is { } me) View = Runners.Of(me.Id);
    }

    public virtual void Dispose()
    {
        Runners.Changed -= OnRunner;
        Store.Changed -= Changed;
        _tick?.Dispose();
        GC.SuppressFinalize(this);
    }
}
