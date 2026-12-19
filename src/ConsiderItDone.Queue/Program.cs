using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConsiderItDone.Core;
using ConsiderItDone.Queue;
using Microsoft.AspNetCore.HttpOverrides;

// The queue of consider-it-done. A task comes in with a POST to /tasks, from whatever sends it: a
// person with curl, a rule of an issue tracker, a script. The queue knows none of them. The cid of
// each developer lists the tasks, takes one on purpose, and says what came of it; the queue keeps
// who has which task and the pull request it led to. A task that should not be worked, sent by
// mistake or no longer wanted, is removed with a DELETE. It sends nothing anywhere.
//
// CID_QUEUE_TOKEN  the token every request has to bring; the queue does not start without one
// CID_QUEUE_DATA   the folder of the one file the queue keeps its tasks in, cid-queue.db
// --urls, ASPNETCORE_URLS  where it listens; HTTPS is for a proxy in front of it, whose
//                          X-Forwarded-For and X-Forwarded-Proto it trusts
//
// The Docker image (the Dockerfile beside this file) listens on 8080 and keeps the tasks in /data,
// a volume: CID_QUEUE_DATA=/data.

var builder = WebApplication.CreateBuilder(args);

// Each request would be logged with its address, which may hold the token.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.AddSingleton(services => new QueueStore(Program.DataFolder(services.GetRequiredService<IConfiguration>())));

// The pages of the server, for whoever signed in with OpenID Connect. The API below stays with its token.
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
SignIn.Add(builder);

// Behind a proxy, the request is the proxy's: it says in X-Forwarded-Proto and -For that it came
// over HTTPS, and from whom. Its address is not known in advance, as it is another container or
// another machine, so the headers are trusted from anyone. The queue decides nothing on the scheme
// or on the address of the client, so a forged header changes nothing; only the token lets one in.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});
var app = builder.Build();

app.UseForwardedHeaders();

var token = app.Configuration["CID_QUEUE_TOKEN"]?.Trim() ?? "";
if (token.Length == 0)
{
    Console.Error.WriteLine(
        "The queue does not start without a token. Set CID_QUEUE_TOKEN to the one whatever sends tasks and every cid will send along.");
    return 1;
}

var store = app.Services.GetRequiredService<QueueStore>();
app.Logger.LogInformation("The tasks are kept in {Database}", store.Database);
if (store.TakenOver > 0)
{
    app.Logger.LogInformation(
        "Took over {Count} {Tasks} from the JSON files of the queue before; the files are in {Imported} now, and can go once the tasks are seen in GET /tasks",
        store.TakenOver, store.TakenOver == 1 ? "task" : "tasks", Path.Combine(store.Folder, QueueStore.Imported));
}

foreach (var problem in store.NotTakenOver) app.Logger.LogWarning("{Problem}", problem);

// Every request to the API brings the token: as a header, or in the address, for a tool that cannot
// set headers. The pages ask for a person who signed in instead.
app.UseWhen(context => Program.IsApi(context.Request.Path), api => api.Use(async (context, next) =>
{
    if (!Program.Authorized(context.Request, token))
    {
        await Program.Json(Program.Error("No token, or not the one this queue was started with."), StatusCodes.Status401Unauthorized)
            .ExecuteAsync(context);
        return;
    }

    await next(context);
}));

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<ConsiderItDone.Queue.Components.App>().AddInteractiveServerRenderMode();
SignIn.Map(app);

app.MapGet("/tasks", (HttpRequest request) =>
{
    var status = request.Query["status"].ToString().Trim();
    if (status.Length == 0) return Program.Json(store.List());
    return Enum.TryParse<QueueTaskStatus>(status, ignoreCase: true, out var only) && Enum.IsDefined(only) && !char.IsAsciiDigit(status[0])
        ? Program.Json(store.List(only))
        : Program.Json(Program.Error("status is open, taken or done."), StatusCodes.Status400BadRequest);
});

app.MapGet("/tasks/{id}", (string id) => store.Get(id) is { } task ? Program.Json(task) : Program.NotFound(id));

// The one way a task comes in: by hand, or from any tool that can send a request. One task per key:
// while a task of the repository has the key and is open or taken, a POST of it is answered with that one.
app.MapPost("/tasks", async (HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<NewTask>(request);
    if (problem is not null) return problem;
    if (body?.Repository?.Trim() is not { Length: > 0 } repository || body.Title?.Trim() is not { Length: > 0 } title)
        return Program.Json(Program.Error("A task needs \"repository\", the address it is cloned from, and a \"title\"."), StatusCodes.Status400BadRequest);

    var answer = store.Add(repository, title, body.Text ?? "", body.Key ?? "", body.Link);
    return Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status201Created : StatusCodes.Status200OK);
});

// For good: an open or a done task; a taken one only with force=true, and its run learns of it at its end.
app.MapDelete("/tasks/{id}", (string id, HttpRequest request) =>
{
    var said = request.Query["force"].ToString().Trim();
    var force = false;
    if (said.Length > 0 && !bool.TryParse(said, out force))
        return Program.Json(Program.Error("force is true or false."), StatusCodes.Status400BadRequest);

    return store.Remove(id, force) is { } answer
        ? Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict)
        : Program.NotFound(id);
});

// Of two who take at the same moment, one gets it; the other is told who has it.
app.MapPost("/tasks/{id}/take", async (string id, HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<TakeBody>(request);
    if (problem is not null) return problem;
    if (body?.By?.Trim() is not { Length: > 0 } by)
        return Program.Json(Program.Error("Say who takes it: \"by\"."), StatusCodes.Status400BadRequest);

    return store.Take(id, by, body.RunId) is { } answer
        ? Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict)
        : Program.NotFound(id);
});

// Without "by", as by hand for a task whose developer is gone, whatever it was; with it, only while it is theirs.
app.MapPost("/tasks/{id}/release", async (string id, HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<ReleaseBody>(request);
    if (problem is not null) return problem;
    var by = body?.By?.Trim() is { Length: > 0 } who ? who : null;
    return store.Release(id, by) is { } answer
        ? Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict)
        : Program.NotFound(id);
});

// Without "by", as by hand, whatever it was; with it, only while it is theirs or was done by them.
app.MapPost("/tasks/{id}/done", async (string id, HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<DoneBody>(request);
    if (problem is not null) return problem;
    var by = body?.By?.Trim() is { Length: > 0 } who ? who : null;
    return store.Done(id, by, body?.RunId, body?.PrUrl) is { } answer
        ? Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict)
        : Program.NotFound(id);
});

app.Run();
return 0;

/// <summary>The queue; partial so that its tests can start it.</summary>
public partial class Program
{
    /// <summary>Whether a path is of the API, which asks for the token, and not of the pages.</summary>
    internal static bool IsApi(PathString path) => path.StartsWithSegments("/tasks");

    /// <summary>The folder of the file the tasks are kept in: CID_QUEUE_DATA, or a folder of the user the queue runs as.</summary>
    internal static string DataFolder(IConfiguration configuration) =>
        configuration["CID_QUEUE_DATA"]?.Trim() is { Length: > 0 } folder
            ? folder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cid-queue");

    /// <summary>
    /// Whether the request brings the token: as <c>Authorization: Bearer</c>, or as <c>?token=</c>.
    /// Compared by their hashes, so that the time it takes says nothing about the token.
    /// </summary>
    internal static bool Authorized(HttpRequest request, string token)
    {
        var header = request.Headers.Authorization.ToString().Trim();
        var given = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : request.Query["token"].ToString().Trim();
        return given.Length > 0
               && CryptographicOperations.FixedTimeEquals(
                   SHA256.HashData(Encoding.UTF8.GetBytes(given)),
                   SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    }

    internal static IResult Json(object value, int status = StatusCodes.Status200OK) => Results.Json(value, ConsiderItDone.Core.Json.Line, statusCode: status);

    internal static object Error(string text) => new { Error = text };

    internal static IResult NotFound(string id) => Json(Error($"There is no task {id}."), StatusCodes.Status404NotFound);

    /// <summary>The body of a request; null where it is empty, and what to answer where it is no JSON of that kind.</summary>
    internal static async Task<(T? Body, IResult? Problem)> BodyAsync<T>(HttpRequest request) where T : class
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(request.HttpContext.RequestAborted);
        if (text.Trim().Length == 0) return (null, null);
        try
        {
            return (JsonSerializer.Deserialize<T>(text, ConsiderItDone.Core.Json.Line), null);
        }
        catch (JsonException e)
        {
            return (null, Json(Error($"The body is not what was expected: {e.Message}"), StatusCodes.Status400BadRequest));
        }
    }
}

/// <summary>A task put into the queue, by whatever sends it.</summary>
internal sealed class NewTask
{
    public string? Repository { get; set; }
    public string? Title { get; set; }
    public string? Text { get; set; }
    public string? Key { get; set; }
    public string? Link { get; set; }
}

internal sealed class TakeBody
{
    public string? By { get; set; }
    public string? RunId { get; set; }
}

internal sealed class ReleaseBody
{
    public string? By { get; set; }
}

internal sealed class DoneBody
{
    public string? By { get; set; }
    public string? RunId { get; set; }
    public string? PrUrl { get; set; }
}
