# Why the review trigger editor test timed out in rc

## Introducing commit

GitHub #100 phase 4b introduced the path editor and its interaction test in
`c219cf3b100d21bb5b24c6698fcbcec84cc0f3c9`. The test repeatedly queried roles across
the full form and entered several complete strings one character at a time. The
assertions cover the completed inputs and the resulting previews and writes.

Windows rc run `9a770974` at `e41c1e8d1f0f75fd664fe87dfcdf0aebdebd2939` reported
`STACK_TRACE_ERROR`. On Linux, the pinned file passed three isolated runs and the
review folder passed all 304 tests. With Vitest and a competing process sharing one CPU,
the pinned test hit the existing 20-second Vitest timeout at 20.88 seconds. Vitest
printed the timeout to the console and recorded `STACK_TRACE_ERROR` in JSON. The
loaded test issued no unhandled MSW requests. Pasting alone still hit the timeout.
An instrumented replay of that revision spent 9.56 seconds waiting for and
clicking Add path entry. It spent another 4.56 seconds finding the same group
and setting its four path and behavior controls before setting the debounce.

## Approving reviews

The introducing commit and available repository history provide no approving review
task, Full or Interim scope, or executed selection. The historical test selection
is unverified.

## Why a scoped run could pass

This is a client's Vitest interaction test. It took 11.51 to 14.48 seconds across
the three isolated runs, so even a pre-land run that selected the file could pass.
The loaded replay exposed the combined cost of locating controls across the
full form and exercising the editor. Editing and reordering now run separately
from validation and removal. Both scenarios dispatch the changes and clicks
they exercise and wait for the query cache to settle after each request.

## Cheapest pre-land check

`client/src/features/review/triggers/Trigger{Path,Rule}Editor.tsx` →
`scripts/antiphon test-client ReviewTriggers.test.tsx -t '^(edits, reorders and previews repository path entries|shows a server validation error on the edited repository path entry and removes it)$'`
under controlled CPU contention.

## Related investigation

CARD-1246 documented the same per-character rendering cost in large client forms
and added the shared `pasteInto` helper. [CARD-1246 evidence](../superpowers/evidence/2026-10-15-card-1246-code.md)
