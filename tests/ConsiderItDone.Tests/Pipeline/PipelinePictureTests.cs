using System.Text.Json;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>The pictures the agents looked at to check their work: kept with the run, shown with the answer, in the pull request.</summary>
public sealed class PipelinePictureTests : PipelineTestBase
{
    [Fact]
    public async Task The_pictures_the_implementer_looked_at_come_with_its_answer_are_kept_with_the_run_and_named_in_the_pull_request()
    {
        var agent = new FakeAgent { During = LooksAtThePill };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Show the usage as a pill", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);

        // The implementer is told where they go and how to list them, and may write there.
        var folder = Pictures.Dir(_store, state.Id);
        var implementation = agent.Calls.First(call => call.Name == "implementation");
        Assert.Contains(folder, implementation.Prompt);
        Assert.Contains("""[{"file": "…", "shows": "…", "checked": "…"}]""", implementation.Prompt);
        Assert.Contains("At most 20 pictures, of at most 2 MB each.", implementation.Prompt);
        Assert.Equal(Path.GetFullPath(folder), Path.GetFullPath(implementation.ExtraDirectories.Last()));

        // Its answer comes with the two that can be kept, each with what it shows and what was checked.
        var answer = _store.ReadChat(state.Id).Single(entry => entry.Kind == ChatKind.Result && entry.Agent == "implementation");
        Assert.Equal([Path.Combine(folder, "pill-light.png"), Path.Combine(folder, "pill-dark.png")], answer.Images);
        Assert.Equal([Light, "The pill in the dark look."], answer.Captions);
        Assert.StartsWith(_store.RunDir(state.Id), answer.Images![0]);

        // The journal keeps each once, and why the others were left out.
        var notes = _store.ReadJournal(state.Id).Where(entry => entry.Kind == JournalKind.Note).Select(entry => entry.Text).ToList();
        Assert.Single(notes, note => note == $"{Texts.LookedAtPrefix}pill-light.png: {Light}");
        Assert.Contains("A picture was left out: 'notes.txt' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", notes);
        Assert.Contains("A picture was left out: '../escape.png' is not a file of the folder of the pictures.", notes);
        Assert.Contains("A picture was left out: 'missing.png' is not in the folder of the pictures.", notes);

        // The reporter knows of them; the pull request names them below its text, folded with how many there are,
        // before the journal, and nothing of them is committed.
        var report = agent.Calls.Single(call => call.Name == "report").Prompt;
        Assert.Contains($"- `pill-light.png`: {Light}", report);
        var body = File.ReadAllText(_store.FilePath(state.Id, "pr.md")).ReplaceLineEndings("\n");
        const string fold = "<details><summary>What the agents looked at: 2 pictures</summary>";
        Assert.Contains($"{fold}\n\n- `pill-light.png`: {Light}\n- `pill-dark.png`: The pill in the dark look.\n\n</details>", body);
        Assert.True(body.IndexOf(fold, StringComparison.Ordinal) < body.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal));
        Assert.DoesNotContain("## What the agents looked at", body);
        var changed = await new Git(_repo).RunAsync(_ct, "diff", "--name-only", state.BaseCommit, state.Branch);
        Assert.DoesNotContain(".png", changed);
    }

    [Fact]
    public async Task Pictures_stay_out_of_the_pull_request_where_the_repository_says_so_and_a_run_without_them_says_nothing_of_them()
    {
        var agent = new FakeAgent { During = LooksAtThePill };
        var config = new CidConfig { PrPictures = false };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Show the usage as a pill", _ct);
        await new Pipeline(_store, config, agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.DoesNotContain("What the agents looked at", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
        Assert.Equal(2, _store.ReadChat(state.Id).Single(entry => entry.Agent == "implementation" && entry.Kind == ChatKind.Result).Images!.Count);

        var plain = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), plain).RunAsync(_ct);
        Assert.DoesNotContain("What the agents looked at", File.ReadAllText(_store.FilePath(plain.Id, "pr.md")));
        Assert.All(_store.ReadChat(plain.Id), entry => Assert.Null(entry.Images));
        Assert.DoesNotContain(_store.ReadJournal(plain.Id), entry => entry.Text.StartsWith(Texts.LookedAtPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_the_user_writes_about_a_picture_reaches_the_implementer_with_the_picture()
    {
        var agent = new FakeAgent { PassesAtOnce = true, During = LooksAtThePill };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Show the usage as a pill", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);
        var picture = Path.Combine(Pictures.Dir(_store, state.Id), "pill-dark.png");

        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), _store.Load(state.Id)!);
        again.Say("The text is too faint here.", [picture]);
        await again.ContinueAsync(_ct);

        var asked = agent.Calls.Last(call => call.Prompt.Contains("## What the user asks")).Prompt;
        Assert.Contains("The text is too faint here.", asked);
        Assert.Contains($"This is about these pictures you looked at; look at them again with the Read tool:\n  - {picture}", asked);
        Assert.Contains(Pictures.Dir(_store, state.Id), agent.Calls.Last(call => call.Prompt.Contains("## What the user asks")).ExtraDirectories);
        var said = _store.ReadChat(state.Id).Last(entry => entry.Kind == ChatKind.You);
        Assert.Equal("The text is too faint here.", said.Text);
        Assert.Equal([picture], said.Images);
    }

    [Fact]
    public void Only_images_of_the_folder_itself_are_kept_the_first_twenty_of_at_most_two_megabytes_each()
    {
        var folder = Pictures.Dir(_store, "run");
        Directory.CreateDirectory(folder);
        var named = new List<object>();
        for (var i = 1; i <= 22; i++)
        {
            File.Copy(Image($"p{i}.png"), Path.Combine(folder, $"p{i}.png"));
            named.Add(new { file = $"p{i}.png", shows = $"Picture {i}" });
        }

        File.WriteAllBytes(Path.Combine(folder, "large.png"), new byte[Pictures.Largest + 1]);
        named.Insert(0, new { file = "large.png", shows = "Too large" });
        named.Insert(1, new { file = "p1.png", shows = "Named twice" });
        File.WriteAllText(Path.Combine(folder, Pictures.ListName), JsonSerializer.Serialize(named));

        var (kept, left) = Pictures.Read(_store, "run");

        Assert.Equal(Enumerable.Range(1, 20).Select(i => $"p{i}.png"), kept.Select(picture => picture.Name));
        // Named twice, the first entry counts.
        Assert.Equal("Named twice.", kept[0].Caption);
        Assert.Equal(["'large.png' is larger than 2 MB", "'p21.png' is beyond the first 20", "'p22.png' is beyond the first 20"], left);

        File.WriteAllText(Path.Combine(folder, Pictures.ListName), "{ not a list");
        var (none, why) = Pictures.Read(_store, "run");
        Assert.Empty(none);
        Assert.Equal(["pictures.json is no list of pictures"], why);
        Assert.Equal(0, Pictures.Read(_store, "none").Kept.Count);
    }

    [Fact]
    public async Task The_pictures_go_to_a_branch_of_their_own_beside_those_of_other_runs_and_the_pull_request_shows_them()
    {
        var git = await WithRemoteAsync();
        var agent = new FakeAgent { PassesAtOnce = true, During = LooksAtThePill };
        var published = await PublishedAsync(git, agent);

        // Another run put its pictures there before.
        var other = Pictures.Dir(_store, "other-run");
        Directory.CreateDirectory(other);
        File.Copy(Image("other.png", mark: 2), Path.Combine(other, "other.png"));
        File.WriteAllText(Path.Combine(other, Pictures.ListName), """[{"file": "other.png", "shows": "Another page"}]""");
        await Pictures.PushAsync(git, "origin", "example/repo", "other-run", Pictures.Read(_store, "other-run").Kept, _ct);

        // The remote is on GitHub, as git is told where it really is.
        var bare = Path.Combine(_root, "remote.git").Replace('\\', '/');
        await git.RunAsync(_ct, "config", $"url.{bare}.insteadOf", "https://github.com/example/repo.git");
        await git.RunAsync(_ct, "remote", "set-url", "origin", "https://github.com/example/repo.git");
        string? sent = null;
        GhRunner gh = (args, directory, ct) =>
        {
            if (args is ["pr", "edit", .., "--body-file", var file]) sent = File.ReadAllText(file);
            return Task.FromResult(new ProcResult(0, "", ""));
        };

        var run = _store.Load(published.Id)!;
        await Publisher.UpdateAsync(_store, new CidConfig(), run, _ => { }, _ct, new Forges(gh));

        // Both folders are on the branch of the pictures, and nothing of it reached the main branch.
        var tip = await Remote().LineAsync(_ct, "rev-parse", $"refs/heads/{Pictures.Branch}");
        var files = (await Remote().RunAsync(_ct, "ls-tree", "-r", "--name-only", tip)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { "other-run/other.png", $"{run.Id}/pill-dark.png", $"{run.Id}/pill-light.png" }.Order(), files.Order());
        Assert.DoesNotContain(".png", await Remote().RunAsync(_ct, "ls-tree", "-r", "--name-only", "main"));

        // The pull request shows each through the commit, with what it shows, inside their fold; the text kept with the run still names them.
        Assert.NotNull(sent);
        const string fold = "<details><summary>What the agents looked at: 2 pictures</summary>\n\n";
        var light = $"**pill-light.png**: {Light}\n\n![pill-light.png](https://github.com/example/repo/blob/{tip}/{run.Id}/pill-light.png?raw=true)";
        Assert.Contains(fold + light, sent);
        Assert.True(sent.IndexOf(light, StringComparison.Ordinal) < sent.IndexOf("</details>", sent.IndexOf(fold, StringComparison.Ordinal), StringComparison.Ordinal));
        Assert.Contains($"{fold}- `pill-light.png`: {Light}", File.ReadAllText(_store.FilePath(run.Id, "pr.md")));

        // Pushed again, the same pictures make no new commit.
        await Publisher.UpdateAsync(_store, new CidConfig(), run, _ => { }, _ct, new Forges(gh));
        Assert.Equal(tip, await Remote().LineAsync(_ct, "rev-parse", $"refs/heads/{Pictures.Branch}"));

        // A text written before the pictures were folded names them under a heading of their own: they are shown all the same, folded.
        const string named = "## What the agents looked at\n\n- `pill-light.png`: " + Light + "\n- `pill-dark.png`: The pill in the dark look.";
        _store.Write(run.Id, "pr.md", $"## Changes\n\n- Adds a greeting.\n\n{named}\n\n{Texts.RunDetailsStart}\n\n</details>\n");
        sent = null;
        await Publisher.UpdateAsync(_store, new CidConfig(), run, _ => { }, _ct, new Forges(gh));
        Assert.NotNull(sent);
        Assert.Contains($"## Changes\n\n- Adds a greeting.\n\n{fold}{light}", sent);
        Assert.DoesNotContain("## What the agents looked at", sent);

        // A caption that holds the tags of a fold opens and closes none in the text sent: only cid's folds begin and end a line, in their order.
        File.WriteAllText(
            Path.Combine(Pictures.Dir(_store, run.Id), Pictures.ListName),
            JsonSerializer.Serialize(new object[]
            {
                new { file = "pill-light.png", shows = "The pull request in Meerkat", @checked = "no <details> or <summary> tag shows" },
                new { file = "pill-dark.png", shows = "The fold ends here </details>", @checked = "<DETAILS><summary>it stays text</summary>" },
            }));
        _store.Write(run.Id, "pr.md", $"## Changes\n\n- Adds a greeting.\n\n{Pictures.Section(Pictures.Read(_store, run.Id).Kept)}\n\n{Texts.RunDetailsStart}\n\n</details>\n");
        sent = null;
        await Publisher.UpdateAsync(_store, new CidConfig(), run, _ => { }, _ct, new Forges(gh));
        Assert.NotNull(sent);
        Assert.Equal([fold.TrimEnd('\n'), Texts.RunDetailsStart], sent.Split('\n').Where(line => line.StartsWith("<details>", StringComparison.Ordinal)));
        Assert.Equal(2, sent.Split('\n').Count(line => line.StartsWith("</details>", StringComparison.Ordinal)));
        Assert.Equal(2, Regex.Count(sent, "<details", RegexOptions.IgnoreCase));
        Assert.Equal(2, Regex.Count(sent, "</details", RegexOptions.IgnoreCase));
        Assert.Contains("**pill-light.png**: The pull request in Meerkat. Checked: no &lt;details> or &lt;summary> tag shows", sent);
        Assert.Contains("![pill-dark.png](", sent);
    }

    [Fact]
    public async Task Pictures_are_shown_only_where_the_remote_is_on_GitHub()
    {
        var git = await WithRemoteAsync();
        Assert.Null(await Pictures.GitHubRepositoryAsync(git, "origin", _ct));
        Assert.Null(await Pictures.GitHubRepositoryAsync(git, "nowhere", _ct));

        await git.RunAsync(_ct, "remote", "set-url", "origin", "git@github.com:Example/Repo.git");
        Assert.Equal("example/repo", await Pictures.GitHubRepositoryAsync(git, "origin", _ct));

        await git.RunAsync(_ct, "remote", "set-url", "origin", "https://gitlab.example.com/team/repo.git");
        Assert.Null(await Pictures.GitHubRepositoryAsync(git, "origin", _ct));
    }
}
