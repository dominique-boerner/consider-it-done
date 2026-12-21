# Working on cid

For whoever works on cid itself: how the repository is laid out, how to run the tests and try a change by hand, and how releases are made.

## Layout

- `src/ConsiderItDone.Core`: the pipeline, without any user interface. A surface implements
  `IRunInteraction` to answer the points where a run needs its user.
- `src/ConsiderItDone.Cli`: the terminal surface.
- `src/ConsiderItDone.Meerkat`: the surface in Meerkat.
- `src/ConsiderItDone.Queue`: the [queue](server.md), a server of its own on ASP.NET Core that
  keeps its tasks in one SQLite file. It is deployed apart, and is not part of the cid a developer
  installs. Its `Dockerfile` builds the image, with the root of the repository as context;
  `docker-compose.yml` and `Caddyfile` at the root start that image with Caddy in front of it and
  a Keycloak beside it, whose realm is `keycloak/realm-cid.json`; `docker-compose.external-idp.yml`
  is the same for an identity provider of one's own.
- `tests/ConsiderItDone.Tests`: the pipeline against a real git repository and played agents.
- `tests/ConsiderItDone.Meerkat.Tests`: the widget and its page in a window no display shows.
  With `CID_PICTURES` set to a folder, the tests save pictures of the page there.
- `tests/ConsiderItDone.Queue.Tests`: the queue, started in the process of the tests and spoken to
  as a sender of tasks and cid speak to it.
- `tools/IconFont`: builds the font with the icons of the page in Meerkat. When an icon is added,
  add a line to its `ICONS` and a constant to `Icons.cs`, run it and commit what it writes.

```
dotnet test
```

The whole suite takes about two minutes on a developer's machine: the projects run side by side,
and so do the classes of `ConsiderItDone.Tests`, each about one part of the pipeline
(`PipelineReviewTests`, `PipelineCatchUpTests`, `PipelineQueueTests` and so on). The tests of
`ConsiderItDone.Meerkat.Tests` run one after the other, as the window no display shows has one
thread. While working on something, run only the tests near it:

```
dotnet test tests/ConsiderItDone.Tests --filter FullyQualifiedName~PipelineQueueTests
dotnet test tests/ConsiderItDone.Meerkat.Tests --filter "FullyQualifiedName~pill"
```

A test that waits for something that does happen, only later on a busy runner of CI, waits for it
up to a minute by the clock: with `Waiting.UntilAsync` in `ConsiderItDone.Tests` and
`ConsiderItDone.Queue.Tests`, where bUnit's `WaitForAssertion` and `WaitForState` wait as long, and
with `Headless.Until` in `ConsiderItDone.Meerkat.Tests`. A test that checks that something does not
happen for a while waits as long as it means to.

### Trying a change by hand

What the implementer of a run tries in this repository, and anyone can try without touching
their own runs or the queue of their team:

- The queue: with a token of its own, its file in a temporary folder, and on a free port. Then
  call it with curl as in [Putting a task there](web.md#putting-a-task-there), with the token and without it, which it
  answers with 401.

  ```
  CID_QUEUE_TOKEN=s3cret CID_QUEUE_DATA=<temporary folder> dotnet run --project src/ConsiderItDone.Queue -- --urls http://127.0.0.1:<free port>
  ```

- The commands of cid: `CID_HOME` set to another temporary folder, with a `config.json` there
  that names that queue: `{"queue_url": "http://127.0.0.1:<free port>", "queue_token": "s3cret"}`.
  Then `dotnet run --project <clone>/src/ConsiderItDone.Cli -- queue`, from a folder outside any
  repository, where it lists all tasks. `runs` and `show` read the runs in that folder.
- The page in Meerkat: `CID_PICTURES` set to a folder, then
  `dotnet test tests/ConsiderItDone.Meerkat.Tests --filter <name of a test>`. The tests that take
  pictures save them there as PNG files, to be looked at.

Only a person can try what needs a real Claude Code, such as `cid take` past "Work this task?" or
a run, and the real Meerkat app.

## Releases

CI builds and tests every push on Windows and Linux. Then it builds the image of the queue, tries
it as `docker-compose.yml` starts it, behind Caddy on `localhost`, and builds it for arm64 as well.
Where something on the runner holds port 80 or 443, the log says what holds it, and compose tries
again every ten seconds, for a minute at most.
From main it publishes the image for amd64 and arm64 as `ghcr.io/dominique-boerner/cid-queue:latest`,
and as `sha-` with the first seven characters of the commit, which the image names as its version
as well.

Pushing a tag `v<version>`, with the
version `src/ConsiderItDone.Meerkat/ConsiderItDone.Meerkat.csproj` states, publishes the plugin
as a release: `ConsiderItDone.Meerkat.zip`, with what an entry in the registry of Meerkat has
to name for it.
