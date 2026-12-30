# Why Grok sign-in teardown failed after the assertions passed

Windows qualification 30a at `886848cee520617220d77cbe670f5cad3fd7d460` hit
PostgreSQL 23503 while deleting the failed task's events. A delivery failure
notification still referred to the event through `SourceEventId`.

## Introducing commit/card

CARD-0324 (`1a5c8844f3ec19089c5fb072c923f8125523f3a7`) deleted events directly.
CARD-1232 (`35215b2ad9fe27b8622707d9f71c9b67bf8cbfa4`) made the dispatcher
save the failure event and caller obligation together. An idle launch queue
does not imply that the database has no notifications.

## Approving reviews

CARD-1232 Final Review `baebd1a5` was Full and clean. It ran
[CP-2 and CP-3](../superpowers/plans/2026-10-20-card-1232-trimmed-code-checkpoints.md#checkpoints),
13 pre-dispatch cases and 23 cases covering role policy, failure delivery,
dispatch recovery and classification. The CARD-0324 commit records the
original FakeGrok run. The board returned no Review outcome for that card.

## Outside the selection

The Integration test in `tests/Antiphon.Tests.Tui/Application/GrokSignInRuntimeTests.cs`
needs Windows ConPTY. Neither dispatcher row exercises its teardown.
A Linux PostgreSQL test now seeds two tasks with dependent notifications.
It reproduced 23503 on the original delete and verifies that cleanup leaves
the second pair intact. The Windows method still needs native qualification.

## Cheapest pre-land check

`server/Application/Services/AgentTaskDispatcher*.cs` → `/*/*/GrokSignInRuntimeTests/*`.
Run the seeded case on Linux and the full class on Windows.

## Exemption

None.
