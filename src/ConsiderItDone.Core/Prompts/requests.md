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
- After a change, build and run the tests that cover it.

Do not commit or push; the pipeline commits.

{{lesson}}

## What to return

The result of a round of fixes:

- `commit_message`: for what you changed, in the style of the repository. Empty if you
  changed nothing.
- `responses`: one per request, with its `finding_id`, `action` (`fixed` when you did it or
  answered it, `rejected` when you did not) and a `note`. The user reads the note as your
  reply: say what you changed, answer their question, or say why not, in a sentence or two.
  Leave `tests` empty, and `lesson` and `lesson_commit_message` too unless they are asked
  for above.
- `assumptions`: new ones you made, if any.
- `verification`: what you built and ran, and the result; empty if you changed nothing.
