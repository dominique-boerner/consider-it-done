using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using ConsiderItDone.Core;
using ConsiderItDone.Queue.Components.Pages;
using CsCheck;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static ConsiderItDone.Queue.Tests.Acting;

namespace ConsiderItDone.Queue.Tests;

/// <summary>The page of the projects: everyone who is signed in sees them, and an admin adds, changes and removes them there.</summary>
public sealed class ProjectsPageTests : IDisposable
{
    private const string Shop = "https://github.com/team/shop.git";
    private const string Web = "https://github.com/team/web.git";
    private const string Api = "git@github.com:team/api.git";
    private const string Other = "https://github.com/kim/elsewhere.git";

    private static readonly Person Alex = TestSignIn.Person(TestSignIn.Alex);
    private static readonly Person Kim = TestSignIn.Person(TestSignIn.Kim);
    private static readonly KeyboardEventArgs Escape = new() { Key = "Escape" };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly WebApplicationFactory<Program> _server;

    /// <summary>The API as a sender of tasks and an admin's script speak to it: with the token of the team.</summary>
    private readonly HttpClient _team;

    public ProjectsPageTests()
    {
        _server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", "s3cret");
            builder.UseSetting("CID_QUEUE_DATA", Path.Combine(_root, "queue"));
            TestSignIn.Use(builder);
        });
        _team = _server.CreateClient();
        _team.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "s3cret");
    }

    public void Dispose()
    {
        _server.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), Json.Line)!;

    private Task<HttpResponseMessage> PutAsync(string name, string repository) =>
        _team.PutAsync($"/projects/{Uri.EscapeDataString(name)}", new StringContent(JsonSerializer.Serialize(new { repository }), Encoding.UTF8, "application/json"));

    private async Task<List<Project>> ProjectsAsync() => await Read<List<Project>>(await _team.GetAsync("/projects"));

    private async Task ThreeAsync()
    {
        foreach (var (name, repository) in new[] { ("SHOP", Shop), ("WEB", Web), ("api_2", Api) })
        {
            Assert.Equal(HttpStatusCode.Created, (await PutAsync(name, repository)).StatusCode);
        }
    }

    private sealed class Refused
    {
        public string Error { get; set; } = "";
    }

    private BunitContext Pages(Person person) => TestPages.Of(_server, person);

    private static string Value(IElement field) => field.GetAttribute("value") ?? "";

    private static string[] Names(IRenderedComponent<ProjectsPage> page) => [.. page.FindAll(".project .name").Select(name => name.TextContent)];

    /// <summary>
    /// Which element each reference of the page is of. bUnit shows the reference of an element only in
    /// the drawing the element comes with, so they are noted drawing by drawing.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _references = new();

    private void Note(IRenderedComponent<ProjectsPage> page)
    {
        foreach (var element in page.FindAll("[id]"))
        {
            if (element.GetAttribute("blazor:elementreference") is { Length: > 0 } reference) _references[reference] = element.Id!;
        }
    }

    /// <summary>The page of the projects as a person sees it, with what can get the focus noted from the first drawing on.</summary>
    private IRenderedComponent<ProjectsPage> Page(BunitContext pages)
    {
        var page = pages.Render<ProjectsPage>();
        Note(page);
        page.OnAfterRender += (_, _) => Note(page);
        return page;
    }

    /// <summary>The id of what the page gave the focus to through what is done here; fails where it gave it to nothing.</summary>
    private string FocusAfter(BunitContext pages, IRenderedComponent<ProjectsPage> page, Action act)
    {
        int Given() => pages.JSInterop.Invocations.Count(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal));
        var before = Given();
        Act(act);
        page.WaitForAssertion(() => Assert.True(Given() > before, "The focus was given to nothing."));
        var reference = (ElementReference)pages.JSInterop.Invocations.Last(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal)).Arguments[0]!;
        Note(page);
        Assert.True(_references.TryGetValue(reference.Id, out var id), "What got the focus was never on the page.");
        // It is there to take the focus.
        Assert.Single(page.FindAll("#" + id));
        return id!;
    }

    private static void Add(IRenderedComponent<ProjectsPage> page, string name, string repository)
    {
        Act(() => page.Find("#project-name").Input(name));
        Act(() => page.Find("#project-repository").Input(repository));
        Act(() => page.Find("#add-project").Submit());
    }

    [Fact]
    public async Task An_admin_adds_a_project_and_the_page_and_the_api_have_it()
    {
        using var pages = Pages(Alex);
        var page = Page(pages);

        // At first: no row, the form, and a line for what happens that is there and says nothing yet.
        Assert.Equal("Projects", page.Find("h1").TextContent);
        Assert.Equal("No projects yet.", page.Find("#no-projects").TextContent);
        Assert.Empty(page.FindAll(".project"));
        Assert.Equal(("status", ""), (page.Find("#said").GetAttribute("role"), page.Find("#said").TextContent));
        Assert.Equal("Add a project", page.Find("#add-project h2").TextContent);
        Assert.Equal(["Name", "Clone address"], page.FindAll("#add-project label").Select(label => label.TextContent.Trim()));
        Assert.Equal(("project-name", "project-repository"), (page.Find("#add-project label:nth-of-type(1) input").Id, page.Find("#add-project label:nth-of-type(2) input").Id));
        Assert.Equal(("submit", "Add"), (page.Find("#add").GetAttribute("type"), page.Find("#add").TextContent));

        // Enter in a field of the form sends it.
        Act(() => page.Find("#project-name").Input(" SHOP "));
        Act(() => page.Find("#project-repository").Input($" {Shop} "));
        var focus = FocusAfter(pages, page, () => page.Find("#add-project").Submit());

        Assert.Empty(page.FindAll("#no-projects"));
        var row = Assert.Single(page.FindAll(".project"));
        Assert.Equal("project-SHOP", row.Id);
        Assert.Equal("SHOP", row.QuerySelector(".name")!.TextContent);
        Assert.Equal(("github.com/team/shop", Shop), (row.QuerySelector(".from")!.TextContent, row.QuerySelector(".from")!.GetAttribute("title")));
        Assert.Equal("SHOP is added.", page.Find("#said").TextContent);
        Assert.Contains("muted", page.Find("#said").ClassList);
        Assert.DoesNotContain("bad", page.Find("#said").ClassList);
        // The form is ready for the next one.
        Assert.Equal(("", "", "project-name"), (Value(page.Find("#project-name")), Value(page.Find("#project-repository")), focus));
        Assert.Equal([new Project("SHOP", Shop)], await ProjectsAsync());

        // Further ones stand by their names, whatever their case.
        Add(page, "web", Web);
        Add(page, "api_2", Api);
        Assert.Equal(["api_2", "SHOP", "web"], Names(page));
        Assert.Equal("github.com:team/api", page.Find("#project-api_2 .from").TextContent);
        Assert.Equal("api_2 is added.", page.Find("#said").TextContent);
        Assert.Equal(["api_2", "SHOP", "web"], (await ProjectsAsync()).Select(project => project.Name));
    }

    [Theory]
    [InlineData("-bad", Shop, "project-name")]
    [InlineData("my shop", Shop, "project-name")]
    [InlineData("SHOP", "", "project-repository")]
    [InlineData("SHOP", "  ", "project-repository")]
    [InlineData("SHOP", "https://x/a.git\nb", "project-repository")]
    // Both are wrong: the name is said first, as the API does.
    [InlineData("a.b", "", "project-name")]
    public async Task What_the_api_refuses_the_page_refuses_with_the_same_sentence_and_names_the_field(string name, string repository, string field)
    {
        var refused = await PutAsync(name, repository);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var sentence = (await Read<Refused>(refused)).Error;
        // Of the name where the name is wrong, also where the address is wrong as well; of the address otherwise.
        Assert.Equal(field == "project-name" ? Projects.NameRule : Projects.NeedsRepository, sentence);
        Assert.Contains(field == "project-name" ? "SHOP for SHOP-123" : "the address it is cloned from", sentence);
        using var pages = Pages(Alex);
        var page = Page(pages);

        Act(() => page.Find("#project-name").Input(name));
        Act(() => page.Find("#project-repository").Input(repository));
        var focus = FocusAfter(pages, page, () => page.Find("#add-project").Submit());

        Assert.Equal(sentence, page.Find("#said").TextContent);
        Assert.Contains("bad", page.Find("#said").ClassList);
        // The field it is about says so, and is where the focus is; the other does not.
        Assert.Equal(("true", "said", field), (page.Find("#" + field).GetAttribute("aria-invalid"), page.Find("#" + field).GetAttribute("aria-describedby"), focus));
        var other = page.Find(field == "project-name" ? "#project-repository" : "#project-name");
        Assert.Equal((null, null), (other.GetAttribute("aria-invalid"), other.GetAttribute("aria-describedby")));
        // What was typed stays to be put right.
        Assert.Equal((name, repository), (Value(page.Find("#project-name")), Value(page.Find("#project-repository"))));
        Assert.Empty(page.FindAll(".project"));
        Assert.Empty(await ProjectsAsync());

        // Put right, it is added, and no field is marked any more.
        Add(page, "SHOP", Shop);
        Assert.Equal("SHOP is added.", page.Find("#said").TextContent);
        Assert.Empty(page.FindAll("[aria-invalid]"));
    }

    [Fact]
    public async Task A_name_that_is_there_already_in_whatever_case_is_refused_and_not_replaced()
    {
        await PutAsync("SHOP", Shop);
        using var pages = Pages(Alex);
        var page = Page(pages);

        Add(page, "shop", Other);

        Assert.Equal("SHOP is there already: change its address in its row.", page.Find("#said").TextContent);
        Assert.Contains("bad", page.Find("#said").ClassList);
        Assert.Equal(("true", "said"), (page.Find("#project-name").GetAttribute("aria-invalid"), page.Find("#project-name").GetAttribute("aria-describedby")));
        Assert.Equal(("shop", Other), (Value(page.Find("#project-name")), Value(page.Find("#project-repository"))));
        Assert.Equal("github.com/team/shop", Assert.Single(page.FindAll(".project .from")).TextContent);
        Assert.Equal([new Project("SHOP", Shop)], await ProjectsAsync());
    }

    [Fact]
    public async Task A_project_someone_else_added_meanwhile_is_not_replaced_and_shows()
    {
        using var pages = Pages(Alex);
        var page = Page(pages);
        Assert.Empty(page.FindAll(".project"));
        // Another admin, or the API, was first.
        await PutAsync("Shop", Shop);

        Add(page, "SHOP", Other);

        Assert.Equal("Shop is there already: change its address in its row.", page.Find("#said").TextContent);
        Assert.Equal(["Shop"], Names(page));
        Assert.Equal([new Project("Shop", Shop)], await ProjectsAsync());
    }

    [Fact]
    public async Task An_admin_changes_the_address_of_a_project_in_its_row_and_Cancel_and_Escape_leave_it()
    {
        await ThreeAsync();
        using var pages = Pages(Alex);
        var page = Page(pages);
        Assert.Empty(page.FindAll(".project input"));

        // "Change" puts the address into a field in the row, whole, and goes into it.
        var focus = FocusAfter(pages, page, () => page.Find("#change-SHOP").Click());
        Assert.Equal("address-SHOP", focus);
        var field = Assert.Single(page.FindAll(".project input"));
        Assert.Equal((Shop, "Clone address of SHOP"), (Value(field), field.GetAttribute("aria-label")));
        Assert.Empty(page.FindAll("#project-SHOP .from"));
        Assert.Equal(["Save", "Cancel"], page.FindAll("#project-SHOP button").Select(button => button.TextContent));
        Assert.Equal("Save the address of SHOP", page.Find("#save-SHOP").GetAttribute("aria-label"));
        // The name is no field: it is the key of its tasks.
        Assert.Equal("SPAN", page.Find("#project-SHOP .name").TagName);
        // The other rows keep their buttons.
        Assert.Equal(["Join", "Change", "Remove"], page.FindAll("#project-WEB button").Select(button => button.TextContent));

        // Cancel: the field is gone, nothing changed, and the focus is back on "Change".
        Act(() => page.Find("#address-SHOP").Input(Other));
        focus = FocusAfter(pages, page, () => page.Find("#cancel-SHOP").Click());
        Assert.Equal("change-SHOP", focus);
        Assert.Empty(page.FindAll(".project input"));
        Assert.Equal(("github.com/team/shop", Shop), (page.Find("#project-SHOP .from").TextContent, page.Find("#project-SHOP .from").GetAttribute("title")));
        Assert.Contains(new Project("SHOP", Shop), await ProjectsAsync());

        // Escape in the field does the same, and what was typed before is not kept for the next time.
        Act(() => page.Find("#change-SHOP").Click());
        Assert.Equal(Shop, Value(page.Find("#address-SHOP")));
        Act(() => page.Find("#address-SHOP").Input(Other));
        focus = FocusAfter(pages, page, () => page.Find("#address-SHOP").KeyDown(Escape));
        Assert.Equal("change-SHOP", focus);
        Assert.Empty(page.FindAll(".project input"));
        Assert.Equal("github.com/team/shop", page.Find("#project-SHOP .from").TextContent);
        Assert.Contains(new Project("SHOP", Shop), await ProjectsAsync());
        Assert.Equal("", page.Find("#said").TextContent);

        // Escape cancels from "Save" and "Cancel" beside the field as well, not only in the field.
        foreach (var button in new[] { "#save-SHOP", "#cancel-SHOP" })
        {
            Act(() => page.Find("#change-SHOP").Click());
            Act(() => page.Find("#address-SHOP").Input(Other));
            Act(() => page.Find(button).KeyDown(new KeyboardEventArgs { Key = "Tab" }));
            Assert.Single(page.FindAll(".project input"));
            focus = FocusAfter(pages, page, () => page.Find(button).KeyDown(Escape));
            Assert.Equal("change-SHOP", focus);
            Assert.Empty(page.FindAll(".project input"));
            Assert.Contains(new Project("SHOP", Shop), await ProjectsAsync());
        }

        // Escape on the buttons of a row that is not being changed does nothing: no focus is moved.
        var moved = pages.JSInterop.Invocations.Count(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal));
        Act(() => page.Find("#change-WEB").KeyDown(Escape));
        page.Render();
        Assert.Equal(moved, pages.JSInterop.Invocations.Count(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal)));
        Assert.Equal("", page.Find("#said").TextContent);

        // Another key in the field closes nothing.
        Act(() => page.Find("#change-SHOP").Click());
        Act(() => page.Find("#address-SHOP").KeyDown(new KeyboardEventArgs { Key = "e" }));
        Assert.Single(page.FindAll(".project input"));

        // Enter in the field saves.
        Act(() => page.Find("#address-SHOP").Input("  git@github.com:team/shop-2.git "));
        focus = FocusAfter(pages, page, () => page.Find("#edit-SHOP").Submit());
        Assert.Equal("change-SHOP", focus);
        Assert.Empty(page.FindAll(".project input"));
        // The focus is given once: a page drawn anew, as it is twice a minute, leaves it where its reader took it.
        var given = pages.JSInterop.Invocations.Count(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal));
        page.Render();
        page.Render();
        Assert.Equal(given, pages.JSInterop.Invocations.Count(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal)));
        Assert.Equal(("github.com:team/shop-2", "git@github.com:team/shop-2.git"), (page.Find("#project-SHOP .from").TextContent, page.Find("#project-SHOP .from").GetAttribute("title")));
        Assert.Equal("SHOP is cloned from github.com:team/shop-2 now.", page.Find("#said").TextContent);
        Assert.Contains("muted", page.Find("#said").ClassList);
        Assert.Contains(new Project("SHOP", "git@github.com:team/shop-2.git"), await ProjectsAsync());

        // And so does the button "Save". The others are as they were.
        Act(() => page.Find("#change-WEB").Click());
        Act(() => page.Find("#address-WEB").Input(Other));
        focus = FocusAfter(pages, page, () => page.Find("#save-WEB").Click());
        Assert.Equal("change-WEB", focus);
        Assert.Equal("WEB is cloned from github.com/kim/elsewhere now.", page.Find("#said").TextContent);
        Assert.Equal([new Project("api_2", Api), new Project("SHOP", "git@github.com:team/shop-2.git"), new Project("WEB", Other)], await ProjectsAsync());
    }

    [Fact]
    public async Task An_address_that_is_refused_keeps_its_field_open_and_marked_and_changes_nothing()
    {
        await PutAsync("SHOP", Shop);
        var sentence = (await Read<Refused>(await PutAsync("SHOP", " "))).Error;
        using var pages = Pages(Alex);
        var page = Page(pages);

        Act(() => page.Find("#change-SHOP").Click());
        Assert.Null(page.Find("#address-SHOP").GetAttribute("aria-invalid"));
        Act(() => page.Find("#address-SHOP").Input("  "));
        var focus = FocusAfter(pages, page, () => page.Find("#save-SHOP").Click());

        Assert.Equal((sentence, "address-SHOP"), (page.Find("#said").TextContent, focus));
        Assert.Contains("bad", page.Find("#said").ClassList);
        Assert.Equal(("true", "said"), (page.Find("#address-SHOP").GetAttribute("aria-invalid"), page.Find("#address-SHOP").GetAttribute("aria-describedby")));
        Assert.Equal([new Project("SHOP", Shop)], await ProjectsAsync());

        // One with a line break in it is no address either.
        Act(() => page.Find("#address-SHOP").Input("https://x/a.git\nb"));
        Act(() => page.Find("#edit-SHOP").Submit());
        Assert.Equal(sentence, page.Find("#said").TextContent);
        Assert.Equal([new Project("SHOP", Shop)], await ProjectsAsync());

        // Left with Cancel, the row is not marked when it is opened again.
        Act(() => page.Find("#cancel-SHOP").Click());
        Act(() => page.Find("#change-SHOP").Click());
        Assert.Null(page.Find("#address-SHOP").GetAttribute("aria-invalid"));
    }

    [Fact]
    public async Task Changing_keeps_how_the_name_is_spelled_and_does_not_add_again_what_was_removed_meanwhile()
    {
        await PutAsync("Shop", Shop);
        await PutAsync("WEB", Web);
        using var pages = Pages(Alex);
        var page = Page(pages);

        Act(() => page.Find("#change-Shop").Click());
        Act(() => page.Find("#address-Shop").Input(Other));
        Act(() => page.Find("#edit-Shop").Submit());
        Assert.Contains(new Project("Shop", Other), await ProjectsAsync());

        // Removed through the API while its row is open: the page says so, and it stays removed.
        Act(() => page.Find("#change-WEB").Click());
        Assert.Equal(HttpStatusCode.OK, (await _team.DeleteAsync("/projects/WEB")).StatusCode);
        Act(() => page.Find("#address-WEB").Input(Other));
        var focus = FocusAfter(pages, page, () => page.Find("#save-WEB").Click());

        Assert.Equal(("There is no project WEB.", "projects-title"), (page.Find("#said").TextContent, focus));
        Assert.Contains("bad", page.Find("#said").ClassList);
        Assert.Equal(["Shop"], Names(page));
        Assert.Empty(page.FindAll(".project input"));
        Assert.Equal([new Project("Shop", Other)], await ProjectsAsync());
    }

    [Fact]
    public async Task An_admin_removes_a_project_after_a_question_in_its_row_and_its_tasks_keep_their_address()
    {
        await ThreeAsync();
        var created = await _team.PostAsync("/tasks", new StringContent("""{ "key": "SHOP-1", "title": "Add a greeting" }""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var task = await Read<QueueTask>(created);
        Assert.Equal(Shop, task.Repository);
        using var pages = Pages(Alex);
        var page = Page(pages);

        // "Remove" asks in the row, and removes nothing yet; the focus is on "Cancel".
        var focus = FocusAfter(pages, page, () => page.Find("#remove-SHOP").Click());
        Assert.Equal("remove-no-SHOP", focus);
        var asks = page.Find("#project-SHOP .confirm");
        Assert.Equal(("group", "remove-asks-SHOP"), (asks.GetAttribute("role"), asks.GetAttribute("aria-labelledby")));
        Assert.Equal("Remove SHOP? Tasks in the queue keep their address.", page.Find("#remove-asks-SHOP").TextContent);
        Assert.Equal(["Remove", "Cancel"], page.FindAll("#project-SHOP button").Select(button => button.TextContent));
        Assert.Equal(["remove-yes-SHOP", "remove-no-SHOP"], page.FindAll("#project-SHOP button").Select(button => button.Id));
        Assert.Single(page.FindAll(".project .confirm"));
        Assert.Equal(3, (await ProjectsAsync()).Count);

        // Cancel: the row is as before, the focus back on its "Remove".
        focus = FocusAfter(pages, page, () => page.Find("#remove-no-SHOP").Click());
        Assert.Equal("remove-SHOP", focus);
        Assert.Empty(page.FindAll(".project .confirm"));
        Assert.Equal(["Join", "Change", "Remove"], page.FindAll("#project-SHOP button").Select(button => button.TextContent));
        Assert.Equal(3, (await ProjectsAsync()).Count);

        // Escape in the question is Cancel; another key is not.
        Act(() => page.Find("#remove-SHOP").Click());
        Act(() => page.Find("#remove-ask-SHOP").KeyDown(new KeyboardEventArgs { Key = "Tab" }));
        Assert.Single(page.FindAll(".project .confirm"));
        focus = FocusAfter(pages, page, () => page.Find("#remove-ask-SHOP").KeyDown(Escape));
        Assert.Equal("remove-SHOP", focus);
        Assert.Empty(page.FindAll(".project .confirm"));
        Assert.Equal(["api_2", "SHOP", "WEB"], Names(page));
        Assert.Equal("", page.Find("#said").TextContent);
        Assert.Equal(3, (await ProjectsAsync()).Count);

        // "Remove" in the question removes it; the focus goes to the heading, as its row is gone.
        Act(() => page.Find("#remove-SHOP").Click());
        focus = FocusAfter(pages, page, () => page.Find("#remove-yes-SHOP").Click());
        Assert.Equal("projects-title", focus);
        Assert.Equal("-1", page.Find("#projects-title").GetAttribute("tabindex"));
        Assert.Equal(["api_2", "WEB"], Names(page));
        Assert.Empty(page.FindAll(".project .confirm"));
        Assert.Equal("SHOP is removed.", page.Find("#said").TextContent);
        Assert.Contains("muted", page.Find("#said").ClassList);
        Assert.Equal([new Project("api_2", Api), new Project("WEB", Web)], await ProjectsAsync());
        // The task that came in by its key is where it was.
        var kept = Assert.Single(await Read<List<QueueTask>>(await _team.GetAsync("/tasks")));
        Assert.Equal((task.Id, Shop), (kept.Id, kept.Repository));

        // The last ones go as well, down to none.
        foreach (var name in new[] { "api_2", "WEB" })
        {
            Act(() => page.Find($"#remove-{name}").Click());
            Act(() => page.Find($"#remove-yes-{name}").Click());
        }

        Assert.Equal("No projects yet.", page.Find("#no-projects").TextContent);
        Assert.Empty(page.FindAll(".project"));
        Assert.Empty(await ProjectsAsync());

        // A second press that was on its way while the first was answered: the page still says what happened.
        Assert.Equal("WEB is removed.", page.Find("#said").TextContent);
        await page.InvokeAsync(() => page.Instance.Remove("WEB"));
        page.Render();
        Assert.Equal("WEB is removed.", page.Find("#said").TextContent);
        Assert.DoesNotContain("bad", page.Find("#said").ClassList);

        // Added again, a project has a row as any other: the question of the one that was removed is not kept for it.
        Add(page, "WEB", Web);
        Assert.Empty(page.FindAll(".project .confirm"));
        Assert.Equal(["Join", "Change", "Remove"], page.FindAll("#project-WEB button").Select(button => button.TextContent));
        // And is not removed by a call that no question of its row stands behind.
        await page.InvokeAsync(() => page.Instance.Remove("WEB"));
        page.Render();
        Assert.Equal(("WEB is added.", 1), (page.Find("#said").TextContent, (await ProjectsAsync()).Count));
    }

    [Fact]
    public async Task A_second_Enter_that_was_on_its_way_while_a_project_was_added_is_no_entry_and_an_empty_form_sent_later_is_refused()
    {
        using var pages = Pages(Alex);
        var page = Page(pages);
        Add(page, "SHOP", Shop);
        Assert.Equal("SHOP is added.", page.Find("#said").TextContent);

        // The second event still has the handler of the drawing before, and finds the fields the first one emptied.
        Act(() => page.Find("#add-project").Submit());

        Assert.Equal("SHOP is added.", page.Find("#said").TextContent);
        Assert.DoesNotContain("bad", page.Find("#said").ClassList);
        Assert.Empty(page.FindAll("[aria-invalid]"));

        // Once something was typed, an empty form is an entry again, and is refused as the API refuses it.
        Act(() => page.Find("#project-name").Input("W"));
        Act(() => page.Find("#project-name").Input(""));
        Act(() => page.Find("#add-project").Submit());
        Assert.Equal(Projects.NameRule, page.Find("#said").TextContent);
        Assert.Equal("true", page.Find("#project-name").GetAttribute("aria-invalid"));
        // And a refused one is not passed over the next time either.
        Act(() => page.Find("#add-project").Submit());
        Assert.Equal(Projects.NameRule, page.Find("#said").TextContent);
        Assert.Equal([new Project("SHOP", Shop)], await ProjectsAsync());
    }

    [Fact]
    public async Task A_name_and_an_address_of_one_letter_are_kept_by_the_page_and_by_the_api()
    {
        using var pages = Pages(Alex);
        var page = Page(pages);

        Add(page, "a", "x");
        Assert.Equal(HttpStatusCode.Created, (await PutAsync("b", "y")).StatusCode);

        Assert.Equal("a is added.", page.Find("#said").TextContent);
        Assert.Equal("x", page.Find("#project-a .from").TextContent);
        Assert.Equal([new Project("a", "x"), new Project("b", "y")], await ProjectsAsync());

        // And an address of one letter is saved in a row.
        Act(() => page.Find("#change-a").Click());
        Act(() => page.Find("#address-a").Input("z"));
        Act(() => page.Find("#edit-a").Submit());
        Assert.Equal("a is cloned from z now.", page.Find("#said").TextContent);
        Assert.Contains(new Project("a", "z"), await ProjectsAsync());
    }

    [Fact]
    public async Task Change_opens_the_address_that_is_there_now_and_not_the_one_the_page_read_earlier()
    {
        await PutAsync("SHOP", Shop);
        await PutAsync("WEB", Web);
        using var pages = Pages(Alex);
        var page = Page(pages);
        // Meanwhile, through the API or by another admin: SHOP moved, and WEB is gone.
        await PutAsync("SHOP", Other);
        await _team.DeleteAsync("/projects/WEB");
        Assert.Equal("github.com/team/shop", page.Find("#project-SHOP .from").TextContent);

        Act(() => page.Find("#change-SHOP").Click());

        Assert.Equal(Other, Value(page.Find("#address-SHOP")));
        // Saved as it stands, the newer address stays.
        Act(() => page.Find("#save-SHOP").Click());
        Assert.Equal("SHOP is cloned from github.com/kim/elsewhere now.", page.Find("#said").TextContent);
        Assert.Equal([new Project("SHOP", Other)], await ProjectsAsync());
        Assert.Equal(["SHOP"], Names(page));
    }

    [Fact]
    public async Task Change_on_a_project_that_was_removed_meanwhile_says_so_and_opens_no_field()
    {
        await PutAsync("SHOP", Shop);
        await PutAsync("WEB", Web);
        using var pages = Pages(Alex);
        var page = Page(pages);
        await _team.DeleteAsync("/projects/WEB");

        var focus = FocusAfter(pages, page, () => page.Find("#change-WEB").Click());

        Assert.Equal(("There is no project WEB.", "projects-title"), (page.Find("#said").TextContent, focus));
        Assert.Contains("bad", page.Find("#said").ClassList);
        Assert.Empty(page.FindAll(".project input"));
        Assert.Equal(["SHOP"], Names(page));
    }

    [Theory]
    [InlineData("https://github.com/team/shop.git", "github.com/team/shop")]
    [InlineData("git@github.com:team/shop.git", "github.com:team/shop")]
    // An SSH address with no slash in it loses its user as well.
    [InlineData("git@gitea.example.com:shop.git", "gitea.example.com:shop")]
    [InlineData("https://alex@git.example.com:8443/team/shop.GIT", "git.example.com:8443/team/shop")]
    [InlineData("ssh://git@git.example.com/team/shop/", "git.example.com/team/shop")]
    // What stands behind the first slash is of the path, also an @.
    [InlineData("https://git.example.com/team/@shop", "git.example.com/team/@shop")]
    public async Task The_line_under_a_name_is_the_host_and_the_path_of_its_address(string repository, string shown)
    {
        await PutAsync("SHOP", repository);
        using var pages = Pages(Kim);

        var page = Page(pages);

        Assert.Equal((shown, repository), (page.Find("#project-SHOP .from").TextContent, page.Find("#project-SHOP .from").GetAttribute("title")));
    }

    [Fact]
    public async Task Removing_what_was_removed_meanwhile_says_so()
    {
        await PutAsync("SHOP", Shop);
        using var pages = Pages(Alex);
        var page = Page(pages);
        Act(() => page.Find("#remove-SHOP").Click());
        await _team.DeleteAsync("/projects/SHOP");

        Act(() => page.Find("#remove-yes-SHOP").Click());

        Assert.Equal("There is no project SHOP.", page.Find("#said").TextContent);
        Assert.Contains("bad", page.Find("#said").ClassList);
        Assert.Empty(page.FindAll(".project"));
    }

    [Fact]
    public async Task One_row_is_changed_or_asked_about_at_a_time()
    {
        await ThreeAsync();
        using var pages = Pages(Alex);
        var page = Page(pages);

        Act(() => page.Find("#remove-WEB").Click());
        Act(() => page.Find("#change-SHOP").Click());
        Assert.Empty(page.FindAll(".project .confirm"));
        Assert.Equal("address-SHOP", Assert.Single(page.FindAll(".project input")).Id);

        // The field of another row has that row's address, not what was typed into the first.
        Act(() => page.Find("#address-SHOP").Input(Other));
        Act(() => page.Find("#change-WEB").Click());
        Assert.Equal(("address-WEB", Web), (Assert.Single(page.FindAll(".project input")).Id, Value(page.Find("#address-WEB"))));

        Act(() => page.Find("#remove-api_2").Click());
        Assert.Empty(page.FindAll(".project input"));
        Assert.Equal("remove-ask-api_2", Assert.Single(page.FindAll(".project .confirm")).Id);
        Assert.Equal([new Project("api_2", Api), new Project("SHOP", Shop), new Project("WEB", Web)], await ProjectsAsync());
    }

    [Fact]
    public async Task Whatever_is_opened_and_left_again_at_most_one_row_is_open_and_no_project_changes()
    {
        await ThreeAsync();
        var before = await ProjectsAsync();
        string[] names = ["api_2", "SHOP", "WEB"];
        // What a press does where its button is there; where it is not, as while another row is open, there is nothing to press.
        string[] presses = ["#change-{0}", "#remove-{0}", "#cancel-{0}", "#remove-no-{0}", "escape"];

        Gen.Select(Gen.Int[0, names.Length - 1], Gen.Int[0, presses.Length - 1]).Array[1, 12].Sample(steps =>
        {
            using var pages = Pages(Alex);
            var page = Page(pages);
            foreach (var (row, press) in steps)
            {
                // Found and pressed in one go, anew where the page was drawn in between; what is not there is not pressed.
                Act(() =>
                {
                    if (presses[press] == "escape") page.FindAll($"#address-{names[row]}, #remove-ask-{names[row]}").FirstOrDefault()?.KeyDown(Escape);
                    else page.FindAll(string.Format(presses[press], names[row])).FirstOrDefault()?.Click();
                });

                var open = page.FindAll(".project .edit, .project .confirm");
                Assert.True(open.Count <= 1, "Two rows are open.");
                // Every row that is not open has both its buttons.
                Assert.Equal((names.Length - open.Count) * 2, page.FindAll(".project .acts button[id^=change-], .project .acts button[id^=remove-]").Count);
                Assert.Equal(names, Names(page));
            }

            Assert.Equal(before, _server.Services.GetRequiredService<Projects>().All());
        }, iter: 40, threads: 1);
    }

    [Fact]
    public async Task Who_is_no_admin_sees_the_projects_and_nothing_to_change_them_with()
    {
        await ThreeAsync();
        using var pages = Pages(Kim);

        var page = Page(pages);

        Assert.Equal(["api_2", "SHOP", "WEB"], Names(page));
        Assert.Equal(["github.com:team/api", "github.com/team/shop", "github.com/team/web"], page.FindAll(".project .from").Select(from => from.TextContent));
        Assert.Equal([Api, Shop, Web], page.FindAll(".project .from").Select(from => from.GetAttribute("title")));
        Assert.Empty(page.FindAll("#add-project"));
        // One button a row, to join it; nothing that changes it.
        Assert.Equal([("Join", "Join api_2"), ("Join", "Join SHOP"), ("Join", "Join WEB")], page.FindAll(".project button").Select(button => (button.TextContent, button.GetAttribute("aria-label")!)));
        Assert.Empty(page.FindAll(".project button[id^=change-], .project button[id^=remove-], .project input"));
        Assert.Empty(page.FindAll(".start input"));
        Assert.Empty(page.FindAll("#no-projects"));
        Assert.Equal(("status", ""), (page.Find("#said").GetAttribute("role"), page.Find("#said").TextContent));
    }

    [Fact]
    public void With_no_project_the_page_says_so_and_who_adds_them()
    {
        using var kims = Pages(Kim);
        using var alexs = Pages(Alex);

        var kim = Page(kims);
        var alex = Page(alexs);

        Assert.Equal("No projects yet. An admin adds them.", kim.Find("#no-projects").TextContent);
        Assert.Empty(kim.FindAll("#add-project"));
        Assert.Empty(kim.FindAll(".project"));
        Assert.Equal("No projects yet.", alex.Find("#no-projects").TextContent);
        Assert.Single(alex.FindAll("#add-project"));
    }

    [Fact]
    public async Task An_admin_has_a_button_to_change_and_one_to_remove_in_every_row_each_named_with_its_project()
    {
        await ThreeAsync();
        using var pages = Pages(Alex);

        var page = Page(pages);

        // The name a screen reader says begins with the word that is shown (2.5.3).
        Assert.Equal(
            [
                ("Join", "Join api_2"), ("Change", "Change the address of api_2"), ("Remove", "Remove api_2"),
                ("Join", "Join SHOP"), ("Change", "Change the address of SHOP"), ("Remove", "Remove SHOP"),
                ("Join", "Join WEB"), ("Change", "Change the address of WEB"), ("Remove", "Remove WEB"),
            ],
            page.FindAll(".project .acts button").Select(button => (button.TextContent, button.GetAttribute("aria-label")!)));
        Assert.All(page.FindAll(".project button"), button => Assert.Equal("button", button.GetAttribute("type")));
        // The list is named by the heading of the page.
        Assert.Equal("projects-title", page.Find("section.projects").GetAttribute("aria-labelledby"));
        Assert.Equal("add-title", page.Find("#add-project").GetAttribute("aria-labelledby"));
    }

    [Fact]
    public async Task The_handlers_of_the_page_change_nothing_for_who_is_no_admin()
    {
        await PutAsync("SHOP", Shop);
        using var pages = Pages(Kim);
        var page = Page(pages);

        // As a message made by hand would call them: the buttons are not there for Kim.
        await page.InvokeAsync(() => page.Instance.Add("WEB", Web));
        page.Render();
        Assert.Equal("Only an admin changes the projects.", page.Find("#said").TextContent);
        Assert.Contains("bad", page.Find("#said").ClassList);
        await page.InvokeAsync(() => page.Instance.Save("SHOP", Other));
        await page.InvokeAsync(() => page.Instance.Remove("SHOP"));
        page.Render();

        Assert.Equal("Only an admin changes the projects.", page.Find("#said").TextContent);
        Assert.Equal(["SHOP"], Names(page));
        Assert.Empty(page.FindAll(".project button:not([id^=join-]), .project input, #add-project"));
        Assert.Equal([new Project("SHOP", Shop)], await ProjectsAsync());

        // The same calls change the projects for an admin: it is the person, not the call, that is refused.
        using var admins = Pages(Alex);
        var admin = Page(admins);
        await admin.InvokeAsync(() => admin.Instance.Add("WEB", Web));
        await admin.InvokeAsync(() => admin.Instance.Save("SHOP", Other));
        Assert.Equal([new Project("SHOP", Other), new Project("WEB", Web)], await ProjectsAsync());
        admin.Render();
        Act(() => admin.Find("#remove-SHOP").Click());
        await admin.InvokeAsync(() => admin.Instance.Remove("SHOP"));
        Assert.Equal([new Project("WEB", Web)], await ProjectsAsync());
    }

    [Fact]
    public async Task The_page_asks_for_a_person_who_signed_in_and_for_no_token()
    {
        await PutAsync("SHOP", Shop);
        var nobody = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var kim = _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        kim.DefaultRequestHeaders.Add(TestSignIn.Header, TestSignIn.Kim);

        var sent = await nobody.GetAsync("/all-projects");
        var shown = await kim.GetAsync("/all-projects");

        Assert.Equal(HttpStatusCode.Redirect, sent.StatusCode);
        Assert.Equal("/signin", sent.Headers.Location!.AbsolutePath);
        Assert.Contains("ReturnUrl=%2Fall-projects", sent.Headers.Location.Query);
        // The token of the team alone is no person: it is for the API.
        Assert.Equal(HttpStatusCode.Redirect, (await _server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).GetAsync("/all-projects?token=s3cret")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
        var html = await shown.Content.ReadAsStringAsync();
        Assert.Matches("<title>Projects (·|&#xB7;) cid</title>", html);
        Assert.Contains(">SHOP<", html);
        Assert.Contains("github.com/team/shop", html);
        Assert.DoesNotContain("add-project", html);
        // The API under /projects still asks for its token, whoever is signed in.
        Assert.Equal(HttpStatusCode.Unauthorized, (await kim.GetAsync("/projects")).StatusCode);
    }

    [Fact]
    public void The_frame_has_a_link_to_the_projects_beside_the_house_and_in_the_menu_marked_on_the_page_itself()
    {
        using var pages = Pages(Kim);

        var page = Page(pages);

        var link = page.Find("#side .top #to-projects");
        Assert.Equal(("A", "/all-projects", "Projects", "Projects", "page"),
            (link.TagName, link.GetAttribute("href"), link.GetAttribute("aria-label"), link.GetAttribute("title"), link.GetAttribute("aria-current")));
        // Its picture is drawn as those beside it, and is not read out: the link has its name.
        var picture = link.QuerySelector("svg")!;
        Assert.Equal(("true", "currentColor", "1.3", "none"), (picture.GetAttribute("aria-hidden"), picture.GetAttribute("stroke"), picture.GetAttribute("stroke-width"), picture.GetAttribute("fill")));
        Assert.Equal(2, picture.QuerySelectorAll("path").Length);
        Assert.Equal("", link.TextContent.Trim());
        // Directly after the house, which is not the current page here.
        Assert.Equal("home", link.PreviousElementSibling!.Id);
        Assert.Null(page.Find("#home").GetAttribute("aria-current"));

        // On a narrow screen also in the menu behind one's initials, under the way to one's machine.
        Assert.Empty(page.FindAll("#me-projects"));
        Act(() => page.Find("#me-open").Click());
        var inMenu = page.Find("#me-menu #me-projects");
        Assert.Equal(("/all-projects", "Projects", "page"), (inMenu.GetAttribute("href"), inMenu.TextContent, inMenu.GetAttribute("aria-current")));
        Assert.Equal("me-machine", inMenu.PreviousElementSibling!.Id);
        Assert.Equal("Your machine and signing out", inMenu.PreviousElementSibling.TextContent);
        // Following it closes the menu.
        Act(() => page.Find("#me-projects").Click());
        Assert.Empty(page.FindAll("#me-menu"));

        // And so does the link in the opened list of runs: on this page nothing else would take the list off the page.
        Act(() => page.Find("#runs-open").Click());
        Assert.Contains("listing", page.Find(".shell").ClassList);
        Assert.Equal("true", page.Find("#runs-open").GetAttribute("aria-expanded"));
        Act(() => page.Find("#to-projects").Click());
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        Assert.Equal("false", page.Find("#runs-open").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void On_the_start_page_the_link_to_the_projects_is_there_and_the_house_is_what_is_marked()
    {
        using var pages = Pages(Kim);

        var start = pages.Render<Home>();

        Assert.Equal(("/all-projects", null), (start.Find("#side .top #to-projects").GetAttribute("href"), start.Find("#to-projects").GetAttribute("aria-current")));
        Assert.Equal("page", start.Find("#home").GetAttribute("aria-current"));
        Act(() => start.Find("#me-open").Click());
        Assert.Equal(("/all-projects", null), (start.Find("#me-projects").GetAttribute("href"), start.Find("#me-projects").GetAttribute("aria-current")));

        // A page that is neither marks none of the two.
        using var others = Pages(Kim);
        var statistics = others.Render<StatisticsPage>();
        Assert.Empty(statistics.FindAll("#side .top [aria-current]"));
    }

    [Fact]
    public async Task An_address_that_would_be_markup_or_a_script_is_shown_as_text_and_never_as_a_link()
    {
        const string hostile = "javascript:alert(1)//\"><img src=x onerror=alert(1)>";
        Assert.Equal(HttpStatusCode.Created, (await PutAsync("SHOP", hostile)).StatusCode);

        foreach (var person in new[] { Kim, Alex })
        {
            using var pages = Pages(person);
            var page = Page(pages);

            var row = page.Find("#project-SHOP");
            Assert.Empty(row.QuerySelectorAll("a, img, script, [href], [src], [onerror]"));
            Assert.Equal((hostile, hostile), (row.QuerySelector(".from")!.GetAttribute("title"), row.QuerySelector(".from")!.TextContent));
            Assert.Empty(page.FindAll(".start img"));
            // In the markup it stands with its signs written out.
            Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", page.Markup);
        }

        // As the page is sent to a browser, before anything is drawn in it.
        var kim = _server.CreateClient();
        kim.DefaultRequestHeaders.Add(TestSignIn.Header, TestSignIn.Kim);
        var html = await kim.GetStringAsync("/all-projects");
        Assert.DoesNotContain("<img src=x", html);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", html);

        // The page refuses, as the API does, what has a control character in it, such as a line break.
        using var admins = Pages(Alex);
        var admin = Page(admins);
        Add(admin, "WEB", "https://x/a.git\u0000<script>");
        Assert.Equal(Projects.NeedsRepository, admin.Find("#said").TextContent);
        Assert.Equal(["SHOP"], (await ProjectsAsync()).Select(project => project.Name));
    }
}
