using System.Net;
using System.Net.Http.Json;

namespace ConsiderItDone.Core;

/// <summary>What the server says to a machine that starts to log in.</summary>
public sealed class LoginStarted
{
    /// <summary>What the machine asks for its token with; it shows it to nobody.</summary>
    public string DeviceCode { get; set; } = "";

    /// <summary>What the developer confirms in the browser, such as "BCDF-GHJK".</summary>
    public string UserCode { get; set; } = "";

    /// <summary>The page the code is confirmed on.</summary>
    public string VerificationUri { get; set; } = "";

    /// <summary>The same page with the code in it already.</summary>
    public string VerificationUriComplete { get; set; } = "";

    /// <summary>How many seconds to let pass between two questions.</summary>
    public int Interval { get; set; } = 2;

    /// <summary>For how many seconds the login waits to be confirmed.</summary>
    public int ExpiresIn { get; set; } = 600;
}

/// <summary>The token a machine got, and whose it is.</summary>
public sealed record LoggedIn(string Token, string Name);

/// <summary>
/// Joins this machine to a CID server, as <c>gh auth login</c> does it: the server gives a code, the
/// developer confirms it on a page of the server where they are signed in, and the machine asks
/// until it gets a token of its own. cid never speaks to the identity provider, so this works with
/// any of them.
/// </summary>
public static class QueueLogin
{
    /// <summary>The address of a server as it is kept: with its scheme, without a slash at its end. Null for what is no address of a server.</summary>
    public static string? Address(string server)
    {
        var text = server.Trim().TrimEnd('/');
        if (!Uri.TryCreate(text, UriKind.Absolute, out var address) || address.Scheme is not ("https" or "http")) return null;
        // A token is not sent in the clear, except to a server on this machine, as in development.
        return address.Scheme == "http" && !address.IsLoopback ? null : text;
    }

    public static async Task<LoginStarted> StartAsync(HttpClient http, string server, string machine, CancellationToken ct)
    {
        using var answer = await http.PostAsJsonAsync($"{server}/login/start", new { machine }, Json.Line, ct);
        if (!answer.IsSuccessStatusCode) throw new PipelineException($"{server} did not start a login: {await SaidAsync(answer, ct)}");
        return await answer.Content.ReadFromJsonAsync<LoginStarted>(Json.Line, ct)
               ?? throw new PipelineException($"{server} answered with nothing where a login should begin.");
    }

    /// <summary>Asks until the code was confirmed; null where it was not in time.</summary>
    public static async Task<LoggedIn?> WaitAsync(HttpClient http, string server, LoginStarted started, TimeProvider time, CancellationToken ct)
    {
        var until = time.GetUtcNow() + TimeSpan.FromSeconds(started.ExpiresIn);
        while (time.GetUtcNow() < until)
        {
            using var answer = await http.PostAsJsonAsync($"{server}/login/token", new { device_code = started.DeviceCode }, Json.Line, ct);
            if (answer.StatusCode == HttpStatusCode.OK)
            {
                return await answer.Content.ReadFromJsonAsync<LoggedIn>(Json.Line, ct) is { Token.Length: > 0 } joined
                    ? joined
                    : throw new PipelineException($"{server} confirmed the login without a token.");
            }

            if (answer.StatusCode == HttpStatusCode.Gone) return null;
            if (answer.StatusCode != HttpStatusCode.Accepted) throw new PipelineException($"{server} did not answer the login: {await SaidAsync(answer, ct)}");
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, started.Interval)), time, ct);
        }

        return null;
    }

    private static async Task<string> SaidAsync(HttpResponseMessage answer, CancellationToken ct)
    {
        var text = (await answer.Content.ReadAsStringAsync(ct)).Trim();
        return text.Length is > 0 and < 300 ? $"{(int)answer.StatusCode} {text}" : $"{(int)answer.StatusCode} {answer.ReasonPhrase}";
    }
}
