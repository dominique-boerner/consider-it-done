A reviewer has read your change. The reviewer saw only the requirements and the diff, not
your reasoning, so a finding may rest on something the reviewer could not know. It may also
be right about something you did not see.

## Findings of review round {{round}}

{{findings}}

## What to do

Go through every finding, the minor ones too.

- If it is right, fix it, and build and run only the tests near the fix.
- If it is wrong, or asks for something outside the requirements, reject it and give the
  reason. {{after}}
- A finding inside the task whose fix you can say in a sentence is not rejected for being
  small: fix it. Reject only what is wrong, outside the task, needs a decision of the user, or
  cannot be done, and say which.
- Do not pass over a finding without an answer.
{{#suite}}
- Once every finding is answered and nothing is left to edit, texts and the README too, run
  the whole test suite once, as the last thing before you answer. Run none if you changed
  nothing.
{{/suite}}
{{#near}}
- Do not run the whole test suite: build, and run only the tests near your fixes. The pipeline
  runs the whole suite itself once the review has ended, and comes back to you with what
  fails.
{{/near}}

Do not commit or push; the pipeline commits.

## What to return

- `commit_message`: for the fixes of this round, in the style of the repository.
- `responses`: one per finding, with its `finding_id`, `action` (`fixed` or `rejected`) and a
  `note` that says what you changed or why you refuse. Only for a fault from mutation testing
  (its id begins with `M`) that you answer with `fixed`, also `tests`: the tests that fail with
  that fault in place now, each with its `file` (from the root of the repository) and its
  `selector`. For every other finding leave `tests` empty.
- `assumptions`: new ones you made while fixing, if any.
- Pictures you look at to check a fix go into {{pictures}} and its `pictures.json`, as in your
  implementation.
- `acceptance_tests`: where you added or changed the test that proves an acceptance criterion,
  guards against a threat, checks a criterion of accessibility or counts the work of a hot path,
  such as for a finding that it had none, that criterion with its `test`, as in your
  implementation. Only those; empty otherwise.
- `measurements`: where a fix changed a hot path whose time you measured in your
  implementation, its time before and after, as there. Empty otherwise.
- `verification`: what you built and which tests ran when, near a fix or the whole suite, and
  with what result.
