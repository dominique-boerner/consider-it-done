A reviewer has read your change. The reviewer saw only the requirements and the diff, not
your reasoning, so a finding may rest on something the reviewer could not know. It may also
be right about something you did not see.

## Findings of review round {{round}}

{{findings}}

## What to do

Go through every finding, the minor ones too.

- If it is right, fix it. Then build and run the tests again.
- If it is wrong, or asks for something outside the requirements, reject it and give the
  reason. The reviewer reads your reason in the next round and decides whether it holds.
- Do not pass over a finding without an answer.

Do not commit or push; the pipeline commits.

## What to return

- `commit_message`: for the fixes of this round, in the style of the repository.
- `responses`: one per finding, with its `finding_id`, `action` (`fixed` or `rejected`) and a
  `note` that says what you changed or why you refuse.
- `assumptions`: new ones you made while fixing, if any.
- `verification`: what you built and ran after the fixes, and the result.
