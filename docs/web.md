# Working with the queue

For developers whose team has a CID server: joining a machine, taking and steering tasks in the browser with the runner, the pages, putting a task into the queue, and taking one at the terminal or in Meerkat. What the queue is, and how it is run, is in [The queue](server.md).

## Joining a machine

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

## Taking a task in the browser, and the runner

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

## The pages

Signed in, a developer works at `/` as on the page of Meerkat, with its looks, its words and its
icons, in the dark and in the light:

- **What should be done?** A task written by hand, for one of the repositories of one's machine.
  It goes into the queue as any other, assigned to whoever wrote it, and their runner starts it.
  Ctrl+Enter sends.
- **In the queue.** The tasks of the repositories one's runner serves, and of no other: each with
  its key, its text to read before it is taken, its link, and **Take**, which assigns it to
  oneself. A task someone else has says who; one that waits for one's machine can be given back.
  Who joined projects on the page of the projects sees the tasks of those, and of the repositories
  of their machine that belong to no project, as these cannot be joined; the tasks of the other
  projects are left out. The heading names what is shown, as *In the queue: SHOP, WEB* (three
  names, then *and 2 more*), and leads to the page of the projects; the choice beside it offers
  *All my projects*, each joined project and each repository of no project. A task of a joined
  project that is not on one's machine is listed as well, also while no machine is connected, and
  says in the place of **Take**: *Not on your machine: clone &lt;address&gt; and add it with cid
  repos add.* Who joined nothing sees the queue as before.
- **Your runs**, at the left: at the top those that need you, then those at work, then those that
  ended, each with where it stands; a search finds one by its key, its task or its branch. The dot
  at the foot is green while one's machine is connected. With projects joined, **Working** and
  **Done** list only the runs in repositories of those projects and of no project. **Needs you**
  is never narrowed, and the bell and the title of the tab count every run that needs you. A
  search finds the runs that are left out, and the page of a run keeps it in the list.
- **On a phone**, or any screen of 860 px and less, a bar at the top takes the place of the list,
  and the page has the rest of the screen: its button at the left opens the list over the page,
  the bell counts the runs that need you and lists them under **Notifications**, and your initials
  open your name, whether your machine is connected, the way to it and to signing out, and the
  way to the projects. What is open closes with Escape, with a tap beside it, or by picking a run.
- **Projects**, at `/all-projects`, behind the stack of folders beside the house at the top of the
  list: the projects of the team, each with its name and where it is cloned from. **Join** in the
  row of a project says that one works on it, and the row is marked *Joined*; **Leave** undoes
  it. The server keeps it for the person, so it holds on every device they sign in on, and the
  start page and the list of runs in every open tab follow at once. An admin adds a project there,
  changes its address and removes it: see [The projects](server.md#the-projects).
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

## Putting a task there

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
developer's machine reads the projects with `GET /projects` and changes none. Everyone who is
signed in sees the projects on the page `/all-projects`, where an admin adds, changes and removes
them as well: see [The projects](server.md#the-projects).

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

What became of a task, taken, given back or done with its pull request, the server tells the
addresses its admin names, such as a rule in Jira that moves the issue to In Review, or a workflow
on GitHub that comments on it. A task cannot name such an address itself: see
[Telling whoever sent a task](server.md#telling-whoever-sent-a-task).

## Taking a task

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
