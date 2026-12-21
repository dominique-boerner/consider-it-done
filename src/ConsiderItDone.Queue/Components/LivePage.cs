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
    [Inject] protected Memberships Memberships { get; set; } = default!;

    /// <summary>What the server knows of the machine of whoever is signed in.</summary>
    protected RunnerView View { get; private set; } = RunnerView.None;

    /// <summary>
    /// The projects whoever is signed in joined. Read anew when they join or leave one, when a task
    /// changes and twice a minute, and not for what their runner says, which comes many times a second.
    /// </summary>
    protected Joined Joined { get; private set; } = Joined.Nothing;

    private ITimer? _tick;

    protected override Task OnSignedInAsync()
    {
        // Listening first: what changes while the page reads is heard, and read again once the page is
        // ready, rather than missed until the tick.
        Runners.Changed += OnRunner;
        Store.Changed += OnStore;
        Memberships.Changed += OnMembership;
        ReadJoined();
        Read();
        _tick = Time.CreateTimer(_ => Changed(joined: true), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        return Task.CompletedTask;
    }

    private void OnRunner(string person)
    {
        if (person == Me?.Id) Changed(joined: false);
    }

    private void OnStore() => Changed(joined: true);

    private void OnMembership(string person)
    {
        if (person == Me?.Id) Changed(joined: true);
    }

    private void Changed(bool joined) => _ = InvokeAsync(() =>
    {
        if (joined) ReadJoined();
        Read();
        StateHasChanged();
    });

    /// <summary>Reads what whoever is signed in joined.</summary>
    protected void ReadJoined()
    {
        if (Me is { } me) Joined = Memberships.Of(me.Id);
    }

    /// <summary>Reads what the page shows; a page that shows more reads it here as well.</summary>
    protected virtual void Read()
    {
        if (Me is { } me) View = Runners.Of(me.Id);
    }

    public virtual void Dispose()
    {
        Runners.Changed -= OnRunner;
        Store.Changed -= OnStore;
        Memberships.Changed -= OnMembership;
        _tick?.Dispose();
        GC.SuppressFinalize(this);
    }
}
