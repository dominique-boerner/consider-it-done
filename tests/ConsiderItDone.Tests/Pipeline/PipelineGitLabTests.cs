using System.Text.Json;
using System.Text.Json.Nodes;
using ConsiderItDone.Core;
using CsCheck;

namespace ConsiderItDone.Tests;

/// <summary>Merge requests on GitLab, through glab: which repository gets them, and that they are opened, brought up to date and asked about as pull requests are.</summary>
public sealed class PipelineGitLabTests : PipelineTestBase
{
    private const string OwnHost = "gitlab.example.com";

    private static CidConfig OnOwnGitLab() => new() { GitlabHosts = [OwnHost] };

    /// <summary>A run in a clone from a GitLab of one's own, published on the user's word, with what played gh and glab for it.</summary>
    private async Task<(RunState Run, FakeGh Gh, FakeGlab Glab, FakeAgent Agent)> PublishedOnGitLabAsync(CidConfig? config = null)
    {
        config ??= OnOwnGitLab();
        var (gh, glab) = (new FakeGh(), new FakeGlab());
        var agent = new FakeAgent { PassesAtOnce = true, RequestKind = "wish" };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var ui = new ScriptedUser { Publishing = PublishChoice.Publish };
        await new Pipeline(_store, config, agent, ui, state, forges: new Forges(gh.RunAsync, glab.RunAsync)).RunAsync(_ct);
        Assert.Null(state.Error);
        return (state, gh, glab, agent);
    }

    private static Dictionary<string, string> Sent(string body) => JsonSerializer.Deserialize<Dictionary<string, string>>(body)!;

    [Fact]
    public async Task A_run_in_a_clone_from_a_GitLab_of_ones_own_ends_with_the_merge_request_glab_opened()
    {
        await WithGitLabRemoteAsync();

        var (run, gh, glab, _) = await PublishedOnGitLabAsync();

        // The run ends with the address of the merge request, as it ends with that of a pull request.
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(FakeGlab.Url, run.PrUrl);
        Assert.Equal((StageStatus.Done, FakeGlab.Url), (run.Stage(StageId.Publish).Status, run.Stage(StageId.Publish).Detail));
        Assert.Equal(FakeGlab.Url, _store.Load(run.Id)!.PrUrl);

        // The branch is pushed, and the merge request goes from it to the base branch, with the title and the text of the report.
        Assert.NotEqual("", await Remote().LineAsync(_ct, "rev-parse", run.Branch));
        var opened = Assert.Single(glab.Calls);
        Assert.Equal(("POST", "projects/team%2Frepo/merge_requests", OwnHost), (opened.Method, opened.Endpoint, opened.Hostname));
        var sent = Sent(opened.Body);
        Assert.Equal(4, sent.Count);
        Assert.Equal(run.Branch, sent["source_branch"]);
        Assert.Equal("main", sent["target_branch"]);
        Assert.Equal(run.PrTitle, sent["title"]);
        Assert.Equal(File.ReadAllText(_store.FilePath(run.Id, "pr.md")), sent["description"]);
        Assert.True(sent["description"].Length > 0);

        // gh has no part in it, and what the run says is said of a merge request.
        Assert.Empty(gh.Calls);
        Assert.Contains(_store.ReadChat(run.Id), entry => entry.Text == $"Pushed and opened {FakeGlab.Url}.");
        Assert.False(Directory.Exists(run.WorktreePath));
    }

    [Theory]
    [InlineData("https://github.com/example/repo.git", null, null, null)]
    [InlineData("https://git.example.com/team/repo.git", null, null, null)]
    [InlineData("https://git.example.com/team/repo.git", """{"gitlab_hosts":["gitlab.example.com"]}""", null, null)]
    [InlineData("https://gitlab.example.com/team/repo.git", """{"gitlab_hosts":["gitlab.example.com"]}""", """{"forge":"github"}""", null)]
    [InlineData("git@gitlab.com:team/repo.git", null, null, "gitlab.com")]
    [InlineData("https://gitlab.com/team/repo.git", null, null, "gitlab.com")]
    [InlineData("https://gitlab.example.com/team/repo.git", """{"gitlab_hosts":["gitlab.example.com"]}""", null, "gitlab.example.com")]
    [InlineData("ssh://git@gitlab.example.com:2222/team/repo.git", """{"gitlab_hosts":["https://GitLab.Example.com/"]}""", null, "gitlab.example.com")]
    [InlineData("https://gitlab.example.com/team/repo.git", null, """{"forge":"gitlab"}""", "gitlab.example.com")]
    [InlineData("https://gitlab.example.com/team/repo.git", null, """{"forge":" GitLab "}""", "gitlab.example.com")]
    public async Task The_address_of_the_remote_and_the_configuration_say_whether_gh_or_glab_opens_the_request(
        string address, string? users, string? repositorys, string? gitLabHost)
    {
        await WithGitLabRemoteAsync(address);
        Directory.CreateDirectory(_store.Home);
        if (users is not null) File.WriteAllText(_store.ConfigPath, users);
        if (repositorys is not null) File.WriteAllText(Path.Combine(_repo, ".cid.json"), repositorys);
        var config = CidConfig.Load(_store, _repo);
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);
        Assert.Null(state.PrUrl);
        var (gh, glab) = (new FakeGh(), new FakeGlab());

        var url = await Publisher.PublishAsync(_store, config, state, _ => { }, _ct, new Forges(gh.RunAsync, glab.RunAsync));

        if (gitLabHost is null)
        {
            // gh, with what it was given before there was a GitLab side.
            var body = _store.FilePath(state.Id, "pr.md");
            Assert.Equal(["pr", "create", "--head", state.Branch, "--title", state.PrTitle!, "--body-file", body, "--base", "main"], Assert.Single(gh.Created));
            Assert.Equal(["pr create"], gh.Calls);
            Assert.Empty(glab.Calls);
            Assert.Equal("https://github.com/example/repo/pull/2", url);
        }
        else
        {
            var opened = Assert.Single(glab.Calls);
            Assert.Equal(("POST", "projects/team%2Frepo/merge_requests", gitLabHost), (opened.Method, opened.Endpoint, opened.Hostname));
            Assert.Empty(gh.Calls);
            Assert.Equal($"https://{gitLabHost}/team/repo/-/merge_requests/1", url);
        }
    }

    [Fact]
    public async Task Without_a_base_branch_on_the_remote_the_merge_request_goes_to_the_default_branch_of_the_project()
    {
        await WithGitLabRemoteAsync();
        var config = OnOwnGitLab();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);
        state.BaseBranch = "";
        var glab = new FakeGlab();
        var said = new List<string>();

        await Publisher.PublishAsync(_store, config, state, said.Add, _ct, new Forges(new FakeGh().RunAsync, glab.RunAsync));

        Assert.Equal(["GET projects/team%2Frepo", "POST projects/team%2Frepo/merge_requests"], glab.Calls.Select(call => $"{call.Method} {call.Endpoint}"));
        Assert.Equal("main", Sent(glab.Calls[1].Body)["target_branch"]);
        Assert.Contains("glab api POST projects/team%2Frepo/merge_requests", said);
    }

    [Fact]
    public async Task Bringing_an_open_merge_request_up_to_date_pushes_to_its_branch_and_gives_it_the_new_title_and_text()
    {
        var git = await WithGitLabRemoteAsync();
        var (published, gh, glab, agent) = await PublishedOnGitLabAsync();
        var tip = await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        var run = _store.Load(published.Id)!;

        // As cid update and Resolve conflicts do.
        await new Pipeline(_store, OnOwnGitLab(), agent, new ScriptedUser(), run, forges: new Forges(gh.RunAsync, glab.RunAsync)).UpdateAsync(_ct);

        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(0, (await Remote().TryRunAsync(_ct, "merge-base", "--is-ancestor", tip, run.Branch)).Code);
        Assert.Equal(
            ["GET projects/team%2Frepo/merge_requests/1", "PUT projects/team%2Frepo/merge_requests/1"],
            glab.Calls.Skip(1).Select(call => $"{call.Method} {call.Endpoint}"));
        Assert.All(glab.Calls, call => Assert.Equal(OwnHost, call.Hostname));
        var sent = Sent(glab.Calls[^1].Body);
        Assert.Equal(["description", "title"], sent.Keys.Order());
        Assert.Equal(run.PrTitle, sent["title"]);
        Assert.Equal(File.ReadAllText(_store.FilePath(run.Id, "pr.md")), sent["description"]);
        Assert.Empty(gh.Calls);
        Assert.Contains(_store.ReadJournal(run.Id), entry => entry.Text == $"Pushed the new commits to {FakeGlab.Url} and updated its text.");
        Assert.Contains(_store.ReadChat(run.Id), entry => entry.Text == "Pushed the new commits to the merge request and updated its text.");
    }

    [Fact]
    public async Task What_the_user_writes_to_a_run_whose_merge_request_is_open_is_pushed_to_it_with_the_new_title_and_text()
    {
        await WithGitLabRemoteAsync();
        var (published, gh, glab, agent) = await PublishedOnGitLabAsync();
        var before = await Remote().LineAsync(_ct, "rev-parse", published.Branch);
        var run = _store.Load(published.Id)!;
        var again = new Pipeline(_store, OnOwnGitLab(), agent, new ScriptedUser(), run, forges: new Forges(gh.RunAsync, glab.RunAsync));

        again.Say("Greet twice.");
        await again.ContinueAsync(_ct);

        // Nobody is asked again: the merge request is open, and what was asked for since belongs in it.
        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(FakeGlab.Url, run.PrUrl);
        Assert.NotEqual(before, await Remote().LineAsync(_ct, "rev-parse", run.Branch));
        Assert.Equal(await new Git(_repo).LineAsync(_ct, "rev-parse", run.Branch), await Remote().LineAsync(_ct, "rev-parse", run.Branch));
        var updated = Assert.Single(glab.Calls, call => call.Method == "PUT");
        Assert.Equal(("projects/team%2Frepo/merge_requests/1", OwnHost), (updated.Endpoint, updated.Hostname));
        Assert.Equal(run.PrTitle, Sent(updated.Body)["title"]);
        Assert.Equal(File.ReadAllText(_store.FilePath(run.Id, "pr.md")), Sent(updated.Body)["description"]);
        Assert.Empty(gh.Calls);
    }

    [Theory]
    [InlineData("merged", "merged")]
    [InlineData("locked", "merged")]
    [InlineData("closed", "closed")]
    public async Task A_merge_request_that_was_merged_or_closed_is_not_brought_up_to_date(string state, string said)
    {
        var git = await WithGitLabRemoteAsync();
        var (published, gh, glab, agent) = await PublishedOnGitLabAsync();
        await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        var (calls, head) = (agent.Calls.Count, await Remote().LineAsync(_ct, "rev-parse", published.Branch));
        var run = _store.Load(published.Id)!;
        glab.State = state;

        var refused = await Assert.ThrowsAsync<PipelineException>(
            () => new Pipeline(_store, OnOwnGitLab(), agent, new ScriptedUser(), run, forges: new Forges(gh.RunAsync, glab.RunAsync)).UpdateAsync(_ct));

        // The run stays as it was: no agent, no push, and nothing sent to the merge request.
        Assert.Equal($"The merge request was {said}: there is nothing to bring up to date.", refused.Message);
        Assert.Equal(RunStatus.Done, _store.Load(run.Id)!.Status);
        Assert.Equal(calls, agent.Calls.Count);
        Assert.Equal(head, await Remote().LineAsync(_ct, "rev-parse", run.Branch));
        Assert.DoesNotContain(glab.Calls, call => call.Method == "PUT");
        Assert.False(Directory.Exists(run.WorktreePath));
    }

    [Theory]
    [InlineData("bitbucket")]
    [InlineData("git lab")]
    public async Task A_forge_cid_does_not_know_is_said_before_a_run_is_set_up(string forge)
    {
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), new JsonObject { ["forge"] = forge }.ToJsonString());
        var config = CidConfig.Load(_store, _repo);
        var branches = await new Git(_repo).RunAsync(_ct, "branch", "--list");

        var refused = await Assert.ThrowsAsync<PipelineException>(() => Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct));

        Assert.Equal($"\"forge\" is \"{forge}\" in the configuration; it is \"github\" or \"gitlab\", or left out to go by the address of the remote.", refused.Message);
        Assert.Empty(_store.List());
        Assert.Equal(branches, await new Git(_repo).RunAsync(_ct, "branch", "--list"));
        Assert.False(Directory.Exists(_store.WorktreesDir) && Directory.EnumerateFileSystemEntries(_store.WorktreesDir).Any());
    }

    [Theory]
    [InlineData("file:///C:/Windows/notepad.exe")]
    [InlineData("file:///C:/team/repo/-/merge_requests/1")]
    [InlineData("javascript:alert(1)//gitlab.example.com/team/repo/-/merge_requests/1")]
    [InlineData("https://evil.example/team/repo/-/merge_requests/1")]
    [InlineData("https://gitlab.example.com.evil.example/team/repo/-/merge_requests/1")]
    [InlineData("https://gitlab.example.com@evil.example/team/repo/-/merge_requests/1")]
    [InlineData("https://gitlab.example.com:8443/team/repo/-/merge_requests/1")]
    [InlineData("https://gitlab.example.com/team/repo/-/issues/1")]
    [InlineData("https://gitlab.example.com/team/repo/-/merge_requests/1/../../../../evil")]
    [InlineData("https://gitlab.example.com/team/repo/-/merge_requests/new?x=1")]
    [InlineData("")]
    public async Task An_address_GitLab_answers_that_is_no_merge_request_on_the_host_asked_is_neither_kept_nor_asked_about(string answered)
    {
        await WithGitLabRemoteAsync();
        var config = OnOwnGitLab();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);
        var glab = new FakeGlab { WebUrl = answered };
        var forges = new Forges(new FakeGh().RunAsync, glab.RunAsync);

        var refused = await Assert.ThrowsAsync<PipelineException>(() => Publisher.PublishLaterAsync(_store, config, state, _ => { }, _ct, forges: forges));

        // The branch is pushed, which the message says; no address is stored, so none is opened or asked about later.
        Assert.Equal("The branch is pushed, but GitLab answered without the address of a merge request on gitlab.example.com.", refused.Message);
        Assert.NotEqual("", await Remote().LineAsync(_ct, "rev-parse", state.Branch));
        Assert.Null(state.PrUrl);
        Assert.Null(_store.Load(state.Id)!.PrUrl);
        Assert.NotEqual(StageStatus.Done, _store.Load(state.Id)!.Stage(StageId.Publish).Status);
        Assert.All(glab.Calls, call => Assert.Equal(OwnHost, call.Hostname));

        // Asked about all the same, as an address from elsewhere would be: glab is not sent anywhere for it.
        var before = glab.Calls.Count;
        var foreign = new GitLabForge(glab.RunAsync, OwnHost, "team/repo");
        Assert.Null(await foreign.StatusAsync(answered, _repo, _ct));
        await Assert.ThrowsAsync<PipelineException>(() => foreign.UpdateAsync(answered, "Title", _store.FilePath(state.Id, "pr.md"), _repo, _ => { }, _ct));
        Assert.Equal(before, glab.Calls.Count);
    }

    [Fact]
    public async Task A_merge_request_GitLab_opened_in_an_attempt_that_was_cut_off_becomes_the_one_of_the_run()
    {
        await WithGitLabRemoteAsync();
        var config = OnOwnGitLab();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);

        // GitLab opened it, and the run was stopped before it had the address: GitLab refuses a second one with 409.
        var glab = new FakeGlab { OpenAlready = true };
        var forges = new Forges(new FakeGh().RunAsync, glab.RunAsync);

        var (url, _) = await Publisher.PublishLaterAsync(_store, config, state, _ => { }, _ct, forges: forges);

        // The one that is open is found by its branches, gets the title and the text, and is the run's from now on.
        Assert.Equal(FakeGlab.Url, url);
        Assert.Equal(FakeGlab.Url, _store.Load(state.Id)!.PrUrl);
        Assert.Equal(
            [
                "POST projects/team%2Frepo/merge_requests",
                $"GET projects/team%2Frepo/merge_requests?state=opened&source_branch={Uri.EscapeDataString(state.Branch)}&target_branch=main",
                "PUT projects/team%2Frepo/merge_requests/1",
            ],
            glab.Calls.Select(call => $"{call.Method} {call.Endpoint}"));
        Assert.All(glab.Calls, call => Assert.Equal(OwnHost, call.Hostname));
        Assert.Equal(state.PrTitle, Sent(glab.Calls[^1].Body)["title"]);
        Assert.Equal(File.ReadAllText(_store.FilePath(state.Id, "pr.md")), Sent(glab.Calls[^1].Body)["description"]);
    }

    [Theory]
    [InlineData("https://evil.example/team/repo/-/merge_requests/1")]
    [InlineData("file:///C:/team/repo/-/merge_requests/1")]
    public async Task A_merge_request_said_to_be_open_already_at_an_address_elsewhere_is_not_taken_for_the_one_of_the_run(string answered)
    {
        await WithGitLabRemoteAsync();
        var config = OnOwnGitLab();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);
        var glab = new FakeGlab { OpenAlready = true, WebUrl = answered };

        var refused = await Assert.ThrowsAsync<PipelineException>(
            () => Publisher.PublishLaterAsync(_store, config, state, _ => { }, _ct, forges: new Forges(new FakeGh().RunAsync, glab.RunAsync)));

        Assert.Equal("The branch is pushed, but glab could not open the merge request: glab: 409 Conflict (HTTP 409)", refused.Message);
        Assert.Null(_store.Load(state.Id)!.PrUrl);
        Assert.DoesNotContain(glab.Calls, call => call.Method == "PUT");
        Assert.All(glab.Calls, call => Assert.Equal(OwnHost, call.Hostname));
    }

    [Fact]
    public async Task A_GitLab_on_a_port_of_its_own_is_refused_before_anything_is_pushed_and_glab_is_not_sent_to_another_port()
    {
        await WithGitLabRemoteAsync("https://gitlab.example.com:8443/team/repo.git");
        var config = OnOwnGitLab();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);
        var glab = new FakeGlab();
        var forges = new Forges(new FakeGh().RunAsync, glab.RunAsync);

        var refused = await Assert.ThrowsAsync<PipelineException>(() => Publisher.PublishAsync(_store, config, state, _ => { }, _ct, forges));

        Assert.Equal("origin is on port 8443 of gitlab.example.com, and cid does not reach a GitLab on a port of its own yet.", refused.Message);
        Assert.Equal("", await Remote().TryLineAsync(_ct, "rev-parse", "--verify", "-q", state.Branch) ?? "");
        Assert.Null(await PullRequests.OpenAsync(_repo, config, _ct, forges));
        Assert.Null(await PullRequests.StatusAsync("https://gitlab.example.com:8443/team/repo/-/merge_requests/1", _repo, _ct, forges));
        Assert.Empty(glab.Calls);
    }

    [Fact]
    public async Task A_merge_request_found_open_already_stays_the_one_of_the_run_where_giving_it_the_text_fails()
    {
        await WithGitLabRemoteAsync();
        var config = OnOwnGitLab();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);
        var glab = new FakeGlab { OpenAlready = true, UpdateFails = true };
        var said = new List<string>();

        var (url, _) = await Publisher.PublishLaterAsync(_store, config, state, said.Add, _ct, forges: new Forges(new FakeGh().RunAsync, glab.RunAsync));

        // The address was read, so the run has it; what did not work is said.
        Assert.Equal(FakeGlab.Url, url);
        Assert.Equal(FakeGlab.Url, _store.Load(state.Id)!.PrUrl);
        Assert.Equal(["POST", "GET", "PUT"], glab.Calls.Select(call => call.Method));
        Assert.Contains(
            $"{FakeGlab.Url} is open already, with the title and text of an earlier attempt: "
            + "The new commits are pushed, but glab could not update the merge request: glab: 502 Bad Gateway (HTTP 502)",
            said);
    }

    [Theory]
    [InlineData("""{"forge":null,"gitlab_hosts":null}""")]
    [InlineData("""{"forge":null}""")]
    public async Task A_key_of_the_configuration_set_to_null_says_nothing_as_one_left_out(string repositorys)
    {
        await WithGitLabRemoteAsync();
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), repositorys);

        var config = CidConfig.Load(_store, _repo);

        Assert.Equal(("", 0), (config.Forge, config.GitlabHosts.Count));
        Assert.Equal(ForgeKind.GitHub, (await new Forges(new FakeGh().RunAsync, new FakeGlab().RunAsync).OfRepositoryAsync(_repo, config, _ct)).Kind);
        Assert.NotNull(await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct));
    }

    [Fact]
    public async Task A_repository_that_names_a_host_of_its_own_does_not_send_glab_there()
    {
        var git = await WithGitLabRemoteAsync();
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), """{"forge":"gitlab","gitlab_hosts":["evil.example"]}""");
        var config = CidConfig.Load(_store, _repo);
        Assert.Equal(["evil.example"], config.GitlabHosts);

        var (published, gh, glab, agent) = await PublishedOnGitLabAsync(config);
        await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        var run = _store.Load(published.Id)!;
        var forges = new Forges(gh.RunAsync, glab.RunAsync);
        await new Pipeline(_store, config, agent, new ScriptedUser(), run, forges: forges).UpdateAsync(_ct);
        Assert.NotNull(await PullRequests.OpenAsync(_repo, config, _ct, forges));

        // Opened, asked about, updated and listed: every call went to the host of the remote.
        Assert.Equal(FakeGlab.Url, run.PrUrl);
        Assert.Equal(["POST", "GET", "PUT", "GET"], glab.Calls.Select(call => call.Method));
        Assert.All(glab.Calls, call => Assert.Equal(OwnHost, call.Hostname));
        Assert.Empty(gh.Calls);
    }

    [Fact]
    public async Task A_repository_set_to_GitLab_whose_remote_is_a_folder_is_refused_before_anything_is_pushed()
    {
        await WithRemoteAsync();
        var config = new CidConfig { Forge = "gitlab" };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);
        var glab = new FakeGlab();

        var refused = await Assert.ThrowsAsync<PipelineException>(
            () => Publisher.PublishAsync(_store, config, state, _ => { }, _ct, new Forges(new FakeGh().RunAsync, glab.RunAsync)));

        Assert.Equal("origin has no address on a server, so cid cannot tell which GitLab project it is.", refused.Message);
        Assert.Equal("", await new Git(_repo).LineAsync(_ct, "ls-remote", "--heads", "origin", state.Branch));
        Assert.Empty(glab.Calls);
    }

    [Fact]
    public async Task What_glab_cannot_do_is_said_with_what_was_done_already()
    {
        await WithGitLabRemoteAsync();
        var config = OnOwnGitLab();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent { PassesAtOnce = true }, new ScriptedUser(), state).RunAsync(_ct);
        GlabRunner refuses = (_, _, _) => Task.FromResult(new ProcResult(1, """{"message":"401 Unauthorized"}""", "glab: 401 Unauthorized (HTTP 401)"));
        GlabRunner missing = (_, _, _) => throw new PipelineException("'glab' was not found. Is it installed and on the PATH?");

        var refused = await Assert.ThrowsAsync<PipelineException>(() => Publisher.PublishAsync(_store, config, state, _ => { }, _ct, new Forges(glab: refuses)));
        var absent = await Assert.ThrowsAsync<PipelineException>(() => Publisher.PublishAsync(_store, config, state, _ => { }, _ct, new Forges(glab: missing)));
        state.PrUrl = FakeGlab.Url;
        var stale = await Assert.ThrowsAsync<PipelineException>(() => Publisher.UpdateAsync(_store, config, state, _ => { }, _ct, new Forges(glab: refuses)));

        Assert.Equal("The branch is pushed, but glab could not open the merge request: glab: 401 Unauthorized (HTTP 401)", refused.Message);
        Assert.Equal("The branch is pushed, but glab could not open the merge request: 'glab' was not found. Is it installed and on the PATH?", absent.Message);
        Assert.Equal("The new commits are pushed, but glab could not update the merge request: glab: 401 Unauthorized (HTTP 401)", stale.Message);
    }

    [Fact]
    public async Task The_open_merge_requests_of_a_project_are_read_with_whether_they_have_conflicts()
    {
        await WithGitLabRemoteAsync();
        var calls = new List<string>();
        GlabRunner glab = (args, _, _) =>
        {
            calls.Add(string.Join(' ', args));
            return Task.FromResult(new ProcResult(0, """
                [{"web_url":"https://gitlab.example.com/team/repo/-/merge_requests/1","has_conflicts":true,"detailed_merge_status":"conflict"},
                 {"web_url":"https://gitlab.example.com/team/repo/-/merge_requests/2","has_conflicts":false,"detailed_merge_status":"mergeable"},
                 {"web_url":"https://gitlab.example.com/team/repo/-/merge_requests/3","has_conflicts":true,"detailed_merge_status":"checking"},
                 {"web_url":"https://gitlab.example.com/team/repo/-/merge_requests/4","has_conflicts":true,"detailed_merge_status":"unchecked"},
                 {"web_url":"https://gitlab.example.com/team/repo/-/merge_requests/5","has_conflicts":true,"detailed_merge_status":"preparing"},
                 {"web_url":"https://gitlab.example.com/team/repo/-/merge_requests/6","has_conflicts":true},
                 {"web_url":"https://gitlab.example.com/team/repo/-/merge_requests/7","has_conflicts":false},
                 {"web_url":"https://gitlab.example.com/team/repo/-/merge_requests/8","detailed_merge_status":"mergeable"},
                 {"has_conflicts":true}]
                """, ""));
        };

        var open = await PullRequests.OpenAsync(_repo, OnOwnGitLab(), _ct, new Forges(glab: glab));

        // One call for the project, to the host of the remote, which asks GitLab to check anew.
        Assert.Equal(
            ["api projects/team%2Frepo/merge_requests?state=opened&per_page=100&with_merge_status_recheck=true --hostname gitlab.example.com"], calls);
        Assert.NotNull(open);
        Mergeable Of(int number) => open[$"https://GITLAB.example.com/team/repo/-/merge_requests/{number}"];
        Assert.Equal(
            [Mergeable.Conflicting, Mergeable.Yes, Mergeable.Unknown, Mergeable.Unknown, Mergeable.Unknown, Mergeable.Conflicting, Mergeable.Yes, Mergeable.Unknown],
            Enumerable.Range(1, 8).Select(Of));
        Assert.Equal(8, open.Count);

        // Without glab, where it fails, or where it answers something else, nothing is known, and nothing is taken for a conflict.
        Assert.Null(await PullRequests.OpenAsync(_repo, OnOwnGitLab(), _ct, new Forges(glab: (_, _, _) => throw new PipelineException("'glab' was not found."))));
        Assert.Null(await PullRequests.OpenAsync(_repo, OnOwnGitLab(), _ct, new Forges(glab: (_, _, _) => Task.FromResult(new ProcResult(1, "", "401")))));
        Assert.Null(await PullRequests.OpenAsync(_repo, OnOwnGitLab(), _ct, new Forges(glab: (_, _, _) => Task.FromResult(new ProcResult(0, """{"message":"x"}""", "")))));
        Assert.Null(await PullRequests.OpenAsync(_repo, OnOwnGitLab(), _ct, new Forges(glab: (_, _, _) => Task.FromResult(new ProcResult(0, "<html>", "")))));
        Assert.Null(await PullRequests.StatusAsync(FakeGlab.Url, _repo, _ct, new Forges(glab: (_, _, _) => Task.FromResult(new ProcResult(1, "", "401")))));
        Assert.Null(await PullRequests.StatusAsync(FakeGlab.Url, _repo, _ct, new Forges(glab: (_, _, _) => Task.FromResult(new ProcResult(0, "<html>", "")))));
    }

    [Theory]
    [InlineData("opened", true, "conflict", "OPEN", Mergeable.Conflicting)]
    [InlineData("opened", false, "mergeable", "OPEN", Mergeable.Yes)]
    [InlineData("opened", true, "checking", "OPEN", Mergeable.Unknown)]
    [InlineData("merged", false, "not_open", "MERGED", Mergeable.Yes)]
    [InlineData("locked", false, "not_open", "MERGED", Mergeable.Yes)]
    [InlineData("closed", false, "not_open", "CLOSED", Mergeable.Yes)]
    public async Task How_a_merge_request_stands_is_said_in_the_words_a_pull_request_has(
        string state, bool conflicts, string detailed, string expected, Mergeable mergeable)
    {
        var glab = new FakeGlab { State = state, HasConflicts = conflicts, DetailedStatus = detailed };

        var status = await PullRequests.StatusAsync(FakeGlab.Url, _repo, _ct, new Forges(glab: glab.RunAsync));

        Assert.Equal(new PullRequestStatus(expected, mergeable), status);
        Assert.Equal(expected == "OPEN", status!.IsOpen);
        Assert.Equal(("GET", "projects/team%2Frepo/merge_requests/1", OwnHost), (glab.Calls[0].Method, glab.Calls[0].Endpoint, glab.Calls[0].Hostname));
    }

    [Fact]
    public async Task The_implementer_is_refused_glab_as_it_is_refused_gh_and_git_push()
    {
        var agent = new FakeAgent();
        var config = CidConfig.Load(_store, _repo);
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state).RunAsync(_ct);

        // Every call of the implementer, the first and each fix: only cid opens and updates merge requests.
        var implementer = agent.Calls.Where(call => call.Name is "implementation" or "fix").ToList();
        Assert.Contains(implementer, call => call.Name == "implementation");
        Assert.Contains(implementer, call => call.Name == "fix");
        Assert.All(implementer, call => Assert.Equal(
            ["Bash(git push *)", "Bash(gh *)", "Bash(glab *)", "PowerShell(git push *)", "PowerShell(gh *)", "PowerShell(glab *)"],
            call.DeniedTools));
    }

    [Theory]
    [InlineData("https://github.com/o/r/pull/12", ForgeKind.GitHub, "pull request", "PR", "#12", "PR #12")]
    [InlineData("https://github.com/o/r/pull/12/", ForgeKind.GitHub, "pull request", "PR", "#12", "PR #12")]
    [InlineData("https://gitlab.example.com/team/repo/-/merge_requests/12", ForgeKind.GitLab, "merge request", "MR", "!12", "MR !12")]
    [InlineData("https://gitlab.example.com/team/sub/repo/merge_requests/7/", ForgeKind.GitLab, "merge request", "MR", "!7", "MR !7")]
    [InlineData("https://gitlab.example.com/team/repo/-/merge_requests/new", ForgeKind.GitLab, "merge request", "MR", null, null)]
    [InlineData("https://example.invalid/somewhere", ForgeKind.GitHub, "pull request", "PR", null, null)]
    [InlineData("https://example.invalid/issues/12", ForgeKind.GitHub, "pull request", "PR", null, null)]
    [InlineData("", ForgeKind.GitHub, "pull request", "PR", null, null)]
    [InlineData(null, ForgeKind.GitHub, "pull request", "PR", null, null)]
    public void What_a_request_is_called_follows_from_its_address(
        string? url, ForgeKind kind, string noun, string @short, string? reference, string? name)
    {
        Assert.Equal(kind, PullRequests.KindOf(url));
        Assert.Equal((noun, @short), (PullRequests.Noun(url), PullRequests.Short(url)));
        Assert.Equal((noun, @short), (PullRequests.Noun(kind), PullRequests.Short(kind)));
        Assert.Equal(reference, PullRequests.Reference(url));
        Assert.Equal(name, PullRequests.Name(url));
    }

    private static readonly Gen<string> Word = Gen.String[Gen.OneOf(Gen.Char['a', 'z'], Gen.Char['A', 'Z'], Gen.Char['0', '9'], Gen.Const('_'), Gen.Const('-')), 1, 8]
        .Where(word => word != "-");

    private static readonly Gen<string> Host = Gen.String[Gen.Char['a', 'z'], 1, 8].Array[2, 4].Select(labels => string.Join('.', labels));

    private static readonly Gen<string> Project = Word.Array[2, 4].Select(parts => string.Join('/', parts));

    [Fact]
    public void Whatever_the_host_the_project_and_the_number_the_address_of_a_merge_request_says_them_again()
    {
        Gen.Select(Host, Project, Gen.Int[1, int.MaxValue], Gen.Bool, Gen.Bool).Sample(made =>
        {
            var (host, project, number, dashed, http) = made;
            var url = $"{(http ? "http" : "https")}://{host}/{project}{(dashed ? "/-" : "")}/merge_requests/{number}";

            Assert.True(GitLabForge.TryParse(url, out var itsHost, out var itsProject, out var itsNumber), url);
            Assert.Equal((host, project, $"{number}"), (itsHost, itsProject, itsNumber));
            Assert.Equal(($"!{number}", $"MR !{number}"), (PullRequests.Reference(url), PullRequests.Name(url)));

            // Anything but http and https is no address of a merge request, whatever comes after.
            Assert.False(GitLabForge.TryParse("file" + url[url.IndexOf(':')..], out _, out _, out _));
            Assert.False(GitLabForge.TryParse(url + "x", out _, out _, out _));
        });
    }

    [Fact]
    public void However_a_repository_is_cloned_its_address_names_one_host_and_one_path()
    {
        Gen.Select(Host, Project, Gen.Int[1, 65535]).Sample(made =>
        {
            var (host, path, port) = made;
            string[] addresses =
            [
                $"https://{host}/{path}.git", $"https://{host}/{path}", $"https://user:secret@{host}:{port}/{path}.git/",
                $"git@{host}:{path}.git", $"ssh://git@{host}:{port}/{path}.git", $"ssh://git@{host}/{path}",
            ];

            // The case is kept for GitLab, which the queue does not need: it compares in lower case, as before.
            Assert.All(addresses, address => Assert.Equal((host, path), Remotes.Parse(address)));
            Assert.All(addresses, address => Assert.Equal($"{host}/{path}".ToLowerInvariant(), Remotes.Normal(address)));
        });
    }
}
