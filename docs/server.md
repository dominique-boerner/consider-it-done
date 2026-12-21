# The queue

For admins who run the CID server of a team: what the queue is, how to start it with Caddy and Keycloak or without them, how people sign in, the projects of the team, telling whoever sent a task, how to back it up, and its API.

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
and what came of it. Whoever put a task there asks it with `GET /tasks/<id>`, or is told: when a
task is taken, given back or done, the queue calls the addresses its configuration names, such as
a rule in Jira or a workflow on GitHub. See [Telling whoever sent a task](#telling-whoever-sent-a-task).

## Starting it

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
  SQLite database with the tasks, the machines of the developers, the projects of the team and who
  joined which of them.
  Without it the folder is `cid-queue` in the local application data of the user it runs as
  (`~/.local/share/cid-queue` on Linux). In the image it is `/data`, a volume.
- `--urls` or `ASPNETCORE_URLS` say where it listens; the image listens on 8080. It speaks plain
  HTTP: put a reverse proxy with HTTPS in front of it, as the token goes along with every request.
  It trusts the `X-Forwarded-For` and `X-Forwarded-Proto` of that proxy, so that it knows it is
  reached over HTTPS and from whom, from whatever address they come: the queue decides nothing on
  them.
- `CID_QUEUE_WEBHOOKS` names the addresses the queue tells when a task is taken, given back or
  done, each followed by the headers it is sent with; `CID_QUEUE_WEBHOOK_SECRET` is the key the
  calls are signed with. Without them the queue tells nobody. See
  [Telling whoever sent a task](#telling-whoever-sent-a-task).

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
| `GET /me/projects` | the names of the projects a developer joined on the page of the projects, such as `["SHOP","WEB"]`: for the token of their machine, or for whoever is signed in on the pages; 403 with the token of the team, 401 with no token and nobody signed in, or with a token the queue does not know |

## Signing in

The server has pages as well, for the people of a team: they sign in with **OpenID Connect**, at
any identity provider that speaks it (Keycloak, Microsoft Entra ID, Okta, GitLab). The server keeps
no passwords, and of a person only what the provider says: their `sub`, their name, and whether
they have the role `cid-admin`, which makes them an admin. The API keeps its token, whoever is
signed in, with one exception: `GET /me/projects` answers for whoever is signed in as well, as it
says what that person joined.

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

## The projects

The server keeps the projects of the team: for each a name, as an issue tracker writes it before
the number of its keys, such as `SHOP`, and the address its repository is cloned from. With them a
sender of tasks names the project, or only a key such as `SHOP-123`, and not the clone address:
see [Putting a task there](web.md#putting-a-task-there).

Everyone who is signed in sees them on the page `/all-projects`, which the link **Projects** of
the frame leads to, and joins there the ones they work on with **Join** in the row, or leaves one
with **Leave**: their start page then lists the tasks of those projects and of repositories that
belong to no project (see [The pages](web.md#the-pages)). The server keeps who joined what by the
`sub` of their sign-in. An admin, who has the role `cid-admin`, keeps the projects up there:

- **Add a project**, below the list: its name and its clone address.
- **Change**, in the row of a project: its address becomes a field, with **Save** and **Cancel**.
  The name is not changed there, as it is the key of its tasks: to rename a project, remove it and
  add it under the new name.
- **Remove**, in the row: the row asks first, and removes the project only then. Who joined it
  joined it no longer, also where the project is added again later; the same holds for
  `DELETE /projects/<name>`.

Through the API it works as before, with the token of the team: `PUT /projects/<name>` adds a
project or replaces the one of that name, and `DELETE /projects/<name>` removes it. The page and
the API refuse the same names and addresses, with the same sentences. They differ in one thing:
the page does not replace a project. A name that is there already is refused where a project is
added, and its address is changed in its row.

A task keeps the address it came in with: changing or removing a project moves no task that is in
the queue already. What the API changes shows on the page when it is loaded the next time.

## Telling whoever sent a task

The queue tells the addresses of `CID_QUEUE_WEBHOOKS` what became of a task, with a POST to each:

- **taken**: the machine of a developer took it, and its run began. A task only assigned in the
  browser is not told, and neither is an assignment that is withdrawn.
- **released**: a task that was taken or done is open again.
- **done**: it was marked done; again each time, as when a run published later says it once more
  with its pull request.

A change that is refused tells nothing, and neither does a new task or one that is removed. The
queue knows nothing of who receives it: every address gets every event, also of tasks that came
from elsewhere, and what it makes of it is up to its own rules. The queue keeps no credentials of
any tracker.

**The setting** is a list of addresses, each followed by the headers it is sent with, as
`Name=value`. The parts are separated by spaces or line breaks. A space in a value is written
`%20`, and a `%` as `%25`; an `=` in a value stays as it is. A value holds visible ASCII and spaces
alone, as HTTP sends nothing else in a header. In `.env`, beside the other settings, the list goes
in double quotes:

```
CID_QUEUE_WEBHOOKS="https://hooks.example.com/<secret> https://jira.example.com/hook X-Automation-Webhook-Token=<secret> https://api.github.com/repos/<owner>/<repo>/dispatches Authorization=Bearer%20<token>"
CID_QUEUE_WEBHOOK_SECRET=<a long random key, such as one from openssl rand -hex 32>
```

Only `http://` and `https://` addresses are called. A user and password before the host, as in
`https://user:password@…`, are refused: send them as an `Authorization` header after the address.
A part the queue cannot read keeps it from starting, as a missing token does, and it says which
part by its position, such as "The 3. part of CID_QUEUE_WEBHOOKS", never by its text, which may
hold a secret. Where the queue does tell, its log says at the start whom, by their hosts, and
whether the calls are signed.

**The body** has the shape GitHub's `repository_dispatch` asks for, so that the queue can call
GitHub directly:

```json
{
  "event_type": "cid-done",
  "client_payload": {
    "event": "done",
    "at": "2026-12-21T15:04:05.1234567+00:00",
    "delivery": "5117e661cc864a6191e5be3d179946e6",
    "task": {
      "id": "3f2a9c1b7d4e",
      "key": "SHOP-123",
      "link": "https://jira.example.com/browse/SHOP-123",
      "repository": "https://github.com/team/shop.git",
      "title": "Pay by invoice"
    },
    "taken_by": "Alex Example",
    "run_id": "20261221-1500-pay-by-invoice",
    "pr_url": "https://github.com/team/shop/pull/7"
  }
}
```

`event` is `taken`, `released` or `done`, and `event_type` the same with `cid-` before it. `at` is
when it happened, in UTC, and `delivery` the id of the call, as in `X-Cid-Delivery`. The task
is named by the fields of `GET /tasks/<id>`; `key` is empty and `link` null where the sender gave
none. `taken_by` is who had the task: for one given back, who had it until then. `run_id` and
`pr_url` are known once it is done, and null before, as a machine takes a task before its run
exists; `pr_url` is null as well for a run that opened no pull request.

**The headers** the queue sets itself, which an entry cannot name:

| Header | |
|---|---|
| `Content-Type` | `application/json; charset=utf-8` |
| `X-Cid-Event` | `taken`, `released` or `done` |
| `X-Cid-Delivery` | an id of the call, the same on every try of it, as `delivery` in the body |
| `X-Cid-Signature` | `sha256=<hex>`, the HMAC-SHA256 of the body with `CID_QUEUE_WEBHOOK_SECRET`; not there without one |

`Content-Length`, `Host` and `Transfer-Encoding` are not named either. A `User-Agent` of
`cid-queue/<version>` goes along unless the entry names another, as GitHub refuses a request
without one.

**Checking the signature**, for a receiver that wants to know where the call came from: compute
the HMAC over the body exactly as it came, before it is read as JSON, and compare it with what
follows `sha256=`, in constant time where the language has a way to:

```
openssl dgst -sha256 -hmac "$CID_QUEUE_WEBHOOK_SECRET" body.json
```

Without `CID_QUEUE_WEBHOOK_SECRET` the calls go out unsigned, and the log says so at the start. An
address can carry a secret of the receiver as well, in its path, its query or a header, as Jira's
does.

**What fails.** A call that is not answered with 2xx within 10 seconds failed; a redirect counts as
failed too, and is not followed, since the headers of the address would go along to wherever it
points. It is tried again after 10 seconds, a minute and five minutes, with the same body and
`X-Cid-Delivery`. After the fourth try the log says so, naming the receiver by its scheme, host and
port, and never its path, its query or its headers:

```
https://jira.example.com could not be told that SHOP-123 was done, after 4 tries: it answered 500
```

A call that fails never changes the task, and no request of the queue waits for one: the calls go
out in the background, in the order the changes were made for each receiver, and one that is down
holds up only itself. Up to 1000 calls wait for a receiver; beyond that the oldest is dropped, with
a line in the log. They wait in memory only: a restart drops what was not told yet. A call of more
than 64 KB, as of a task with a title of that length, is told to nobody, with a line in the log.

**A call can come more than once.** Where a receiver took a call but its answer came too late, or
the connection broke after the body went out, the queue counts the try as failed and sends the
same call again. `delivery` in the body, and `X-Cid-Delivery`, are the same on every try of one
call and differ between calls: a receiver that must act once keeps those it has had. Calls to
different receivers, and the runs a receiver starts for them, are in no order among themselves:
`at` says when each event happened.

**Why the configuration alone.** The addresses and their headers come from the setting of the
server, and from no task: otherwise whoever sends a task could make the server call any address in
its network, such as an admin interface or the metadata of a cloud, with any header. The `link` of
a task goes along in the body, and is never called.

### Jira

An automation rule moves the ticket to **In Review** and comments the link to the pull request:

1. In the project settings of Jira, under **Automation**, create a rule with the trigger
   **Incoming webhook**. Under its issues, choose **Issues provided by running the following JQL
   search**, with `key = {{webhookData.client_payload.task.key}}`.
2. Add the condition **Advanced compare condition**: `{{webhookData.client_payload.event}}` equals
   `done`.
3. Add the action **Transition issue** to **In Review**, and the action **Comment on issue** with
   `The pull request: {{webhookData.client_payload.pr_url}}`.
4. Turn the rule on, and take its webhook URL and its secret into the setting. Jira Cloud wants the
   secret in a header: `<webhook URL> X-Automation-Webhook-Token=<secret>`. For Jira Data Center,
   and for hooks of Jira Cloud made before, the URL alone holds the secret: `<webhook URL>`.

A task that came from elsewhere, whose key Jira does not know, finds no issue, and the rule does
nothing.

### GitHub

A workflow on `repository_dispatch` comments on the issue the task came from. The address is the
API of the repository, with a fine-grained token that has **Contents: read and write** on that
repository:

```
https://api.github.com/repos/<owner>/<repo>/dispatches Authorization=Bearer%20<token>
```

GitHub answers 204 and starts every workflow of the repository that listens to the event. This
repository has one, [`.github/workflows/queue-events.yml`](../.github/workflows/queue-events.yml),
to copy: it comments who took an issue, that it was given back, and the pull request it is done
with, each with the time of its event, as runs started close together may comment in the other
order. A call that comes again is commented once: the comment keeps its `delivery` out of sight.
It acts only where the link of the task is an issue of its own repository, so the events of other
tasks pass by.

## Backing it up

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
