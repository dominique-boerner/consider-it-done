# consider-it-done

Write a task in your browser and get a pull request you can trust. A pipeline of agents analyses
it, asks what the code cannot answer, shows you its plan, builds, tests and reviews the change,
and opens the pull request on your word. The agents work on your own machine, in your own clone,
on top of [Claude Code](https://claude.com/claude-code); the browser is where you hand them work
and answer them.

**consider-it-done** (cid) comes in two parts:

- **CID Web**, a small server for you or your team: the queue of tasks, and the pages where you
  write a task, approve a plan, follow a run, read what it changed and see how well your runs hold.
- **cid**, on each developer's machine: it runs the agents, and its runner is the link between
  that machine and the pages.

## How it works

```
  Browser                     CID server                      Your machine
 ┌───────────────┐   HTTPS   ┌──────────────────┐  one       ┌────────────────────────────┐
 │ write a task  │ ────────▶ │ queue of tasks   │  outgoing  │ cid runner                 │
 │ approve plan  │           │ pages, sign-in   │ ◀───────── │  └ a run per task:         │
 │ follow, steer │ ◀──────── │ (no code, no     │ connection │    agents of Claude Code   │
 │ read the diff │           │  agents)         │            │    in a git worktree → PR  │
 └───────────────┘           └──────────────────┘            └────────────────────────────┘
```

1. You write a task on the start page, or take one that an issue tracker or a script put into the
   queue.
2. The server tells **your** runner, which starts the run in your clone of that repository, on a
   branch and in a worktree of its own. Your checkout stays as it is.
3. What the run asks (questions, the plan, a finding it cannot settle, whether to publish) shows
   in the browser, and your answer goes back to it. You can write to a run at any time.
4. The run ends with a pull request: what changed, each acceptance criterion with the test that
   proves it, and what is left for you to try by hand.

The agents and your Claude Code session stay on your machine, and the server holds no clone. It
never calls a machine: the runner opens one connection to it, starts a run only for a task
assigned to its own developer in a repository it was told to serve, and runs nothing the server
sends as a command. What a run says and changes is shown to you through the server while you
look at it.

## The workflow comes with it

cid is not a blank agent with a prompt box. It brings a workflow that follows what careful teams
do by hand, and that you get without setting anything up:

- **A plan before any code.** The analyst reads the code, asks you, and proposes a plan with
  acceptance criteria ("When …, then …"). Nothing is built before you approve it.
- **Threats, accessibility and performance named up front**, where the change touches them: a
  threat model for input from outside, the WCAG 2.1 AA criteria for a user interface, the hot
  paths whose work grows with the data.
- **A test for every criterion**, through the outermost layer the tests reach, and for every
  threat a test that tries the attack. Interface tests act as a user does.
- **An independent review**, by a reviewer that sees the requirements and the diff, not the
  implementer's reasoning, with a second one for what fails half way or at the same time, and the
  security scanners your repository names.
- **Mutation testing**, where you turn it on: faults are put into the new code to see whether
  the tests notice, and the tests are strengthened where they do not.
- **Lessons that stay.** A fault you find after a run becomes, on your word, a rule of the
  repository that later runs follow.
- **Figures.** How many runs needed no correction, what the reviews found and how many planted
  faults the tests noticed, on the statistics page.

Every part of it can be changed for a repository or for yourself: the commands that build, test
and scan, the number of review rounds, the models, what an agent may do without asking, and the
agents' prompts themselves. See [docs/configuration.md](docs/configuration.md); the workflow
itself is described in [docs/pipeline.md](docs/pipeline.md).

## Getting started

**1. Start the server**, once for the team, on a machine with Docker. With HTTPS by Caddy and a
Keycloak to sign in at, or behind the identity provider you already have:
[Starting it](docs/server.md#starting-it).

**2. Join your machine.** Each developer needs the .NET SDK 10, git, Claude Code (signed in) and
`gh` or `glab`; the details are under [Install](docs/commands.md#install).

```
git clone https://github.com/dominique-boerner/consider-it-done
cd consider-it-done
./install.ps1                          # Windows; ./install.sh on macOS and Linux

cid login https://cid.example.com      # once: confirms a code in the browser
cid repos add ~/code/shop              # the clones your runner serves
cid runner                             # keeps running; Ctrl+C stops it
```

**3. Write your first task.** Open the server in your browser, choose the repository, describe
the change and send it. The run asks, shows its plan, and builds once you approve. How the pages
work is in [docs/web.md](docs/web.md).

## Without a server

The same pipeline runs at a terminal, for one developer and with nothing to host:

```
cd ~/code/shop
cid "Add a dark theme to the settings"
```

There is also a plugin for Meerkat: [docs/meerkat.md](docs/meerkat.md).

## Documents

For developers:

- [docs/web.md](docs/web.md): joining a machine, the runner, the pages, and putting tasks into
  the queue from an issue tracker or a script.
- [docs/pipeline.md](docs/pipeline.md): what a run does from the task to the pull request, how it
  catches up with the main branch, its rules and its journal.
- [docs/configuration.md](docs/configuration.md): what `config.json` and `.cid.json` can set,
  GitLab, mutation testing, and your own versions of the prompts.
- [docs/commands.md](docs/commands.md): installing, the commands of the terminal, and what cid
  keeps where on your machine.
- [docs/meerkat.md](docs/meerkat.md): the plugin for Meerkat.

For admins:

- [docs/server.md](docs/server.md): starting the server, signing in, the projects of the team,
  telling whoever sent a task, backing it up, and its API.

For whoever works on cid itself:

- [docs/contributing.md](docs/contributing.md): how the repository is laid out, how to run the
  tests and try a change by hand, and how releases are made.
