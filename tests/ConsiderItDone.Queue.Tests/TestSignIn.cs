using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// Signing in for the tests, with no identity provider: a request is of the person its header
/// <see cref="Header"/> names, as "id|given name|whole name", with "|admin" for an admin.
/// </summary>
public sealed class TestSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Scheme = "Test";
    public const string Header = "X-Test-Person";

    public const string Alex = "alex-id|Alex|Alex Example|admin";
    public const string Kim = "kim-id|Kim|Kim Example";

    /// <summary>Has the server take the person of a request from its header, and not from a cookie.</summary>
    public static void Use(IWebHostBuilder builder) => builder.ConfigureTestServices(services =>
    {
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, TestSignIn>(Scheme, _ => { });
        services.PostConfigure<AuthenticationOptions>(authentication => authentication.DefaultAuthenticateScheme = Scheme);
    });

    public static Person Person(string header)
    {
        var parts = header.Split('|');
        return new Person(parts[0], parts[1], parts[2], parts.Length > 3 && parts[3] == "admin");
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Request.Headers[Header].ToString() is not { Length: > 0 } header) return Task.FromResult(AuthenticateResult.NoResult());
        var principal = SignIn.Principal(Person(header), Scheme);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme)));
    }
}
