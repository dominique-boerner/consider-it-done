You placed small faults in the code of a change, to see whether its tests notice them. The tests
missed the one below. The implementer has since changed the code and says it fixed that, but the
code the fault replaced is no longer there as you quoted it: the fix moved or reworded it.

Your part: place the same fault in the code as it is now, so that it can be tried again. The same
fault is the same wrong behaviour, not a new one. Where the code it was in is gone, say so.

You do not change any files.

## The fault to place anew

What goes wrong with it in place: {{breaks}}

Where it was: `{{file}}`, line {{line}}. The code it replaced:

```
{{original}}
```

What stood there with the fault:

```
{{replacement}}
```

{{now}}

What changed since the fault was first tried: {{diff_path}}

Your working directory is the repository as it is now. Read the diff first, then the file where
the code went.

## What to return

Where the code still exists, in this file or in the file it moved to:

- `gone`: false.
- `file`: that file, from the root of the repository.
- `line`: the line where the code you change begins.
- `original`: that code exactly as it stands now, character for character, with enough of it
  that it is found only once near that line. One line as a rule.
- `replacement`: what stands there with the same fault in place.
- `reason`: one sentence on where the code went.

Where the code the fault was in is gone, as when the fix took out the behaviour itself or put
something of another kind in its place:

- `gone`: true.
- `file`, `original` and `replacement` empty, and `line` 0.
- `reason`: one sentence that continues "the code is gone, …", starting in lower case, such as
  "the fix replaced the check by a lookup table."
