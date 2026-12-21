using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ConsiderItDone.Core;

// The queue: a server of its own that takes tasks with a POST, from whatever sends them, and that
// the cid of each developer asks for them. A task is only ever taken on purpose, and the server makes sure only one
// developer gets it. What came of it is told back when the run ends. These are what the server and
// cid share.

/// <summary>
/// Where a task of the queue stands. <see cref="Assigned"/> is a task a developer took in the
/// browser, until the runner on their machine takes it and starts its run. <see cref="Taken"/> stays
/// while its run is at work, failed or interrupted, since those can be taken up again; an aborted
/// run gives its task back.
/// </summary>
public enum QueueTaskStatus { Open, Assigned, Taken, Done }

/// <summary>An image that came with a task: its name, by which the queue serves it, and how many bytes it has.</summary>
public sealed class QueueImage
{
    public string Name { get; set; } = "";

    public long Size { get; set; }
}

/// <summary>The images of a task, fetched into a folder of their own, which goes when they were handed on.</summary>
public sealed class FetchedImages(string folder, IReadOnlyList<string> paths) : IDisposable
{
    public IReadOnlyList<string> Paths => paths;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The temporary files are cleared by the system.
        }
    }
}

/// <summary>A task in the queue, as the server keeps it and hands it out.</summary>
public sealed class QueueTask
{
    public string Id { get; set; } = "";

    /// <summary>The images its developer attached to it on the pages; none for a task that came from outside.</summary>
    public List<QueueImage> Images { get; set; } = [];

    /// <summary>The repository the task is for, by the address it is cloned from. Local clones are found by the address of their remote.</summary>
    public string Repository { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>What is to be done, as it was posted.</summary>
    public string Text { get; set; } = "";

    /// <summary>A short name the sender gave it, such as the key "SHOP-123" of an issue; empty where it gave none.</summary>
    public string Key { get; set; } = "";

    /// <summary>Where more about it is to be read, such as the issue; null where the sender gave none.</summary>
    public string? Link { get; set; }

    public QueueTaskStatus Status { get; set; }

    /// <summary>Who took it, or whom it is assigned to; null while it is open.</summary>
    public string? TakenBy { get; set; }

    public DateTimeOffset? TakenAt { get; set; }

    /// <summary>
    /// Whose it is, by the id their identity provider gave them, where it was taken with a token
    /// of their own (<c>cid login</c>); null where it was taken with the token of the team.
    /// </summary>
    public string? Person { get; set; }

    /// <summary>The run that worked it, once it is done; null before.</summary>
    public string? RunId { get; set; }

    /// <summary>The pull request that came of it; null while it is not done, and for a run kept local or one that only answered.</summary>
    public string? PrUrl { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>How the task is named to a person: its key, or else the beginning of its id.</summary>
    [JsonIgnore]
    public string Name => Key.Length > 0 ? Key : Id.Length > 8 ? Id[..8] : Id;

    /// <summary>
    /// The task a run gets: the key and the title as a heading, the text, and the link. The key
    /// thereby also ends up in the name of the branch.
    /// </summary>
    public string RunTask()
    {
        var text = new StringBuilder();
        text.Append(Key.Length > 0 ? $"# {Key}: {Title.Trim()}" : $"# {Title.Trim()}");
        if (Text.Trim().Length > 0) text.Append("\n\n").Append(Text.Trim());
        if (Link is { Length: > 0 } link) text.Append("\n\n").Append(link.Trim());
        return text.ToString();
    }
}

/// <summary>What a run keeps of the task of the queue it works, to tell the queue how it ended.</summary>
public sealed class QueueLink
{
    /// <summary>The address of the queue the task came from.</summary>
    public string Server { get; set; } = "";

    public string TaskId { get; set; } = "";
    public string Key { get; set; } = "";
    public string? Link { get; set; }

    /// <summary>Who took the task: a run gives back only what its developer still has.</summary>
    public string TakenBy { get; set; } = "";

    /// <summary>How the task is named to a person.</summary>
    [JsonIgnore]
    public string Name => Key.Length > 0 ? Key : "the task";
}

/// <summary>
/// What the queue answered to a change: whether it made it, and the task as it is now. A task
/// someone else took meanwhile is not taken again, and <see cref="QueueTask.TakenBy"/> says by whom.
/// </summary>
public sealed record QueueAnswer(bool Accepted, QueueTask Task);

/// <summary>The addresses of a repository, made comparable: one repository, cloned over HTTPS or SSH, is one.</summary>
public static class Remotes
{
    /// <summary>
    /// The host and the path of a clone address, in lower case, without user, port and ".git":
    /// <c>https://github.com/Org/Repo.git</c>, <c>git@github.com:Org/Repo.git</c> and
    /// <c>ssh://git@github.com/Org/Repo</c> all become <c>github.com/org/repo</c>. A folder on
    /// this machine becomes its path with forward slashes.
    /// </summary>
    public static string Normal(string url)
    {
        var (host, path) = Parse(url);
        return (host.Length > 0 ? $"{host}/{path}" : path).ToLowerInvariant();
    }

    /// <summary>
    /// The host and the path of a clone address as they are written, without user, port and ".git".
    /// A folder on this machine has no host, and its path with forward slashes.
    /// </summary>
    public static (string Host, string Path) Parse(string url)
    {
        var text = url.Trim();
        if (text.Length == 0) return ("", "");

        var host = "";
        string path;
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme > 0 && text[..scheme].Equals("file", StringComparison.OrdinalIgnoreCase))
        {
            path = text[(scheme + 3)..];
        }
        else if (scheme > 0)
        {
            var rest = text[(scheme + 3)..];
            var slash = rest.IndexOf('/');
            var authority = slash < 0 ? rest : rest[..slash];
            path = slash < 0 ? "" : rest[slash..];
            if (authority.LastIndexOf('@') is >= 0 and var at) authority = authority[(at + 1)..];
            if (!authority.StartsWith('[') && authority.LastIndexOf(':') is >= 0 and var port) authority = authority[..port];
            host = authority;
        }
        else if (text.IndexOf(':') is > 1 and var colon && !text[..colon].Contains('/') && !text[..colon].Contains('\\'))
        {
            // As git writes it for SSH: [user@]host:path. One letter before the colon is a drive of Windows.
            var authority = text[..colon];
            if (authority.LastIndexOf('@') is >= 0 and var at) authority = authority[(at + 1)..];
            host = authority;
            path = text[(colon + 1)..];
        }
        else
        {
            path = text;
        }

        path = path.Replace('\\', '/').Trim('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) path = path[..^4].TrimEnd('/');
        return (host, path);
    }

    /// <summary>The normal address of the remote of a repository; null where it has no such remote.</summary>
    public static async Task<string?> OfAsync(string repository, string remote, CancellationToken ct)
    {
        var url = await new Git(repository).TryLineAsync(ct, "remote", "get-url", remote);
        return url is { Length: > 0 } ? Normal(url) : null;
    }
}

/// <summary>Speaks with the queue: lists its tasks, takes one, gives it back, says it is done, takes one out.</summary>
/// <param name="server">The address of the queue, such as <c>https://queue.example.com</c>.</param>
public sealed class QueueClient(HttpClient http, string server, string token)
{
    private static readonly Lazy<HttpClient> SharedHttp = new(() => new HttpClient { Timeout = TimeSpan.FromSeconds(30) });

    public string Server { get; } = server.Trim().TrimEnd('/');

    /// <summary>The queue the user's configuration names; null where it names none.</summary>
    /// <param name="http">For tests; one client for the whole process otherwise.</param>
    public static QueueClient? From(CidConfig config, HttpClient? http = null) =>
        config.QueueUrl.Trim().Length > 0 ? To(config.QueueUrl, config, http) : null;

    /// <summary>A queue by its address, with the token of the user's configuration: the one a run came from.</summary>
    public static QueueClient To(string server, CidConfig config, HttpClient? http = null) =>
        new(http ?? SharedHttp.Value, server, config.QueueToken.Trim());

    /// <summary>The tasks of the queue, the oldest first; with a status, only those.</summary>
    /// <param name="mine">Only what is assigned to or taken by the developer of the token of this machine.</param>
    public async Task<IReadOnlyList<QueueTask>> ListAsync(CancellationToken ct, QueueTaskStatus? status = null, bool mine = false)
    {
        var path = status is { } only ? $"/tasks?status={only.ToString().ToLowerInvariant()}" : "/tasks";
        if (mine) path += (status is null ? "?" : "&") + "mine=true";
        // A queue older than the state that is asked for (HTTP 400) has no such tasks.
        var (answer, tasks) = await ExchangeAsync<List<QueueTask>>(HttpMethod.Get, path, null, ct, HttpStatusCode.OK, HttpStatusCode.BadRequest);
        return answer == HttpStatusCode.OK ? tasks! : [];
    }

    /// <summary>Takes a task for <paramref name="by"/>. Someone else has it already (HTTP 409): not accepted, and the task says who.</summary>
    public async Task<QueueAnswer> TakeAsync(string id, string by, CancellationToken ct)
    {
        var (status, task) = await ExchangeAsync<QueueTask>(
            HttpMethod.Post, $"/tasks/{Uri.EscapeDataString(id)}/take", new { By = by }, ct, HttpStatusCode.OK, HttpStatusCode.Conflict);
        return new QueueAnswer(status == HttpStatusCode.OK, task!);
    }

    /// <summary>
    /// Gives a task back to the queue, open for anyone. With <paramref name="by"/>, only while it
    /// is still theirs: a task that is done, or that was given back by hand and taken by someone
    /// else since, stays as it is, and the answer is not accepted. Null for a task that is no longer
    /// in the queue, as one removed meanwhile.
    /// </summary>
    public async Task<QueueAnswer?> ReleaseAsync(string id, string? by, CancellationToken ct)
    {
        var (status, task) = await ExchangeAsync<QueueTask>(
            HttpMethod.Post, $"/tasks/{Uri.EscapeDataString(id)}/release", by is null ? null : new { By = by }, ct,
            HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.NotFound);
        return task is null ? null : new QueueAnswer(status == HttpStatusCode.OK, task);
    }

    /// <summary>
    /// Says that the task is done, by which run, and with which pull request; null for none. With
    /// <paramref name="by"/>, only while it is theirs, taken or done by them: a task that was given
    /// back by hand meanwhile, and maybe taken by someone else, stays as it is, and the answer is
    /// not accepted. Null for a task that is no longer in the queue, as one removed meanwhile.
    /// </summary>
    public async Task<QueueAnswer?> DoneAsync(string id, string? by, string runId, string? prUrl, CancellationToken ct)
    {
        var (status, task) = await ExchangeAsync<QueueTask>(
            HttpMethod.Post, $"/tasks/{Uri.EscapeDataString(id)}/done", new { By = by, RunId = runId, PrUrl = prUrl }, ct,
            HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.NotFound);
        return task is null ? null : new QueueAnswer(status == HttpStatusCode.OK, task);
    }

    /// <summary>
    /// Takes a task out of the queue for good. One that someone has is taken out only with
    /// <paramref name="force"/>; without it the answer is not accepted, and the task says who has
    /// it. The answer holds the task as it was. Null for a task that is no longer in the queue.
    /// </summary>
    public async Task<QueueAnswer?> RemoveAsync(string id, bool force, CancellationToken ct)
    {
        var (status, task) = await ExchangeAsync<QueueTask>(
            HttpMethod.Delete, $"/tasks/{Uri.EscapeDataString(id)}{(force ? "?force=true" : "")}", null, ct,
            HttpStatusCode.OK, HttpStatusCode.Conflict, HttpStatusCode.NotFound);
        return task is null ? null : new QueueAnswer(status == HttpStatusCode.OK, task);
    }

    /// <summary>
    /// Fetches the images of a task, for the run that is started for it. The folder they are in
    /// goes when what is returned is disposed: the run keeps copies of its own.
    /// </summary>
    /// <exception cref="PipelineException">One could not be fetched; the sentence says which.</exception>
    public Task<FetchedImages> FetchImagesAsync(QueueTask task, CancellationToken ct) =>
        FetchAsync($"/tasks/{Uri.EscapeDataString(task.Id)}/images", task.Images, task.Name, ct);

    /// <summary>Fetches the images of a message its developer wrote to a run on the pages, which the server holds until this machine has answered.</summary>
    /// <exception cref="PipelineException">One could not be fetched; the sentence says which.</exception>
    public Task<FetchedImages> FetchMessageImagesAsync(string message, IReadOnlyList<QueueImage> images, CancellationToken ct) =>
        FetchAsync($"/messages/{Uri.EscapeDataString(message)}/images", images, "the message", ct);

    private async Task<FetchedImages> FetchAsync(string from, IReadOnlyList<QueueImage> images, string whose, CancellationToken ct)
    {
        var folder = Path.Combine(Path.GetTempPath(), "cid-task-images", Guid.NewGuid().ToString("N"));
        var fetched = new FetchedImages(folder, []);
        if (images.Count == 0) return fetched;
        var paths = new List<string>();
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var image in images)
            {
                // The name is the queue's word: only its last part names a file here, and only an image is kept.
                var name = Path.GetFileName(image.Name.Replace('\\', '/'));
                if (name.Length == 0 || !Attachments.IsImage(name) || paths.Any(path => string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase)))
                    throw new PipelineException($"The image '{image.Name}' of {whose} cannot be taken: its name is not one of an image the agents can look at, or it is there twice.");
                if (!Uri.TryCreate($"{Server}{from}/{Uri.EscapeDataString(image.Name)}", UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
                    throw new PipelineException($"\"{Server}\" is no address of a queue. queue_url is one such as https://queue.example.com.");

                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                if (token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                try
                {
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (!response.IsSuccessStatusCode)
                        throw new PipelineException($"The image '{image.Name}' of {whose} could not be fetched: the queue at {Server} answered {(int)response.StatusCode}.");

                    var path = Path.Combine(folder, name);
                    await using (var to = File.Create(path)) await response.Content.CopyToAsync(to, ct);
                    paths.Add(path);
                }
                catch (Exception e) when (e is HttpRequestException or IOException)
                {
                    throw new PipelineException($"The image '{image.Name}' of {whose} could not be fetched from the queue at {Server}: {e.Message}");
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new PipelineException($"The image '{image.Name}' of {whose} could not be fetched: the queue at {Server} did not answer in time.");
                }
            }
        }
        catch
        {
            fetched.Dispose();
            throw;
        }

        return new FetchedImages(folder, paths);
    }

    /// <summary>
    /// One request and what came back, read as <typeparamref name="T"/>. Whatever goes wrong on the
    /// way is said in a sentence. A 404 that was expected has no body: there is nothing of that kind.
    /// </summary>
    private async Task<(HttpStatusCode Status, T? Body)> ExchangeAsync<T>(
        HttpMethod method, string path, object? body, CancellationToken ct, params HttpStatusCode[] expected) where T : class
    {
        if (!Uri.TryCreate(Server + path, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
            throw new PipelineException($"\"{Server}\" is no address of a queue. queue_url is one such as https://queue.example.com.");

        using var request = new HttpRequestMessage(method, address);
        if (token.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = new StringContent(JsonSerializer.Serialize(body, Json.Line), Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (!expected.Contains(response.StatusCode))
            {
                throw new PipelineException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized =>
                        $"The queue at {Server} refused the token. queue_token in your config.json has to be the one the queue was started with.",
                    _ => $"The queue at {Server} answered {(int)response.StatusCode}: {ErrorOf(text, response)}",
                });
            }

            if (response.StatusCode == HttpStatusCode.NotFound) return (response.StatusCode, null);

            try
            {
                return (response.StatusCode, JsonSerializer.Deserialize<T>(text, Json.Line)
                                             ?? throw new PipelineException($"The queue at {Server} answered with nothing."));
            }
            catch (JsonException e)
            {
                throw new PipelineException($"The queue at {Server} answered with something that is not what was asked for: {e.Message}");
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            throw new PipelineException($"The queue at {Server} cannot be reached: {e.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PipelineException($"The queue at {Server} did not answer in time.");
        }
    }

    /// <summary>What the server said was wrong, in its own words where it gave some.</summary>
    private static string ErrorOf(string text, HttpResponseMessage response)
    {
        text = text.Trim();
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement is { ValueKind: JsonValueKind.Object } root
                && root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                return error.GetString()!;
        }
        catch (JsonException)
        {
        }

        return text.Length > 200 ? text[..200] + "…" : text.Length > 0 ? text : response.ReasonPhrase ?? "";
    }
}

/// <summary>Tells the queue how the run of one of its tasks ended.</summary>
public static class QueueReport
{
    /// <summary>How long the queue is given to answer at the end of a run, which must not wait on it.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A run that is done says so, with its pull request where it has one; one that was aborted
    /// gives its task back. One that failed or was interrupted says nothing: it can be taken up
    /// again, and its task stays taken meanwhile. A task that is no longer the run's, given back
    /// by hand and maybe taken by someone else, or removed from the queue, stays as it is, and the
    /// run says which. What the queue answered goes into the conversation; where the queue was left
    /// as it is, or could not be told, into the journal as well. Nothing here changes how the run
    /// stands.
    /// </summary>
    /// <param name="queue">The queue to tell; the one the run came from, with the token of the configuration, where none is given.</param>
    /// <returns>What was written to the run, for the place it ended to show as well; null where nothing was.</returns>
    public static async Task<string?> TellAsync(RunStore store, CidConfig config, RunState state, QueueClient? queue = null)
    {
        if (state.Queue is not { } link || state.Status is not (RunStatus.Done or RunStatus.Aborted)) return null;

        var stage = state.Current.Id;
        string said;
        try
        {
            queue ??= QueueClient.To(link.Server, config);
            using var patience = new CancellationTokenSource(Patience);
            var by = link.TakenBy.Length > 0 ? link.TakenBy : null;
            if (state.Status == RunStatus.Done)
            {
                var done = await queue.DoneAsync(link.TaskId, by, state.Id, state.PrUrl, patience.Token);
                said = done is null
                    ? Noted(store, state, stage, Removed(link))
                    : done.Accepted
                        ? state.PrUrl is { } url
                            ? $"Told the queue that {link.Name} is done, with {url}."
                            : $"Told the queue that {link.Name} is done."
                        : Noted(store, state, stage, Elsewhere(link, done.Task));
            }
            else
            {
                var answer = await queue.ReleaseAsync(link.TaskId, by, patience.Token);
                said = answer is null
                    ? Noted(store, state, stage, Removed(link))
                    : answer.Accepted
                        ? $"Gave {link.Name} back to the queue, for anyone to take."
                        : Noted(store, state, stage, answer.Task.Status == QueueTaskStatus.Done
                            ? $"{link.Name} stays done in the queue."
                            : Elsewhere(link, answer.Task));
            }
        }
        catch (Exception e) when (e is PipelineException or OperationCanceledException or HttpRequestException or IOException)
        {
            var reason = e is OperationCanceledException ? $"it did not answer within {Patience.TotalSeconds:0} seconds." : e.Message;
            said = Noted(store, state, stage, $"The queue could not be told: {reason}");
        }

        store.AppendChat(state.Id, new ChatEntry { Time = DateTimeOffset.Now, Stage = stage, Kind = ChatKind.Note, Text = said });
        return said;
    }

    /// <summary>Why the queue was left as it is: the task was taken out of it while the run worked it.</summary>
    private static string Removed(QueueLink link) =>
        $"{link.Name} is no longer in the queue: it was removed meanwhile. The queue was left as it is.";

    /// <summary>Why the queue was left as it is: the task is no longer this run's to report on.</summary>
    private static string Elsewhere(QueueLink link, QueueTask task) =>
        task.Status == QueueTaskStatus.Open
            ? $"{link.Name} was given back to the queue meanwhile; the queue was left as it is."
            : $"{task.TakenBy} has {link.Name} now; the queue was left as it is.";

    /// <summary>
    /// Writes into the journal what the queue did not do, which 'cid show' reads, and hands it on
    /// for the conversation.
    /// </summary>
    private static string Noted(RunStore store, RunState state, StageId stage, string text)
    {
        store.AppendJournal(state.Id, new JournalEntry { Time = DateTimeOffset.Now, Stage = stage, Kind = JournalKind.Note, Text = text });
        return text;
    }
}
