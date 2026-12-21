# Install and commands

For developers who use cid: how to install it, its commands, where a run begins, and what it keeps where on your machine.

## Install

Needs the [.NET SDK](https://dotnet.microsoft.com/download) 10 or newer, git, Claude Code
(signed in), and `gh` for opening pull requests, or `glab` for merge requests on GitLab. For a
GitLab server of your own, sign `glab` in for it (`glab auth login --hostname gitlab.example.com`)
and name the server in `gitlab_hosts` (see [Configuration](configuration.md)). Without them, or where the remote is neither on
GitHub nor on GitLab, keep a run local when it asks at the end and push its branch yourself; `cid show`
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
| `--attach <file>` | with any of these: an image that comes with the task, such as a mockup; once for each image |
| `cid runs` | list the runs |
| `cid show [run]` | journal and pull request text of a run |
| `cid resume [run]` | take a run that was interrupted or failed up again where it stopped |
| `cid publish [run]` | push the branch of a run and open its pull request later |
| `cid update [run\|--all]` | bring the open pull request of a run up to date with the branch it goes to, resolving its conflicts; `--all`: every one of this repository that has conflicts |
| `cid clean [run\|--all]` | remove the worktree of a run; branch and record stay |
| `cid stats` | how many runs of this repository still needed a [correction](pipeline.md#how-often-a-run-is-corrected) after their end, in the last 30 days and week by week |
| `cid queue` | the tasks of the [queue](server.md) for the repository of the current folder |
| `cid take [key\|id]` | take a task of the queue and work it here: the one named, or the oldest open one |
| `cid queue remove <key\|id>` | take a task out of the queue for good; asks first where someone has it |
| `cid login <server>` | join this machine to a CID server: confirm a code in the browser, and get a token of your own |
| `cid repos [add\|remove] [path]` | the clones the runner of this machine serves; without arguments, lists them |
| `cid runner` | run until stopped: start the tasks you took in the browser, and have their runs asked about and steered from there |

Without `[run]`, the newest run of the current repository is meant.

While a run works at a terminal, Ctrl+C interrupts it: `cid resume` takes it up there later. `x`
aborts it, and an aborted run stays ended.

A task of several lines, or one with quotes in it, does not survive a command line: the shell
cuts it at the first line or quote and runs the rest as commands. Copy it and use `cid paste`,
which shows what it took and asks before it starts, or put it in a file.

Images, such as mockups of what is wanted, come with the task with `--attach <file>`, anywhere
on the line and once for each: `cid "Lay the settings out as in the mockup" --attach mockup.png`.
PNG, JPEG, GIF and WebP are taken, as Claude Code shows them as images; anything else is refused
before the run is set up. The images are input to the run, not part of the change: they are
copied into the folder of the run, never into the repository, and the analyst, the implementer
and the reviewer are told where they are and look at them there. `cid show` names them.

### Where a run begins

A run begins where your checkout stands, if that has everything the main branch of the remote
has. If it lacks commits, as a checkout left on an old branch does, cid says so and asks whether
to begin at the newest state of the main branch instead. `--here` and `--from <ref>` say it up
front. Runs started in Meerkat begin at the main branch of the remote.

## Where things are

Nothing is written into your repository except the branch. On it, a [rule](pipeline.md#rules) you keep goes
into `.cid/rules.md`.

```
~/.consider-it-done/
  config.json                 settings for all repositories
  usage.json                  what Claude Code last reported of the limits of your plan
  rules.md                    your own rules, for every repository
  prompts/                    your own versions of the agents' instructions
  worktrees/<run>/            where the implementer works
  runs/<run>/
    run.json                  state of the run, rewritten on every change
    journal.jsonl             the journal
    chat.jsonl                what the agents and you said, for the conversation in Meerkat
    task.md, requirements.md  what was asked, what was agreed
    attachments/              the images that came with the task, which the agents look at
    pictures/                 the pictures the implementer looked at to check its work, and
                              pictures.json, which names each with what it shows
    review-1.diff, review-1.json, …
                              what each round of review read and found; the diff of the
                              review of the fixes after the review holds only those fixes
    history.md                what later reviewers are told of the earlier rounds
    pr.md                     the pull request text
    mr.json                   on GitLab, what was last sent to open or update the merge request
    logs/                     the raw event stream of every agent
```

`run.json` and `journal.jsonl` are the interface for other surfaces: anything that can read
them can show a run. Its status is `running`, `waiting`, `done`, `failed`, `aborted`, or
`interrupted`, for a run whose program ended while it worked. `retest_steps` is how many steps
its pull request leaves for a person to try by hand, counted from what the reporter last
returned: 0 where the agents tried everything, and null before the report, in a run that
answered its task, and in runs older than that field. `CID_HOME` moves the folder.
