using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>What the agents may do without asking, and what the user is asked.</summary>
public sealed class PipelinePermissionTests : PipelineTestBase
{
    [Fact]
    public async Task What_Claude_Code_would_ask_at_a_terminal_is_asked_of_the_user_and_a_refusal_is_kept()
    {
        var config = new CidConfig();
        var agent = new FakeAgent { Asks = true };
        var user = new ScriptedUser { Permit = _ => new PermissionAnswer(false, "Not on this machine.") };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        // Every agent has someone to ask. No mode is set, and nothing is allowed ahead but to search
        // for files and in them, wherever: the rest is for the settings of Claude Code. What
        // publishing needs stays refused.
        Assert.All(agent.Calls, call =>
        {
            Assert.NotNull(call.Permission);
            Assert.Null(call.PermissionMode);
            Assert.Equal(["Glob", "Grep"], call.AllowedTools);
        });
        var implementer = agent.Calls.First(call => call.Name == "implementation");
        Assert.NotEmpty(implementer.DeniedTools);
        Assert.Contains("Bash(glab *)", implementer.DeniedTools);
        Assert.Contains("PowerShell(glab *)", implementer.DeniedTools);
        Assert.All(agent.Calls.Where(call => call.DeniedTools.Length == 0), call => Assert.DoesNotContain("Edit", call.Tools!));

        var asked = Assert.Single(user.Permissions);
        Assert.Equal(
            (StageId.Implementation, "implementation", "Bash", "Run the tests", "dotnet test"),
            (asked.Stage, asked.Agent, asked.Tool, asked.Subject, asked.Detail));
        Assert.Equal(new PermissionAnswer(false, "Not on this machine."), Assert.Single(agent.Answers));
        Assert.Contains(
            _store.ReadJournal(state.Id),
            entry => entry is { Stage: StageId.Implementation, Kind: JournalKind.Human }
                     && entry.Text == "Did not allow the implementation agent to use Bash: Run the tests. Said why: Not on this machine.");

        // In the conversation the refusal is a step of the run, with what the user said, and no decision.
        var refused = Assert.Single(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Permission);
        Assert.StartsWith("Did not allow the implementation agent to use Bash: Run the tests", refused.Text);
        Assert.Contains("Not on this machine.", refused.Text);
        Assert.Equal(StageId.Implementation, refused.Stage);

        // The stage went on after the answer and is none that still waits.
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(StageStatus.Done, state.Stage(StageId.Implementation).Status);
    }

    [Fact]
    public async Task Changes_of_the_worktree_allowed_for_the_run_are_not_asked_again_and_commands_still_are()
    {
        var config = new CidConfig();
        var outside = Path.Combine(_root, "elsewhere.txt");
        var agent = new FakeAgent
        {
            AsksFor =
            [
                new ToolCall("Write", "greeting.txt", "hello"),
                new ToolCall("Edit", "src/Greeting.cs", "- a\n+ b"),
                new ToolCall("Write", outside, "not here"),
                new ToolCall("Bash", "Run the tests", "dotnet test"),
            ],
        };
        var user = new ScriptedUser { Permit = question => new PermissionAnswer(true, ForTheRun: question.Tool == "Write") };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        // The first change of the worktree could be allowed for the run, and was. The next one went
        // through unasked; a file elsewhere and a command were asked for all the same.
        Assert.Equal(
            [("Write", "greeting.txt", true), ("Write", outside, false), ("Bash", "Run the tests", false)],
            user.Permissions.Select(asked => (asked.Tool, asked.Subject, asked.ChangesTheWorktree)));
        Assert.All(agent.Answers, answer => Assert.True(answer.Allowed));
        Assert.True(state.EditsAllowed);
        Assert.True(_store.Load(state.Id)!.EditsAllowed);
        Assert.Single(
            _store.ReadJournal(state.Id),
            entry => entry.Text == "Allowed the implementation agent to change the files of the worktree without asking, for the rest of the run.");

        // Each answer is a step of the run in the conversation, and none of them a decision.
        var chat = _store.ReadChat(state.Id);
        Assert.Contains(chat, entry => entry.Kind == ChatKind.Permission && entry.Text.EndsWith("and to change files from now on without asking.", StringComparison.Ordinal));
        Assert.Equal(3, chat.Count(entry => entry.Kind == ChatKind.Permission));
        Assert.DoesNotContain(chat, entry => entry.Kind == ChatKind.Decided && entry.Text.Contains("agent to use"));
        Assert.Contains(chat, entry => entry is { Kind: ChatKind.Decided, Text: "Approved the plan." });
    }

    [Fact]
    public async Task With_approve_all_cid_allows_what_the_agents_ask_for_and_says_so_once()
    {
        // The user's configuration says so; the setting is read with each question.
        CidConfig.SetForUser(_store, CidConfig.ApproveAllKey, true);
        var config = new CidConfig();
        var agent = new FakeAgent
        {
            Asks = true,
            AsksFor = [new ToolCall("Read", @"C:\Users\someone\.nuget\packages\avalonia\README.md", "")],
        };
        var user = new ScriptedUser { Permit = _ => new PermissionAnswer(false, "Should not be asked.") };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        // Nobody was asked, everything was allowed, and the run went through.
        Assert.Empty(user.Permissions);
        Assert.Equal([new PermissionAnswer(true), new PermissionAnswer(true)], agent.Answers);
        Assert.Equal(RunStatus.Done, _store.Load(state.Id)!.Status);

        // The conversation says so once, where it began; refusing what publishing needs is not for it to lift.
        var said = Assert.Single(_store.ReadChat(state.Id), entry => entry.Text.StartsWith("Approve all is on", StringComparison.Ordinal));
        Assert.Equal((StageId.Implementation, ChatKind.Note), (said.Stage, said.Kind));
        Assert.NotEmpty(agent.Calls.First(call => call.Name == "implementation").DeniedTools);

        // Turned off, the next question is the user's again, in the same configuration file.
        CidConfig.SetForUser(_store, CidConfig.ApproveAllKey, false);
        Assert.False(CidConfig.ApprovesAll(_store));
        Assert.Contains("\"approve_all\": false", File.ReadAllText(_store.ConfigPath));
    }

    [Fact]
    public async Task A_repository_cannot_approve_all_for_itself()
    {
        // The .cid.json of a repository says so, the user's configuration does not.
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), """{ "approve_all": true, "language": "English" }""");
        var config = CidConfig.Load(_store, _repo);
        Assert.Equal("English", config.Language);
        Assert.False(CidConfig.ApprovesAll(_store));

        var agent = new FakeAgent { Asks = true };
        var user = new ScriptedUser { Permit = _ => new PermissionAnswer(true) };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        Assert.Single(user.Permissions);
        Assert.DoesNotContain(_store.ReadChat(state.Id), entry => entry.Text.StartsWith("Approve all is on", StringComparison.Ordinal));
    }

    [Fact]
    public void A_configuration_that_cannot_be_read_approves_nothing()
    {
        Directory.CreateDirectory(_store.Home);
        File.WriteAllText(_store.ConfigPath, "{ not json");
        Assert.False(CidConfig.ApprovesAll(_store));
        File.WriteAllText(_store.ConfigPath, """{ "approve_all": "yes" }""");
        Assert.False(CidConfig.ApprovesAll(_store));
    }

    [Fact]
    public async Task What_the_configuration_lets_the_implementer_do_unasked_is_passed_on_to_it_alone()
    {
        // Only the calls that write are refused what publishing needs: by that they are told apart here.
        var config = new CidConfig { ImplementerAllowedTools = ["Bash(dotnet *)"] };
        var agent = new FakeAgent();
        var user = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        Assert.All(agent.Calls, call =>
            Assert.Equal(call.DeniedTools.Length > 0 ? ["Glob", "Grep", "Bash(dotnet *)"] : ["Glob", "Grep"], call.AllowedTools));
        Assert.Empty(user.Permissions);
    }
}
