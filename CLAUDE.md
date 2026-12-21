# consider-it-done

## Documentation

The documentation is under `docs/`, one file per reader:

- [docs/pipeline.md](docs/pipeline.md), for developers who use cid: the pipeline, catching up,
  rules, the journal, how often a run is corrected, what to know.
- [docs/commands.md](docs/commands.md), for developers: install, the commands, where a run begins,
  where things are.
- [docs/configuration.md](docs/configuration.md), for developers: the configuration, what an agent
  may do without asking, GitLab, mutation testing, the prompts.
- [docs/web.md](docs/web.md), for developers whose team has a CID server: joining a machine, taking
  a task in the browser and the runner, the pages, putting a task there, taking a task.
- [docs/meerkat.md](docs/meerkat.md), for developers who use cid in Meerkat: the plugin.
- [docs/server.md](docs/server.md), for admins who run the CID server: what the queue is, starting
  it, signing in, telling whoever sent a task, backing it up, the API.
- [docs/contributing.md](docs/contributing.md), for whoever works on cid: the layout, trying a
  change by hand, releases.

A change that a user, an admin or a contributor has to know about is written into the file of that
reader, in the section it belongs to, not into `README.md`.

The README stays short and leads with CID Web, the pages in the browser, as what cid is: how it
works with the runner on a developer's machine, the workflow it comes with, how to get started,
and the list of these documents. The terminal and Meerkat are other ways to the same pipeline.

`DocumentationTests` (in `tests/ConsiderItDone.Tests`) fails when `README.md` has more than 150
lines, when one of the seven documents is missing, or when a relative link in `README.md`,
`CLAUDE.md` or a file under `docs/` leads to a file or a heading that is not there.
