using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ConsiderItDone.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace ConsiderItDone.Queue.Tests;

/// <summary>The images of a task written on the pages: what the server takes as one, where it keeps them, who reads them, and when they go.</summary>
public sealed class TaskImagesTests : IDisposable
{
    private const string Token = "s3cret";
    private const string Shop = "https://github.com/team/shop.git";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly List<WebApplicationFactory<Program>> _servers = [];

    public TaskImagesTests() => Start();

    private string Data => Path.Combine(_root, "queue");

    private WebApplicationFactory<Program> Running => _servers[^1];

    private QueueStore Store => Running.Services.GetRequiredService<QueueStore>();

    private TaskImages Images => Running.Services.GetRequiredService<TaskImages>();

    private void Start() => _servers.Add(new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseSetting("CID_QUEUE_TOKEN", Token);
        builder.UseSetting("CID_QUEUE_DATA", Data);
        TestSignIn.Use(builder);
    }));

    public void Dispose()
    {
        foreach (var server in _servers) server.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private HttpClient As(string? token)
    {
        var http = Running.CreateClient();
        if (token is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>The token of a machine of a developer, joined as cid login does.</summary>
    private string Machine(string who)
    {
        var machines = Running.Services.GetRequiredService<Machines>();
        var started = machines.Start(who + "-laptop")!;
        Assert.True(machines.Confirm(started.UserCode, TestSignIn.Person(who)));
        return machines.Redeem(started.DeviceCode).Token!;
    }

    internal static byte[] Png(int length = 64, byte fill = 7) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Enumerable.Repeat(fill, Math.Max(0, length - 8))];

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];
    private static readonly byte[] Gif = [.. "GIF89a"u8, 1, 2, 3];
    private static readonly byte[] Webp = [.. "RIFF"u8, 9, 0, 0, 0, .. "WEBP"u8, 1, 2];

    private Task<string?> Add(TaskImages.Draft draft, string name, byte[] bytes, long? said = null) =>
        Images.AddAsync(draft, name, said ?? bytes.Length, () => new MemoryStream(bytes));

    /// <summary>A task with images, as the start page makes one.</summary>
    private async Task<QueueTask> WithImages(params (string Name, byte[] Bytes)[] images)
    {
        using var draft = Images.Begin();
        foreach (var (name, bytes) in images) Assert.Null(await Add(draft, name, bytes));
        return Images.Keep(Store.Add(Shop, "Add a greeting", "", "", null).Task.Id, draft)!;
    }

    [Fact]
    public async Task What_is_an_image_is_decided_by_its_name_and_its_first_bytes_and_everything_else_is_refused_with_a_sentence()
    {
        using var draft = Images.Begin();

        // The four kinds, each under its own extension; a JPEG under either of its two.
        Assert.Null(await Add(draft, "a.png", Png()));
        Assert.Null(await Add(draft, "b.jpg", Jpeg));
        Assert.Null(await Add(draft, "c.JPEG", Jpeg));
        Assert.Null(await Add(draft, "d.gif", Gif));
        Assert.Null(await Add(draft, "e.webp", Webp));
        Assert.Equal(["a.png", "b.jpg", "c.JPEG", "d.gif", "e.webp"], draft.Images.Select(image => image.Name));
        Assert.Equal(Png().Length, draft.Images[0].Size);
        Assert.Equal(Png(), File.ReadAllBytes(draft.PathOf(draft.Images[0])));

        // Not one of the four by its name; a text or another kind under the name of one; SVG; nothing at all.
        Assert.Equal("'x.bmp' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", await Add(draft, "x.bmp", Png()));
        Assert.Equal("'x.png' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", await Add(draft, "x.png", Encoding.UTF8.GetBytes("<script>alert(1)</script>")));
        Assert.Equal("'y.png' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", await Add(draft, "y.png", Jpeg));
        Assert.Equal("'z.svg' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", await Add(draft, "z.svg", Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>")));
        Assert.Equal("'empty.png' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", await Add(draft, "empty.png", []));

        // Over 10 MB: by what the browser says, and by what is read when the browser says less.
        var large = Png((int)TaskImages.Largest + 1);
        Assert.Equal("'large.png' is larger than 10 MB.", await Add(draft, "large.png", large));
        Assert.Equal("'liar.png' is larger than 10 MB.", await Add(draft, "liar.png", large, said: 10));
        Assert.Null(await Add(draft, "limit.png", Png((int)TaskImages.Largest)));

        // What was refused left no file behind.
        Assert.Equal(["a.png", "b.jpg", "c.JPEG", "d.gif", "e.webp", "limit.png"], Directory.GetFiles(draft.Folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // The eleventh is refused.
        foreach (var number in Enumerable.Range(7, 4)) Assert.Null(await Add(draft, $"more-{number}.png", Png()));
        Assert.Equal(10, draft.Images.Count);
        Assert.Equal("At most 10 images can be attached.", await Add(draft, "eleventh.png", Png()));
        Assert.Equal(10, Directory.GetFiles(draft.Folder).Length);
    }

    [Fact]
    public async Task A_name_never_leaves_the_folder_and_a_pasted_or_repeated_one_is_numbered()
    {
        using var draft = Images.Begin();

        Assert.Null(await Add(draft, "../../cid-queue.png", Png()));
        Assert.Null(await Add(draft, @"..\..\secrets\key.png", Png()));
        Assert.Null(await Add(draft, "C:\\Users\\alex\\a:b*c?.png", Png()));
        Assert.Null(await Add(draft, ".hidden.png", Png()));
        Assert.Null(await Add(draft, "pasted.png", Png()));
        Assert.Null(await Add(draft, "pasted.png", Png()));
        Assert.Null(await Add(draft, "mockup.png", Png()));
        Assert.Null(await Add(draft, "MOCKUP.png", Png()));

        Assert.Equal(["cid-queue.png", "key.png", "a-b-c-.png", "hidden.png", "pasted-1.png", "pasted-2.png", "mockup.png", "MOCKUP-2.png"], draft.Images.Select(image => image.Name));
        // Every file is in the folder of the draft, and nowhere else under the data folder.
        Assert.Equal(8, Directory.GetFiles(draft.Folder).Length);
        Assert.All(Directory.GetFiles(Data, "*.png", SearchOption.AllDirectories), path => Assert.Equal(Path.GetFullPath(draft.Folder), Path.GetDirectoryName(Path.GetFullPath(path))));
    }

    [Fact]
    public async Task The_queue_lists_the_images_of_a_task_and_serves_each_as_the_image_it_is()
    {
        var task = await WithImages(("mockup.png", Png(100)), ("photo.jpg", Jpeg));
        using var http = As(Token);

        // Kept beside the database, a folder a task; nothing of a draft is left.
        Assert.Equal(["mockup.png", "photo.jpg"], Directory.GetFiles(Path.Combine(Data, "images", task.Id)).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(Data, "images", "drafts")) && Directory.GetDirectories(Path.Combine(Data, "images", "drafts")).Length > 0);

        using var listed = JsonDocument.Parse(await http.GetStringAsync("/tasks"));
        var images = listed.RootElement[0].GetProperty("images");
        Assert.Equal(["mockup.png:100", "photo.jpg:8"], images.EnumerateArray().Select(image => $"{image.GetProperty("name").GetString()}:{image.GetProperty("size").GetInt64()}"));
        using var one = JsonDocument.Parse(await http.GetStringAsync($"/tasks/{task.Id}"));
        Assert.Equal(2, one.RootElement.GetProperty("images").GetArrayLength());

        using var png = await http.GetAsync($"/tasks/{task.Id}/images/mockup.png");
        Assert.Equal(HttpStatusCode.OK, png.StatusCode);
        Assert.Equal("image/png", png.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", Assert.Single(png.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(Png(100), await png.Content.ReadAsByteArrayAsync());
        using var jpeg = await http.GetAsync($"/tasks/{task.Id}/images/photo.jpg");
        Assert.Equal("image/jpeg", jpeg.Content.Headers.ContentType?.MediaType);

        // A task that came from outside has none.
        using var posted = await http.PostAsync("/tasks", new StringContent("""{"repository":"https://github.com/team/shop.git","title":"From outside","images":[{"name":"x.png","size":1}]}""", Encoding.UTF8, "application/json"));
        using var made = JsonDocument.Parse(await posted.Content.ReadAsStringAsync());
        Assert.Equal(0, made.RootElement.GetProperty("images").GetArrayLength());
    }

    [Theory]
    [InlineData("nothing.png")]
    [InlineData("MOCKUP.PNG")]
    [InlineData("..%2Fcid-queue.db")]
    [InlineData("..%2F..%2Fcid-queue.db")]
    [InlineData("..%5Ccid-queue.db")]
    [InlineData("%2E%2E%2Fcid-queue.db")]
    [InlineData("drafts")]
    public async Task A_name_the_task_does_not_have_is_answered_with_404_and_reads_nothing(string name)
    {
        var task = await WithImages(("mockup.png", Png()));
        using var http = As(Token);

        using var answer = await http.GetAsync($"/tasks/{task.Id}/images/{name}");

        Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
        Assert.DoesNotContain("SQLite", await answer.Content.ReadAsStringAsync());
        Assert.NotEqual("image/png", answer.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Only_who_may_work_a_task_reads_its_images()
    {
        var task = await WithImages(("mockup.png", Png()));
        var (alex, kim) = (Machine(TestSignIn.Alex), Machine(TestSignIn.Kim));
        var address = $"/tasks/{task.Id}/images/mockup.png";

        // Nobody without a token, and nobody with one the queue does not know.
        using (var none = As(null)) Assert.Equal(HttpStatusCode.Unauthorized, (await none.GetAsync(address)).StatusCode);
        using (var wrong = As("wrong")) Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.GetAsync(address)).StatusCode);

        // While it is nobody's, any machine may take it, and so reads them.
        using var asAlex = As(alex);
        using var asKim = As(kim);
        Assert.Equal(HttpStatusCode.OK, (await asKim.GetAsync(address)).StatusCode);

        // Assigned to Alex: Alex's machine and the token of the team, and nobody else's machine.
        Assert.True(Store.Assign(task.Id, TestSignIn.Person(TestSignIn.Alex))!.Accepted);
        Assert.Equal(HttpStatusCode.OK, (await asAlex.GetAsync(address)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await asKim.GetAsync(address)).StatusCode);
        using (var team = As(Token)) Assert.Equal(HttpStatusCode.OK, (await team.GetAsync(address)).StatusCode);

        // A task that is not there.
        Assert.Equal(HttpStatusCode.NotFound, (await asAlex.GetAsync("/tasks/nosuchtask/images/mockup.png")).StatusCode);
    }

    [Fact]
    public async Task The_images_go_when_the_task_is_removed_or_done_and_stay_while_it_is_given_back()
    {
        using var http = As(Token);
        var removed = await WithImages(("mockup.png", Png()));
        var done = await WithImages(("mockup.png", Png()), ("second.png", Png()));
        var kept = await WithImages(("mockup.png", Png()));
        string Folder(QueueTask task) => Path.Combine(Data, "images", task.Id);

        using (var answer = await http.DeleteAsync($"/tasks/{removed.Id}")) Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.False(Directory.Exists(Folder(removed)));

        // Taken and given back: still there for who takes it next.
        Assert.True(Store.Take(kept.Id, "Alex", null)!.Accepted);
        Assert.True(Store.Release(kept.Id, "Alex")!.Accepted);
        Assert.Single(Store.Get(kept.Id)!.Images);
        Assert.True(File.Exists(Path.Combine(Folder(kept), "mockup.png")));

        // Done: the run has its copies, and the queue keeps none.
        Assert.True(Store.Take(done.Id, "Alex", null)!.Accepted);
        using (var answer = await http.PostAsync($"/tasks/{done.Id}/done", new StringContent("""{"by":"Alex","run_id":"run-1"}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            using var said = JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
            Assert.Equal(0, said.RootElement.GetProperty("images").GetArrayLength());
        }

        Assert.False(Directory.Exists(Folder(done)));
        Assert.Empty(Store.Get(done.Id)!.Images);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/tasks/{done.Id}/images/mockup.png")).StatusCode);
        // Only the one that is still open has a folder.
        Assert.Equal([kept.Id], Directory.GetDirectories(Path.Combine(Data, "images")).Select(Path.GetFileName).Where(name => name != "drafts"));
    }

    [Fact]
    public async Task A_machine_that_takes_the_task_fetches_its_images_and_is_told_which_one_it_could_not_get()
    {
        var task = await WithImages(("mockup.png", Png(300, 1)), ("photo.jpg", Jpeg));
        using var http = As(null);
        var queue = new QueueClient(http, "http://localhost", Token);
        var listed = Assert.Single(await queue.ListAsync(CancellationToken.None));
        Assert.Equal(["mockup.png", "photo.jpg"], listed.Images.Select(image => image.Name));

        string folder;
        using (var fetched = await queue.FetchImagesAsync(listed, CancellationToken.None))
        {
            Assert.Equal(["mockup.png", "photo.jpg"], fetched.Paths.Select(Path.GetFileName));
            Assert.Equal(Png(300, 1), File.ReadAllBytes(fetched.Paths[0]));
            Assert.Equal(Jpeg, File.ReadAllBytes(fetched.Paths[1]));
            // What a run is started with: images the agents can look at.
            Attachments.Check(fetched.Paths);
            folder = Path.GetDirectoryName(fetched.Paths[0])!;
        }

        // Handed on, the folder they were fetched into is gone.
        Assert.False(Directory.Exists(folder));

        // One whose file is gone: nothing is handed on, and the sentence names it.
        File.Delete(Path.Combine(Data, "images", task.Id, "photo.jpg"));
        var failed = await Assert.ThrowsAsync<PipelineException>(() => queue.FetchImagesAsync(listed, CancellationToken.None));
        Assert.Contains("'photo.jpg'", failed.Message);
        Assert.Contains("404", failed.Message);

        // A queue that names something else than an image, or a path: refused before anything is asked for.
        var hostile = new QueueTask { Id = task.Id, Title = "x", Images = [new QueueImage { Name = "../../evil.exe", Size = 1 }] };
        Assert.Contains("'../../evil.exe'", (await Assert.ThrowsAsync<PipelineException>(() => queue.FetchImagesAsync(hostile, CancellationToken.None))).Message);

        // A task without images asks the queue for nothing.
        using var nothing = await queue.FetchImagesAsync(new QueueTask { Id = "x" }, CancellationToken.None);
        Assert.Empty(nothing.Paths);
    }

    [Fact]
    public async Task A_database_of_the_server_before_gets_the_table_of_the_images_and_keeps_its_tasks()
    {
        var before = Store.Add(Shop, "From before", "", "SHOP-1", null).Task;
        Running.Dispose();
        SqliteConnection.ClearAllPools();
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(Data, "cid-queue.db")}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE task_images; PRAGMA user_version = 4;";
            command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        Start();

        Assert.Equal(before.Id, Assert.Single(Store.List()).Id);
        var task = await WithImages(("mockup.png", Png()));
        Assert.Equal("mockup.png", Assert.Single(Store.Get(task.Id)!.Images).Name);
    }

    [Fact]
    public async Task What_was_attached_to_a_task_nobody_sent_goes_when_its_page_is_left_and_when_the_server_starts()
    {
        var left = Images.Begin();
        Assert.Null(await Add(left, "mockup.png", Png()));
        var folder = left.Folder;
        left.Dispose();
        Assert.False(Directory.Exists(folder));

        var forgotten = Images.Begin();
        Assert.Null(await Add(forgotten, "mockup.png", Png()));
        Running.Dispose();
        Start();
        _ = Images;
        Assert.False(Directory.Exists(forgotten.Folder));
    }
}
