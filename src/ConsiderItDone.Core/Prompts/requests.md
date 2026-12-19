The user has read what you did and asks for more. They wrote it while the run worked or
after it ended; the change is not final until you are done with it.

{{context}}

## What the user asks

{{requests}}

## What to do

- Do what each request asks. The user's word decides over the plan and over what you
  decided before.
- If a request asks a question rather than for a change, answer it and change nothing for it.
- If a request cannot be done, or should not be, change nothing for it and say why.
- While you work, build and run only the tests near a change. Once every request is done and
  nothing is left to edit, texts and the README too, run the whole test suite once, as the last
  thing before you answer. Run none if you changed nothing.

Do not commit or push; the pipeline commits.

{{lesson}}

Where a request is about a picture you looked at, it names the picture: look at it again. Pictures
you look at to check what you did go into {{pictures}} and its `pictures.json`, as before.

## What to return

The result of a round of fixes:

- `commit_message`: for what you changed, in the style of the repository. Empty if you
  changed nothing.
- `responses`: one per request, with its `finding_id`, `action` (`fixed` when you did it or
  answered it, `rejected` when you did not), its `kind` and a `note`. The user reads the note
  as your reply: say what you changed, answer their question, or say why not, in a sentence or
  two. Leave `tests` empty, and `lesson` and `lesson_commit_message` too unless they are asked
  for above.
- `kind` says what the request was, measured against what this run owed:
  - `correction`: it fixes something the run did wrong, or adds what the task, the
    requirements or the plan asked for and the run left out. A question that turns up a fault,
    which you then fix, is a correction too.
  - `wish`: it asks for something beyond what was agreed, changes the user's mind about
    something the run did as agreed, or is a question that turned up nothing wrong.

  Decide by what the run owed, not by how the user put it: a request worded as a wish can be
  a correction, and a sharp one a wish. Where in doubt, it is a correction.
- `assumptions`: new ones you made, if any.
- `verification`: what you built and which tests ran when, near a change or the whole suite,
  and with what result; empty if you changed nothing.
