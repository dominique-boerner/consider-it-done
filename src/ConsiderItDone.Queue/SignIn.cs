using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace ConsiderItDone.Queue;

/// <summary>Who is signed in on the pages of the server: the <c>sub</c> of their identity provider, their name, and whether they are an admin.</summary>
/// <param name="Id">The <c>sub</c> the identity provider gave them: what the server knows them by.</param>
/// <param name="Name">What they are called on the pages: their given name, or what else the provider says.</param>
/// <param name="FullName">Their whole name, for the initials beside it.</param>
public sealed record Person(string Id, string Name, string FullName, bool IsAdmin)
{
    /// <summary>Two letters for the mark beside the name: of the first and the last word of the whole name.</summary>
    public string Initials
    {
        get
        {
            var words = FullName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (words.Length == 0) return "?";
            var letters = words.Length == 1 ? words[0][..Math.Min(2, words[0].Length)] : $"{words[0][0]}{words[^1][0]}";
            return letters.ToUpperInvariant();
        }
    }

    /// <summary>"Alex, admin", or the name alone.</summary>
    public string Described => IsAdmin ? $"{Name}, admin" : Name;

    /// <summary>"Alex Example, admin", or the whole name alone.</summary>
    public string DescribedInFull => IsAdmin ? $"{FullName}, admin" : FullName;
}

/// <summary>
/// Signing in on the pages of the server, with OpenID Connect: any identity provider that speaks it
/// (Keycloak, Microsoft Entra ID, Okta, GitLab). The server keeps no passwords. Once signed in, a
/// person is kept in a cookie of the server by what <see cref="Person"/> holds, and nothing else of
/// what the provider said.
///
/// CID_OIDC_AUTHORITY      the address of the provider, such as https://sso.example.com/realms/cid
/// CID_OIDC_CLIENT_ID      the client the server is there
/// CID_OIDC_CLIENT_SECRET  its secret
/// CID_OIDC_ROLES_CLAIM    the claim the roles of a person are in; "roles" unless set
/// </summary>
public static class SignIn
{
    public const string Oidc = "oidc";

    /// <summary>The role of the provider that makes a person an admin of the server.</summary>
    public const string AdminRole = "cid-admin";

    private const string IdClaim = "sub";
    private const string NameClaim = "name";
    private const string FullNameClaim = "full_name";
    private const string AdminClaim = "cid_admin";

    public static bool IsSetUp(IConfiguration configuration) =>
        Setting(configuration, "CID_OIDC_AUTHORITY").Length > 0 && Setting(configuration, "CID_OIDC_CLIENT_ID").Length > 0;

    public static void Add(WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var authentication = builder.Services
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "cid";
                options.LoginPath = "/signin";
                options.ExpireTimeSpan = TimeSpan.FromDays(14);
                options.SlidingExpiration = true;
            });
        builder.Services.AddAuthorization();
        builder.Services.AddCascadingAuthenticationState();
        if (!IsSetUp(configuration)) return;

        var roles = Setting(configuration, "CID_OIDC_ROLES_CLAIM") is { Length: > 0 } claim ? claim : "roles";
        authentication.AddOpenIdConnect(Oidc, options =>
        {
            options.Authority = Setting(configuration, "CID_OIDC_AUTHORITY");
            options.ClientId = Setting(configuration, "CID_OIDC_CLIENT_ID");
            options.ClientSecret = Setting(configuration, "CID_OIDC_CLIENT_SECRET");
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            options.MapInboundClaims = false;
            options.GetClaimsFromUserInfoEndpoint = true;
            options.SaveTokens = true;
            // Plain HTTP only for the Keycloak of development, on this machine.
            options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
            options.Events.OnTicketReceived = context =>
            {
                if (context.Principal is { } principal) context.Principal = Principal(From(principal, roles));
                // Only what signing out at the provider needs is kept in the cookie.
                var id = context.Properties?.GetTokenValue("id_token");
                context.Properties?.StoreTokens(id is null ? [] : [new AuthenticationToken { Name = "id_token", Value = id }]);
                return Task.CompletedTask;
            };
        });
    }

    /// <summary>The pages of signing in and out; everything else of the pages asks for a person.</summary>
    public static void Map(WebApplication app)
    {
        var setUp = IsSetUp(app.Configuration);

        // The cookie sends whoever is not signed in here, with the page they wanted.
        app.MapGet("/signin", (HttpContext context, string? returnUrl) =>
        {
            var back = returnUrl is { Length: > 1 } url && url[0] == '/' && url[1] != '/' && url[1] != '\\' ? url : "/";
            if (context.User.Identity?.IsAuthenticated == true) return Results.LocalRedirect(back);
            return setUp
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = back }, [Oidc])
                : Results.Text(
                    "Signing in is not set up on this server. Set CID_OIDC_AUTHORITY, CID_OIDC_CLIENT_ID and CID_OIDC_CLIENT_SECRET to an identity provider that speaks OpenID Connect.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        app.MapPost("/signout", () =>
            Results.SignOut(new AuthenticationProperties { RedirectUri = "/" },
                setUp ? [CookieAuthenticationDefaults.AuthenticationScheme, Oidc] : [CookieAuthenticationDefaults.AuthenticationScheme]));
    }

    /// <summary>The person of what an identity provider said of them.</summary>
    public static Person From(ClaimsPrincipal provider, string rolesClaim = "roles")
    {
        string Said(params string[] claims) =>
            claims.Select(claim => provider.FindFirst(claim)?.Value?.Trim()).FirstOrDefault(value => value is { Length: > 0 }) ?? "";

        var id = Said("sub", ClaimTypes.NameIdentifier);
        var full = Said("name", "preferred_username", "email") is { Length: > 0 } name ? name : id;
        var given = Said("given_name") is { Length: > 0 } first ? first : full;
        var admin = provider.FindAll(rolesClaim).SelectMany(claim => Roles(claim.Value))
            .Concat(provider.FindAll("realm_access").SelectMany(claim => Roles(claim.Value)))
            .Contains(AdminRole, StringComparer.Ordinal);
        return new Person(id, given, full, admin);
    }

    /// <summary>The person as the cookie of the server keeps them.</summary>
    public static ClaimsPrincipal Principal(Person person, string scheme = CookieAuthenticationDefaults.AuthenticationScheme)
    {
        var identity = new ClaimsIdentity(scheme, NameClaim, "role");
        identity.AddClaim(new Claim(IdClaim, person.Id));
        identity.AddClaim(new Claim(NameClaim, person.Name));
        identity.AddClaim(new Claim(FullNameClaim, person.FullName));
        if (person.IsAdmin) identity.AddClaim(new Claim(AdminClaim, "true"));
        return new ClaimsPrincipal(identity);
    }

    /// <summary>Who is signed in, or null.</summary>
    public static Person? Of(ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true || user.FindFirst(IdClaim)?.Value is not { Length: > 0 } id) return null;
        var name = user.FindFirst(NameClaim)?.Value ?? id;
        return new Person(id, name, user.FindFirst(FullNameClaim)?.Value ?? name, user.HasClaim(AdminClaim, "true"));
    }

    /// <summary>
    /// The roles a claim holds: one role, a JSON list of them, or what Keycloak puts into
    /// <c>realm_access</c>, <c>{"roles":[…]}</c>.
    /// </summary>
    internal static IEnumerable<string> Roles(string value)
    {
        value = value.Trim();
        if (value.Length == 0) return [];
        if (value[0] is not ('[' or '{')) return [value];
        try
        {
            using var json = JsonDocument.Parse(value);
            var list = json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("roles", out var inner)
                ? inner
                : json.RootElement;
            return list.ValueKind == JsonValueKind.Array
                ? [.. list.EnumerateArray().Where(role => role.ValueKind == JsonValueKind.String).Select(role => role.GetString()!)]
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Setting(IConfiguration configuration, string name) => configuration[name]?.Trim() ?? "";
}
