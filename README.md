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
   answer. Then it says what it would do, in two parts. Yours is short: what it understood, the
   choices it made where another way was possible, a plan of three to seven steps, the
   acceptance criteria ("When …, then …", named A1, A2, …) that the change is proven by, and
   the assumptions that change what you get. Where the change touches a boundary of trust
   (input from outside, tokens, shell commands, SQL or paths built from input,
   deserialization, input without a limit), it adds a threat model: for each threat (T1, T2, …)
   what is worth protecting, where untrusted input comes in, what someone could do with it,
   the protection, and the test that shows it holds. Where the change touches a user interface,
   it names the criteria of WCAG 2.1 level AA it affects (W1, W2, …), such as contrast, the
   keyboard and names for screen readers, each with how it will be checked. Where the work of
   the code grows with the amount of data (rows, runs, files, requests at once), or it runs
   per item inside a loop or per request of many, it names these hot paths (H1, H2, …) with
   what their work grows with. Code that runs once per action of a user, or once a minute over
   a handful of items, is not one; most changes have none. The implementer's is as detailed as the task needs:
   files, types and how to go about each step. It is folded away under "Details for the
   implementer", at the terminal and in Meerkat, and opens when you want it. Nothing is
   implemented before you approve the plan; you can also send it back with what should change,
   and both parts are written anew. A task that asks for an answer rather
   than a change (explain, analyse, find out) ends here, with the answer: nothing is built,
   and what you then ask for is built as in a run that was done. This agent cannot change files.
   Where other runs are at work in the same repository, it is shown what they plan and what
   they changed so far, and says next to its plan where this task changes the same code, and
   which of the two should go first. It also sees the ten files that grew most in the last 30
   days, with their lines then and now and their commits, because what grows by a little with
   every run shows in no single run. Next to its plan it says which patterns of the codebase
   the plan follows and whether they still fit, and where the plan extends code that has
   outgrown its place, proposing a small split as part of this change or a task of its own
   afterwards. Approving or revising the plan decides both.
2. **Implementation.** Builds what was agreed, in a git worktree on its own branch, so your
   checkout stays as it is. Where the requirements are silent it decides and writes the
   decision down instead of stopping. Only where the code and the task contradict each other
   in a way it should not settle alone does it stop and ask you, with what it would suggest.
   It gets the [rules](#rules) of the repository and your own with its task, and follows them.
   It proves each acceptance criterion with a test through the outermost layer the tests
   reach (an HTTP API, a command, a page rendered headless), or says why none can. For each
   threat it writes a test that tries the attack. For each criterion of accessibility it writes
   the test a program can run: axe-core on a web page, or in a desktop user interface headless
   tests that every control has a name, that Tab reaches everything, and that the colours keep
   their contrast in both looks, computed from the colours. For each hot path it writes a test
   that counts the work (queries, files read, items touched), which is the same on any machine,
   through what is there already (a played runner, a wrapped connection, a handler that counts
   calls) and without a counter added to the product for the test. It measures the time before
   the change, on the base commit checked out beside the worktree, and after it only where the
   analyst asked for that or the count went up. Where the
   change has a state machine or a conversion, it adds a property-based test (CsCheck in .NET)
   that tries many sequences and shrinks a failing one to the shortest. Where the analysis
   names a file of a user interface (a `.razor`, `.axaml`, `.cshtml`, `.xaml`, `.html`, `.tsx`,
   `.jsx`, `.vue` or `.svelte` file) or lists criteria of accessibility, it is asked for tests
   that act as a user does (a click, a key, typed text) and check what the user gets: the text,
   the state, the focus, what a screen reader is told. It covers the boundaries of each new
   control and what opens and closes it, and checks the attribute behind each state shown by
   its look alone, such as `aria-expanded`. Before it ends, it breaks three lines of the new
   interface code by hand, one at a time (a boundary, a condition, a target of focus), runs the
   tests and puts each back, and adds a test for a fault none noticed; the folded details of
   the pull request name the three, or say that it named none. Once it builds and its tests pass, it tries the change as its user would, wherever that can
   be done in the worktree: a server on a free port called over HTTP, the commands of a program
   against a temporary folder, a page rendered headless and looked at. The commands for that
   ask leave like any other. Every picture it looks at to check its work goes into the folder
   of the run, never into the repository, listed with what it shows and what it checked: at
   most 20, of at most 2 MB each. They come with its answer, and in Meerkat a picture can be
   answered to; what you write then goes to the implementer with the picture. What it leaves
   open says why: `[outside the task]`, `[needs a decision]` or `[could not be done]`. A point
   left open without one of these it is asked once to fix before the review, so that a known
   issue is what the run could not settle, not what it chose not to.
3. **Review.** A reviewer that gets the requirements and the diff, and not the implementer's
   reasoning. It also checks the change against the [rules](#rules), and a change that breaks
   one is a blocking finding that names the rule. So is an acceptance criterion without a test
   that would fail without the change, unless the implementer said why none can be written,
   and a threat without a test that tries the attack, and a criterion of accessibility without
   a test, and a hot path without a test that counts its work. It looks for controls without a
   name, colour as the only signal, keyboard traps and a focus one cannot see, and for work
   that grows with the data on a hot path, naming the size at which it hurts. A test of new
   interface code that would still pass with the handler of its control emptied, such as one
   that only checks that an element exists, is a finding: minor, or blocking where it is the
   test of an acceptance criterion. It looks for injection, secrets in logs
   and errors, missing checks of who may do something, paths that lead out of their folder,
   unsafe deserialization and input without a limit, and names the input that does harm. The
   scanners a repository names in `security_commands` run in the worktree before each round,
   and the reviewer reads what they said; the pull request names what ran. Blocking findings go back to the implementer,
   who fixes each one or rejects it with a reason; a new reviewer, again without history of its
   own, checks the result. Beside it and at the same time, in every round of the whole change, a second reviewer asks
   only what a review of the whole passes over: what happens when a call or a write fails half
   way, when two do the same at once, when something waits while what it read goes stale, and
   which of memory and disk wins. Each of its findings names the scenario that proves it, in
   which order what happens and what comes out wrong; one without a scenario is left out as a
   guess. Its findings join the round's. `failure_review: false` in `.cid.json` turns it off for
   a repository. After three rounds (configurable) the open findings come to you. The
   reviewer also sees the size and the last 30 days of history of every file in the diff, and
   reports code added where it does not belong, such as one more line in a list that grows with
   every change. Once the review has passed, what it left goes to the implementer as well: its
   minor findings (`fix_minor_findings`) and the faults the tests did not notice. A last reviewer
   then checks only what the implementer changed for them: whether each change does what its
   finding asked, and whether it breaks anything around it or one of the rules. Its blocking
   findings go back to the implementer as in any round, and count against `max_review_rounds`;
   its minor ones go to the pull request; a crash, an unhandled exception or lost data is
   never minor there. Where the implementer changes nothing for them, there is nothing to
   review again.
4. **Report.** Writes the pull request from the journal of the run. Only three sections are
   visible, in this order: Changes, at most six bullets of one sentence, what the change does
   for its user first; Retest required, only the steps that need a person, such as the
   criteria without a test, each saying why (a real Claude Code, a real tracker or remote
   service, an app on a display, a real screen reader and what to listen for); and Known
   issues, which names every criterion, threat, criterion of accessibility and hot path
   without a test, failed tests, a scanner's finding in code the change touched, and faults
   the tests still do not notice. Every item is one line, and there is no table. Below them
   cid folds what it counts itself, each fold with its result on its summary line, so that a
   bad result shows without opening it: "Acceptance criteria: 7 of 8 tested", with the test
   of each; "Performance: 1 hot path, counted by a test", with a time only where one was measured;
   "Checked automatically: 415 tests passed, 7 of 10 faults noticed, 1 of 2 scanners reported
   something", with what was built, tried and run (a scanner cid stopped after ten minutes or
   could not start counts as one that "did not finish", and the scanners count as the last review
   round that ran them found them, whatever `security_commands` says when the report is
   written); and "What the agents looked at: 16 pictures", each with what it shows and what
   was checked on it. A tag of a fold or the start of a comment in what the reporter writes
   outside a list stands as text, so that it cannot open, close or hide one of these folds.
   "Details of the run", the journal, comes last: each entry on one line, as its first
   sentence (at most 300 characters of it), and the fold under 20,000 characters, with the
   last entries left out where they do not fit. Its last sentence says so, and that the whole
   journal is in `cid show <run>` and in `journal.jsonl` in the folder of the run. GitHub
   takes at most 65,536 characters as the text of a pull request: a longer one, such as one
   written by an older cid, goes to it with the entries of that journal cut short, the
   longest first, and with its first entries left out where that is not enough, which the
   fold says; everything above the journal stays as written, and `pr.md` stays as it is. A
   fold with nothing to count is left out, and so is Known issues
   where nothing is wrong. Meerkat shows the text as GitHub does with the folds closed, and
   Copy as Markdown copies that.

Then you are shown the pull request and asked. What you write then instead of deciding is done first; where the implementer changes nothing for it, as for a question, the change is not reviewed again. Only on your word is the branch pushed and the
pull request opened (with `gh`, or `glab` on GitLab). The implementer itself is denied `git push`,
`gh` and `glab`. Where
the remote is on GitHub, cid pushes the pictures to the branch `cid/pictures` as well, in a
folder of the run, and the pull request shows them through that commit, inside their fold. That
branch is never merged; only cid pushes there. In a private repository the pictures show to
whoever can read it. Elsewhere, and where pushing them fails, the fold names them. Pictures can show what
should not be there, such as data on a screen: `"pr_pictures": false` in `.cid.json` keeps them
out of the pull request, and Meerkat still shows them.

### Catching up

Runs work side by side, and others push to the main branch while one works. So before the
review, and once more when you say to push, cid asks the remote for the newest state of the
branch the pull request goes to. Where something came in, the branch is brought up to date:
rebased onto it while nobody has the branch yet and that goes without a conflict, merged
otherwise, as a pushed branch needs. The implementer then resolves the conflicts, keeping both
changes, and builds and runs the tests on what came of it, since two changes that each pass can
fail together. The review sees the change as it would be merged now. Where catching up after
your word changed the change, only what that changed is reviewed, and not the whole change
again: a reviewer reads the merge against both its sides, for the files that had conflicts,
and what the implementer changed after it, and asks whether both changes are kept, whether
anything is dropped or twice there, and whether either is broken. What blocks goes back to the
implementer, and its fix is reviewed the same narrow way; anything else it finds goes to the
pull request, with no fix round. Then the change is written up again and pushed without asking
again. The pull request that arrives can be merged as it stands. A remote that cannot be
reached is noted in the journal, and the run goes on as it was.

That holds until the next pull request is merged. Where that changes the same lines, an open pull
request of a run is left with conflicts, and cannot be merged as it stands any more. `cid update`
brings it up to date the same way: what came in is merged, the implementer resolves the
conflicts, builds and runs the tests, and where that changed the change, the review of what it
changed and the report follow again. What you write to the run meanwhile is done first, and then
the whole change is reviewed. Then the new commits go to the pull request without asking, as it was opened on your
word. Where what came in fits without a conflict, only the merge is pushed. Meerkat asks GitHub or GitLab
once a minute how the pull requests of its runs stand, and puts one with conflicts at the top of
its list, with "Resolve conflicts". A pull request that was merged or closed is left as it is.

### Rules

A fault you find after a run has ended, and write to it, is fixed by that run; without more, the
next run can make it again. So where the implementer fixes such a fault, it also says the lesson
in it: a line or two that hold for other changes too, such as "Decide on the state on disk, not on
what a list still shows." You are asked whether to keep it as a rule for the repository, and can
change its words first: on the page in Meerkat, or at the terminal where the run is worked there,
as after `cid resume`. Nothing is kept without you, and a lesson you decline is written nowhere.
Only a correction has a lesson: a question, a wish (see
[How often a run is corrected](#how-often-a-run-is-corrected)) or a matter of taste has none.

The rules of a repository are kept in it, in `.cid/rules.md`. A rule you keep is committed there on
the branch of the run, with a message the implementer writes in the style of your history, so it
comes with its pull request, and the team sees it in its history; it holds for the runs that begin
after that pull request is merged. Your own rules, for every
repository, are in `~/.consider-it-done/rules.md`, which you write yourself.

The implementer of every run gets both with its task, and the reviewer checks the change against
them: a change that breaks one is a blocking finding that names the rule, in the journal and in the
pull request. Rules are plain Markdown, one item of a list each, and are best kept few. cid only
appends one you agreed to; a rule that keeps being broken, or no longer holds, you change or remove
by hand, in a commit like any other.

## The queue

Tasks can also come from outside. A POST to the queue puts one there, from whatever sends it: a
person with curl, a rule in an issue tracker, a script. The queue knows none of them. It is a small
server of its own that the whole team points its cid at. Each developer sees the open tasks for the
repositories they have checked out and takes one on purpose, with `cid take` at a terminal or Take
in Meerkat. Nothing is taken without them, and of two who take the same task at the same moment
only one gets it. The task then runs on that developer's machine like any other run: the
questions, the plan, the steps an agent asks leave for and the decision to publish stay with them.

When the run ends, cid tells the queue how it went: done, with the link to the pull request where
it opened one, or given back, open for anyone, where it was aborted. A run that failed or was
interrupted keeps its task, since it can be taken up again; started anew with Start anew in Meerkat,
the task goes on with the new run. One that was aborted gave its task back, so Start anew takes it
again first, and starts nothing where someone else took it since. A run kept local and published
later tells the queue its pull request then, and one taken up again after its end says it is done
once more. A task given back by hand or removed from the queue meanwhile is no longer the run's:
the queue stays as it is, and the run says which. Where the queue cannot be reached at that
moment, the run says so in its journal and stays as it ended. The queue keeps who took which task
and what came of it, and sends nothing anywhere: whoever put a task there asks it with
`GET /tasks/<id>`.

### Starting it

The queue is a project of its own, `src/ConsiderItDone.Queue`, and runs where the team and
whatever sends it tasks can reach it. CI publishes it as an image,
`ghcr.io/dominique-boerner/cid-queue`, so a machine with Docker is all it needs there; the cid of
each developer needs neither.

With Caddy in front of it for HTTPS, and a Keycloak the team signs in at, take `docker-compose.yml`,
`Caddyfile` and `keycloak/realm-cid.json` from the root of a clone, or from main:

```
curl -O https://raw.githubusercontent.com/dominique-boerner/consider-it-done/main/docker-compose.yml
curl -O https://raw.githubusercontent.com/dominique-boerner/consider-it-done/main/Caddyfile
curl --create-dirs -o keycloak/realm-cid.json https://raw.githubusercontent.com/dominique-boerner/consider-it-done/main/keycloak/realm-cid.json
```

Write a `.env` beside them with the domain the server is to be reached at, the token of the queue,
and three more secrets, each such as one from `openssl rand -hex 32`:

```
CID_QUEUE_DOMAIN=cid.example.com
CID_QUEUE_TOKEN=<a long random token>
CID_OIDC_CLIENT_SECRET=<another: the server and Keycloak share it>
KEYCLOAK_ADMIN_PASSWORD=<the password of the first admin of Keycloak>
KEYCLOAK_DB_PASSWORD=<another: Keycloak and its database share it>
```

Point the DNS of the domain at the machine, open ports 80 and 443 there, and start it:

```
docker compose up -d
```

Caddy gets the certificate for the domain by itself and renews it. The server answers at
`https://cid.example.com`, and Keycloak under `/auth` of the same domain, so that one domain and
one certificate do. At its first start Keycloak imports the realm `cid` from
`keycloak/realm-cid.json`, with the client of the server and the role `cid-admin`, and without
people. To let the team in:

1. Open `https://cid.example.com/auth` and sign in as `admin` with `KEYCLOAK_ADMIN_PASSWORD`.
2. Switch to the realm `cid`, and under **Users** create each person, with a password under
   **Credentials**. Under **Role mapping**, `cid-admin` makes one an admin of the server.
3. They sign in at `https://cid.example.com`.

Whatever Keycloak can ask instead of keeping passwords itself (GitLab, GitHub, an LDAP, another
OpenID Connect provider) is set up in that realm under **Identity providers** or **User
federation**; the server needs nothing changed for it.

The secrets belong in `.env` and not only on the command line, as every later `docker compose`
needs them again. To update the server, `docker compose pull && docker compose up -d`: the tasks are
kept in a volume of their own and the people in another, and both stay. `docker compose down -v`
deletes them. With Keycloak and its PostgreSQL, the whole wants about 1 GB of memory.

**A company with an identity provider of its own** takes `docker-compose.external-idp.yml` and
`Caddyfile.external-idp` instead, which are the same without Keycloak:

```
CID_QUEUE_DOMAIN=cid.example.com
CID_QUEUE_TOKEN=<a long random token>
CID_OIDC_AUTHORITY=https://sso.example.com/realms/company
CID_OIDC_CLIENT_SECRET=<the secret of the client there>
```

```
docker compose -f docker-compose.external-idp.yml up -d
```

In a Keycloak, `keycloak/client-cid-web.json` sets the client up: put the domain of the server into
it in place of `cid.example.com`, import it in the admin console of the realm under **Clients →
Import client**, and take its secret from its tab **Credentials**. A role `cid-admin` of that realm
makes a person an admin of the server. The provider is not routed through Caddy: it puts its own
address into every token as the issuer, and the server refuses a token whose issuer is not the
authority it was given. The container of the server has to reach that address; where it is
reachable only inside the company, it runs in a network that sees it. What else can be set is under
[Signing in](#signing-in).

To try it on your own machine, where nothing else listens on ports 80 and 443, set
`CID_QUEUE_DOMAIN=localhost`. Caddy then makes a certificate of its own, which the server does not
take from Keycloak: the queue answers there, but nobody signs in; for that there is the Keycloak of
development under [Signing in](#signing-in). curl takes the certificate with `-k`, or with the root
Caddy made it with:

```
docker compose cp caddy:/data/caddy/pki/authorities/local/root.crt .
curl --cacert root.crt -H "Authorization: Bearer <token>" https://localhost/tasks
```

The curl of Windows wants `--ssl-no-revoke` as well, as that root names nowhere to ask whether a
certificate was revoked.

Within a network or a VPN, a published port is enough, without Caddy:

```
docker run -d --name cid-queue --restart unless-stopped -e CID_QUEUE_TOKEN=<token> -v cid-queue:/data -p 8080:8080 ghcr.io/dominique-boerner/cid-queue
```

To update it, `docker pull ghcr.io/dominique-boerner/cid-queue`, then `docker rm -f cid-queue` and
the same line again; the tasks stay in the volume `cid-queue`. In the container the queue runs as a
user of its own (UID 1654), not as root: a folder of the machine given as `/data` instead of a
volume has to be writable by that UID.

A team that has a proxy already, such as Traefik or nginx, leaves Caddy out as well. It starts the
queue as above and has the proxy forward to port 8080 with `X-Forwarded-Proto` set, in nginx with
`proxy_set_header X-Forwarded-Proto $scheme;`. A Caddy of its own sets it by itself and needs no
more than this, with the name it reaches the queue by in place of `cid`:

```
cid.example.com {
    reverse_proxy cid:8080
}
```

From source, the queue needs the ASP.NET Core runtime 10 on the machine, and the SDK to build it:

```
CID_QUEUE_TOKEN=<a long random token> dotnet run --project src/ConsiderItDone.Queue -- --urls http://0.0.0.0:5080
```

- `CID_QUEUE_TOKEN` is the token every request has to bring, as `Authorization: Bearer <token>`
  or as `?token=<token>` in the address. The queue does not start without one. It does not log the
  addresses it is called at, but a proxy in front of it does unless told otherwise: there a token
  in the address ends up in its access log. Caddy writes no access log unless told to, and the
  `Caddyfile` of the repository replaces such a token in what it does log.
- `CID_QUEUE_DATA` is the folder of the one file the queue keeps everything in: `cid-queue.db`, a
  SQLite database with the tasks, the machines of the developers and the projects of the team.
  Without it the folder is `cid-queue` in the local application data of the user it runs as
  (`~/.local/share/cid-queue` on Linux). In the image it is `/data`, a volume.
- `--urls` or `ASPNETCORE_URLS` say where it listens; the image listens on 8080. It speaks plain
  HTTP: put a reverse proxy with HTTPS in front of it, as the token goes along with every request.
  It trusts the `X-Forwarded-For` and `X-Forwarded-Proto` of that proxy, so that it knows it is
  reached over HTTPS and from whom, from whatever address they come: the queue decides nothing on
  them.

| | |
|---|---|
| `GET /tasks[?status=open]` | the tasks, the oldest first; `open`, `taken` or `done` narrows it |
| `GET /tasks/<id>` | one task |
| `GET /tasks/<id>/images/<name>` | one image of a task written on the pages, by a name the task lists under `images`; 404 for any other name, and for the machine of another developer than the one the task is assigned to or taken by |
| `POST /tasks` | a new task: `title`, and `text`, `key`, `link` where there are some; its repository by `repository`, or by `project`, or by a `key` whose prefix is a project; 201 with it. 200 with the task that has the key already, while it is open or taken. 422 with the projects the server knows, for a project it does not know |
| `POST /tasks/<id>/take` | `{"by": "<who>"}`; 409 with who has it, where someone was faster |
| `POST /tasks/<id>/release` | back to open; with `{"by": "<who>"}` only while it is theirs |
| `POST /tasks/<id>/done` | `{"run_id": "…", "pr_url": "…"}`; with `"by"` only while it is theirs, taken or done by them |
| `DELETE /tasks/<id>[?force=true]` | takes an open or a done task out for good, 200 with it as it was; a taken one only with `force=true`, else 409 with who has it; 404 where there is none |
| `GET /projects` | the projects, each with its `name` and the `repository` it is cloned from |
| `PUT /projects/<name>` | `{"repository": "<clone address>"}`, with the token of the team; 201 with a new project, 200 with a replaced one; 403 with the token of a machine |
| `DELETE /projects/<name>` | with the token of the team; 200 with the project as it was; 404 where there is none |

### Signing in

The server has pages as well, for the people of a team: they sign in with **OpenID Connect**, at
any identity provider that speaks it (Keycloak, Microsoft Entra ID, Okta, GitLab). The server keeps
no passwords, and of a person only what the provider says: their `sub`, their name, and whether
they have the role `cid-admin`, which makes them an admin. The API keeps its token, whoever is
signed in.

| Setting | |
|---|---|
| `CID_OIDC_AUTHORITY` | The address of the provider, such as `https://sso.example.com/realms/cid`. |
| `CID_OIDC_CLIENT_ID` | The client the server is there. It sends the browser back to `/signin-oidc`, and after signing out to `/signout-callback-oidc`. |
| `CID_OIDC_CLIENT_SECRET` | Its secret. |
| `CID_OIDC_ROLES_CLAIM` | The claim the roles of a person are in: `roles` unless set. What Keycloak puts into `realm_access` is read as well. |

Without the first two, the pages say that signing in is not set up, and the API works as before.

**For development** there is a Keycloak with nothing to set up:

```
docker compose -f docker-compose.dev.yml up -d
dotnet run --project src/ConsiderItDone.Queue
```

Then `http://localhost:5080` asks to sign in: as `alex`, an admin, or as `kim`, each with their
name as password. The Keycloak runs in its development mode on `localhost:8180` and imports
`keycloak/realm-cid.dev.json`: the realm `cid`, the client `cid-web`, the role `cid-admin` and the
two users. `dotnet run` takes its settings from `Properties/launchSettings.json`, the token `dev`
among them. None of it is for a real server. The automated tests need no Keycloak: they sign in by
a header of the request (`TestSignIn`).

### Joining a machine

The server has to know which machine is whose: what a developer takes or writes in the browser is
started by their own machine, and only there. `cid login https://cid.example.com` joins a machine,
as `gh auth login` does it:

1. cid asks the server for a code, shows it, and opens the page `/login/device` in the browser.
2. The developer, signed in there, confirms the code. The page names the machine that asks.
3. cid gets a token of its own and keeps it, with the address of the server, as `queue_url` and
   `queue_token` in `~/.consider-it-done/config.json`.

cid never speaks to the identity provider, so this works with any of them. The server keeps only a
hash of the token. A code waits ten minutes to be confirmed. A token is asked for over HTTPS only,
or from a server on the machine itself.

- **One machine per developer.** A login on another machine takes the place of the one before, as
  for a new laptop, and the old token stops working.
- With such a token, the API takes, gives back and marks done **as that developer**, whoever the
  body names, and a task taken so can be given back or marked done by them alone. The token of
  the team works as before.
- `/machine` shows a developer their machine, when it was last seen, and withdraws it; an admin
  sees and withdraws everyone's. A withdrawn token gets 401.
- **Images with a task written on the start page.** The paperclip of the text field opens the
  file chooser, several at once; an image can also be pasted into the field or dropped onto it.
  Each shows under the text with its name, its size and a button that removes it. PNG, JPEG, GIF
  and WebP are taken, up to 10 MB each and 10 for a task; what a file is the server decides by
  its name and its first bytes, and anything else is refused with a sentence. The images are kept
  on the server beside the database (`images/<task id>/` in the data folder), the task lists them
  as `images`, and its card in the queue shows a paperclip with their number. A machine that takes
  the task (`cid take`, Take in Meerkat, the runner) fetches them and starts the run with them as
  `--attach` does in the terminal; where one cannot be fetched, no run starts and the task goes back.
  They go from the server when the task is removed or done. A task that comes in by `POST /tasks`
  has none.
- **Images with a message on the page of a run.** The field under the conversation has the same
  paperclip, and takes a pasted or dropped image as well. The message goes to your machine with
  the names of its images, not with the images: the runner fetches each from the server
  (`GET /messages/<id>/images/<name>`, for the token of your machine alone), so that a message
  stays far under the 4 MB the connection takes. It keeps them with the attachments of the run,
  where the agents may read, and tells the agent at work where they are. Once the machine has
  answered, the server holds nothing of the message any more. Where an image cannot be fetched,
  nothing is said to the run, and the page says which. The conversation names the images of a
  message; it does not show them, as they are on your machine and not on the server.
- **What a run changed, beside its conversation.** The page of a run has a column "Changes": the
  diff of the run against the commit it started from, what is not committed yet and the files git
  does not know yet included. The code is on your machine, so the runner reads it from git (the
  worktree of the run, or its branch once the worktree is gone) and sends it, only for a run whose
  page is open, only when it changed, and looking at most every 5 seconds while the run works.
  Each file folds, the first ten are open; lines carry their old and new numbers and `+` or `−`
  in front. A file over 200 KB or 2,000 lines and a binary one come with their numbers and a
  sentence instead of their lines, and so do the files after 1.5 MB in all. The server keeps the
  newest diff in memory with the runner's connection alone: it is not written down, and gone when
  the runner is. From 1,200 px the column stands beside the conversation, its width is dragged
  (or moved with the arrow keys) and kept in the browser, and the button "Changes" in the head
  folds it away; narrower, the button switches between the two. A runner older than this sends
  no diff, and the column says to install cid anew.
- **The tab counts what needs you.** On every page with the list of runs the title of the tab
  starts with the number of runs that need their developer, as the bell has it: `(1) cid`,
  `(3) Fix the login · cid`, `(99+)` above 99, and no brackets with none. It follows while the
  tab is in the background.
- **Notifications of the browser**, for who wants them: `/machine` has a switch "Tell me when a
  run needs me", off by default. Turning it on asks the browser for its permission, then and never
  by itself; a browser that refuses leaves the switch off and the page says where to allow it
  again. With it on, a run that comes to need you gives one notification with its key and title
  and what it needs, and a click on it opens the run. None comes for what waited already when the
  page was opened, and none while you look at the page. The switch is kept by the browser
  (`cid.notify` in its storage), so it is a matter of the device and nothing of it goes to the
  server. **A notification comes only while a tab of the pages is open**, in the background or in
  another window: with every tab closed nothing tells you.
- `/statistics` shows a developer what their runs came to over 7, 30 or 90 days, in three views:
  the runs and how many needed no correction after their end, the findings of the review by kind,
  and the faults of mutation testing the tests noticed at first, each with a line for every day,
  and below them the totals. The start page shows the same for this week, from its Monday on:
  the runs, the lines their changes added and removed, the share without a correction, and the
  findings. They are the figures of `cid stats`, which the runner of a machine tells the server for
  each run that ended done: numbers only, nothing of the task or the code. The server keeps them,
  so a run still counts when its folder is gone from the machine. A run counts on the day it began
  (UTC), and only once a machine with cid at least as new as the server reported it; the runner
  tells its 60 newest runs, so older ones are not in it. Runs that failed, were aborted or are
  still at work are in no figure, as in `cid stats`.

| | |
|---|---|
| `POST /login/start` | `{"machine": "<its name>"}`, without a token; answers with `device_code`, `user_code`, `verification_uri` and for how long they are good |
| `POST /login/token` | `{"device_code": "…"}`; 202 while nobody confirmed the code, 200 with the `token` once, 410 where the login is gone |

### Taking a task in the browser, and the runner

The work stays on the machines of the developers, with their clones and their agents. The server
never calls a machine: `cid runner` on it opens one connection to the server and keeps it open,
and nothing listens on the machine.

```
cid login https://cid.example.com    # once
cid repos add ~/code/shop            # the clones the runner serves; cid repos lists them
cid runner                           # runs until stopped with Ctrl+C
```

- **Assigned.** `POST /tasks/<id>/assign` assigns an open task to the developer of the token, and
  to nobody else: there is no way to name another, and the token of the team is refused. The task
  is `assigned`, between open and taken, and `POST /tasks/<id>/unassign` withdraws that until a
  machine took it. `GET /tasks?mine=true` lists only what is the developer's.
- **Started.** The server tells the runner of that developer at once, or when it connects next.
  The runner takes the task the atomic way, so that only one machine gets it, finds the clone by
  the address of its remote, and starts the run, from the newest state of the main branch. A task
  of a repository it does not serve stays assigned. `cid take` without a name offers what is
  assigned to its developer first, for those who work at a terminal.
- **Steered.** What a run asks (the questions of the analyst, the plan, an escalation, the
  publish, leave for a tool, a rule) goes to the server with all that is needed to answer it, and
  the answer comes back from there. So do a message to the run, Abort, Resume, Start anew, Resolve
  conflicts and Publish. With the server gone, a run that waits keeps waiting, and the runner
  connects again by itself and says everything anew.
- **Shown.** The runner tells the server the newest runs of the repositories it serves, also
  those of a terminal or of Meerkat, which stay to be answered where they run, and the
  conversation of a run once someone looks at it. The server keeps this in memory only.

What a server can make a machine do is little, on purpose: the runner starts a run only for a
task the queue has assigned to its own developer, in a repository it was told to serve, and it
runs nothing the server sends as a command. What agents may do without asking (`approve_all`,
`implementer_allowed_tools`) stays in the configuration of the machine; the server answers one
question at a time. One runner per developer: a second takes the place of the first.

### The pages

Signed in, a developer works at `/` as on the page of Meerkat, with its looks, its words and its
icons, in the dark and in the light:

- **What should be done?** A task written by hand, for one of the repositories of one's machine.
  It goes into the queue as any other, assigned to whoever wrote it, and their runner starts it.
  Ctrl+Enter sends.
- **In the queue.** The tasks of the repositories one's runner serves, and of no other: each with
  its key, its text to read before it is taken, its link, and **Take**, which assigns it to
  oneself. A task someone else has says who; one that waits for one's machine can be given back.
- **Your runs**, at the left: at the top those that need you, then those at work, then those that
  ended, each with where it stands; a search finds one by its key, its task or its branch. The dot
  at the foot is green while one's machine is connected.
- **On a phone**, or any screen of 860 px and less, a bar at the top takes the place of the list,
  and the page has the rest of the screen: its button at the left opens the list over the page,
  the bell counts the runs that need you and lists them under **Notifications**, and your initials
  open your name, whether your machine is connected, and the way to it and to signing out. What
  is open closes with Escape, with a tap beside it, or by picking a run.
- **A run**, at `/runs/<id>`: its head with the branch, the time and the pull request, the line
  of its stages with how often each ran and what it found, and its conversation, fetched from the
  machine when the page is opened. As in Meerkat, what the agents wrote down on the way stands
  where it happened: their decisions and where they left the plan, their notes and the findings of
  the review folded to a line. A run that ended closes with a card: what came out, and what was
  left open, each point with **Do it**, which asks the run for it.

- **Answering and steering a run**, on its page, for the runs the runner of one's machine has:
  the questions of an agent (an option, or one's own words), the plan (approve, ask for changes,
  abort, with the details for the implementer folded), findings left open, the publish, leave for
  a step (once, for the run, or refused with the reason), a rule. Below the conversation: a
  message to the agent at work, Abort, and for a run that ended Resume, Start anew, Resolve conflicts
  or Push and open pull request; a message to a run that is done takes it up again. Every answer
  goes to one's own machine, and what it says is wrong is shown. A run at a terminal or in
  Meerkat is shown, and answered where it works.

The pages are drawn anew as the runner tells and as the queue changes; nothing has to be loaded
again. Where no machine is connected, the start says how to connect one.

### Backing it up

`cid-queue.db` is all there is to back up. While the queue runs, let SQLite copy it, which copies
the file whole and, told so with `.timeout`, waits up to ten seconds for a change being written:

```
sqlite3 -cmd ".timeout 10000" <folder>/cid-queue.db ".backup '<backup>/cid-queue.db'"
```

Otherwise stop the queue and copy the file. Never copy it as a file while the queue runs: a change
written at that moment leaves a copy that is neither the one before nor the one after. To restore
it, stop the queue, put the file back, delete a `cid-queue.db-journal` beside it should one be
left from a change that was cut off, and start the queue again.

A folder of an earlier queue, which kept one JSON file per task, is taken over at the first start:
the tasks go into the file with their status, who took them and their pull requests, and their
JSON files are moved to `json-imported` in the folder. That folder can go once the tasks are seen in
`GET /tasks`. A JSON file that is no task stays where it is, and the log says so at every start.

### Putting a task there

`POST /tasks` is the one way in. Its body names the repository by its clone address, a title, and
what is to be done:

```
curl -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"repository": "https://github.com/team/shop.git", "title": "Add a dark theme", "text": "To the settings page."}' \
  https://queue.example.com/tasks
```

`key` and `link` are for a task that comes from somewhere: a key such as `SHOP-123` stands before
the title in the task a run gets, and so in the name of its branch, and the link follows the text.
Which tasks go to the queue, and when, is up to whatever sends them; an issue tracker's rule that
sends a web request on an issue moved to a status does, with the issue's fields put into that
body. A tool that cannot set a header can bring the token as `?token=<token>` in the address
instead; keep that address out of the access log of the proxy.

A sender does not have to know the clone address. The server keeps the **projects** of the team,
each with the address its repository is cloned from. An admin adds one with the token of the team:

```
curl -X PUT -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"repository": "https://github.com/team/shop.git"}' \
  https://queue.example.com/projects/SHOP
```

A task may then name `"project": "SHOP"` instead of `repository`. It may also name neither: the
prefix of its key picks the project, so `SHOP-123` goes to the repository of `SHOP`, and
`MY-APP-7` to the one of `MY-APP`. So one rule of an issue tracker does for every project. In
Jira, its web request sends this body:

```
{"key": "{{issue.key}}", "title": "{{issue.summary.jsonEncode}}", "text": "{{issue.description.jsonEncode}}", "link": "{{issue.url}}"}
```

The name of a project is what stands before the number in its keys: letters, digits, hyphens and
underscores, compared ignoring case. A `repository` in the body wins over the prefix of the key,
so a sender that names the address works as before; a body with both `repository` and `project`
is refused with 400. A project the server does not know is answered with 422: the `error` names
the projects it knows, and `projects` lists them for a tool to read. `PUT` on a name that is
there replaces its address, and `DELETE /projects/SHOP` removes it. A task keeps the address it
came in with: a project that is changed or removed later moves no task that is in the queue
already. An issue that is sent again after its project got another address therefore comes in as
a new task at the new address, beside the one at the old address that is still open or taken:
remove that one with `DELETE /tasks/<id>`, best before you change the project. The token of a
developer's machine reads the projects with `GET /projects` and changes none. For now they are
edited through the API only; a page in CID Web comes later.

One task per key: while a task of the same repository has the key and is open or taken, a POST of
it makes no second one, so an issue moved to that status twice is in the queue once. The key is
compared ignoring case, and the repository as cid compares clones, so its HTTPS and its SSH address
are one; another repository may have a key of the same name. The answer is then 200, with the task
there is as it is: what the second POST says does not change it. Once that task is done, the key
comes in as a new task again, as for an issue that was opened again. A POST without a key is always
a task of its own.

The answer, 201 for a new task and 200 for the one there was, is the task with its `id`. A sender
that may want to take its task back later keeps that id, as a task is removed by its id: a Jira
rule, for one, puts `{{webResponse.body.id}}` into a property of the issue, and a later rule for an
issue that leaves the status sends `DELETE /tasks/<id>` with it.

### Taking a task

Set `queue_url` and `queue_token` in your `~/.consider-it-done/config.json`, or "Queue address" and
"Queue token" in the settings of the widget in Meerkat, which writes the same. A task is for the
clones whose remote (`remote`, `origin` unless you set another) has its address; the HTTPS and the
SSH address of one repository count as one.

- `cid queue` lists the tasks for the repository of the current folder, with who has them and
  their pull requests; outside a repository, all of them.
- `cid take` shows the oldest open task for this repository and asks whether to work it;
  `cid take SHOP-123` means that one, by its key or by any part of its id. Then it asks where the
  run begins as `cid "<task>"` does (`--here` and `--from` work as there), takes the task, and
  starts the run. Taken by someone else meanwhile, it says by whom and starts nothing.
- `cid queue remove SHOP-123` takes a task out of the queue for good, such as one sent by mistake,
  found by its key or by any part of its id; within a repository, its own task of that key is
  meant, and of a key done before, the task still in work. A part of an id that several tasks have
  names none of them: it lists them with their ids. An open or a done task goes without a
  question. One that someone has is only removed after asking, since a run of theirs may be
  working on it: that run keeps its work, and says at its end that the task is no longer in the
  queue.
- In Meerkat the open tasks for the repositories of the settings are below the runs, under "In the
  queue". Take takes one and starts its run, which joins the list. The menu behind the dots of a
  task removes it from the queue, after asking.

The queue names you by `git config user.name` of the repository, or else by your user name on the
system. A run gets `# KEY: title`, the text and the link as its task, so the key is in the name of
its branch as well.

A task whose developer is gone, or one that should be worked once more, goes back to open with
`POST /tasks/<id>/release` and no body. The queue does not notice by itself that someone stopped
working on a task. One that nobody should work, such as one sent by mistake or whose issue went
back, is taken out for good with `cid queue remove` or `DELETE /tasks/<id>`; nothing brings it
back but a backup of `cid-queue.db`.

## The journal

Everything a human should know about how the result came to be is kept in a journal:
questions and your answers, assumptions, decisions, deviations from the plan, every review
finding and whether it was fixed or rejected, what the implementer tried in the worktree and
what it saw, and what you decided on the way. The pipeline writes it from the structured
results of the agents, so it does not depend on an agent remembering to. `cid show` prints it;
the reporter builds the pull request from it.

## How often a run is corrected

Whether the agents check their work well enough shows in how often you still find something
after they said done. `cid stats` shows it for the runs of the repository of the current
folder that were started in the last 30 days and ended done; outside a repository, for all
runs. Above all it says how many needed no correction, such as "8 of 10 runs needed no
correction in the last 30 days".

What you write to a run in Meerkat after its end, while no agent of it is at work, becomes a
request to the implementer, which also says what it was: a
**correction**, where it fixes what the run did wrong or adds what the task, the requirements or
the plan asked for and the run left out, or a **wish**, where it asks for more than was agreed,
changes your mind, or asks a question that turns up nothing wrong. It decides by what the run
owed, not by how you put it, and where in doubt it is a correction. The journal keeps which it
was, on your machine: the details of the pull request leave it out. Only corrections count
against a run. What you write while a run works, or when it asks
whether to push, is no correction. What you write after the end while an agent of that round
is at work, that agent reads as it works, as in any run; it becomes no request, and nobody says
what it was.

Runs from before this, runs whose implementer was not asked (as with your own copy of the
`requests` prompt), and runs where an agent at work read what you wrote after the end cannot
tell a correction from a wish. Where such a run had something written to it after its end, it
is left out of the share, and `cid stats` says how many were; one that was corrected all the
same counts as corrected. A run with nothing written after its end counts as one that needed no
correction. Runs that failed, were aborted or interrupted, or are at work count in nothing, and
are named as a number.

For the 30 days and each week since Monday, a table shows the runs, how many needed no
correction, the corrections, the changes you asked for to the plan, the review rounds, the
findings by severity, the faults mutation testing tried and how many the tests noticed (where
an agent only estimated that, it says how many), and the steps of "Retest required" left for a
person. Those come from `retest_steps` in `run.json`, which a run writes once the agents try
"Retest required" themselves (#28); cid counts it from the steps the reporter returns. A run
without it has no figure there, rather than none, and the table says how many runs the sum
covers. Below the table the corrected runs are named,
for `cid show`. Everything is read from `~/.consider-it-done/runs` on your machine, and nothing
is sent anywhere.

## Install

Needs the [.NET SDK](https://dotnet.microsoft.com/download) 10 or newer, git, Claude Code
(signed in), and `gh` for opening pull requests, or `glab` for merge requests on GitLab. For a
GitLab server of your own, sign `glab` in for it (`glab auth login --hostname gitlab.example.com`)
and name the server in `gitlab_hosts` (see [Configuration](#configuration)). Without them, or where the remote is neither on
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
| `cid stats` | how many runs of this repository still needed a [correction](#how-often-a-run-is-corrected) after their end, in the last 30 days and week by week |
| `cid queue` | the tasks of the [queue](#the-queue) for the repository of the current folder |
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

Nothing is written into your repository except the branch. On it, a [rule](#rules) you keep goes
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

## Configuration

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
blocking finding of a round of its own, the fix is reviewed, and the suite runs again. The same
command tests what came in on the main branch without a conflict: the implementer is asked only
where there are conflicts or the suite fails on the two together. Without `test_command`, the
implementer runs the whole suite in every round, and after every catch-up.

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

`queue_url` and `queue_token` name the [queue](#the-queue) you take tasks from. Like
`approve_all`, only your own `config.json` can set them: in the `.cid.json` of a repository they
are ignored, as a repository is not to have your token sent where it likes. The token is kept there
in plain text, as the rest of the file is.

### What an agent may do without asking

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

### GitLab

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

Everything said here of pull requests holds for merge requests on GitLab: opened on your word,
brought up to date by `cid update` and by what you ask after the end, watched by Meerkat for
conflicts once a minute. Meerkat calls them "MR !12" and offers "Open MR". Two things differ:
the pictures the agents looked at are named in a merge request and not shown, and Meerkat looks
at the 100 newest open merge requests of a project.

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

The instructions of the agents are in [`src/ConsiderItDone.Core/Prompts`](src/ConsiderItDone.Core/Prompts).
To change one, copy it to `.cid/prompts/` in a repository or to `~/.consider-it-done/prompts/`.
In your own text of the implementation, the review, `review-fixes` or `review-merge`, `{{rules}}` stands where the
[rules](#rules) go, and in that of `requests`, `{{lesson}}` where the implementer is asked for the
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

## What to know

- The implementer has to build and test, so it runs commands: those your Claude Code settings
  allow, and those you allow when it asks. It also starts servers and runs the program to try
  the change, in temporary folders and on free ports; those commands ask leave like any other,
  and run unasked where your Claude Code settings, `implementer_allowed_tools` or `approve_all`
  allow them. It works in a worktree, but that is a convention and not a sandbox.
- What a run costs is mostly context that is read again with every step an agent takes. The
  implementer therefore gets a short list of tools (`implementer_tools`; an empty list gives
  it all of Claude Code's, at about twice the context per step), the analyst hands it the
  files to start from, and the reporter writes from the journal instead of reading the
  change. For the same reason the analyst and the reporter run on smaller models unless you say otherwise.
- A run starts from a commit. Uncommitted changes in your checkout are not part of it, and in
  Meerkat neither are commits you have not pushed: the agents work on what the remote has.
- Runs side by side are worth most where their tasks lie in different parts of the code.
  Several tasks in the same files are best worked one after the other: catching up resolves
  each conflict, but every one of them is a decision the implementer makes alone.
- When the analyst finds that a task should not be worked at all, such as one that builds on
  code the checkout lacks, it says so next to its plan. Abort then; approving has the
  implementer do what little the plan still holds.
- A run that was interrupted, because the program that worked it ended, and a run that failed are
  taken up again where they stopped, as the same run: with Resume in Meerkat, or with
  `cid resume`. What was agreed and committed stays, and the step that was cut off or failed is
  done again; the analyst and the implementer go on in their sessions, and a question that waited
  for you is asked again. A run that was aborted stays ended; Start anew starts its task anew.
- A run that runs into the usage limit of your plan does not fail: it waits until the limit
  starts anew, a minute past the time Claude Code gave, and goes on by itself where it stopped,
  the implementer in its session. Its clock stands still meanwhile, and the journal keeps when it
  stopped and went on. Other runs learn of it from `usage.json` and wait without asking their
  agent; extra credit that takes over is no limit, and the run works on. A run whose program
  ended while it waited is taken up by Meerkat when it starts, or by `cid resume`, and waits on.
  In Meerkat, Continue now lets it go on at once, as after you changed your plan; refused again,
  it waits again.
- A task of the queue is text from anyone who can post to it, or write what a tool posts there,
  such as an issue, and the agents read it as their task. The questions and the plan stay with you,
  and `cid take` shows the task before anything starts; but with `approve_all` on, the commands an
  agent takes from it are allowed without asking. Read what you take.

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

- **The field for a task** takes Enter as a new line, as a task is often a whole issue; Ctrl+Enter
  (Cmd+Enter on a Mac) sends it. Images, such as mockups, come with the task: chosen with the
  paperclip next to the repository, dropped on the field, or pasted into it as a screenshot. Each
  stands below the text as a chip with a small picture of it, and × takes it away again; what is
  no PNG, JPEG, GIF or WebP is refused. A task still needs words. The page shows the images with
  the task that opens the conversation of the run, and a click opens one. The agents look at them
  in the folder of the run; they are not put into the repository. Start anew takes them along.
- **The list** is below the field, as a list of chats. Runs work side by side, so a task can be
  sent while others work. At the top, tinted, is what needs you: a run that waits for an answer,
  with the question and how many there are; one that was interrupted, with Resume and Abort, until
  it is resumed or aborted; one whose pull request has conflicts with what was merged since, with
  Resolve conflicts, until they are resolved; and one that ended, done or failed, while you were
  not looking, until you have opened it once, with Resume beside Start anew where it failed. Below are
  the runs at work, each with what its agent does right now; one that waits for the usage limit
  of your plan is among them, with when it goes on, since it goes on by itself. Where the runs work in more than one repository, those
  at work are grouped by their repository, under its name, the one whose run spoke last first;
  what needs you stays together at the top, and each of its runs names its repository. With one
  repository the list has no such names. A search narrows it. What ended and was looked at is in
  a menu behind the clock next to the heading, the newest first, each with its last word; a run
  that was aborted is shown in neither. At the top of that menu a line says how many runs of
  every repository needed no [correction](#how-often-a-run-is-corrected) after their end in the
  last 30 days, read when the menu opens. No run is brought into view by itself, not even one just
  started: sent from the field, it joins the list, and the field is empty for the next task;
  started from a run in view ("Start anew", or a point it left open), the page goes back to the list
  once it is set up. A click on a run opens it, and the arrow at its head leads back.
- **The page** shows one run at a time. A run is a conversation: at the head its task, how it
  stands and its stages in a line; below, each agent in a bubble of its own with what it said and
  handed on, and what is at work right now. What they write is shown as they mean it: lists,
  code in its own font, and a long text folded to its beginning until you open it. Questions of the analyst and the implementer, the
  plan, findings that stay, the pull request and each step an agent needs your leave for wait at
  the end of it, as cards with their answers. The field at the bottom answers them in your own
  words; while an agent works it reaches that agent at its next step; and once the run is done it
  takes it up again: the implementer does what you ask, and where that changes code the review
  and the report follow again and an open pull request gets the new commits. Where it fixed a
  fault you found, a card asks whether to keep the lesson in it as a [rule](#rules) for the
  repository, in a field where you can change its words first; what you write meanwhile is done
  once you have decided. The conversation is
  the history of the run: what the agents wrote down stands where it happened. Decisions stand out,
  yours and theirs, such as where the implementer left the plan or why it did not fix a finding;
  a step you allowed an agent or refused it is none: it stands as a line between the bubbles;
  assumptions and what the review found are folded to a line each; the text of the pull request
  is below the words of the reporter, to be copied as Markdown. Filters narrow it to the decisions
  or to what is left open. The last card says how the run ended, with the way to the pull request
  and what is left open, each point with the way to it: a round of its own for a run that is done,
  a new run for one that is not. Other runs that wait for an answer are named above the one in view.
- **The usage** of your Claude plan is a pill left of the clock: a small bar, how much of the
  current session is left, and when it starts anew ("18% · 42m"). The session is the five hours
  that `/usage` in Claude Code calls "Current session". A click opens the session and the week, each
  with what is left as a bar and when it resets, and when the numbers came in. Each bar takes its
  color from what is left: green above 80 %, blue from 40 % to 80 %, orange below 40 %, red below
  20 %. Claude Code reports the numbers, as percentages and not as tokens, with the steps of the
  agents of any run, at a terminal or in Meerkat, and the page follows within seconds. Between runs
  the last report stands; a window whose time is up counts as started anew. Before the first report,
  or where Claude Code is signed in by API key and the plan has no limits, there is no pill.
- **The repository** chosen in the field stays chosen when Meerkat starts again.
- **The settings** name the repositories runs may work in. "Edit" opens what holds for the runs
  in one: the language, and mutation testing with the commands for it. "Save" writes it to the
  `.cid.json` of the repository, which `cid` at a terminal reads as well. "Approve all" lets cid
  allow whatever the agents ask leave for, for every run (see the configuration). "Queue address"
  and "Queue token" name the queue of your team, in your own configuration as well.
- **The queue**, where one is set, is below the list: "In the queue" holds the open tasks for the
  repositories of the settings, each with the first line of its text and its link, where it has
  one. It is asked when Meerkat starts and every half minute while you look at the page. Take takes
  a task and starts its run, which joins the list like any other and is not brought into view;
  nothing is taken without it. Where someone else was a moment faster, it says who has the task. A
  task that should not be worked is taken out of the queue from the menu behind its dots: "Remove
  from the queue …" asks first, and Remove takes it out for good, Keep leaves it. A line says so
  where the queue cannot be reached.
- **The status bar** shows a run at work, and turns yellow with a card when one waits for you.
  A run that fails gets a red card until you have looked at it. A pull request with conflicts gets
  a yellow card until they are resolved.
- **The menu of a note** gets an entry per repository: the note becomes the task, and the widget
  opens on the list, where the run joins the others.
- **Runs started at a terminal** show up too, with their pipeline and journal. They are answered
  in their terminal; Meerkat says that they wait.

A run started in Meerkat is worked inside Meerkat: exiting Meerkat interrupts it, and Resume takes
it up again where it stopped.

## Layout

- `src/ConsiderItDone.Core`: the pipeline, without any user interface. A surface implements
  `IRunInteraction` to answer the points where a run needs its user.
- `src/ConsiderItDone.Cli`: the terminal surface.
- `src/ConsiderItDone.Meerkat`: the surface in Meerkat.
- `src/ConsiderItDone.Queue`: the [queue](#the-queue), a server of its own on ASP.NET Core that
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
  call it with curl as [above](#putting-a-task-there), with the token and without it, which it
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
From main it publishes the image for amd64 and arm64 as `ghcr.io/dominique-boerner/cid-queue:latest`,
and as `sha-` with the first seven characters of the commit, which the image names as its version
as well.

Pushing a tag `v<version>`, with the
version `src/ConsiderItDone.Meerkat/ConsiderItDone.Meerkat.csproj` states, publishes the plugin
as a release: `ConsiderItDone.Meerkat.zip`, with what an entry in the registry of Meerkat has
to name for it.
