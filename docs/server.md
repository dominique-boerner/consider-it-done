# The queue

For admins who run the CID server of a team: what the queue is, how to start it with Caddy and Keycloak or without them, how people sign in, the projects of the team, how to back it up, and its API.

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
