# The pipeline

For developers who use cid: what a run does from the task to the pull request, how it catches up with the main branch, the rules it keeps, its journal, how often a run is corrected, and what to know before you start one.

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

## Catching up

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

## Rules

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
