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

## Install

```
git clone https://github.com/dominique-boerner/consider-it-done
cd consider-it-done
./install.ps1        # Windows
./install.sh         # macOS, Linux
```

What it needs (the .NET SDK 10, git, Claude Code, and `gh` or `glab`), and how to put `cid` on your
`PATH`, is under [Install](docs/commands.md#install); the plugin for Meerkat is in
[docs/meerkat.md](docs/meerkat.md).

## A first run

```
cd ~/code/shop                            # a clone whose remote is on GitHub or GitLab
cid "Add a dark theme to the settings"    # asks, shows its plan, and builds once you approve
cid show                                  # the journal and the text of the pull request
```

Nothing is built before you approve the plan, and only on your word is the branch pushed and the
pull request opened. How a run goes from there is in [docs/pipeline.md](docs/pipeline.md).

## Documents

For developers who use cid:

- [docs/pipeline.md](docs/pipeline.md): what a run does from the task to the pull request, how it
  catches up with the main branch, the rules it keeps, its journal, how often a run is corrected,
  and what to know before you start one.
- [docs/commands.md](docs/commands.md): the full text on installing, the commands, where a run
  begins, and what cid keeps where on your machine.
- [docs/configuration.md](docs/configuration.md): what `config.json` and `.cid.json` can set, what
  an agent may do without asking, GitLab, mutation testing, and your own versions of the agents'
  prompts.
- [docs/web.md](docs/web.md): for a team with a CID server: joining a machine, taking and steering
  tasks in the browser with the runner, the pages, putting a task into the queue, and taking one.
- [docs/meerkat.md](docs/meerkat.md): the plugin for Meerkat, and what its widget and its page
  show and do.

For admins who run the CID server of a team:

- [docs/server.md](docs/server.md): what the queue is, how to start it with Caddy and Keycloak or
  without them, how people sign in, how to back it up, and its API.

For whoever works on cid itself:

- [docs/contributing.md](docs/contributing.md): how the repository is laid out, how to run the
  tests and try a change by hand, and how releases are made.
