using Bunit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace ConsiderItDone.Queue.Tests;

/// <summary>The pages of a running server drawn by bUnit for a person who is signed in: what they change is what the API of that server answers.</summary>
internal static class TestPages
{
    public static BunitContext Of(WebApplicationFactory<Program> server, Person person)
    {
        var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        pages.Services.AddSingleton(server.Services.GetRequiredService<Runners>());
        pages.Services.AddSingleton(server.Services.GetRequiredService<QueueStore>());
        pages.Services.AddSingleton(server.Services.GetRequiredService<Statistics>());
        pages.Services.AddSingleton(server.Services.GetRequiredService<TaskImages>());
        pages.Services.AddSingleton(server.Services.GetRequiredService<Machines>());
        pages.Services.AddSingleton(server.Services.GetRequiredService<Projects>());
        pages.Services.AddSingleton(server.Services.GetRequiredService<Memberships>());
        pages.Services.AddSingleton(TimeProvider.System);
        pages.AddAuthorization().SetAuthorized(person.Name).SetClaims(SignIn.Principal(person).Claims.ToArray());
        return pages;
    }
}
