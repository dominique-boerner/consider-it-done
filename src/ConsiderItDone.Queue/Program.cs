using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConsiderItDone.Core;
using ConsiderItDone.Queue;

// The queue of consider-it-done. Tasks come in from JIRA (POST /jira) and by hand (POST /tasks).
// The cid of each developer lists them, takes one on purpose, and says what came of it; the queue
// keeps who has which task and the pull request it led to. Nothing is sent back to JIRA.
//
// CID_QUEUE_TOKEN  the token every request has to bring; the queue does not start without one
// CID_QUEUE_DATA   the folder the tasks are kept in, one file each
// --urls, ASPNETCORE_URLS  where it listens; HTTPS is for a proxy in front of it

var builder = WebApplication.CreateBuilder(args);

// Each request would be logged with its address, and that of a webhook of JIRA holds the token.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.AddSingleton(services => new QueueStore(Program.DataFolder(services.GetRequiredService<IConfiguration>())));
var app = builder.Build();

var token = app.Configuration["CID_QUEUE_TOKEN"]?.Trim() ?? "";
if (token.Length == 0)
{
    Console.Error.WriteLine(
        "The queue does not start without a token. Set CID_QUEUE_TOKEN to the one JIRA and every cid will send along.");
    return 1;
}

var store = app.Services.GetRequiredService<QueueStore>();
app.Logger.LogInformation("The tasks are kept in {Folder}", store.Folder);

// Every request brings the token: as a header, or in the address, since a webhook of JIRA cannot set headers.
app.Use(async (context, next) =>
{
    if (!Program.Authorized(context.Request, token))
    {
        await Program.Json(Program.Error("No token, or not the one this queue was started with."), StatusCodes.Status401Unauthorized)
            .ExecuteAsync(context);
        return;
    }

    await next(context);
});

app.MapGet("/tasks", (HttpRequest request) =>
{
    var status = request.Query["status"].ToString().Trim();
    if (status.Length == 0) return Program.Json(store.List());
    return Enum.TryParse<QueueTaskStatus>(status, ignoreCase: true, out var only) && Enum.IsDefined(only) && !char.IsAsciiDigit(status[0])
        ? Program.Json(store.List(only))
        : Program.Json(Program.Error("status is open, taken or done."), StatusCodes.Status400BadRequest);
});

app.MapGet("/tasks/{id}", (string id) => store.Get(id) is { } task ? Program.Json(task) : Program.NotFound(id));

// A task by hand, or from any tool that can send a request.
app.MapPost("/tasks", async (HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<NewTask>(request);
    if (problem is not null) return problem;
    if (body?.Repository?.Trim() is not { Length: > 0 } repository || body.Title?.Trim() is not { Length: > 0 } title)
        return Program.Json(Program.Error("A task needs \"repository\", the address it is cloned from, and a \"title\"."), StatusCodes.Status400BadRequest);

    var task = store.Add(repository, title, body.Text ?? "", body.Key ?? "", body.Link);
    return Program.Json(task, StatusCodes.Status201Created);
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

// What JIRA sends: one rule or webhook per repository, which the address names.
app.MapPost("/jira", async (HttpRequest request) =>
{
    var repository = request.Query["repository"].ToString().Trim();
    if (repository.Length == 0)
    {
        return Program.Json(
            Program.Error("Say which repository the issues are for: /jira?repository=<the address it is cloned from>."),
            StatusCodes.Status400BadRequest);
    }

    JsonNode? body;
    try
    {
        body = await JsonNode.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
    }
    catch (JsonException e)
    {
        return Program.Json(Program.Error($"The body is no JSON: {e.Message}"), StatusCodes.Status400BadRequest);
    }

    if (Jira.Read(body) is not { } issue)
        return Program.Json(Program.Error("The body holds no issue with a key."), StatusCodes.Status400BadRequest);

    // The task as it is now, so that the audit log of JIRA shows what came of the call.
    var (task, added) = store.FromIssue(repository, issue.Key, issue.Title, issue.Text, issue.Link);
    return Program.Json(task, added ? StatusCodes.Status201Created : StatusCodes.Status200OK);
});

app.Run();
return 0;

/// <summary>The queue; partial so that its tests can start it.</summary>
public partial class Program
{
    /// <summary>Where the tasks are kept: CID_QUEUE_DATA, or a folder of the user the queue runs as.</summary>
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

/// <summary>A task put into the queue by hand.</summary>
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
