using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// An address on this machine that a queue calls, as a Jira hook or GitHub would be: it keeps every
/// request it gets, and answers each as its script says, by the number of the call, or holds it
/// unanswered until it is disposed.
/// </summary>
internal sealed class Receiver : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Func<int, int?> _script;
    private readonly string? _location;
    private readonly ConcurrentBag<HttpListenerContext> _held = [];
    private int _calls;

    /// <summary>What came in: the path and query, the headers and the body, as they were sent.</summary>
    public sealed record Call(string Method, string PathAndQuery, NameValueCollection Headers, byte[] Body)
    {
        public JsonElement Json => JsonDocument.Parse(Body).RootElement;

        public JsonElement Payload => Json.GetProperty("client_payload");
    }

    /// <param name="script">The status of the answer to the call of that number, from 1; null holds it unanswered.</param>
    /// <param name="location">Where an answer of 3xx points.</param>
    private Receiver(Func<int, int?> script, string? location = null)
    {
        _script = script;
        _location = location;
        Address = $"http://localhost:{FreePort()}";
        _listener.Prefixes.Add(Address + "/");
        _listener.Start();
        _ = AnswerAsync();
    }

    /// <summary>Answers with these, one a call; with the last of them from then on.</summary>
    public static Receiver Answering(params int[] statuses) => new(call => statuses[Math.Min(call, statuses.Length) - 1]);

    /// <summary>Never answers.</summary>
    public static Receiver Holding() => new(_ => null);

    /// <summary>Answers every call with 307, pointing to <paramref name="location"/>.</summary>
    public static Receiver Redirecting(string location) => new(_ => 307, location);

    /// <summary>An address on this machine where nothing listens.</summary>
    public static string Down() => $"http://localhost:{FreePort()}";

    public string Address { get; }

    public ConcurrentQueue<Call> Received { get; } = new();

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task AnswerAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);
                Received.Enqueue(new Call(
                    context.Request.HttpMethod, context.Request.Url!.PathAndQuery, new NameValueCollection(context.Request.Headers), body.ToArray()));
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException)
            {
                if (!_listener.IsListening) return;
                continue;
            }

            if (_script(Interlocked.Increment(ref _calls)) is not { } status)
            {
                _held.Add(context);
                continue;
            }

            try
            {
                context.Response.StatusCode = status;
                if (status is >= 300 and < 400 && _location is not null) context.Response.RedirectLocation = _location;
                context.Response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException or IOException)
            {
                // The queue gave up waiting.
            }
        }
    }

    public void Dispose()
    {
        foreach (var context in _held) context.Response.Abort();
        _listener.Abort();
    }
}
