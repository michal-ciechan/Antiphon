# Why the host load, placement and reconnect tests failed on a busy host

Debug `9b0c029b` found five more Linux failures during the full SessionRunner run
at `954dd4f271cf846919ca85c9d3cfe6d0ded05ee4`. All five overlapped the 39 s
custody stress case. Overlap shows contention was possible, but does not identify
the cause of each delay. The five passed in isolation at
`350c01ffead616d19b372950cc1dacdff91d7a12`. The caller also reported a TUI
collector race on the same host.

## Introducing commit/card

- CARD-1514 `4a9963626b6b6acdbea94d7c21d765e4c9a631e2` added the wire and spool tests.
- CARD-2084 `1efd586c50905a98edd62cb5ce5ab0504941b7e8` added the placement wait.
- CARD-1884 `86af086fc17fc3e255223bff803dc3043595059e` added the live scan.
  Commit `6bc9f050da0dd6ea4180f1d2dbe2268e4b378543` required truncation when
  enumeration spends the budget. Commit `fa90c443c27a6eb1aa946d7d89687f0b338fbcdd`
  implemented that bound.
- CARD-2785 `959b84c38e62802fbf224f1d87f84818d3748d63` added the reconnect sweep test.

## Approving reviews

The [earlier Windows investigation](2026-11-10-why-missed-sr-profile-199-hosttop.md)
records that CARD-1884 reviews selected `HostTopConsumerTests*` and sampler classes
on Linux. The retained evidence does not establish the review IDs, Full or Interim
scope or the exact selections for these commits.

## Outside the selection

The difference was the schedule. A class filter alone does not force it.
The first three entries are under `tests/Antiphon.SessionRunner.Tests/`.

- Integration, `C1514HostLoadWireTests.cs` and `C1514HostLoadSpoolTests.cs`.
  A temporary 11 s pause reproduced the three TUnit 10 s timeouts. The two wire
  tests use a real loopback endpoint. History writes 121 samples and the cap
  test writes 30 before reopening the spool. The 22 s deadlock guards are
  provisional, about twice the longest observed timeout (11 s, censored).
  Cursor, ordinal, cap, expiry and gap assertions are unchanged.
- Integration, Linux, `PhoneHomePendingPlacementCleanupTests.cs`. Delaying the
  provider by 5.5 s failed the first 5 s wait before placement was signalled.
  Both launches now share a 15 s deadlock guard, about twice the observed
  7.13 s case. The provider still holds the first launch while the second waits.
- Unit, Linux, `HostTopConsumerTests.cs`. Spending thread CPU during enumeration
  reproduced zero rows with truncation. The live test now requires its own PID
  within the process cap without a CPU deadline. The injected-clock cases still
  require the real scan to stop even when no row has been read. A truncated empty
  observation replaces the ranking and clears CPU baselines. Ticks continue and
  the next successful scan rebuilds the baselines.
- Integration, Unix, `tests/Antiphon.Tests.Tui/Agents/PtyHostReconnectTests.cs`.
  Delaying exit collection by 750 ms exposed three assertions that read the
  list before the collector ran. Wait for the event before checking cardinality.
  The sweep requests shutdown, so an extra kill can race a host that has exited.
  The test still verifies that both processes exit.

## Cheapest pre-land check

- `src/Antiphon.SessionRunner/HostLoadSpool.cs` → `/*/*/(C1514HostLoadSpoolTests*)|(C1514HostLoadWireTests*)/*`
- `src/Antiphon.SessionRunner/PhoneHomeCommandDispatcher*.cs` → `/*/*/PhoneHomePendingPlacementCleanupTests/*`
- `src/Antiphon.SessionRunner/HostProcessTable.cs` → `/*/*/HostTopConsumerTests/*` on Linux
- `src/Antiphon.SessionRunner/SessionRunnerRuntime*.cs` → `/*/*/PtyHostReconnectTests/*` on Linux

## Exemption

The guards share the [runner scheduling cause](2026-12-30-why-missed-runner-scheduling-and-receipts.md).
The asynchronous collector has a [prior fixture precedent](2026-11-09-why-missed-pty-host-fixture.md).
No exemption for assuming the live Linux scan always returns a row.
