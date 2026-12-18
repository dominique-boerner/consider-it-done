# consider-it-done

Hand a task to a pipeline of agents and get a pull request. Runs on your machine, in any git
repository, on top of [Claude Code](https://claude.com/claude-code).

```
cid "Add a dark theme to the settings"
```

```
╭─ Pipeline ──────────────────────────────────────────────────╮
│ cid/add-a-dark-theme-3f9c                           running │
│                                                             │
│ ✓ Analysis  45.0s  6 steps                                  │
│ ✓ Implementation  3m 12s  ×2                                │
│ ⠹ Review  21.4s  ×2                                         │
│ · Report                                                    │
│ · PR                                                        │
╰─────────────────────────────────────────────────────────────╯
╭─ Review ────────────────────────────────────────────────────╮
│ round 2                                                     │
│   Read review-2.diff                                        │
│ ● Read src/Settings/ThemeService.cs                         │
╰─────────────────────────────────────────────────────────────╯
 x abort                              $0.84  20261212-1431-…
```

## The pipeline

Four agents, each a Claude Code process of its own with a fresh context. What one hands to
the next is a document, never a memory.

1. **Analysis.** Takes the task apart, reads the code, and asks you what the code cannot
   answer. Then it says what it would do. Nothing is implemented before you approve the plan;
   you can also send it back with what should change. This agent cannot change files.
2. **Implementation.** Builds what was agreed, in a git worktree on its own branch, so your
   checkout stays as it is. Where the requirements are silent it decides and writes the
   decision down instead of stopping.
3. **Review.** A reviewer that gets the requirements and the diff, and not the implementer's
   reasoning. Blocking findings go back to the implementer, who fixes each one or rejects it
   with a reason; a new reviewer, again without history of its own, checks the result. After
   three rounds (configurable) the open findings come to you.
4. **Report.** Writes the pull request from the journal of the run: what changed, what the
   agents assumed without asking, what the review found and what became of it, what was
   verified, what is open.

Then you are shown the pull request and asked. Only on your word is the branch pushed and the
pull request opened (with `gh`). The implementer itself is denied `git push` and `gh`.

## The journal

Everything a human should know about how the result came to be is kept in a journal:
questions and your answers, assumptions, decisions, deviations from the plan, every review
finding and whether it was fixed or rejected, and what you decided on the way. The pipeline
writes it from the structured results of the agents, so it does not depend on an agent
remembering to. `cid show` prints it; the reporter builds the pull request from it.

## Install

Needs the [.NET SDK](https://dotnet.microsoft.com/download) 10 or newer, git, Claude Code
(signed in), and `gh` for opening pull requests. Without `gh`, or where the remote is not
GitHub, keep a run local when it asks at the end and push its branch yourself; `cid show`
prints the text for the pull request.

```
git clone https://github.com/dominique-boerner/consider-it-done
cd consider-it-done
./install.ps1        # Windows
./install.sh         # macOS, Linux
```

This builds the tool into `~/.consider-it-done/bin` as `consider-it-done` and `cid`. Put that
folder on your `PATH` (`./install.ps1 -AddToPath` does it for you on Windows).

## Commands

| | |
|---|---|
| `cid "<task>"` | work a task in the repository of the current folder |
| `cid paste` | the same, with the task taken from the clipboard |
| `cid run -f task.md` | the same, with the task read from a file |
| `cid runs` | list the runs |
| `cid show [run]` | journal and pull request text of a run |
| `cid publish [run]` | push the branch of a run and open its pull request later |
| `cid clean [run\|--all]` | remove the worktree of a run; branch and record stay |

Without `[run]`, the newest run of the current repository is meant.

A task of several lines, or one with quotes in it, does not survive a command line: the shell
cuts it at the first line or quote and runs the rest as commands. Copy it and use `cid paste`,
which shows what it took and asks before it starts, or put it in a file.

### Where a run begins

A run begins where your checkout stands, if that has everything the main branch of the remote
has. If it lacks commits, as a checkout left on an old branch does, cid says so and asks whether
to begin at the newest state of the main branch instead. `--here` and `--from <ref>` say it up
front. Runs started in Meerkat begin at the main branch of the remote.

## Where things are

Nothing is written into your repository except the branch.

```
~/.consider-it-done/
  config.json                 settings for all repositories
  prompts/                    your own versions of the agents' instructions
  worktrees/<run>/            where the implementer works
  runs/<run>/
    run.json                  state of the run, rewritten on every change
    journal.jsonl             the journal
    task.md, requirements.md  what was asked, what was agreed
    review-1.diff, review-1.json, …
    pr.md                     the pull request text
    logs/                     the raw event stream of every agent
```

`run.json` and `journal.jsonl` are the interface for other surfaces: anything that can read
them can show a run. `CID_HOME` moves the folder.

## Configuration

`~/.consider-it-done/config.json`, and `.cid.json` in a repository, which wins:

```json
{
  "models": { "analysis": "opus", "implementation": "sonnet", "review": "opus", "report": "sonnet" },
  "max_review_rounds": 3,
  "fix_minor_findings": true,
  "language": "German",
  "mutation": "off",
  "mutation_limit": 10,
  "mutation_test": "",
  "mutation_build": "",
  "mutation_timeout_minutes": 10,
  "branch_prefix": "cid/",
  "remote": "origin",
  "agent_timeout_minutes": 60,
  "agent_connectors": false,
  "implementer_tools": ["Read", "Grep", "Glob", "Edit", "Write", "Bash", "PowerShell"],
  "implementer_allowed_tools": [],
  "implementer_denied_tools": ["Bash(git push *)", "Bash(gh *)", "PowerShell(git push *)", "PowerShell(gh *)"]
}
```

Without `models`, the analyst and the mutation tester run on `opus`, the reporter on `sonnet`, and the implementer and the
reviewer on the default of your Claude Code. Name a stage to change that; an empty name
(`"analysis": ""`) gives it the default of your Claude Code as well. The agents run with your Claude
Code settings and the `CLAUDE.md` of the repository, so its conventions apply to them.

`language` is what the agents write in for you: questions, the plan, the journal, and the pull
request with its title. Without it, all of that is written in the language of the repository,
which its newest commits show; neither the language of the task nor the one your Claude Code is
set to decides. Commit messages follow the commit history either way.

`agent_connectors` lets the agents have the connectors (MCP servers) your Claude Code is set up
with. They are left out unless you say so: no stage needs one, and a connector that joins after
the first request changes the tools an agent is told about, so that the session is written to the
cache anew with every call instead of read from it.

### What an agent may do without asking

That is for the settings of Claude Code to say, not for cid: yours, those of the repository and
those of your organization, with the permission mode and the rules they hold. cid sets no mode
and allows nothing on top. What Claude Code would ask at a terminal, it asks in a run: the step
waits until you allow or deny it, at the terminal or on the page in Meerkat, and a refusal is
kept in the journal with what you said about it. There is no answer for all that follow. The time
you take does not count against `agent_timeout_minutes`.

So a run goes through without you where your settings let Claude Code edit files and run
commands, and asks for each of them where they do not. To have runs go through without changing
those settings, name what the implementer may do unasked in `implementer_allowed_tools`, for
example `["Edit", "Write", "Bash(dotnet *)", "Bash(git status)"]`. Rules of an organization
still come first.

cid only narrows: the analyst, the mutation tester, the reviewer and the reporter have tools for
reading alone, and the implementer is refused what publishing needs
(`implementer_denied_tools`). What cid runs itself, such as the tests of mutation testing, is
not asked for.

### Mutation testing

A run can look for faults its tests would not notice. After the implementation, an agent proposes
up to `mutation_limit` small faults in the code the run changed, the kind a person makes by
mistake, and names the tests that should fail with each. What the tests miss goes to the
implementer together with the findings of the review: it adds a test, or says why the fault cannot
matter. With `measured`, its answer is tried again (see below). `mutation` says how the faults are
judged:

| `mutation` | What happens |
|---|---|
| `off` | Nothing. This is the default. |
| `estimated` | The agent reads the tests and says which fault they would miss. Nothing is run, and the journal and the pull request call the result an estimate. |
| `measured` | The pipeline puts each fault in place in the worktree, runs the tests named for it, and takes it out again. A test that fails has noticed the fault. |

`measured` needs `mutation_test`, the command that runs one test: a line for the shell, run in the
root of the repository, that ends with 0 where the test passes. `{test}` stands for what selects
the test, `{file}` for its file, and `{module}` for the folder of the module it lies in, which is
the nearest folder above the test with a project or build file. Set it per repository in
`.cid.json`:

```json
{ "mutation": "measured",
  "mutation_build": "dotnet build {module} -v q",
  "mutation_test": "dotnet test {module} --no-build --filter FullyQualifiedName~{test} -- RunConfiguration.TreatNoTestsAsError=true" }
```

```json
{ "mutation": "measured",
  "mutation_build": "./gradlew -p {module} testClasses -q",
  "mutation_test": "./gradlew -p {module} test --tests {test}" }
```

- Set `mutation_build` for a compiled language. A fault with which it fails does not build and
  counts for nothing; without it, such a fault looks like one the tests noticed.
- Every test named is run once with nothing changed first. One that fails then is left out.
- The faults are tried one after the other, each with one build and its tests, so the stage takes
  as long as that takes times `mutation_limit`. It costs time and no tokens; the agent is done
  before the first test runs. A command that runs longer than `mutation_timeout_minutes` is
  stopped and counts as noticed.
- It suits tests that are fast and close to the code. Where a test needs the product installed
  or a service started first, `estimated` is the mode to use.
- A run that changed no code skips the stage without calling the agent.
- With `measured`, the implementer's answer is tried again. Every fault it says it fixed is put in
  place once more after its answer and run the same way as the first time, against the tests named
  for it before and the tests the implementer says it added. The journal and the pull request say
  for each whether the tests notice it now. One they still do not notice, or one that could not be
  tried again, is listed under "Known issues"; it does not go to the implementer a second time. A
  fault the implementer rejected is not tried again. No fault stays in the worktree or in a commit.
- With `estimated`, the implementer's answer is not checked: nothing is run, and the journal and
  the pull request say so.

The instructions of the agents are in [`src/ConsiderItDone.Core/Prompts`](src/ConsiderItDone.Core/Prompts).
To change one, copy it to `.cid/prompts/` in a repository or to `~/.consider-it-done/prompts/`.

## What to know

- The implementer has to build and test, so it runs commands: those your Claude Code settings
  allow, and those you allow when it asks. It works in a worktree, but that is a convention and
  not a sandbox.
- What a run costs is mostly context that is read again with every step an agent takes. The
  implementer therefore gets a short list of tools (`implementer_tools`; an empty list gives
  it all of Claude Code's, at about twice the context per step), the analyst hands it the
  files to start from, and the reporter writes from the journal instead of reading the
  change. For the same reason the analyst and the reporter run on smaller models unless you say otherwise.
- A run starts from a commit. Uncommitted changes in your checkout are not part of it.
- When the analyst finds that a task should not be worked at all, such as one that builds on
  code the checkout lacks, it says so next to its plan. Abort then; approving has the
  implementer do what little the plan still holds.
- A run that failed or was aborted cannot be continued yet; start a new one.

## In Meerkat

`src/ConsiderItDone.Meerkat` is a plugin for [Meerkat](https://github.com/dominique-boerner/meerkat)
that brings the same pipeline into its panel. It needs Meerkat 2.10 or newer, and git and Claude
Code as above.

To install it, take `ConsiderItDone.Meerkat.zip` from the
[newest release](https://github.com/dominique-boerner/consider-it-done/releases/latest) and unpack
it into a folder named `ConsiderItDone.Meerkat` in the plugins folder of Meerkat. Or build it
from a clone, which puts it there:

```
dotnet build src/ConsiderItDone.Meerkat -c Release -t:InstallPlugin
```

Exit Meerkat before, as a loaded plugin keeps its files open, and start it afterwards. Then name
the repositories runs may work in, in the settings of the widget.

The plugin brings `cid` along, in the folder `cli` next to it, so that Meerkat and the terminal
are one installation at one version. "Set up cid" in the settings of the widget points the
terminal to that copy: `~/.consider-it-done/bin` then holds only two starters, and
`install.ps1` is not needed. The copy needs the .NET runtime 10 on the machine; the one of a
release is the same for every system and is started with `dotnet`.

- **The page** shows one run at a time. With none in view it asks for a task, typed or pasted.
  With one it shows the stages as a line, what the agent at work says and does, and when the run
  is done its result first: the pull request text, what to look at in the review, and the journal
  folded by stage. Questions of the analyst, the plan, findings that stay, the pull request and
  each step an agent needs your leave for are answered there. Other runs that work or
  wait are named above the one in view; earlier ones are in a menu next to the field for a task.
- **The settings** name the repositories runs may work in. "Edit" opens what holds for the runs
  in one: the language, and mutation testing with the commands for it. "Save" writes it to the
  `.cid.json` of the repository, which `cid` at a terminal reads as well.
- **The status bar** shows a run at work, and turns yellow with a card when one waits for you.
  A run that fails gets a red card until you have looked at it.
- **The menu of a note** gets an entry per repository: the note becomes the task.
- **Runs started at a terminal** show up too, with their pipeline and journal. They are answered
  in their terminal; Meerkat says that they wait.

A run started in Meerkat is worked inside Meerkat and ends with it: exiting Meerkat aborts it.

## Layout

- `src/ConsiderItDone.Core`: the pipeline, without any user interface. A surface implements
  `IRunInteraction` to answer the points where a run needs its user.
- `src/ConsiderItDone.Cli`: the terminal surface.
- `src/ConsiderItDone.Meerkat`: the surface in Meerkat.
- `tests/ConsiderItDone.Tests`: the pipeline against a real git repository and played agents.
- `tests/ConsiderItDone.Meerkat.Tests`: the widget and its page in a window no display shows.
  With `CID_PICTURES` set to a folder, the tests save pictures of the page there.

```
dotnet test
```

## Releases

CI builds and tests every push on Windows and Linux. Pushing a tag `v<version>`, with the
version `src/ConsiderItDone.Meerkat/ConsiderItDone.Meerkat.csproj` states, publishes the plugin
as a release: `ConsiderItDone.Meerkat.zip`, with what an entry in the registry of Meerkat has
to name for it.
