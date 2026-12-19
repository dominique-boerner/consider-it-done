using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace ConsiderItDone.Queue.Components;

/// <summary>A page for whoever is signed in: it knows them as <see cref="Me"/> once it is set up.</summary>
public abstract class PersonPage : ComponentBase
{
    [CascadingParameter] private Task<AuthenticationState>? State { get; set; }

    /// <summary>Who is signed in; null only where nobody is, which the pages do not let in.</summary>
    protected Person? Me { get; private set; }

    protected override async Task OnInitializedAsync()
    {
        if (State is not null) Me = SignIn.Of((await State).User);
        await OnSignedInAsync();
    }

    /// <summary>What a page does once it knows who is signed in.</summary>
    protected virtual Task OnSignedInAsync() => Task.CompletedTask;
}
