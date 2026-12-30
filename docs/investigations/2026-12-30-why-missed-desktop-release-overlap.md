# Why the concurrent desktop release test missed lease deferral

## Introducing commit and card

CARD-0824 introduced `Double_run_is_idempotent(concurrent)` in
`d883c22e92bbd5d6d5333d9d7fab670f3f1c200b`. It joined both ticks and expected both
worktrees to be gone for every ordering. An [earlier rc failure](2026-11-22-rc-run-3528e6b1-final-analysis.md)
had the same assertion. Its run rows are unknown.

CARD-2761 released the repository lease during scans in
`b3003997bf502f7a37be769ae66695e0e0377ca9` and protected the active command in
`2360cff1a733d7ebe60ef65ad2bc5c4edeeeecfb`. At the December 30 pin, the second tick
can defer A and hold the lease for B while the first tries to resume A. Both ticks
then record `Deferred / repository_lease_required` for A. An uncontended next tick
opens a fresh attempt on the same release without waiting for refusal backoff.
The [policy](../orchestration-loop.md#reported-desktop-worktrees) gives
unseen work priority. Production schedules non-overlapping wakes.

## Approving reviews

The checkout has no confirmed approving review scope or selection for this order.
[Interim audit adbd81fe](2026-11-04-s4a-independent-audit-b.md) ran CP-23 with
`C0824DesktopLegacyReleaseSettingsTests` and `C0824DesktopLegacyReleasePolicyTests`
(155 passed). It reported findings and predates CARD-2761.

## Selection gap

The Integration case was in that selection. Scheduling two tasks left the order
to the host. The test now holds one tick before filing to check one release and
one command per task. A separate case holds it in the unlocked scan to check
both deferrals, the intact tree and retirement on the next tick.

## Cheapest pre-land check

`server/Application/Services/TaskWorktreeRetirementService.cs` → `/*/*/C0824DesktopLegacyReleasePolicyTests/*`
in `tests/Antiphon.Server.DesktopLegacyRelease.Tests`.

## Exemption

None.
