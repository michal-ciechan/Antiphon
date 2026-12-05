# Why rc group 45 missed the report settlement stamp

## Introducing commit

CARD-2275 repair commit `7f184e6840cd5810a0a4c1fe939c61ef4d28b3cd` recorded the report's attempt and settlement event for `delegate watch`. When a report skips the Git progress probe, the stamp is stored in a schema-version-zero record. `TaskProgressJson.TryReadEvidence` already returns null for that record. The change reached master at `3e164371862ccbbaf318e936ed7ebdfa313b234c`.

## Review selections

- Round 1 `4d5bc5c1-217b-4f8e-b94e-d9037a0d2ffa` was commissioned Final/Full and recorded `ordinaryScopeCompleted: Interim`. Its CP-11 ran 15 direct `DelegateWatchScriptTests` cases before the stamp was introduced.
- Round 2 `a5312782-547d-4d7b-bddb-4c620624663f` was commissioned Final/Full and recorded `ordinaryScopeCompleted: Interim`. It ran `/*/*/DelegateWatchScriptTests/*` (18 cases) and `/*/*/DelegateWatchDeliveryTests/*` (3 cases). Both reviews returned findings. Merge task `8337779a-18f9-49bc-8b8e-72d93d496c0d` recorded a push-only land with no compilation or test execution.

## Outside the selection

The review selections omitted the `Integration` and `Slow` class `tests/Antiphon.Tests/Application/RepairSourceSettlementTests.cs`. The rc 19 ordinary group 45 ran both C499 V28 verdicts. The test still equated a missing probe result with a null database column, so the stamp made both cases fail even though the probe remained skipped.

## Cheapest pre-land check

For `server/Application/Dtos/TaskProgressDtos.cs`, select `/*/Antiphon.Tests.Application/RepairSourceSettlementTests/*` when changing the stored completion record. The derived impact index already links that file to the class. The round 2 review selection omitted the class.

## Exemption

None.
