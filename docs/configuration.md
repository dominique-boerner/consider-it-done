# Configuration

For developers who use cid: what config.json and .cid.json can set, what an agent may do without asking, GitLab, mutation testing, and your own versions of the agents' prompts.

`~/.consider-it-done/config.json`, and `.cid.json` in a repository, which wins:

```json
{
  "models": { "analysis": "opus", "implementation": "sonnet", "review": "opus", "report": "sonnet" },
  "max_review_rounds": 3,
  "fix_minor_findings": true,
  "failure_review": true,
  "security_commands": [],
  "pr_pictures": true,
  "language": "German",
  "mutation": "off",
  "mutation_limit": 10,
  "mutation_test": "",
  "mutation_build": "",
  "mutation_timeout_minutes": 10,
  "test_command": "",
  "test_failed": "",
  "test_again": "",
  "test_again_join": " ",
  "branch_prefix": "cid/",
  "remote": "origin",
  "agent_timeout_minutes": 60,
  "agent_connectors": false,
  "implementer_tools": ["Read", "Grep", "Glob", "Edit", "Write", "Bash", "PowerShell"],
  "implementer_allowed_tools": [],
  "implementer_denied_tools": ["Bash(git push *)", "Bash(gh *)", "Bash(glab *)", "PowerShell(git push *)", "PowerShell(gh *)", "PowerShell(glab *)"],
  "gitlab_hosts": [],
  "forge": "",
  "approve_all": false,
  "queue_url": "",
  "queue_token": ""
}
```

Without `models`, the analyst and the mutation tester run on `opus`, the reporter on `sonnet`, and the implementer and the
reviewer on the default of your Claude Code. Name a stage to change that; an empty name
(`"analysis": ""`) gives it the default of your Claude Code as well. The agents run with your Claude
Code settings and the `CLAUDE.md` of the repository, so its conventions apply to them.

`test_command` is the command that runs the whole test suite of a repository, such as
`dotnet test --configuration Release`; it belongs in the `.cid.json` of the repository. Where
it is set, cid runs the suite itself, with no agent waiting on it: once after the last review
and before the report, with its output kept as `suite.log` in the folder of the run. A fix
round then builds and runs only the tests near its fixes. A suite that fails is run once more.
Where it passes then, a test in it is flaky, which the pull request says under Known issues,
and the run goes on. Where it fails again, the end of its output goes to the implementer as a
blocking finding of a round of its own, the fix is reviewed, and the suite runs again. The
journal says how long each run of the suite took; in the steps of a run that time is counted
with the report, which waits for it. The same
command tests what came in on the main branch without a conflict: the implementer is asked only
where there are conflicts or the suite fails on the two together. Without `test_command`, the
implementer runs the whole suite in every round, and after every catch-up.

`test_failed` and `test_again` make the second try of a suite that failed run only what failed,
which is much shorter where one test of many fails by chance. `test_failed` is a regular
expression whose first group is the name of a failed test in what the suite wrote. `test_again`
is the command that runs only some tests: `{tests}` stands for the names that were found,
joined by `test_again_join` (a blank where it is not set). For `dotnet test` with xUnit:

```json
{
  "test_command": "dotnet test --configuration Release",
  "test_failed": "\\]\\s+([\\w.+]+)(?:\\(.*\\))? \\[FAIL\\]",
  "test_again": "dotnet test --configuration Release --filter \"FullyQualifiedName~{tests}\"",
  "test_again_join": "|FullyQualifiedName~"
}
```

The whole suite is run again instead where no failed test is found, as when the build failed,
where there are more than fifty, or where a name has a character in it that is none of a test's
name: letters, digits, `_`, `.`, `+`, `-` and a backtick. A name goes into a line for the
shell, so nothing else is put there.

Only what `test_failed` finds is run again. What failed without a line the expression matches,
such as a test process that broke off beside a test that failed, is not, and the second try can
then pass without it: write the expression so that it finds every failure the suite can write,
and keep a check that runs the whole suite, such as the pipeline of the pull request.

`language` is what the agents write in for you: questions, the plan, the journal, and the pull
request with its title. Without it, all of that is written in the language of the repository,
which its newest commits show; neither the language of the task nor the one your Claude Code is
set to decides. Commit messages follow the commit history either way. What cid writes itself in
the pull request stays English: its headings, the summary lines of its folds and "Details of
the run".

`agent_connectors` lets the agents have the connectors (MCP servers) your Claude Code is set up
with. They are left out unless you say so: no stage needs one, and a connector that joins after
the first request changes the tools an agent is told about, so that the session is written to the
cache anew with every call instead of read from it.

`queue_url` and `queue_token` name the [queue](server.md) you take tasks from. Like
`approve_all`, only your own `config.json` can set them: in the `.cid.json` of a repository they
are ignored, as a repository is not to have your token sent where it likes. The token is kept there
in plain text, as the rest of the file is.

## What an agent may do without asking

That is for the settings of Claude Code to say, not for cid: yours, those of the repository and
those of your organization, with the permission mode and the rules they hold. cid sets no mode
and allows nothing on top. What Claude Code would ask at a terminal, it asks in a run: the step
waits until you allow or deny it, at the terminal or on the page in Meerkat, and a refusal is
kept in the journal with what you said about it. Only a change of a file in the worktree of the run
can be allowed for the rest of the run at once ("Allow edits for this run"), since the agent works
on a branch of its own there; a command, or a file elsewhere, is asked each time. The time you
take does not count against `agent_timeout_minutes`.

So a run goes through without you where your settings let Claude Code edit files and run
commands, and asks for each of them where they do not. To have runs go through without changing
those settings, name what the implementer may do unasked in `implementer_allowed_tools`, for
example `["Edit", "Write", "Bash(dotnet *)", "Bash(git status)"]`. Rules of an organization
still come first.

Or let cid answer every such question itself: `"approve_all": true` in
`~/.consider-it-done/config.json`, or "Approve all" in the settings of the widget in Meerkat,
which writes the same. Then whatever an agent would ask leave for is allowed, commands and files
outside the worktree alike, and the conversation of the run says so once. What is refused stays
refused, so publishing remains with you, and so do the questions of the analyst, the plan and
the pull request. Only your own configuration can turn it on: in the `.cid.json` of a repository
it is ignored, as a repository is not to allow itself everything. It is read anew with every
question, so turning it on or off holds at once, also for runs at work.

cid only narrows: the analyst, the mutation tester, the reviewer and the reporter have tools for
reading alone, and the implementer is refused what publishing needs
(`implementer_denied_tools`). What cid runs itself, such as the tests of mutation testing, is
not asked for. The one thing every agent may do unasked is to search, for files and in them
(Glob and Grep), also outside the worktree, such as in the package cache or a project beside it;
Claude Code would ask for each of those searches, and an agent that looks around searches a lot.
Reading a file outside the worktree is still asked for.

## GitLab

Where a repository is hosted follows from the address of its remote: on `github.com` cid opens
pull requests with `gh`, on `gitlab.com` merge requests with `glab`. A GitLab server of your own
has an address cid cannot tell from any other, so name it:

```json
{ "gitlab_hosts": ["gitlab.example.com"] }
```

in `~/.consider-it-done/config.json`, for every repository cloned from it, or
`"forge": "gitlab"` in the `.cid.json` of one repository (`"forge": "github"` says the opposite).
Both only choose the tool.
The server `glab` is sent to is always the one in the address of the remote, never one a
configuration names, so a repository cannot have your sign-in sent elsewhere. A remote on any
other server stays with `gh`, as before. A GitLab reached over http or https on a port of its own
(`https://gitlab.example.com:8443/…`) is not supported yet: cid says so and asks nobody, where it
would otherwise send `glab` to another port of that machine. An SSH remote on a port of its own is fine.

`glab` has to be signed in for the server: `glab auth login`, or
`glab auth login --hostname gitlab.example.com` for your own. cid keeps no token itself, and
speaks to GitLab through `glab api`.

Everything said in these documents of pull requests holds for merge requests on GitLab: opened on your word,
brought up to date by `cid update` and by what you ask after the end, watched by Meerkat for
conflicts once a minute. Meerkat calls them "MR !12" and offers "Open MR". Two things differ:
the pictures the agents looked at are named in a merge request and not shown, and Meerkat looks
at the 100 newest open merge requests of a project.

## Mutation testing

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

Mutation testing works at the same time as the first round of the review, and the pipeline goes
on once both have ended: what the review found and the faults the tests did not notice go to the
implementer in one fix round. The reviewer of that round is told nothing of the faults. So that
it never reads a file with a fault in it, `measured` puts the faults into a second worktree of the
same commit, beside the worktree of the run and named after it with `-mutation` at the end. It is
built and tested there, and removed when the stage ends, when the run is stopped, and when a run
that was interrupted is taken up again. That worktree is a fresh checkout: what the tests need
and git does not hold, such as installed packages, `mutation_build` has to put there. Trying the
answers of the implementer again, after the fix round, happens in the worktree of the run. A run
stopped while both were at work does both again.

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
  as long as that takes times `mutation_limit`. The first try costs time and no tokens; the agent
  is done before the first test runs. Placing a fault anew after a fix (see below) is one more
  call of the mutation tester, counted in the cost of the run. A command that runs longer than
  `mutation_timeout_minutes` is stopped and counts as noticed.
- It suits tests that are fast and close to the code. Where a test needs the product installed
  or a service started first, `estimated` is the mode to use.
- A run that changed no code skips the stage without calling the agent.
- With `measured`, the implementer's answer is tried again. Every fault it says it fixed is put in
  place once more after its answer and run the same way as the first time, against the tests named
  for it before and the tests the implementer says it added. The journal and the pull request say
  for each whether the tests notice it now. One they still do not notice, or one that could not be
  tried again, is listed under "Known issues"; it does not go to the implementer a second time. A
  fault the implementer rejected is not tried again. No fault stays in the worktree or in a commit.
- Where the fix moved or reworded the code a fault replaces, the mutation tester is asked once to
  place the same fault anew in the code as it is now, in the same file or the one the code moved
  to. It is tried the same way, under the same id. Where the mutation tester says the code is
  gone, the pull request lists the fault under "Known issues" as gone, such as "M2: the code is
  gone, the fix replaced the check by a lookup table", instead of as one that could not be tried
  again. A fault it places where its code is not found either is listed as not tried, with what
  was attempted. A fault is only ever put in place in a file inside the worktree.
- With `estimated`, the implementer's answer is not checked: nothing is run, and the journal and
  the pull request say so.

The instructions of the agents are in [`src/ConsiderItDone.Core/Prompts`](../src/ConsiderItDone.Core/Prompts).
To change one, copy it to `.cid/prompts/` in a repository or to `~/.consider-it-done/prompts/`.
In your own text of the implementation, the review, `review-fixes` or `review-merge`, `{{rules}}` stands where the
[rules](pipeline.md#rules) go, and in that of `requests`, `{{lesson}}` where the implementer is asked for the
lesson after the end; a text without them gets them at its end. In the implementer's text, the
lines between `{{#interface}}` and `{{/interface}}` are given only to a run whose analysis names
a file of a user interface or criteria of accessibility, and left out, with the two markers, for
every other run. A copy of your own without those lines leaves the part out for every run. The
reporter returns the parts of the pull request one by one (`changes`, `retest`, `known_issues`
and so on) rather than one text, so a `report.md` of your own from before has to ask for them.

The prompts of the implementer and the reviewer carry a few rules that hold in every codebase,
under "Rules that hold in every codebase": a summary or doc comment says what something is for
and what its callers must know, not everything it does, and code marked as a workaround (a
`HACK`, a `TODO` with a reason) is no model to copy. Where a convention of the codebase
contradicts one, the rule wins, and the pull request says so. The list stays short on purpose:
a rule belongs there only if it holds in every project. A copy of your own of one of these
prompts keeps the rules it had when you made it.
