# Why missed: owned pty-host manifest read gave up while the host was still exiting

Debug task cecbdc35. Qualification run a4f7e6f8, chunk `antiphon-ordinary-all-group-69`,
`rc/2026-12-07.4` = `d116f09a5b625267b9d0f4a00f9ad740b6b8292d`, Windows desktop under the Full run load.

## Failure

`Antiphon.Tests.Application.SessionQueueReceiptPlumbingTests.C475_AlreadyIdleWhenIdleHasRecipientReceipt`
passed its assertions and failed in `PtyWorld.DisposeCoreAsync()`:

```
PtyWorld cleanup failed (test-owned disposal unresolved elapsed=00:00:00.0397940
  (cleanup-unresolved elapsed=00:00:00.0003672 (capture session=cc6d9179-... manifest=...\pty-hosts\manifests\cc6d9179....json)))
```

## Classification

Test-helper timing defect on a loaded host, not a product regression. `PtyWorld` kills the session,
then disposes `DirectSessionRunnerClient`, whose `TestOwnedPtyHost` disposal re-captures the
session from its manifest. The killed host deletes the manifest after the runner's ack and then
exits. On Windows a read that overlaps that delete fails (delete pending / sharing violation).
The group-79 fix (`e718850bdd`) retried three times 10 ms apart, then accepted the read as absent
only if every retained process of the session was already dead. Under load the host was still
exiting when the 30 ms ran out, so the capture error was kept. The cleanup that followed found
every process dead at once (0.0004 s, no wait, no kill). The 0.04 s disposal time matches two
capture calls of three reads and two 10 ms pauses each.

The fix keeps the three quick retries. While the session's processes are only still alive, it
retries the read for `ManifestExitSettleBudget` (2 s, 20 ms polls, once per session). An unknown or
reused process, an uncaptured host, or a process still alive at the end of the budget keeps the
original read failure and the same `capture session=... manifest=...` diagnostic.

The class is Windows-only (ConPTY), so it cannot be reproduced on server2. The witness is
`TestOwnedPtyHostPolicyTests.Capture_waits_a_bounded_settle_for_a_host_still_exiting` (fake host
that exits 200 ms after the retries). It is red before the fix and green after.

## Introducing commit/card

introducing commit/card: e718850bdd45507ea4dd134ecce3a05eed350580 (group-79 Debug, rc 766e3df5; the 3 x 10 ms budget)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- group-79 Debug repair: fake-I/O witness `TestOwnedPtyHostPolicyTests/Capture_tolerates_a_manifest_read_during_host_exit` only, on Linux; no Windows loaded-host run

## Outside the selection

why the failing test was outside that selection (lane/category/path): the C475 class is Windows-only
Integration (`tests/Antiphon.Tests/Application/SessionQueueReceiptPlumbingTests.cs`). It runs only in the
Windows Full lane, and the race needs a loaded host. The fake witness modelled a host that was
already dead or never died, not one that dies a little after the retries.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`tests/Antiphon.Tests/TestHelpers/TestOwnedPtyHost.cs` -> `/*/*/TestOwnedPtyHostPolicyTests/*` (project `tests/Antiphon.Tests.Tui`; `impacted-classes` does not list it today)

## Exemption

none
