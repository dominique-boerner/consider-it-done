using Microsoft.AspNetCore.DataProtection;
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
// mistake or no longer wanted, is removed with a DELETE. When a task is taken, given back or done,
// it tells the addresses of CID_QUEUE_WEBHOOKS, and those alone: what they make of it is up to them.
//
// The server keeps the projects of the team as well, each with the address its repository is cloned
// from, in the same file: a sender names a project, or only a key of one, instead of the address.
//
// CID_QUEUE_TOKEN  the token every request has to bring; the queue does not start without one
// CID_QUEUE_DATA   the folder of the one file the queue keeps its tasks in, cid-queue.db
// CID_QUEUE_WEBHOOKS  whom to tell what became of a task, as <address> [Name=value …] …: addresses,
//                     each followed by the headers sent to it; none where it is empty
// CID_QUEUE_WEBHOOK_SECRET  the key the calls are signed with, in X-Cid-Signature; unsigned without one
// --urls, ASPNETCORE_URLS  where it listens; HTTPS is for a proxy in front of it, whose
//                          X-Forwarded-For and X-Forwarded-Proto it trusts
//
// The Docker image (the Dockerfile beside this file) listens on 8080 and keeps the tasks in /data,
// a volume: CID_QUEUE_DATA=/data.

var builder = WebApplication.CreateBuilder(args);

// Each request would be logged with its address, which may hold the token.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.AddSingleton(services => new QueueStore(Program.DataFolder(services.GetRequiredService<IConfiguration>())));
// The keys that seal the cookie of who is signed in are kept beside the tasks: a container made anew
// still knows them, and nobody has to sign in again because the server was brought up to date.
builder.Services.AddDataProtection().SetApplicationName("cid");
builder.Services.AddOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>().Configure<IConfiguration>((keys, configuration) =>
    keys.XmlRepository = new Microsoft.AspNetCore.DataProtection.Repositories.FileSystemXmlRepository(
        Directory.CreateDirectory(Path.Combine(Program.DataFolder(configuration), "keys")), Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Machines>();
builder.Services.AddSingleton<Projects>();
builder.Services.AddSingleton<Memberships>();
builder.Services.AddSingleton<TaskImages>();
builder.Services.AddSingleton<Statistics>();
builder.Services.AddSingleton<Runners>();
// A setting that cannot be read keeps the queue from starting, below, before anything is told.
builder.Services.AddSingleton(services => WebhookSettings.Read(services.GetRequiredService<IConfiguration>()).Settings);
builder.Services.AddSingleton(WebhookPatience.Default);
builder.Services.AddSingleton<Webhooks>();
builder.Services.AddHostedService(services => services.GetRequiredService<Webhooks>());
// What a runner says of a run, with its plan and its findings, is larger than the 32 KB a message may have by default.
builder.Services.AddSignalR(options => options.MaximumReceiveMessageSize = 4 * 1024 * 1024);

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

// The text of the setting is never written out: an address or a header in it may hold a secret.
var (webhooks, refusal) = WebhookSettings.Read(app.Configuration);
if (refusal is not null)
{
    Console.Error.WriteLine(refusal);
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

if (webhooks.Receivers.Count > 0)
{
    // By their hosts alone, without their paths and headers.
    app.Logger.LogInformation(
        "Tells {Count} {Receivers} ({Hosts}) when a task is taken, given back or done, {Signed}",
        webhooks.Receivers.Count, webhooks.Receivers.Count == 1 ? "receiver" : "receivers",
        string.Join(", ", webhooks.Receivers.Select(receiver => receiver.Name)),
        webhooks.Secret.Length > 0 ? "signed with CID_QUEUE_WEBHOOK_SECRET" : "unsigned: CID_QUEUE_WEBHOOK_SECRET is not set");
}

var machines = app.Services.GetRequiredService<Machines>();
var runners = app.Services.GetRequiredService<Runners>();
var projects = app.Services.GetRequiredService<Projects>();
var memberships = app.Services.GetRequiredService<Memberships>();
var images = app.Services.GetRequiredService<TaskImages>();

// Every request to the API brings a token: as a header, or in the address, for a tool that cannot
// set headers. It is the token of the team, or the one a developer's machine got with cid login:
// with that one, what is asked is asked as that developer. The pages ask for a person who signed
// in instead.
app.UseWhen(context => Program.IsApi(context.Request.Path), api => api.Use(async (context, next) =>
{
    var given = Program.Given(context.Request);
    if (!Program.Same(given, token))
    {
        if (machines.Of(given) is not { } person)
        {
            await Program.Json(Program.Error("No token, or not one this queue knows: the one it was started with, or the one of a machine joined with cid login."), StatusCodes.Status401Unauthorized)
                .ExecuteAsync(context);
            return;
        }

        context.Items[Program.PersonItem] = person;
    }

    await next(context);
}));

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<ConsiderItDone.Queue.Components.App>().AddInteractiveServerRenderMode();
SignIn.Map(app);
app.MapHub<RunnerHub>(RunnerProtocol.Path);

app.MapGet("/tasks", (HttpRequest request) =>
{
    var status = request.Query["status"].ToString().Trim();
    QueueTaskStatus? only = null;
    if (status.Length > 0)
    {
        if (!Enum.TryParse<QueueTaskStatus>(status, ignoreCase: true, out var named) || !Enum.IsDefined(named) || char.IsAsciiDigit(status[0]))
            return Program.Json(Program.Error("status is open, assigned, taken or done."), StatusCodes.Status400BadRequest);
        only = named;
    }

    // mine=true: only what is assigned to or taken by the developer of the token; none with the token of the team.
    var said = request.Query["mine"].ToString().Trim();
    var mine = false;
    if (said.Length > 0 && !bool.TryParse(said, out mine))
        return Program.Json(Program.Error("mine is true or false."), StatusCodes.Status400BadRequest);

    var tasks = store.List(only);
    return Program.Json(mine ? [.. tasks.Where(task => task.Person is { } whose && whose == Program.Person(request)?.Id)] : tasks);
});

app.MapGet("/tasks/{id}", (string id) => store.Get(id) is { } task ? Program.Json(task) : Program.NotFound(id));

// One image of a task, for whoever may work it: the token of the team, or the machine of the
// developer it is assigned to or taken by, and any machine while it is nobody's. It is served as
// the kind of image its name says, which was checked against its bytes when it came, and never as
// anything a browser would run.
app.MapGet("/tasks/{id}/images/{name}", (string id, string name, HttpRequest request) =>
{
    if (store.Get(id) is not { } task) return Program.NotFound(id);
    var theirs = Program.Person(request) is not { } person || task.Person is not { } whose || whose == person.Id;
    if (!theirs || images.PathOf(task, name) is not { } path)
        return Program.Json(Program.Error($"The task {id} has no such image."), StatusCodes.Status404NotFound);

    request.HttpContext.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.File(path, TaskImages.ContentType(name));
});

// One image of a message a developer wrote to a run on the pages, for their machine alone, while
// the message is on its way: the command to the runner names it, and the runner fetches it here,
// so that the message itself stays small. Nothing of it is kept once the runner has answered.
app.MapGet("/messages/{id}/images/{name}", (string id, string name, HttpRequest request) =>
{
    if (Program.Person(request) is not { } person || images.PathOf(id, name, person.Id) is not { } path)
        return Program.Json(Program.Error("There is no such image of a message for this machine."), StatusCodes.Status404NotFound);

    request.HttpContext.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.File(path, TaskImages.ContentType(name));
});

// The one way a task comes in: by hand, or from any tool that can send a request. One task per key:
// while a task of the repository has the key and is open or taken, a POST of it is answered with that one.
// Its repository is named by its address, or by a project, or by the key alone, whose prefix is one.
// The task keeps the address: nothing that reads the queue has to know of projects.
app.MapPost("/tasks", async (HttpRequest request) =>
{
    const string needs = "A task needs \"repository\", the address it is cloned from, or \"project\", or a \"key\" such as SHOP-123 whose prefix is a project of this server; and a \"title\".";
    var (body, problem) = await Program.BodyAsync<NewTask>(request);
    if (problem is not null) return problem;
    if (body?.Title?.Trim() is not { Length: > 0 } title) return Program.Json(Program.Error(needs), StatusCodes.Status400BadRequest);

    var repository = body.Repository?.Trim() ?? "";
    var project = body.Project?.Trim() ?? "";
    if (repository.Length > 0 && project.Length > 0)
        return Program.Json(Program.Error("A task names \"repository\" or \"project\", not both."), StatusCodes.Status400BadRequest);

    if (repository.Length == 0)
    {
        if ((project.Length > 0 ? project : Projects.OfKey(body.Key ?? "")) is not { } named)
            return Program.Json(Program.Error(needs), StatusCodes.Status400BadRequest);

        var found = projects.Find(named);
        if (found is null)
        {
            // The sentence and the list are of one reading of the table: a project that was added
            // since the lookup is in it, and the task goes there after all.
            var all = projects.All();
            found = all.FirstOrDefault(one => Ascii.EqualsIgnoreCase(one.Name, named));
            if (found is null)
            {
                var known = all.Select(one => one.Name).ToList();
                var unknown = project.Length > 0
                    ? $"There is no project {named} on this server."
                    : $"The key {body.Key!.Trim()} names the project {named}, which this server does not know, and the task names no \"repository\".";
                var knows = known.Count > 0
                    ? $"It knows {string.Join(", ", known)}."
                    : "It knows none yet: an admin adds one with PUT /projects/<name> and the token of the team.";
                return Program.Json(new { Error = $"{unknown} {knows}", Projects = known }, StatusCodes.Status422UnprocessableEntity);
            }
        }

        repository = found.Repository;
    }

    var answer = store.Add(repository, title, body.Text ?? "", body.Key ?? "", body.Link);
    if (answer.Accepted) store.Tell();
    return Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status201Created : StatusCodes.Status200OK);
});

// For good: an open or a done task; a taken one only with force=true, and its run learns of it at its end.
app.MapDelete("/tasks/{id}", (string id, HttpRequest request) =>
{
    var said = request.Query["force"].ToString().Trim();
    var force = false;
    if (said.Length > 0 && !bool.TryParse(said, out force))
        return Program.Json(Program.Error("force is true or false."), StatusCodes.Status400BadRequest);

    if (store.Remove(id, force) is not { } answer) return Program.NotFound(id);
    if (answer.Accepted) store.Tell();
    return Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);
});

// Of two who take at the same moment, one gets it; the other is told who has it.
app.MapPost("/tasks/{id}/take", async (string id, HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<TakeBody>(request);
    if (problem is not null) return problem;
    // With the token of a machine, its developer takes it, whoever the body names.
    var person = Program.Person(request);
    if ((person?.FullName ?? body?.By?.Trim()) is not { Length: > 0 } by)
        return Program.Json(Program.Error("Say who takes it: \"by\"."), StatusCodes.Status400BadRequest);

    return store.Take(id, by, body?.RunId, person?.Id) is { } answer
        ? Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict)
        : Program.NotFound(id);
});

// A developer assigns a task to themselves, and to nobody else: there is no way to name another.
// It waits for the runner on their machine, which takes it. The token of the team is nobody's.
app.MapPost("/tasks/{id}/assign", (string id, HttpRequest request) =>
{
    if (Program.Person(request) is not { } person)
        return Program.Json(Program.Error("A task is assigned to the developer of a token, and the token of the team is nobody's. Join a machine with cid login, and use its token."), StatusCodes.Status403Forbidden);

    if (store.Assign(id, person) is not { } answer) return Program.NotFound(id);
    if (answer.Accepted) runners.Assigned(person.Id);
    return Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict);
});

// Only whose it is withdraws an assignment, and only until a machine took the task.
app.MapPost("/tasks/{id}/unassign", (string id, HttpRequest request) =>
{
    if (Program.Person(request) is not { } person)
        return Program.Json(Program.Error("Only the developer a task is assigned to withdraws that, with the token of their machine."), StatusCodes.Status403Forbidden);

    return store.Unassign(id, person.Id) is { } answer
        ? Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict)
        : Program.NotFound(id);
});

// Without "by", as by hand for a task whose developer is gone, whatever it was; with it, only while it is theirs.
app.MapPost("/tasks/{id}/release", async (string id, HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<ReleaseBody>(request);
    if (problem is not null) return problem;
    var by = body?.By?.Trim() is { Length: > 0 } who ? who : null;
    return store.Release(id, by, Program.Person(request)?.Id) is { } answer
        ? Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict)
        : Program.NotFound(id);
});

// Without "by", as by hand, whatever it was; with it, only while it is theirs or was done by them.
app.MapPost("/tasks/{id}/done", async (string id, HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<DoneBody>(request);
    if (problem is not null) return problem;
    var by = body?.By?.Trim() is { Length: > 0 } who ? who : null;
    return store.Done(id, by, body?.RunId, body?.PrUrl, Program.Person(request)?.Id) is { } answer
        ? Program.Json(answer.Task, answer.Accepted ? StatusCodes.Status200OK : StatusCodes.Status409Conflict)
        : Program.NotFound(id);
});

// The projects and the addresses their repositories are cloned from, for any token.
app.MapGet("/projects", () => Program.Json(projects.All()));

// Adds a project, or replaces the one of that name. Only with the token of the team: whoever
// changes where a project points decides where its tasks are worked.
app.MapPut("/projects/{name}", async (string name, HttpRequest request) =>
{
    if (Program.Person(request) is not null) return Program.ProjectsAreTheTeams();
    var (body, problem) = await Program.BodyAsync<ProjectBody>(request);
    if (problem is not null) return problem;
    if (Projects.Refusal(name, body?.Repository) is { } refused) return Program.Json(Program.Error(refused), StatusCodes.Status400BadRequest);

    var (created, project) = projects.Put(name, body!.Repository!);
    return Program.Json(project, created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
});

// Tasks that came in by the project stay where they are.
app.MapDelete("/projects/{name}", (string name, HttpRequest request) =>
{
    if (Program.Person(request) is not null) return Program.ProjectsAreTheTeams();
    return projects.Remove(name) is { } project
        ? Program.Json(project)
        : Program.Json(Program.Error(Projects.Missing(name)), StatusCodes.Status404NotFound);
});

// The names of the projects a developer joined on the page of the projects, for the token of their
// machine or for whoever is signed in: the one way to the API with the cookie of the pages, which is
// why /me is not among the paths of the API that ask for a token. Nothing in the address names a
// person, and the token of the team is nobody's.
app.MapGet("/me/projects", (HttpContext context) =>
{
    var given = Program.Given(context.Request);
    Person? person;
    if (given.Length > 0)
    {
        if (Program.Same(given, token))
            return Program.Json(Program.Error("The token of the team is nobody's: /me/projects answers for the token of a machine joined with cid login, or for whoever is signed in."), StatusCodes.Status403Forbidden);
        person = machines.Of(given);
    }
    else
    {
        person = SignIn.Of(context.User);
    }

    return person is null
        ? Program.Json(Program.Error("No token, or not one this queue knows, and nobody signed in: /me/projects answers for the token of a machine joined with cid login, or for whoever is signed in."), StatusCodes.Status401Unauthorized)
        : Program.Json(memberships.Of(person.Id).Projects.Select(project => project.Name).ToList());
});

// A machine logs in without a token, as it has none yet: it asks for a code, its developer confirms
// the code on the page /login/device where they are signed in, and the machine asks until then.
app.MapPost("/login/start", async (HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<LoginStartBody>(request);
    if (problem is not null) return problem;
    if (machines.Start(body?.Machine ?? "") is not { } codes)
        return Program.Json(Program.Error("Too many logins wait to be confirmed. Try again in a few minutes."), StatusCodes.Status429TooManyRequests);

    var page = $"{request.Scheme}://{request.Host}/login/device";
    return Program.Json(new
    {
        codes.DeviceCode,
        codes.UserCode,
        VerificationUri = page,
        VerificationUriComplete = $"{page}?code={codes.UserCode}",
        Interval = 2,
        ExpiresIn = (int)Machines.Patience.TotalSeconds,
    });
});

app.MapPost("/login/token", async (HttpRequest request) =>
{
    var (body, problem) = await Program.BodyAsync<LoginTokenBody>(request);
    if (problem is not null) return problem;
    var answer = machines.Redeem(body?.DeviceCode ?? "");
    return answer.State switch
    {
        LoginState.Joined => Program.Json(new { answer.Token, Name = answer.Person!.FullName }),
        LoginState.Waiting => Program.Json(new { Status = "waiting" }, StatusCodes.Status202Accepted),
        _ => Program.Json(Program.Error("This login is not there any more: it was not confirmed in time. Start again with cid login."), StatusCodes.Status410Gone),
    };
});

app.Run();
return 0;

/// <summary>The queue; partial so that its tests can start it.</summary>
public partial class Program
{
    /// <summary>
    /// Whether a path is of the API, which asks for the token, and not of the pages. A page must not
    /// live under one of these paths, as it would be asked for the token: that is why the page of
    /// the projects is /all-projects. /me is not among them: it answers for a person who is signed
    /// in as well, and asks for who it answers for itself.
    /// </summary>
    internal static bool IsApi(PathString path) =>
        path.StartsWithSegments("/tasks") || path.StartsWithSegments("/projects") || path.StartsWithSegments("/messages") || path.StartsWithSegments(RunnerProtocol.Path);

    /// <summary>The folder of the file the tasks are kept in: CID_QUEUE_DATA, or a folder of the user the queue runs as.</summary>
    internal static string DataFolder(IConfiguration configuration) =>
        configuration["CID_QUEUE_DATA"]?.Trim() is { Length: > 0 } folder
            ? folder
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cid-queue");

    /// <summary>
    /// Whether the request brings the token: as <c>Authorization: Bearer</c>, or as <c>?token=</c>.
    /// Compared by their hashes, so that the time it takes says nothing about the token.
    /// </summary>
    internal static bool Authorized(HttpRequest request, string token) => Same(Given(request), token);

    /// <summary>The token a request brings; empty where it brings none.</summary>
    internal static string Given(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString().Trim();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : request.Query["token"].ToString().Trim();
    }

    internal static bool Same(string given, string token) =>
        given.Length > 0
        && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(given)),
            SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    internal const string PersonItem = "cid.person";

    /// <summary>The developer a request to the API is of, where it came with the token of their machine; null with the token of the team.</summary>
    internal static Person? Person(HttpRequest request) => request.HttpContext.Items[PersonItem] as Person;

    internal static IResult Json(object value, int status = StatusCodes.Status200OK) => Results.Json(value, ConsiderItDone.Core.Json.Line, statusCode: status);

    internal static object Error(string text) => new { Error = text };

    /// <summary>What a request that would change the projects with the token of a machine is answered.</summary>
    internal static IResult ProjectsAreTheTeams() =>
        Json(Error("The projects are changed with the token of the team, by an admin. The token of a machine only reads them."), StatusCodes.Status403Forbidden);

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
    public string? Project { get; set; }
    public string? Title { get; set; }
    public string? Text { get; set; }
    public string? Key { get; set; }
    public string? Link { get; set; }
}

/// <summary>What a project is put with: where its repository is cloned from.</summary>
internal sealed class ProjectBody
{
    public string? Repository { get; set; }
}

internal sealed class LoginStartBody
{
    public string? Machine { get; set; }
}

internal sealed class LoginTokenBody
{
    public string? DeviceCode { get; set; }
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
