# In Meerkat

For developers who use cid in Meerkat: installing the plugin, and what its widget and its page show and do.

`src/ConsiderItDone.Meerkat` is a plugin for [Meerkat](https://github.com/dominique-boerner/meerkat)
that brings the same pipeline into its panel. It needs Meerkat 2.10 or newer, and git and Claude
Code as under [Install](commands.md#install).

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
  every repository needed no [correction](pipeline.md#how-often-a-run-is-corrected) after their end in the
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
  fault you found, a card asks whether to keep the lesson in it as a [rule](pipeline.md#rules) for the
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
  allow whatever the agents ask leave for, for every run (see [the configuration](configuration.md#what-an-agent-may-do-without-asking)). "Queue address"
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
