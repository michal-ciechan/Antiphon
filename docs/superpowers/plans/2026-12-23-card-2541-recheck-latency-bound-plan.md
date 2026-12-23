# CARD-2541 item 4 · Bound quarantine rechecks before a workspace lease

Give automatic quarantine rechecks **one 20-second deadline per maintenance pass**.
On expiry, stop the current proof, leave unfinished rows open and continue the
request with its original cancellation token. Only a fully verified removal can
close a row. Keep `ScheduledExecute=false`.

This is a medium Plan. TestDesign follows separately. The Linux cases and
checkpoint rows below are the proposed minimum for that stage.

## Ground truth

Source at `e75f583498e5fff37894097910b567c58c1ec43b`. Runner paths below are
relative to `src/Antiphon.SessionRunner/`. Measurements come from
[Investigate 33c264b7](../../investigations/2026-12-23-card-2541-quarantine-recheck-follow-ups-activate-scheduledexecute-on-server2-surface-open-quarantines-server2-temp-reset-exception.md).

| Card assumption | What the code and observations establish |
|---|---|
| A lease can wait behind rechecks. | `PhoneHomeCommandDispatcher.cs:483–526,1282–1310` holds the mutation lock through preparation and mirror. On server2, 12 mirrors with logged rechecks had median lock hold 50.18 s versus 31.35 s for 51 without. Other work varies. For mirror `bdaf8a69` the three rechecks took **28.663–37.860 s** of 79.556 s. The lower estimate excludes the first check and the upper includes earlier lock work. |
| Maintenance runs every 15 minutes. | `RunnerWorkspaceSlotExecutor.cs:45–62,113–143` runs startup on first use, then maintenance on a qualifying operation at least 15 minutes after the prior start. No periodic wakeup. Warm mirrors first recover transitions. A release first resumes its matching interrupted operation. Direct calls have their own outer cancellation and recovery contract. |
| Four rows and individual timeouts cap the pass. | `RunnerWorkspaceSlotPool.cs:30,1927–1990,2486–2498,2684–2688` selects up to four eligible rows ordered by nullable `LastAutoCheckAt`, then `At`. Each can spend 15 s refreshing all origin heads. Holder scans have 5 s each (`WorkspaceSlotSeams.cs:104`), inventory has 30 s per call (`../Antiphon.SessionRunner.Abstractions/RunnerWorkspaceNoFollowDelete.cs:239–282`). History, index, evidence, lock waits and disposal all add time. The previous [120 s estimate](2026-12-20-card-2541-quarantine-auto-release-plan.md#performance-budget) is no enforceable bound. The server's 300 s reply timer covers the entire mirror (`PhoneHomeLiveConnection.cs:414–419,504–515`). |
| Turning on scheduled execution will release them. | `RemovalAuthorized` uses `AutoReleaseVerifiedQuarantines` (default true) independently. Scheduled resets and idle retirement stay off. Seven open rows counted toward admission at observation time, including four with unpublished work. All 47 logged rechecks returned `origin_unavailable`, 45 within 14 s of lock acquisition or the preceding result. No confirmed automatic closure. Neither cause nor successful release follows from those timings. |
| Cancellation can safely end a check at any instruction. | Pool lines 2004–2229 journal `AutoRemovalStarted` and the exact registration proof before unlink. `DeleteOwnedAsync` validates, calls `beforeDisposition`, then checks cancellation during the recursive walk. `FinishInterruptedQuarantineAsync` can resume with an absent tree and matching registration. A partially deleted tree still exists and must be held. |

## Decisions

**D-1. One pool deadline.** Start timing at entry to
`RecheckSettledQuarantinesAsync`, before reading or ordering the ledger.
Use a private 20 s constant alongside `QuarantineChecksPerPass`, the injected
`_clock.GetTimestamp()/GetElapsedTime` and one `CancellationTokenSource(duration, _clock)`
linked with the caller. Dispose both sources on exit. The deadline includes
selection, every row, waits, proof, retention, interrupted removal and cleanup.
20 s allows one 5 s probe plus a full 15 s fetch. With prompt cancellation the
observed pass would have been 8.663–17.860 s shorter. Actual savings need
measurement. A per-row timer multiplies the wait. A one-row limit still
leaves slow proofs unbounded and sacrifices throughput for fast rows.
Keep four serial attempts at most and the current inner caps. Parallel Git
or background work would compete for repository and mutation ownership.

Keep `StartAsync` recovery, direct reset completion, scheduled marks, due
settlements, idle retirement and the actual lease outside this budget.
The sole call site is pool line 2496. Leave the executor's ordering and
`_maintainedAt` update intact. Local expiry counts as a completed pass.
A timeout on the executor would also cancel required recovery or mirror work.

**D-2. Distinguish expiry from refusal and caller cancellation.** Before each
row, honor caller cancellation first and stop if elapsed time is at least 20 s
or the deadline has fired. Pass the linked token through the existing admission,
holder, repository wait, origin, history, status, nested repository, inventory
and recovery calls. Check it across synchronous boundaries that can consume the
remainder. In `RetainEvidence` observe cancellation while enumerating retained
and source files, before sorting and between verified copies. Preserve the
existing settlement caller and evidence caps. Finish an in-flight copy intact.

Handle only pass expiry locally. If caller cancellation coincides or arrives
during unwind, propagate it before returning to the executor. Preserve unrelated
exceptions and the direct executor's invalidation path. A fetch's own timeout
or failure still yields `origin_unavailable` while the pass is live.
`RefreshOriginAsync` also serves terminal release. Keep its 15 s child limit
and parent-cancellation distinction. Await child termination and drain on the
existing path. A detached task racing the timer could still mutate after unlock.

| State at expiry | Durable result and next operation |
|---|---|
| No check started for this row | Leave the directory, proof, outcome and timestamps untouched. Never stamp the unvisited suffix. |
| Active check interrupted | Use the existing open-row hold write once with `LastAutoCheckAt` and `automatic: recheck_budget_exhausted`. Before intent preserve the locked tree and all bytes. After intent preserve the registration proof and stop at the next safe boundary in D-3. Break the loop. The timestamp lets unvisited rows precede a persistently slow row next pass. |
| Check finished | Preserve the actual hold or completed close, even if the deadline fires while recording it. Never overwrite a committed result. Start no further row after expiry. |

Use the caller token for any final hold bookkeeping, independent of the expired
timer. Do not swallow a ledger failure. Continue ordinary admission against
**all** open directories. More than the configured maximum (default 100), or
any open quarantine with less than `max(20 GiB, 10% of volume)` free, still
refuses a new lease. A deferred pass confers no extra capacity.

**D-3. Preserve custody across the deadline.** Keep the
[existing proofs](../../session-runtime-invariants.md#runner-workspace-slots-card-0824-s1)
and `IsAutoRecheckable` unchanged. Require workspace admission and no active
owner, Linux, the switch, fence clearance, directory and applicable lease or
direct-store identity, complete empty holder scans, fresh atomic pruned origin
heads, published HEAD, reflog and applicable branch, clean index and tree, no
sequencer, nested custody, retained evidence and protected inventory. An
unsettled row acquires neither a replacement lease stamp nor its branch.
An incomplete proof cannot authorize deletion, even on the last millisecond.

1. Carry the budget through `DeleteOwnedAsync` validation and the existing
   final scan. Use the cancellable ledger lock overload and check expiry
   inside the existing intent mutation before granting removal. If expired,
   leave `AutoRemovalStarted` false. No path revalidation is added.
2. Once committed, finish **only the current root's authorized unlink** under
   the mutation lock. Keep caller cancellation. Shield just that recursive
   walk from the pass timer to avoid creating an unrecoverable partial tree.
   A pool-local implementation can link the walk token to the caller and
   forward pass cancellation with a disposable registration. Detach that
   registration in `beforeDisposition` just before committing, using the
   original pass token and elapsed time for the final decision. Apply the same
   rule to registration unlink, including interrupted recovery. Leave the
   shared delete API and idle retirement alone.
3. Return to the original deadline between roots and before closing. After
   worktree unlink, expiry leaves the exact registration proof on the open
   row. If the registration is already gone, defer the uncommitted close too.
   On the next pass use `FinishInterruptedQuarantineAsync` under a fresh
   20 s budget shared across rows. A present tree, changed registration or missing authority stays
   held. Historical intents can certify full absence only. Close once, only
   after confirmed removal, as `Pushed` with `ClosedAt`, outcome
   `removed: automatic settled-task recheck` and one
   `workspace_slot_quarantine_auto_released` attention for the directory.

**D-4. Measure the full pass.** Use the existing pool logger and clock. For
each nonempty pass emit one structured summary on exit with budget and actual
elapsed milliseconds, selected (at most four), attempted, held, removed,
unstarted and whether the deadline expired. Preserve per-row logs. Measure
through child cleanup, disposal and ledger updates. Include any overrun in
elapsed time. Avoid payloads, extra ledger reads, new settings and wire fields.
The dispatcher already logs lock wait and hold separately.

## Known issues

The 20 s deadline is cooperative. Timer delivery, a synchronous filesystem
operation, process reap, an atomic ledger write or one committed unlink can
delay return. Never abandon a writer or erase proof to hit a stopwatch value.
Use **25 s elapsed** as the provisional operational ceiling, allowing one 5 s
probe interval for unwind. This adds no working time. Report and investigate
any breach, including the responsible phase. No end-to-end mirror guarantee.
Large rows may need repeated passes or operator attention. Without a qualifying
operation there is no next-pass time guarantee.

Under [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29)
an outside writer replacing files after admission is unsupported and can cause
unexpected state. Repeating Git, hash or path checks for that race adds
unnecessary complexity. Keep existing custody decisions and use elapsed time
only to stop work.

## Slices

**S1 is one runner change with two pushed commits.** Keep the timer, hold
semantics and interruption handling together. An intermediate timer-only
release could cancel a mirror or strand a partially removed tree.

- **S1-red** adds the Linux witnesses below in
  `tests/Antiphon.SessionRunner.Tests/C2546WorkspaceSlotRecoveryTests.cs`,
  `C2541QuarantineAutoReleaseTests.cs` and `C0824WorkspaceSlotRehomeTests.cs`.
  Reuse `C0824SlotScratch`, `Runner`, `ResetScan`, `PhaseCut` and the disk
  and filesystem fakes. Add only an inert `PhaseCut` observation immediately
  after the pool commits removal intent for V-4. Commit before CP-1.
- **S1-green** implements D-1 through D-4 in
  `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs`. Document the
  expiry versus cancellation contract at `RunnerWorkspaceSlotExecutor.cs`
  `MaintainAsync` without adding another timer. Update
  [the dispatch runbook](../../incident-runbook-server2-dispatch.md#automatic-and-operator-release)
  with the bound, overrun rule, cadence, log fields, hold and recovery states
  and unchanged manual `Pushed` procedure. Correct the stale scheduled-execution
  prerequisite in “Why the quarantines opened”. Commit before CP-2.

### Existing tests affected

Extend the existing C2061 method in place. This keeps the Rehome method
inventory in `C1722GitTimeoutBudgetTests` valid. Preserve the existing C2126
registration crash and replacement cases, C2440 cold resets, C2627 abandoned
leases and C2546 transition cases for rc. No weakened assertions or timeout
increases. [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782)
maps test files to `test-fixture-cleanup`. No migration, public DTO/route,
timing operation label, remote script function or statement budget changes.
The dispatcher stays unchanged. Reconcile actual paths at Code. Leave broad
guards and downstream qualification to rc.

## Rollout and exclusions

No deployment in Plan. After ordinary Code, Review and land, the rollout
owner needs an **rc runner image** carrying S1. Follow the
[named server2 rolling rollout](../../docker-stack.md#staged-server2-rolling-rollout-card-0934)
and all stop gates. Verify the broker, `deploy-temp` beside old, smoke and
canary temp, `drain-old` to zero, `redeploy-old`, verify build version,
smoke, canary and Both, then `drain-temp`, `retire-temp` preview and gated
apply, and Retired verification. Maintain continuous dispatch on the ready
runner. A failed gate keeps the healthy runner serving per the runbook.
Rollback uses the prior verified image through the same gates. No server
restart, environment change, manual cleanup or ledger edits.

For latency evidence collect the first ten nonempty passes within 24 h on the
new build, including a multi-row mirror if one occurs. Match summaries to
mutation-lock intervals and row outcomes. Report sample size, median, max,
overruns, held backlog and next-pass progress. Require no new check after
20 s, no unexplained closure and no pass above 25 s. Investigate a breach
with build, load, times and phase evidence. Report missing observations as
unverified. A fast failure alone proves nothing about successful removal.

### Separate follow-ups for the caller

- **Debug brief 1 · Diagnose live `origin_unavailable`.** Correlate a naturally
  occurring all-head refresh with its runner build, directory, time, repository
  wait, Git exit, bounded sanitized error and cancellation source. Distinguish
  admission, child failure, the 15 s timer, pass expiry and caller cancellation.
  The two dry runs (39.4 and 35.6 s, exit 128) cannot settle the live cause.
  Return the evidence and smallest repair proposal. Keep origin proof and
  custody intact. Do not change timeouts or release any directory.
- **Debug brief 2 · Verify live automatic release.** Once refresh is healthy,
  observe a naturally eligible verified quarantine through a maintenance pass
  with scheduled execution off. Correlate the same directory ID, generation
  and build before and after. Require retained evidence where applicable,
  absent worktree and registration, the automatic removal log, closed
  `Pushed` outcome and exactly one matching attention. Verify unpublished
  rows remain held. Report the first failed gate or missing sample. Never
  substitute manual release or manufacture production data.

Neither Debug task is part of S1. Keep
[CARD-2440(b) PC-1–6](2026-12-15-card-2440-cold-reset-quarantine-recheck-plan.md#positive-controls-pending-for-sourcelanding-mutation)
(including the expected-red gaps in PC-3 and PC-6) and
[CARD-2541 PC-1–8](2026-12-20-card-2541-quarantine-auto-release-plan.md#positive-controls-post-land-mutation)
**pending** on their own SourceLanding inventories. No Mutation credit here.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards).
One Linux `Antiphon.SessionRunner.Tests` Integration batch per SHA, shared
workspace/Git operations. The project references SessionRunner, CustodyTestChild
and FakeLlmApi. Only the runner is exercised. Its existing Contracts,
Abstractions, GitInProcess, RepoCommands, Pty, PtyHost/Client, Herdr, Codex
and Observability dependencies stay in place. No new project or dependency.
Keep downstream phone-home, server, agent and E2E consumers in rc.

Both exact filters have n=0. The
[CARD-2616 Linux proxy](2026-12-19-card-2616-plan.md#performance-budget)
has 18 granted green 1–10 result rows, Debian 12, 24 cores, analyzers off,
load 6.57–38.83. Median charged time 65 s, p95 242 s, build/driver p95
233/19 s, combined queue p95 390 s. The p95 row was `20261217-150630-f853`
CP-2 at `4e7f025935004a4a8a30afd1673be2312d2a4bc7`, load 19.75.
[CARD-1722](2026-11-06-ab37b2cf-git-timeout-budgets.md#measured-cases)
measured comparable Linux rehome cases at
`1038d07e66a54b630a1bc1d394923bc7049b73dd`, n=5, p95 up to 2.665 s.

| Phase per run | CP-1 red | CP-2 green |
|---|---:|---:|
| Native build, discovery, driver | 60 + 6 + 14 s | 60 + 6 + 14 s |
| Seven new or extended results, V-1 about 8 s and six at 4 s | 32 s | 32 s |
| Three unchanged results at about 5 s | — | 15 s |
| Expected row, batch and run excluding admission | 112 s | 127 s |

One build per committed SHA. Each case includes 0.5 s preparation and
0.5 s teardown, remainder body. Share `GitTreeTemplate` once per test
process, copy a tiny isolated origin and clone, ledger and clock per case.
Reopen only the pool over the same ledger to witness restart. No AppHost,
host readiness, container, database, migrations, snapshot, HTTP or live
provider. Use fake holders and disk and libgit2 setup. Real local Git proves
linked registration and publication. Keep the assembly's
`ParallelLimiter<ProcessSpawnLimit>` of one. No new sleeps, helper shells
or child hosts. Advance `FakeTimeProvider` for cadence and the pass deadline.
Drive cancellation by events. A wall timeout is never the expiry assertion.

Estimate zero setup/teardown children. Allow 10–30 product Git invocations
for one lease and rehome, 20–60 for two cycles and up to 90 for V-1.
Count actual starts including Git helpers separately from in-process reads.
V-3 retains one existing fault shell and a Git registration listing.
Git for Windows may use three processes per invocation at about 0.6 s per
invocation including launcher children (6–54 s if every call starts Git).
Windows cannot establish the protected deletion result. Keep existing
60 s class guards under the CARD-1722 loaded-Windows exception.

Reserve 8 min charged per row and single-row run (about twice 242 s), plus
13 min queue allowance (twice 390 s) within 21 min hard wall. The two
estimated-minute reservations total 16 min. Apply the overrides below
because import derives a 24 min row timeout from an 8 min estimate. Record actual
slot waits separately. Exit 4 is unrun. Keep TRX, report, exact membership,
SHA, host/load, category, graph, build, waits, wall, per-case phases, file I/O,
Git spans, child exit/drain and teardown under ignored
`.antiphon/checkpoints/<run-id>/`. Use test cancellation and existing child
limits. Mark unobserved splits unknown. Under CARD-2541/CARD-1404 refine
provisional limits toward twice measured p95 from these receipts and the next
three comparable rc runs per platform. Any selection, batch or run expected
or observed over 30 minutes needs Debug with timing evidence.

## Linux verification obligations

TestDesign should finalize the verification design, cost and controls against
the implementation base. The runner defaults and catalogue reads returned
HTTP 200, with a dispatch-eligible Linux default. Use the **native Linux**
lane without a host pin. Other platforms must preserve the existing unsupported
removal result and cannot supply Linux evidence.

Use real scratch leases and matching releases with `TaskSettled: true`
for eligible lingering rows. The convenience release helper omits that flag.
Only the test fixture sets `LingerRetries=0` to create them immediately.
Use fresh ledger reads by `DirId` and verify the old directory independently
of its replacement. Keep existing test setup where it already creates a
qualifying reset. All new cases leave scheduled execution off.

| ID | Method | Required observation on Linux |
|---|---|---|
| V-1 | `C2546WorkspaceSlotRecoveryTests.C2541_Pass_bounds_mirror_and_rotates` | In the same warmed dispatcher arrange three eligible rows A/B/C, with an only-copy file in C. At the due mirror inject 12.825 s of aggregate pass time during A and the remaining 7.175 s during B via scripted probes. Hold A normally. B exhausts the shared budget. C has no scan, timestamp or outcome change. Require a valid independent lease, intact quarantines, no audit, and a summary of 20,000 ms, 3 selected, 2 attempted, 2 held, 0 removed, 1 unstarted. Immediate replay returns the same generation without maintenance. The next qualifying mirror at 15 minutes visits C first and keeps its bytes. Pre-fix C runs in pass one. |
| V-2 | `C2541QuarantineAutoReleaseTests.C2541_Pass_cancels_refresh_wait` | Hold the repository semaphore through `RunUnderRepositoryLockAsync` and call `StartAsync` on a stable pool with one eligible row. Capture the token via the fake's `Scan(path, ct)` overload. Account for 12,825 ms in the probe. Advance elapsed time from 19,999 to 20,000 ms while refresh waits. Require cancellation only at the boundary. Always release the fixture lock and join the pass. Require the budget hold, intact registration, no intent and a live caller. Pre-fix the token stays live and refresh proceeds. |
| V-3 | `C0824WorkspaceSlotRehomeTests.C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean` | Keep the existing holder, unpublished, dirty and failed-refresh checks. Before the final clean success, arm a one-shot fake final scan at `before-quarantine-removal` that advances to expiry and returns empty. Require no intent, unlink or attention. Clear the cut and require the original fresh-pass success, evidence and sibling lease. Pre-fix the tree disappears early. |
| V-4 | `C2541QuarantineAutoReleaseTests.C2541_Pass_resumes_proved_registration` | Two arguments, original or substituted registration. Expire immediately after durable intent. Require complete worktree unlink, original proof and registration still present, row open, no audit. Reopen the pool. Original closes once across startup and another pass. A replacement at the same path with copied pointer and unique bytes stays intact and held. Preserve the sibling. Pre-fix the first pass deletes the registration and closes. |
| V-5 | `C2541QuarantineAutoReleaseTests.C2541_Pass_stops_evidence_copy` | Two small ordered reports. Advance to expiry inside the first `CopyFault` callback without failing the copy. Only the first copy completes. Both sources survive and the row stays open without intent. A fresh pass retains both before closing. Pre-fix the second copy starts. |
| R-1 | `C2541QuarantineAutoReleaseTests.C2541_Pass_propagates_caller_cancellation` | In one case cancel the caller during the scan, then repeat with both tokens cancelled before the probe throws. Require cancellation to escape, no false local outcome, no deletion and usable gates on a fresh call. Remains green on the base. |
| R-2 | `C2546WorkspaceSlotRecoveryTests.InterruptedLeaseReusesTreeAndReplays` | Unresolved preparation blocks a duplicate, sibling recovery proceeds and committed replay preserves generation. |
| R-3 | `C2541QuarantineAutoReleaseTests.C2624_Unpublished_reset_survives_replacement_settlement` | Dirty bytes and an unpublished commit survive after the replacement settles. |
| R-4 | `C2541QuarantineAutoReleaseTests.Low_disk_with_an_open_quarantine_refuses_lease` | Open custody still counts against disk admission. |

### Positive controls pending for item 4 only

Reserve PC-9 onward to keep the earlier inventories distinct. Separate
post-land SourceLanding Mutation only. For each change run just the named
method with `/*/*/Class/ExactMethod`, require the stated assertion red,
restore and repeat green. No zero-test, timeout, build or fixture failure
counts. Code and Review perform no mutations.

| Control | Compiling change | Expected red |
|---|---|---|
| PC-9 | Increase only the shared pass constant to 40 s. | V-1 visits C before the mirror. |
| PC-10 | Forward only the caller token to the automatic row proof. | V-2's scan token remains live at expiry. |
| PC-11 | Omit the interrupted hold's `LastAutoCheckAt` write. | V-1 retries B before C. |
| PC-12 | Let the pass timer cancel the authorized worktree walk after intent. | V-4 finds the worktree still present. |
| PC-13 | Ignore the pass token only in retention. | V-5 observes a second copy. |
| PC-14 | Treat simultaneous caller cancellation and expiry as a normal budget return. | R-1 receives ordinary completion. |
| PC-15 | Grant removal intent after an empty final scan even when the pass has expired, using only caller cancellation for that decision and ledger wait. | V-3 sees `AutoRemovalStarted` on the expired pass. |

### Checkpoints

Proposed Linux rows for TestDesign. At the base the three class prefixes
and each existing method prefix below have one match each. `C2541_Pass_`
has none yet. It adds five methods and six results including both V-4
arguments. V-3 adds one execution to the selection. Inspect exact fresh
TRX names and arguments. Run CP-1 alone at S1-red, then CP-2 alone at
S1-green. No broad suite. Use the checkpoint runner with committed HEAD,
`--rows CP-n --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 8m --total-timeout 8m --hard-wall-timeout 21m --total-timeout-override-reason "CARD-2541 single Linux row at twice comparable p95"`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | tests/Antiphon.SessionRunner.Tests -> bin-c2541-pass-red/ | pass-red | `/*/Antiphon.SessionRunner.Tests/(C2546WorkspaceSlotRecoveryTests*)\|(C2541QuarantineAutoReleaseTests*)\|(C0824WorkspaceSlotRehomeTests*)/(C2541_Pass_*)\|(C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean*)` | V-1, V-2, V-3, V-4, V-5, R-1 | 6 intended assertion failures, R-1 passes, 0 skipped | 7 | 8 |
| CP-2 | S1-green | tests/Antiphon.SessionRunner.Tests -> bin-c2541-pass-green/ | pass-green | `/*/Antiphon.SessionRunner.Tests/(C2546WorkspaceSlotRecoveryTests*)\|(C2541QuarantineAutoReleaseTests*)\|(C0824WorkspaceSlotRehomeTests*)/(C2541_Pass_*)\|(C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean*)\|(InterruptedLeaseReusesTreeAndReplays*)\|(C2624_Unpublished_reset_survives_replacement_settlement*)\|(Low_disk_with_an_open_quarantine_refuses_lease*)` | V-1, V-2, V-3, V-4, V-5, R-1, R-2, R-3, R-4 | 10 passed, 0 failed or skipped | 10 | 8 |
