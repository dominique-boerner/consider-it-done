using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ConsiderItDone.Core;

namespace ConsiderItDone.Queue;

/// <summary>An address of CID_QUEUE_WEBHOOKS, with the headers its entry names, in their order.</summary>
internal sealed record WebhookReceiver(Uri Address, IReadOnlyList<KeyValuePair<string, string>> Headers)
{
    /// <summary>
    /// How the log names it: its scheme, host and port. Never its path, its query or its headers,
    /// which hold the secret of a Jira hook or the token of GitHub.
    /// </summary>
    public string Name => $"{Address.Scheme}://{Address.Host}{(Address.IsDefaultPort ? "" : ":" + Address.Port)}";
}

/// <summary>
/// Whom the queue tells what became of a task, as the configuration of the server says, and never a
/// task: otherwise whoever sends a task could make the server call any address in its network.
/// </summary>
internal sealed record WebhookSettings(IReadOnlyList<WebhookReceiver> Receivers, string Secret)
{
    /// <summary>The headers the queue sets itself, which an entry must not name.</summary>
    internal static readonly string[] Reserved =
        ["Content-Type", "Content-Length", "Host", "Transfer-Encoding", "X-Cid-Event", "X-Cid-Delivery", "X-Cid-Signature"];

    /// <summary>
    /// Reads CID_QUEUE_WEBHOOKS, addresses each followed by the headers sent to it, as
    /// <c>&lt;address&gt; [Name=value …] …</c>, and CID_QUEUE_WEBHOOK_SECRET. The parts are separated by
    /// spaces or line breaks, and a space in a value is written %20. Where a part cannot be read, the
    /// sentence that refuses the start, naming the part by its position alone, since its text may
    /// hold a secret; no receivers then.
    /// </summary>
    public static (WebhookSettings Settings, string? Refusal) Read(IConfiguration configuration)
    {
        var secret = configuration["CID_QUEUE_WEBHOOK_SECRET"]?.Trim() ?? "";
        var parts = (configuration["CID_QUEUE_WEBHOOKS"] ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var receivers = new List<(Uri Address, List<KeyValuePair<string, string>> Headers)>();
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (Refusal(part, receivers.Count > 0, out var address, out var header) is { } wrong)
                return (new WebhookSettings([], secret), $"The {i + 1}. part of CID_QUEUE_WEBHOOKS is {wrong}. The queue does not start until it is right, or gone.");

            if (address is not null) receivers.Add((address, []));
            else receivers[^1].Headers.Add(header);
        }

        return (new WebhookSettings([.. receivers.Select(receiver => new WebhookReceiver(receiver.Address, receiver.Headers))], secret), null);
    }

    /// <summary>What is wrong with a part, said without its text; null where it is an address or a header.</summary>
    private static string? Refusal(string part, bool afterAnAddress, out Uri? address, out KeyValuePair<string, string> header)
    {
        address = null;
        header = default;
        var equals = part.IndexOf('=');
        var scheme = part.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0 && (equals < 0 || scheme < equals))
        {
            if (!Uri.TryCreate(part, UriKind.Absolute, out var read) || read.Scheme is not ("http" or "https") || read.Host.Length == 0)
                return "an address the queue cannot call: it calls http:// and https:// addresses with a host";
            if (read.UserInfo.Length > 0)
                return "an address that names a user and password before its host: send them as an Authorization header after the address";
            address = read;
            return null;
        }

        if (equals < 0) return "neither an address nor a header written as Name=value";
        if (!afterAnAddress) return "a header with no address before it: a header follows the address it is sent to";

        var name = part[..equals];
        if (name.Length == 0 || !name.All(IsTokenCharacter))
            return "a header whose name cannot be one: a name has letters, digits and !#$%&'*+-.^_`|~ only";
        if (Reserved.Contains(name, StringComparer.OrdinalIgnoreCase))
            return $"a header the queue sets itself, one of {string.Join(", ", Reserved)}";

        // HttpClient sends ASCII alone in a header, and refuses every call with anything else in it.
        var value = Uri.UnescapeDataString(part[(equals + 1)..]);
        if (value.Length == 0 || value.Any(c => c is < ' ' or > '~'))
            return "a header whose value is empty or holds what is not visible ASCII or a space, such as a line break or an umlaut";

        header = new KeyValuePair<string, string>(name, value);
        return null;
    }

    /// <summary>A character of a token, as RFC 7230 has the name of a header.</summary>
    private static bool IsTokenCharacter(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);
}

/// <summary>How long the queue waits for a receiver, how often it tries again, and how many calls a receiver may be behind.</summary>
internal sealed record WebhookPatience(TimeSpan Timeout, IReadOnlyList<TimeSpan> Waits, int Backlog)
{
    /// <summary>Ten seconds a call, then again after ten seconds, a minute and five minutes; a thousand calls behind at most.</summary>
    public static readonly WebhookPatience Default =
        new(TimeSpan.FromSeconds(10), [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)], 1000);
}

/// <summary>
/// The body of a call. It has the shape GitHub's repository_dispatch asks for, event_type and
/// client_payload, so that the queue can call GitHub directly.
/// </summary>
internal sealed record WebhookBody(string EventType, WebhookPayload ClientPayload);

/// <summary>
/// What happened to which task. GitHub takes at most 10 properties at the top of client_payload:
/// what is added goes under one of these.
/// </summary>
/// <param name="Delivery">The id of the call, as X-Cid-Delivery: the same on every try, for a receiver that sees the body alone to know a call it has had.</param>
/// <param name="TakenBy">Who had the task: for one given back, who had it before.</param>
internal sealed record WebhookPayload(string Event, DateTimeOffset At, string Delivery, WebhookTask Task, string? TakenBy, string? RunId, string? PrUrl);

/// <summary>The task, by the fields of the task API: key is empty where the sender gave none.</summary>
internal sealed record WebhookTask(string Id, string Key, string? Link, string Repository, string Title);

/// <summary>
/// Tells the addresses of CID_QUEUE_WEBHOOKS when a task is taken, given back or done. The calls go
/// out in the background, in order for each receiver, and a receiver that is down or slow delays only
/// itself: no request of the queue waits for one, and a call that fails never changes a task. What
/// waits is kept in memory only, and a restart drops it.
/// </summary>
internal sealed class Webhooks : BackgroundService
{
    private readonly QueueStore _store;
    private readonly WebhookSettings _settings;
    private readonly WebhookPatience _patience;
    private readonly ILogger<Webhooks> _log;
    private readonly HttpClient _http;
    private readonly Channel<Call>[] _waiting;
    private readonly byte[] _secret;
    private readonly string _agent;

    /// <summary>One call to every receiver: the same body and delivery id on every try.</summary>
    private sealed record Call(string Event, string Task, string Delivery, byte[] Body);

    public Webhooks(QueueStore store, WebhookSettings settings, WebhookPatience patience, ILogger<Webhooks> log)
    {
        _store = store;
        _settings = settings;
        _patience = patience;
        _log = log;
        _secret = Encoding.UTF8.GetBytes(settings.Secret);
        _agent = $"cid-queue/{typeof(Webhooks).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0"}";

        // A receiver that redirects is not followed: its headers would go along to wherever it points.
        _http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = patience.Timeout,
        };

        _waiting =
        [
            .. settings.Receivers.Select(receiver => Channel.CreateBounded<Call>(
                new BoundedChannelOptions(patience.Backlog) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
                dropped => _log.LogWarning(
                    "{Receiver} is {Backlog} calls behind: the oldest, that {Task} was {Event}, is dropped untold",
                    receiver.Name, patience.Backlog, dropped.Task, dropped.Event))),
        ];

        if (settings.Receivers.Count > 0) store.TaskChanged += Tell;
    }

    /// <summary>
    /// What a change of a task is told as: <c>taken</c> where a machine took it, <c>released</c> where
    /// one that was taken or done is open again, <c>done</c> each time it is marked done; null for
    /// what is not told, such as an assignment or its withdrawal.
    /// </summary>
    internal static string? EventOf(QueueTask before, QueueTask after) => (before.Status, after.Status) switch
    {
        (QueueTaskStatus.Open or QueueTaskStatus.Assigned, QueueTaskStatus.Taken) => "taken",
        (QueueTaskStatus.Taken or QueueTaskStatus.Done, QueueTaskStatus.Open) => "released",
        (_, QueueTaskStatus.Done) => "done",
        _ => null,
    };

    /// <summary>
    /// The most bytes a call may have. Its fields are as senders wrote them, with nothing that limits
    /// their length: what waits for a receiver is bounded by the bytes of each call as well as by their number.
    /// </summary>
    internal const int MostBytes = 64 * 1024;

    /// <summary>The body of the call for an event, as the receivers get it: who had a task given back is read from before.</summary>
    internal static byte[] Body(string said, QueueTask before, QueueTask after, DateTimeOffset at, string delivery)
    {
        var whose = said == "released" ? before : after;
        var payload = new WebhookPayload(
            said, at, delivery, new WebhookTask(after.Id, after.Key, after.Link, after.Repository, after.Title), whose.TakenBy, whose.RunId, whose.PrUrl);
        return JsonSerializer.SerializeToUtf8Bytes(new WebhookBody($"cid-{said}", payload), Json.Line);
    }

    /// <summary>Puts the call of a change in line for every receiver. Within the request that made the change: it waits for nothing.</summary>
    private void Tell(QueueTask before, QueueTask after)
    {
        try
        {
            if (EventOf(before, after) is not { } said) return;
            var delivery = Guid.NewGuid().ToString("N");
            var call = new Call(said, after.Name, delivery, Body(said, before, after, DateTimeOffset.UtcNow, delivery));
            if (call.Body.Length > MostBytes)
            {
                _log.LogWarning(
                    "That {Task} was {Event} is told to nobody: its call would have {Bytes} bytes, and a call has {Most} at most",
                    call.Task, call.Event, call.Body.Length, MostBytes);
                return;
            }

            foreach (var waiting in _waiting) waiting.Writer.TryWrite(call);
        }
        catch (Exception e)
        {
            // A request never fails because of a webhook.
            _log.LogError("That {Task} changed could not be put in line for the webhooks: {Problem}", after.Name, e.Message);
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(_settings.Receivers.Select((receiver, i) => DeliverAsync(receiver, _waiting[i].Reader, stoppingToken)));

    private async Task DeliverAsync(WebhookReceiver receiver, ChannelReader<Call> waiting, CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var call in waiting.ReadAllAsync(stoppingToken)) await TellAsync(receiver, call, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The server stops: what waits is dropped.
        }
    }

    /// <summary>One call, tried again after each wait of the patience; noted in the log where the last try failed as well.</summary>
    private async Task TellAsync(WebhookReceiver receiver, Call call, CancellationToken stoppingToken)
    {
        var tries = 1 + _patience.Waits.Count;
        var answer = "";
        for (var tried = 1; ; tried++)
        {
            try
            {
                using var request = Request(receiver, call);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stoppingToken);
                if (response.IsSuccessStatusCode) return;
                answer = $"it answered {(int)response.StatusCode}";
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                // Refused, not reached, or no answer in time. Anything else as well: a receiver never stops the loop, nor the server.
                answer = e.Message;
            }

            if (tried == tries) break;
            await Task.Delay(_patience.Waits[tried - 1], stoppingToken);
        }

        // By its host alone, and without the exception: the address and the headers may hold secrets.
        _log.LogWarning(
            "{Receiver} could not be told that {Task} was {Event}, after {Tries} tries: {Answer}",
            receiver.Name, call.Task, call.Event, tries, answer);
    }

    private HttpRequestMessage Request(WebhookReceiver receiver, Call call)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, receiver.Address) { Content = new ByteArrayContent(call.Body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        // GitHub refuses a request without a User-Agent; one the entry names takes its place.
        if (!receiver.Headers.Any(header => header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)))
            request.Headers.TryAddWithoutValidation("User-Agent", _agent);
        request.Headers.TryAddWithoutValidation("X-Cid-Event", call.Event);
        request.Headers.TryAddWithoutValidation("X-Cid-Delivery", call.Delivery);
        if (_secret.Length > 0)
            request.Headers.TryAddWithoutValidation("X-Cid-Signature", "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(_secret, call.Body)));

        // Checked when the queue started. A header of the content, such as Content-Language, goes with the content.
        foreach (var (name, value) in receiver.Headers)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value)) request.Content.Headers.TryAddWithoutValidation(name, value);
        }

        return request;
    }

    public override void Dispose()
    {
        _store.TaskChanged -= Tell;
        _http.Dispose();
        base.Dispose();
    }
}
