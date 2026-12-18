The branch your pull request goes to moved on while you worked: other people or other runs
pushed to it. Before your change is reviewed and published, your branch is brought up to date
with it, so that the pull request can be merged as it stands.

{{context}}

## What came in on {{target}}

{{commits}}

{{conflicts}}

## What to do

- Where a file has conflicts, resolve each so that both changes hold: what came in and what you
  did. Take one side alone only where the other does the same thing. Leave no conflict marker.
- Build, and run the tests that cover your change and what came in near it. Where the two
  together break something, fix it so that both work, and change nothing else.
- Do not run git merge, rebase, reset, checkout or commit: the pipeline commits.

## What to return

The result of a round of fixes:

- `commit_message`: for what you changed beyond resolving the conflicts, in the style of the
  repository. Empty if you changed nothing else.
- `responses`: empty.
- `assumptions`: where you had to decide how the two fit together, if anywhere.
- `verification`: what you built and ran, and with what result. The user reads it as what you
  say about catching up, in a sentence or two.
