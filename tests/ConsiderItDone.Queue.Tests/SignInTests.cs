using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace ConsiderItDone.Queue.Tests;

/// <summary>The pages of the server ask for a person who signed in; the API stays with its token.</summary>
public sealed class SignInTests : IDisposable
{
    private const string Token = "s3cret";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly List<WebApplicationFactory<Program>> _servers = [];

    private HttpClient Start(string? person = null)
    {
        var server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", Token);
            builder.UseSetting("CID_QUEUE_DATA", Path.Combine(_root, "queue"));
            TestSignIn.Use(builder);
        });
        _servers.Add(server);
        var http = server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (person is not null) http.DefaultRequestHeaders.Add(TestSignIn.Header, person);
        return http;
    }

    public void Dispose()
    {
        foreach (var server in _servers) server.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Whoever_is_not_signed_in_is_sent_to_sign_in_with_the_page_they_wanted()
    {
        var http = Start();

        var answer = await http.GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Equal("/signin", answer.Headers.Location!.AbsolutePath);
        Assert.Contains("ReturnUrl=%2F", answer.Headers.Location.Query);
    }

    [Fact]
    public async Task A_server_without_an_identity_provider_says_what_to_set()
    {
        var http = Start();

        var answer = await http.GetAsync("/signin");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        Assert.Contains("Set CID_OIDC_AUTHORITY, CID_OIDC_CLIENT_ID and CID_OIDC_CLIENT_SECRET", await answer.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_pages_say_who_is_signed_in_and_whether_they_are_an_admin()
    {
        // The start, with one's name at the foot of the list of runs.
        var start = await Start(TestSignIn.Alex).GetStringAsync("/");
        Assert.Contains(">AE<", start);
        Assert.Contains("What should be done?", start);

        // The page of one's machine, where one signs out.
        var alex = await Start(TestSignIn.Alex).GetStringAsync("/machine");
        var kim = await Start(TestSignIn.Kim).GetStringAsync("/machine");

        Assert.Contains("Alex, admin", alex);
        Assert.Contains("action=\"/signout\"", alex);
        Assert.Contains("Kim", kim);
        Assert.DoesNotContain("admin", kim);
    }

    [Fact]
    public async Task Whoever_is_signed_in_is_sent_on_from_signing_in_but_never_to_another_site()
    {
        var http = Start(TestSignIn.Kim);

        Assert.Equal("/runs", (await http.GetAsync("/signin?returnUrl=%2Fruns")).Headers.Location!.OriginalString);
        Assert.Equal("/", (await http.GetAsync("/signin?returnUrl=%2F%2Fevil.example.com")).Headers.Location!.OriginalString);
        Assert.Equal("/", (await http.GetAsync("/signin?returnUrl=https%3A%2F%2Fevil.example.com")).Headers.Location!.OriginalString);
        Assert.Equal("/", (await http.GetAsync("/signin?returnUrl=%2F%5Cevil.example.com")).Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task The_api_asks_for_its_token_whoever_is_signed_in()
    {
        var http = Start(TestSignIn.Alex);

        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/tasks")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/tasks")).StatusCode);
    }

    [Fact]
    public void A_person_is_what_the_identity_provider_says_of_them()
    {
        static ClaimsPrincipal Said(params (string Type, string Value)[] claims) =>
            new(new ClaimsIdentity(claims.Select(claim => new Claim(claim.Type, claim.Value)), "oidc"));

        // Keycloak with the mapper of the realm this repository brings: a claim per role.
        var alex = SignIn.From(Said(("sub", "1"), ("name", "Alex Example"), ("given_name", "Alex"), ("roles", "offline_access"), ("roles", "cid-admin")));
        Assert.Equal(new Person("1", "Alex", "Alex Example", true), alex);
        Assert.Equal("AE", alex.Initials);
        Assert.Equal("Alex, admin", alex.Described);

        // Keycloak as it comes, and a list in one claim.
        Assert.True(SignIn.From(Said(("sub", "2"), ("realm_access", """{"roles":["cid-admin"]}"""))).IsAdmin);
        Assert.True(SignIn.From(Said(("sub", "2"), ("groups", """["dev","cid-admin"]""")), "groups").IsAdmin);
        Assert.False(SignIn.From(Said(("sub", "2"), ("roles", "cid-administrator"), ("realm_access", "{broken"))).IsAdmin);

        // A provider that says little: the name it has, or the id.
        var kim = SignIn.From(Said(("sub", "3"), ("preferred_username", "kim")));
        Assert.Equal(new Person("3", "kim", "kim", false), kim);
        Assert.Equal("KI", kim.Initials);
        Assert.Equal("4", SignIn.From(Said(("sub", "4"))).Name);

        // The cookie keeps a person whole.
        Assert.Equal(alex, SignIn.Of(SignIn.Principal(alex)));
        Assert.Null(SignIn.Of(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
