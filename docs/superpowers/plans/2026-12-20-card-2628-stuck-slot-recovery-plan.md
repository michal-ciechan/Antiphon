# CARD-2628 · Slots stuck Leasing or Releasing after a phone-home abort: already fixed on master

**Verdict: no code.** CARD-2546 already fixed this on master. Its main fix is
`64ecf19aa8b2` ("resume interrupted transitions under the dispatcher lock"), and `708ae7ba21` keeps
restart recovery from blocking on one bad row. Both landed 2026-12-19 08:14 UTC. The production
server2 runner still runs `rc/2026-12-17` (`8f8c2f3ad3`), which does not have them. Recommend
closing CARD-2628, and CARD-2509 as its duplicate, once CARD-2546 reaches the rc the runner tracks.
Do not widen into ScheduledExecute activation (CARD-2541).

Checked against master `3cf04fa825f99e6e099717c26bb34b0ca24e6fb6` on 2026-12-20. The card API
returned HTTP 502 throughout, so the card body was not read. This plan works from the brief, the
live server2 ledger `/work/workspace-slots/ledger.json` and the runner logs
`/state/runner-logs/session-runner-20261219.log`.

## Root cause (from the live evidence)

Both slots were interrupted the same way. The phone-home liveness loop ended the connection while a
workspace command was running under the mutation gate. The command was cancelled after its intent
write and before its final write. rc has no on-demand recovery, so only a runner restart clears it.

| Slot | Ledger now | Log evidence |
|---|---|---|
| `ws-12` (`ws-12-d2`), task `038ad65c` (settled) | `Releasing`, lease 98, `releaseRequested`/`settledRelease` true, `lingerAttempts` 1, `nextLingerAt` 21:29:00, detail `pid=5283 argv0=claude kind=cwd` (pid 5283 is gone now) | 21:28:00 release deferred on a holder (it returned to Leased with backoff). Its 21:29 retry (`8fce5ce5`) waited 88 s behind mirror `b3ff36ca`, took the lock and was cancelled 75 ms later when `Phone-home connection ended: epoch=4 loop=liveness … inFlight=2` (21:30:28). The cut came after `SettleAsync` wrote Releasing (`RunnerWorkspaceSlotPool.cs:583` on master; same shape on rc). |
| `ws-16` (`ws-16-d10`), task `2c035070` | `Leasing`, lease 90, `idleSince` 20:07:10. `leasedAt` 18:49 is left over from the previous lease. `PickAsync` does not reset it. | Mirror `c70158e0` held the lock 143 s and was cancelled by `connection ended: epoch=5 loop=liveness … inFlight=2` (21:48:13). The cut came after `PickAsync` wrote Leasing (`RunnerWorkspaceSlotPool.cs:326`) and before the Leased write (`:242`). |

On rc, every later retry for ws-12 gets `deferred "release in progress"`
(`rc RunnerWorkspaceSlotPool.cs:438`). A Leasing row is refused or ignored until
`StartAsync → RecoverAsync(null)` runs, and that only happens after a restart
(`rc RunnerWorkspaceSlotPool.cs:2201-2215`). rc has no `RecoverForMirrorAsync` and no
`RecoverReleaseAsync`.

## Ground truth (card assumption vs master)

| Card / brief assumes | Master `3cf04fa825` does |
|---|---|
| A slot stuck Releasing for a settled task has no recovery short of a restart | `RunnerWorkspaceSlotExecutor.ReleaseAsync` (`RunnerWorkspaceSlotExecutor.cs:52-64`) calls `RecoverReleaseAsync` (`RunnerWorkspaceSlotPool.cs:2396-2402`) first on a warm executor. A matching retry (slot, generation, task) resumes the Releasing row through `SettleAsync(allowDefer: false)`. A live holder is quarantined and re-homed with custody kept. A clean tree goes Free. The server still owes the release and retries each pass. |
| A slot stuck Leasing (task already slotted elsewhere) has no recovery short of a restart | Every bound phone-home mirror calls `PrepareMirrorAsync` under `MutationLock` (`PhoneHomeCommandDispatcher.cs:519-520`, `:1232`). That calls `RecoverForMirrorAsync` (`RunnerWorkspaceSlotPool.cs:2404-2415`), which settles every interrupted Leasing, Releasing and Rehoming row, whatever task owns it. A cold executor still takes `StartAsync → RecoverAsync(null)` (`:2465-2467`). |
| The task can be handed a second slot while the first is stuck | `LeaseAsync` refuses a new preparation while the task has a transition row (`RunnerWorkspaceSlotPool.cs:181-185`). `RequireNewAttempt` refuses a task that holds any unreleased slot (`:279-285`, also on rc). The other slot `2c035070` holds is not in this runner's ledger, so it must be on another runner. That is outside this runner's custody. |
| A fix needs AcceptLoss or a ledger edit | No. Recovery reuses the full custody check: ownership proof, holder scan, unpushed and dirt checks, evidence retention, quarantine and re-home (`RunnerWorkspaceSlotPool.cs:573-700`). |
| CARD-2403/2584/2618/2626/2630 matter here | Not to this defect. CARD-2584 and CARD-2618 cover launch fencing and launch retry. Neither changes slot transition recovery. The only master commits after 2026-12-19 08:14 on the slot pool, executor, dispatcher or release service are CARD-2546's integration and CARD-2451 S2 (`66604848f9`, release eligibility). |

## Decisions

- **D-1. Close CARD-2628 as fixed by CARD-2546 (recommended).** Close CARD-2509 as a duplicate.
  The alternative is a new fix, rejected because it would duplicate `RecoverForMirrorAsync` and
  `RecoverReleaseAsync`.
- **D-2. Activation is an rc question, not a code task (recommended).** CARD-2546 is master-only.
  `git log origin/rc/2026-12-17` has no CARD-2546 commit. Carry it in the next rc cut, or port it
  under the rc rules. Port the whole set (both slices plus the `WorkspaceSlotTransitionStuck`
  = 70 renumber `8bac209c8a`). Do not cherry-pick parts. The rejected alternative is a smaller rc
  patch with only the executor hooks: it drops CARD-2546's ledger timestamps and the `TransitionStartedAtUtc` journal.
- **D-3. The slots stuck now stay until a restart (recommended: wait for activation; a restart is the fallback).**
  `restart-session-runner` (owner policy in `docs/orchestration-loop.md`) recovers both rows even
  on rc, through `RecoverAsync(null)` with `allowDefer: false`. ws-12 has no holder now, so it
  should go Free if the tree is clean and published. ws-16 was cut mid-checkout and will probably
  be quarantined as dirty with its custody kept. Never hand-edit `ledger.json` and never use AcceptLoss.
- **D-4. The liveness-loop disconnects during 100–143 s mirrors are not part of this card.** They
  caused the interruptions. CARD-2546 makes interruptions recoverable. If disconnects during long
  mirrors keep happening, file them separately with the two epoch-end lines above as evidence.

## Risks

- **Availability:** until CARD-2546 is activated, every phone-home abort during a slot command
  takes a slot until restart. The server2 pool is already degraded (5–6 open quarantines above the
  maximum of 4 on 2026-12-20, and 16 of 28 slots Retired). Recovering ws-16 by quarantine adds one more.
- **Custody/data integrity:** none from this plan. Recovery uses the existing custody path, and
  unsafe work stays quarantined in place.
- **Authorization/secrets:** none.

## Slices

None. Nothing to build.

## Existing tests affected

None. No migration, public DTO/route, operation label, remote script function or statement budget
changes. CARD-1782 impacted-classes table: not applicable.

## Performance budget

No new or changed tests. The recheck ran one existing selection at master `3cf04fa825` on server2
(Linux, normal load). One build plus 3 cases took 41 s wall under one build-slot lease (waited 0 s).
That is inside the CARD-2546 runner row budget of 8 min. No new timeouts.

## Verification design

The witnesses already exist. They prove recovery on the same executor without a restart:

| CP | Lane | Filter | Expected | Observed at `3cf04fa825` |
|---|---|---|---|---|
| CP-1 | Linux (Any) | `/*/*/C2546WorkspaceSlotRecoveryTests/(InterruptedReleaseWakesWaiter*)\|(InterruptedLeaseReusesTreeAndReplays*)\|(RepeatedCutKeepsAgeAndLeaseOwner*)` in `tests/Antiphon.SessionRunner.Tests` | 3 executed, 3 passed | 3/3 passed, 0 failed, 0 skipped (build-slot run, 41 s) |

CARD-2546's TestDesign recorded the red-before-green for these methods
(`docs/superpowers/plans/2026-12-18-card-2546-plan.md` § Verification design: V-1, V-2, V-5). They
match the ws-12 shape (interrupted Releasing) and the ws-16 shape (interrupted Leasing).

## Waiting sessions

No session that waits for input is added or changed.
