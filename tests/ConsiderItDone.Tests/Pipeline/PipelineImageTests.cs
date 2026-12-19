using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Images that come with a task.</summary>
public sealed class PipelineImageTests : PipelineTestBase
{
    [Fact]
    public async Task Images_that_come_with_the_task_are_kept_with_the_run_and_looked_at_by_the_agents_but_never_committed()
    {
        var agent = new FakeAgent();
        var mockup = Image("mockup.png");
        var flow = Image("flow.PNG");
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [mockup, flow]);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // Copied into the folder of the run, and named in what another surface reads.
        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        var folder = _store.AttachmentsDir(state.Id);
        Assert.Equal(Path.Combine(_store.RunDir(state.Id), "attachments"), folder);
        Assert.Equal(["mockup.png", "flow.PNG"], _store.Load(state.Id)!.Attachments);
        Assert.Equal(File.ReadAllBytes(mockup), File.ReadAllBytes(Path.Combine(folder, "mockup.png")));
        Assert.Equal(File.ReadAllBytes(flow), File.ReadAllBytes(Path.Combine(folder, "flow.PNG")));
        var kept = _store.Attachments(state);
        Assert.Equal([Path.Combine(folder, "mockup.png"), Path.Combine(folder, "flow.PNG")], kept);

        // Nothing of them is in the worktree or on the branch.
        Assert.Equal("", (await new Git(state.WorktreePath).RunAsync(_ct, "status", "--porcelain")).Trim());
        Assert.DoesNotContain(Directory.EnumerateFiles(state.WorktreePath, "*", SearchOption.AllDirectories), Attachments.IsImage);
        var changed = await new Git(_repo).RunAsync(_ct, "diff", "--name-only", state.BaseCommit, state.Branch);
        Assert.Equal(["greeting.txt"], changed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        // The analyst is told of them with the task; the implementer, the reviewer and the reporter
        // through the requirements, where they follow the task.
        var analyst = agent.Calls.First(c => c.Name == "analysis");
        var implementer = agent.Calls.Single(c => c.Name == "implementation");
        var reviewer = agent.Calls.First(c => c.Name == "review");
        var reporter = agent.Calls.Single(c => c.Name == "report");
        Assert.All([analyst, implementer, reviewer, reporter], call =>
        {
            Assert.Contains("### Images attached to the task", call.Prompt);
            Assert.Contains("Look at each with the Read tool", call.Prompt);
            Assert.All(kept, path => Assert.Contains($"- {path}\n", call.Prompt.ReplaceLineEndings("\n")));
        });
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md"));
        var task = requirements.IndexOf("### Task, as the user wrote it", StringComparison.Ordinal);
        var images = requirements.IndexOf("### Images attached to the task", StringComparison.Ordinal);
        Assert.InRange(images, task + 1, requirements.IndexOf("### Understanding", StringComparison.Ordinal));

        // Each may read the folder without asking: the analyst and the reporter it alone, the
        // implementer it and the folder for the pictures it looks at, the review the whole folder
        // of the run, which holds both.
        Assert.All(agent.Calls.Where(c => c.Name is "analysis" or "report"), call => Assert.Equal([folder], call.ExtraDirectories));
        Assert.All(
            agent.Calls.Where(c => c.Name is "implementation" or "fix"),
            call => Assert.Equal([folder, Pictures.Dir(_store, state.Id)], call.ExtraDirectories));
        Assert.Equal([_store.RunDir(state.Id)], reviewer.ExtraDirectories);

        // The journal says it once, for the details of the pull request.
        var note = Assert.Single(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith("The task came with", StringComparison.Ordinal));
        Assert.Equal((StageId.Analysis, JournalKind.Note, "The task came with 2 images: mockup.png, flow.PNG."), (note.Stage, note.Kind, note.Text));
        Assert.Contains("The task came with 2 images: mockup.png, flow.PNG.", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
    }

    [Fact]
    public async Task A_run_begins_its_conversation_before_its_journal_says_anything()
    {
        // The analyst fails at once, having said nothing: the run is still no run older than the chat.
        var agent = new FakeAgent { FailOn = "analysis" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png")]);
        Assert.False(File.Exists(_store.FilePath(state.Id, "chat.jsonl")));

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.NotEmpty(_store.ReadJournal(state.Id));
        Assert.True(File.Exists(_store.FilePath(state.Id, "chat.jsonl")));
    }

    [Fact]
    public async Task Two_images_of_the_same_name_are_both_kept_under_names_of_their_own()
    {
        var first = Image("mockup.png", "a", 1);
        var second = Image("mockup.png", "b", 2);

        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [first, second]);

        Assert.Equal(["mockup.png", "mockup-2.png"], state.Attachments);
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(Path.Combine(_store.AttachmentsDir(state.Id), "mockup.png")));
        Assert.Equal(File.ReadAllBytes(second), File.ReadAllBytes(Path.Combine(_store.AttachmentsDir(state.Id), "mockup-2.png")));
    }

    [Fact]
    public async Task A_file_that_is_not_there_or_no_image_is_refused_before_anything_is_set_up()
    {
        var gone = Path.Combine(_root, "gone.png");
        var missing = await Assert.ThrowsAsync<PipelineException>(() =>
            Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png"), gone]));
        Assert.Equal($"'{gone}' does not exist.", missing.Message);

        var notes = Path.Combine(_root, "notes.txt");
        File.WriteAllText(notes, "Make it blue.\n");
        var text = await Assert.ThrowsAsync<PipelineException>(() =>
            Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png"), notes]));
        Assert.Equal("'notes.txt' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", text.Message);

        // No run folder, no worktree, no branch.
        Assert.Empty(Directory.Exists(_store.RunsDir) ? Directory.GetDirectories(_store.RunsDir) : []);
        Assert.Empty(Directory.Exists(_store.WorktreesDir) ? Directory.GetFileSystemEntries(_store.WorktreesDir) : []);
        var git = new Git(_repo);
        Assert.Equal("main", (await git.RunAsync(_ct, "branch", "--format=%(refname:short)")).Trim());
        Assert.Single((await git.RunAsync(_ct, "worktree", "list", "--porcelain")).Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_without_images_says_nothing_of_them()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Empty(state.Attachments);
        Assert.False(Directory.Exists(_store.AttachmentsDir(state.Id)));
        Assert.All(agent.Calls, call => Assert.DoesNotContain("Images attached to the task", call.Prompt));
        Assert.All(agent.Calls.Where(c => c.Name is "analysis"), call => Assert.Empty(call.ExtraDirectories));
        Assert.All(agent.Calls.Where(c => c.Name is "implementation" or "fix"), call => Assert.Equal([Pictures.Dir(_store, state.Id)], call.ExtraDirectories));
        Assert.DoesNotContain(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith("The task came with", StringComparison.Ordinal));

        // A run.json written before there were images loads as a run without them.
        var path = _store.FilePath(state.Id, "run.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(json.Remove("attachments"));
        File.WriteAllText(path, json.ToJsonString());
        Assert.Empty(_store.Load(state.Id)!.Attachments);
    }

    [Fact]
    public async Task A_run_with_images_taken_up_again_in_its_implementation_still_reads_them()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png")]);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        agent.During = request =>
        {
            if (request.Name == "implementation") throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal((RunStatus.Interrupted, StageStatus.Running), (saved.Status, saved.Stage(StageId.Implementation).Status));
        var before = agent.Calls.Count;
        agent.During = null;
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        // The implementer goes on in its session, and it and every later call may still read the images.
        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        var calls = agent.Calls.Skip(before).ToList();
        Assert.Equal(("implementation", true), (calls[0].Name, calls[0].Resume));
        var folder = _store.AttachmentsDir(state.Id);
        Assert.All(calls.Where(c => c.Name is "report"), call => Assert.Equal([folder], call.ExtraDirectories));
        Assert.All(calls.Where(c => c.Name is "implementation" or "fix"), call => Assert.Equal([folder, Pictures.Dir(_store, state.Id)], call.ExtraDirectories));
        Assert.Contains(Path.Combine(folder, "mockup.png"), calls.First(c => c.Name == "review").Prompt);

        // Said once, at the first start, and not again where the run was taken up.
        Assert.Single(_store.ReadJournal(state.Id), entry => entry.Text == "The task came with 1 image: mockup.png.");
    }

    [Fact]
    public async Task An_image_deleted_from_the_folder_of_the_run_is_named_to_no_agent()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png"), Image("flow.png")]);
        var folder = _store.AttachmentsDir(state.Id);
        File.Delete(Path.Combine(folder, "flow.png"));

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // The run goes on with the image that is left, and no agent is sent to look for one that is not there.
        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal([Path.Combine(folder, "mockup.png")], _store.Attachments(state));
        var told = new[] { "analysis", "implementation", "review" }.Select(name => agent.Calls.First(c => c.Name == name));
        Assert.All(told, call =>
        {
            Assert.Contains(Path.Combine(folder, "mockup.png"), call.Prompt);
            Assert.DoesNotContain(Path.Combine(folder, "flow.png"), call.Prompt);
        });
    }
}
