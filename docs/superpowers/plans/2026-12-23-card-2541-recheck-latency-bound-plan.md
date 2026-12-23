# CARD-2541 item 4 · Bound quarantine rechecks before a workspace lease

Give automatic quarantine rechecks **one 20-second deadline per maintenance pass**.
On expiry, stop the current proof, leave unfinished rows open and continue the
request with its original cancellation token. Only a fully verified removal can
close a row. Keep `ScheduledExecute=false`.

This medium Plan includes the [Linux verification design](#verification-design).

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
| V-1 about 8 s and six other Pass or C2061 results at 4 s | 32 s | 32 s |
| R-3 on both SHAs, R-2 and R-4 on green at 5 s each | 5 s | 15 s |
| Expected row, batch and run excluding admission | 117 s | 127 s |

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

## Verification design

### Inspection

Reviewed at Plan HEAD `416b0f65b0365fd16d94b12436316eb43aa71a52`.
The Linux integration cases below finalize the proposed minimum. All paths
in the first column are in `tests/Antiphon.SessionRunner.Tests/`.

| Bodies read | Boundary and evidence |
|---|---|
| `C2546WorkspaceSlotRecoveryTests` · InterruptedLeaseReusesTreeAndReplays, BusyWriterOwnsSlotPastWarning, Runner, frames, SlotLog | Dispatcher Workspace, MutateAsync and mirror → executor PrepareMirrorAsync, MaintainAsync → pool recovery, selection and actual lease → V-1, R-2. |
| `C2541QuarantineAutoReleaseTests` · settled release, QuarantineSettledAsync, ResetScan, SettleReplacementAsync, both C2624 cases and disk refusal | StartAsync and MaintainAsync → ScanHolders, RefreshOriginAsync, RepositoryGitAsync, RetainEvidence, RequirePoolAdmission → V-2, V-5, R-1, R-3, R-4. |
| `C0824WorkspaceSlotRehomeTests` · C2061 settled lingering and C2126 registration restart, both branches | CheckAndRemoveSettledQuarantineAsync → DisposeScheduledWorktreeAsync, cancellable MutateAsync, DeleteOwnedAsync and its Linux walk → FinishInterruptedQuarantineAsync, CloseQuarantineAsync → V-3, V-4, R-1. |
| `C0824SlotScratch`, ScratchGit, ProcessSpawnLimit, C1722GitTimeoutBudgetTests | Shared template, local refs, fake disk, probes, CopyFault, launcher and timeout inventory → all cases and Cost. |

Use the real Linux slot pool, ledger replacement, linked registrations and
descriptor-relative deletion in SessionRunner.Abstractions. The dispatcher
fixture supplies the pool that `PhoneHomeCommandDispatcher.Workspace`
would create. The default Linux probe is `ProcWorkspaceSlotProcessProbe`.
Script its results, disk space and clock. FakeProcesses only exposes Holders.
For token observations add a test-local callback to ResetScan's
`Scan(path, ct)` overload, preserving its old behavior when unarmed.
Use the existing `RunnerWorkspaceService.RunGitCoreAsync` kill, reap and
reader drain path. Review timing from before selection, disposal of both
sources, token flow through waits, inventory, enumeration and ledger writes,
and the shield on both registration paths. The cut exercises the worktree
walk directly. Registration walk shielding is a source check. The blocked
wait starts no stalled child.

### Delivery inventory

Zero new or changed asynchronous deliveries. The mirror caller awaits a result
under the same mutation lock. There is no producer queue, enqueue failure,
recipient session or prompt. V-1 consumes the real dispatch result, matches
the leased slot and checkout and resends the same preparation. R-2 exercises
reply loss. V-4 recovers a persisted removal intent by directory ID. The
attention entry is part of the close write. Logs alone prove neither lease
nor removal. No live broker, socket peer or transcript is simulated as proof.

### Linux fixture

Use `C0824SlotScratch.Create()`, automatic release enabled, fence clear,
`ScheduledExecute=false` throughout. Remove the explicit true setting in
the selected V-3 and R-3 fixtures only. Preserve their other assertions.
Keep Rehome's existing Linux marker. In portable classes exercise the
existing unsupported hold off Linux before arming Linux-only callbacks.
Require the locked open row, `automatic: protected_removal_unsupported`,
intact tree and no audit there. No new skips or policy changes.

For lingering rows use a named holder on just the old path, fixture-only
`LingerRetries=0` and a matching release with `TaskSettled: true`.
Neither Release nor ReleaseFrame supplies that bit. Require quarantined,
a rehomed slot and the original directory and settled lease generations.
Clear the holder. For one clean row V-2, V-4, V-5 and R-1 can reuse
QuarantineSettledAsync's eligible settled reset with its scan cleared.
Reject an ineligible or already visited setup. Keep scripts local to
each case and clear them in finally.

Read fresh ledger snapshots by `DirId`, checking the same path, slot, task
and generations. A **budget hold** means open, null disposition and close
time, check time at the fake interruption, outcome
`automatic: recheck_budget_exhausted` and zero matching release attentions.
Before intent require false AutoRemovalStarted, null registration proof,
original bytes, locked registration and pointer. A **close** requires both
roots absent, Pushed, ClosedAt at fake completion, outcome
`removed: automatic settled-task recheck` and exactly one
`WorkspaceSlotCodes.QuarantineAutoReleased` with Detail equal to DirId.
Confirm no other directory was closed. Record observations in callbacks and
assert on the joined operation. Fail on a missed cut.

### Proves it works now

V-1 · `C2546WorkspaceSlotRecoveryTests.C2541_Pass_bounds_mirror_and_rotates`
uses one warm Runner. Mirror and quarantine A, B and C before maintenance
is due. Space their At values by one fake tick or more. Commit one file
only on B before its holder release, confirm its SHA absent at origin,
and leave one untracked file in C. Save the old paths and unique bytes.
Use an independent `Extra(1)` request for the due mirror.

- Advance to 15 minutes from first preparation. Count scans by old path,
  excluding setup and the new lease. At A charge 12,825 ms and return a
  holder. At B charge 7,175 ms and return empty. These advances model
  aggregate elapsed work. They do not change the real 5 s probe limit.
- First assert zero C scans (base visits C). Require A then B only,
  A's ordinary `automatic: holders` and timestamp at +12,825 ms, B's
  budget hold at +20,000 ms with original local HEAD and bytes, C's
  unchanged outcome, timestamps, proof and bytes. All three stay open
  and locked. Check the actual result, task, preparation, leased path
  distinct from A/B/C, matching generation, requested branch and SHA.
- Capture structured fields in SlotLog. Expect one nonempty summary with
  (budget ms, elapsed ms, selected, attempted, held, removed, unstarted,
  expired) = (20000, 20000, 3, 2, 2, 0, 1, true) and two matching row logs.
  Immediate replay gives the same lease and no new pass.
- Advance to exactly 15 minutes from the **start** of the due mirror,
  including the 20 seconds already spent. Replay. C must go first.
  Let its real dirty hold commit. Advance 22 s once in the per-row log
  callback for C to model delayed return. Require that dirty result and
  bytes preserved, no A/B attempt or stamp change, and one further
  summary (20000, 22000, 3, 1, 1, 0, 2, true). Check B's first stamp
  directly before rotation so a missing stamp cannot hide behind a tie.

V-2 · `C2541QuarantineAutoReleaseTests.C2541_Pass_cancels_refresh_wait`
holds the real repository semaphore with RunUnderRepositoryLockAsync.
With no transitions, competing ledger writer or due settlement, invoke
StartAsync directly inside the callback. Its synchronous prefix reaches
the first empty scan, records its token and advances 12,825 ms. The first
incomplete await is the repository wait. Require scan reached and pass
pending. Advance 7,174 ms, record live token and pending task, then 1 ms
and record cancelled token. Only if cancellation was observed, join the
pass while still holding the semaphore, bounded by test cancellation.
Otherwise leave the callback immediately so the base can progress. Always
release and join even on failure. Assert the 19,999/20,000 ms token pair
first (base live/live), no refresh entered while blocked, normal completion,
live caller and budget hold. No polling or race against the 15 s child cap.

V-3 · `C0824WorkspaceSlotRehomeTests.C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean`
keeps the existing holder, local commit, dirty and failed fresh fetch
sequence. Require `automatic: origin_unavailable` while time remains.
On the next clean pass use `before-quarantine-removal` only to arm the
next holder callback on this path. Advance 20 s **inside** that final
scan and return empty. Assert it ran once, then no intent (base true),
budget hold and no unlink. Disarm. With the existing maximum of zero
and ample disk, a new B lease must still throw PhoneHomeAdmissionException
with PoolDegraded. A fresh pass must give the original close, retained
task.md bytes, successful B lease and uncertified-release hold.

V-4 · `C2541QuarantineAutoReleaseTests.C2541_Pass_resumes_proved_registration`
has two argument results, false for original and true for replacement.
Keep a live B sibling with a marker and saved registration pointer. On
clean A use the sole new inert PhaseCut immediately after the durable
intent write, before the worktree walk. Capture the on-disk row and advance
21 s in one step. Require the cut once, the worktree absent, then the
original locked registration present (base absent). Compare proof path,
leaf, raw gitdir pointer and nonempty entry sequence by value at intent
and after return. Require AutoRemovalStarted and a budget hold. Dispose
and reopen over the same ledger.

- **false** · Exercise the second deadline too. On restart use a test
  TimeProvider forwarding timestamps, frequency and UTC to the scratch
  clock and timers to a separate frozen FakeTimeProvider. At the first
  recovery Git call with both roots absent (the final listing), use
  `GitCallForTest` to advance only elapsed/UTC by 20 s. This models a
  late timer callback without cancelling Git. Require a successful listing
  path, both roots gone, proof retained and a budget hold before close.
  Disarm. A fresh pass must close. A further pass preserves the close
  time and single attention.
- **true** · Between owners move the original registration aside, retaining
  its inode. Recreate the path with copied pointer and unique bytes as in
  C2126. StartAsync must leave it intact and open with
  `automatic: registration_changed`, original proof and zero release
  attentions. Both cases preserve B's lease, marker and registration.

V-5 · `C2541QuarantineAutoReleaseTests.C2541_Pass_stops_evidence_copy`
plants only a.md and b.md under .antiphon/reports after quarantine.
Record ordered CopyFault sources. Advance 20 s on a.md and return null
so the physical verified copy completes. Assert one copy (base two),
exact retained a.md bytes under task/generation, absent retained b.md,
both original files intact and budget hold. Clear the callback. A fresh
pass must retain both correctly and close.

### Guards the regression

R-1 · `C2541QuarantineAutoReleaseTests.C2541_Pass_propagates_caller_cancellation`
is one result. Reuse the open clean row with fresh caller sources linked
to the test token. First throw an unrelated cancellation from the scan
with both sources live. Then cancel only the caller. Then advance 20 s
and cancel the caller before the probe throws. Each must propagate
OperationCanceledException with the test token live. Require no false
budget stamp, intent, deletion or audit. Finally cancel just the caller
at the V-4 intent cut without throwing in the callback. Require cancellation,
the still-present worktree, registration and durable proof. Start again
with a live token. Require `automatic: worktree_reappeared`, open and
unaudited. This both exercises the gates again and distinguishes caller
cancellation from shielded local expiry.

| ID | Existing method | Decisive result |
|---|---|---|
| R-2 | `C2546WorkspaceSlotRecoveryTests.InterruptedLeaseReusesTreeAndReplays` | Failed preparation refuses a duplicate while the sibling recovers. Lost reply replays one committed generation. |
| R-3 | `C2541QuarantineAutoReleaseTests.C2624_Unpublished_reset_survives_replacement_settlement` | After B settles, the old reset has no settled generation. Dirty bytes then a clean unpublished detached commit survive with the specific dirty and history holds. |
| R-4 | `C2541QuarantineAutoReleaseTests.Low_disk_with_an_open_quarantine_refuses_lease` | 50 GiB free on 1000 GiB gives PoolDegraded with open custody, 100 GiB admits the new lease. |

### Guard inventory

These item 4 IDs continue at 9. Each guard has one control. D-4 is
included because the operational ceiling depends on its measurement.
Admission limits, eligibility and the pre-existing publication, dirt,
fence and custody predicates do not change. R-2–R-4 protect their callers.
The two earlier batteries remain independent.

| Guard | Decision and invariant | Control |
|---|---|---|
| G-9 | D-1 · One inclusive 20 s allowance across rows. Stop before the untouched suffix. | PC-9 |
| G-10 | D-2 · Propagate the linked deadline into the active proof and repository wait. | PC-10 |
| G-11 | D-2 · Persist one interrupted hold with a rotation timestamp. | PC-11 |
| G-12 | D-3 · Shield the committed root's walk from local expiry only. Same rule for registration. | PC-12 |
| G-13 | D-2 · Finish the current verified copy and start no further copy after expiry. | PC-13 |
| G-14 | D-2 · Caller cancellation wins even at expiry and during unwind. | PC-14 |
| G-15 | D-3 · Final scan, ledger wait and intent grant must still be in budget. | PC-15 |
| G-16 | D-3 · A completed worktree walk grants no extra time for the registration. | PC-16 |
| G-17 | D-3 · The durable intent carries exact registration authority before removal. | PC-17 |
| G-18 | D-3 · A fresh recovery cannot close a substituted registration. | PC-18 |
| G-19 | D-3 · The caller can still interrupt a committed unlink. | PC-19 |
| G-20 | D-3 · Reapply elapsed time before closing even with no timer signal and no roots left. | PC-20 |
| G-21 | D-3 · A confirmed recovered close records one release attention. | PC-21 |
| G-22 | D-2/D-3 · An expired proof cannot make an unpublished row count as released. | PC-22 |
| G-23 | D-3 · An intent with a present tree stays held on recovery. | PC-23 |
| G-24 | D-4 · Report elapsed time through unwind, including any overrun. | PC-24 |
| G-25 | D-2 · Interrupted rows still count for admission before the next lease. | PC-25 |

### Positive controls

**Pending, binding required after Code.** Each row is one named variant
in `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs`. All are
`higher-tier-required` (`binding-missing`). Bind the exact compiling
changes, preimages, assertion sites, filters and argument identities at
confirmed O/L under the [mechanical contract](../../mechanical-pc-contract.md).
Code runs V/R. Ordinary Review checks evidence and reachability before
land. Only separate Linux SourceLanding Mutation runs **all 17**.

| PC | Variant, compiling defect and reachability | Detecting method | Expected red |
|---|---|---|---|
| PC-9 | Long pass · Raise only the common duration to 40 s. B finishes a history refusal with time left. | `/*/*/C2546WorkspaceSlotRecoveryTests/C2541_Pass_bounds_mirror_and_rotates` | First pass C scan count 0 → 1. |
| PC-10 | Detached wait · Pass the caller alone into CheckAndRemoveSettledQuarantineAsync. The outer elapsed check cannot cancel the captured scan token. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_cancels_refresh_wait` | Token cancelled at 20,000 ms true → false. |
| PC-11 | Lost rotation · Skip LastAutoCheckAt only for a budget hold. B was previously unchecked. | `/*/*/C2546WorkspaceSlotRecoveryTests/C2541_Pass_bounds_mirror_and_rotates` | First B check time start + 20 s → null. |
| PC-12 | Unshielded walk · Give the worktree DeleteOwnedAsync the original pass token through the walk. The intent cut cancels it before the first recursive step. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_resumes_proved_registration` | Both · worktree exists false → true. |
| PC-13 | Unchecked retention · Disable pass cancellation and elapsed checks only inside automatic RetainEvidence. Both files fit the caps. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_stops_evidence_copy` | First-pass copy count 1 → 2. |
| PC-14 | Swallowed caller · Return normally on coincident cancellation from the pass catch, bypassing its caller rethrow on this exit. Keep single-source behavior. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_propagates_caller_cancellation` | Both cancelled · expected OperationCanceledException → normal return. |
| PC-15 | Late grant · After the final empty scan use caller-only cancellation through the intent lock and decision, omitting that decision's elapsed veto. Earlier proof is clean. | `/*/*/C0824WorkspaceSlotRehomeTests/C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean` | Expired pass AutoRemovalStarted false → true. |
| PC-16 | Extended authority · Carry the shield across the root boundary through registration validation and grant, using only the caller there. The original proof matches. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_resumes_proved_registration` | Both · registration present after first pass true → false. |
| PC-17 | Lost proof · Store null instead of the computed proof on intent. Keep the worktree grant and expiry cut. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_resumes_proved_registration` | Both · saved proof present true → false. |
| PC-18 | False recovery · At the leaf mismatch in FinishInterruptedQuarantineAsync commit the automatic close and return success instead of a hold. The copied pointer passes the name check. Later inventory cannot mask the early close. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_resumes_proved_registration` | True only · open after restart true → false. |
| PC-19 | Ignored caller · Disconnect the walk source from the caller after grant as well as detaching the timer. Keep the next root's caller veto. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_propagates_caller_cancellation` | Caller at intent · original worktree present true → false. |
| PC-20 | Late close · Ignore elapsed expiry from the recovery listing through the close mutation, keeping token checks. The clock advances with timers frozen. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_resumes_proved_registration` | False only · open after the listing true → false. |
| PC-21 | Double audit · Append a second identical release attention in the automatic close write. Only the original reaches that write. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_resumes_proved_registration` | False only · matching attention count 1 → 2. |
| PC-22 | False settlement · In the budget hold write set ClosedAt to now as well. Leave paths and timestamp untouched. B is the sole interrupted row. | `/*/*/C2546WorkspaceSlotRecoveryTests/C2541_Pass_bounds_mirror_and_rotates` | First B snapshot IsOpen true → false. |
| PC-23 | Intent alone · At recovery's present-worktree refusal close automatically and return success. The caller cut left both roots in place. | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Pass_propagates_caller_cancellation` | After restart IsOpen true → false. |
| PC-24 | Clipped measurement · Cap only the logged elapsed milliseconds at the budget. The second row-log callback advances time after a completed hold. | `/*/*/C2546WorkspaceSlotRecoveryTests/C2541_Pass_bounds_mirror_and_rotates` | Second summary elapsed ms 22000 → 20000. |
| PC-25 | Free capacity · In RequirePoolAdmission skip the degraded-count refusal when an open budget hold exists. Both admission calls use this helper. One open row, maximum zero and healthy disk isolate the count. | `/*/*/C0824WorkspaceSlotRehomeTests/C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean` | Before fresh pass · B lease refused with PoolDegraded → B lease succeeds. |

Use one method per phase. Bind V-4's unique method prefix with trailing
`*` for argument expansion per the [Mutation driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451).
Require fresh baseline, break/red and exact byte restore/green with
forced builds, verified outputs and TRX per phase. Exits 0/1/0, zero
skips. Single-result methods pass/fail/pass. Both V-4 arguments pass
on baseline and restore. Mutant reds are exactly the marked arguments
with any other argument green. Reject zero, extra or missing results,
setup/build errors, timeouts and unrelated reds. Keep per-attempt
evidence and restoration records outside the snapshot. No snapshot pushes.

### Out of scope

- No deployment or live performance verdict. The 25 s ceiling is a
  provisional operating target. Fake time proves the 20 s decision and
  overrun accounting. Use the [rollout sample](#rollout-and-exclusions)
  for real latency. Keep both [Debug briefs](#separate-follow-ups-for-the-caller)
  separate, including live `origin_unavailable` diagnosis and automatic
  release acceptance with scheduled execution off.
- Leave CARD-2440(b) PC-1–6 (including PC-3/6 gaps) and the earlier
  CARD-2541 PC-1–8 pending. No historical credit or cost here.
- No new tests for unchanged direct-store ownership, terminal release,
  manual release, idle retirement or the real child crash. The direct
  factory passes no pool logger. Require D-4 on the logged phone-home
  path. V-4 uses durable restart, C2126 keeps the process-kill proof in rc.
- Repeating Git, hashes or ownership checks against outside writes during
  one operation adds unsupported complexity (CARD-2590). The changed
  registration is a new recovery admission after disposal of the owner.

### Existing tests affected

Only C2546WorkspaceSlotRecoveryTests, C2541QuarantineAutoReleaseTests and
C0824WorkspaceSlotRehomeTests enter ordinary scope. Extend C2061 in place
for C1722GitTimeoutBudgetTests. The CARD-1782 `test-fixture-cleanup`
match names TestFixtureCleanupGuardTests for rc. No migration, public
DTO/route, timing operation label, remote script function or statement
budget changes. No dispatcher, limiter or Linux policy edit. Preserve the
existing rc cases listed in S1.

### Cost

**Ordinary V/R floor (Code) 16 min** = 8 + 8 for the two exact filters
below. **PC floor (Mutation) 85 min** = 17 separate variants at 5 min
each. Combined floors **101 min**. Allow another 4 min for discovery
and reporting, plus cold launcher setup if needed (about 85 s once per
stage in the [CARD-2546 sample](2026-12-18-card-2546-plan.md#measurements-and-budgets)).
This Linux import reported 75 s for the checkpoint tool bootstrap alone.
Exclude authoring, binding and broker waits. No combined long run.

Use the [measured proxies](#performance-budget). The same dispatcher
fixture's six-result red row `20261219-000854-3f9d`, SHA
`a98827ec5e8e498ac3141b07ce413e7d941363b5`, Debian 12 host
`0a7724e724ef`, load 14.40, took 95.328 s including 73.790 s build,
7.383 s tests and zero admission. A single red observation cannot size
the tail. Retain the broader 18-row p95 and provisional CARD-1404
collection above. Per PC allow 90 s each for baseline, mutant and
restored phase (60 build, 20 driver/discovery, up to 10 case setup,
body and teardown), plus 30 s edit/restore and evidence. No sharing
across mutations to the same file. Apply the same 8 min execution limit
per phase. Investigate any selection, batch or run over 30 min via Debug.

**R10/R11.** Estimated starts per result, including the leases used to
arrange state in the product column. One Linux Git invocation starts one
main process. The helper allowance covers local transport and packing.
Windows estimates use up to three processes per Git invocation and 0.6 s
per measured invocation including its launcher. Full-path comparisons
are sizing estimates only. Windows takes the unsupported branch.

| Cases | Setup / product Git / teardown | Extra Linux children estimated | Windows Git starts and cost at high end |
|---|---|---|---|
| V-1 | 0 / 60–90 / 0 | up to 12 helpers | 270, 54 s |
| V-2, V-5, R-1 each | 0 / 10–30 / 0 | up to 4 helpers | 90, 18 s |
| V-3 | 0 / 20–60 / 0 | up to 12 helpers, 1 existing fault shell and 1 assertion Git | Linux-only, equivalent 183 plus shell, about 37 s |
| V-4 each argument, R-2, R-3 each | 0 / 20–60 / 0 | up to 8 helpers | 180, 36 s |
| R-4 | 0 / 20–60 / 0 | up to 8 helpers and 1 existing fault shell | 180 plus shell, about 37 s |

- Share GitTreeTemplate once per process. Each case owns a tiny copy,
  clock, ledger, fakes and callbacks. Use files and ScratchGit for data.
  Keep real lease and release history for registration, generation and
  settlement authority. Real local Git is justified here because those
  physical effects and runner fallback must agree with protected deletion.
  Count spawned Git separately from in-process answers in Argv using
  `git.spawned` and available child traces. Unknown helper counts stay
  unknown. No new shell, host, command-text or launch-count assertions.
- Three rows expose completed, interrupted and untouched work. Two
  reports expose the copy boundary. One sibling detects collateral loss.
  Reuse saved proofs and a single snapshot per decision. Index snapshots
  by ID. Avoid per-file rescans and repeated ledger scans per candidate
  that can grow quadratically. Use only fake advances and call/return
  signals. The 60 s class limits are watchdogs. Keep existing external
  limits, record phase gaps and attribution as in the performance budget.
- Independent scratches could overlap, but actual Git children justify
  the assembly-local ProcessSpawnLimit of one. Two native builds, one
  per SHA, at most one cold. One filter per build saves four redundant
  builds versus three class runs on each SHA, about 4 min at 60 s each.
  No Unit shards, cross-SHA reuse or additional setup needed.

### Checkpoints

Closed ordinary scope on native Linux, no host pin. Commit and push
S1-red before CP-1, then S1-green before CP-2. Run only the selected row
on each SHA. The two labels identify receipts for native bin/obj builds.
For each row substitute its ID for CP-n and use the checkpoint runner.

```sh
scripts/antiphon checkpoints run \
  --plan docs/superpowers/plans/2026-12-23-card-2541-recheck-latency-bound-plan.md \
  --rows CP-n --expected-source-sha "$(git rev-parse HEAD)" \
  --row-timeout 8m --total-timeout 8m --hard-wall-timeout 21m \
  --total-timeout-override-reason "CARD-2541 single Linux row at twice comparable charged p95"
```

The default total is 42 min for the unused union and 30 min per selected
row. The CLI supplies totalTimeoutOverrideReason for the measured override.
The broker default is 45 min per acquisition, constrained here by the
21 min hard wall, leaving 13 min for admission at full execution cost.
Wait on exit 75. Exit 4 is unrun. Preserve each CHECKPOINT line and
`.antiphon/checkpoints/<run-id>/rows/CP-n/run.trx`. Min is the
`--min-executed` floor. Check exact fresh class, method, argument,
assertion and count membership, clean source and verified build.
Five new Pass methods give six results including both V-4 arguments.
CP-1 includes extended C2061 and R-3 with its scheduling opt-in removed.
Expect only V-1 through V-5 red at the first indicated assertions.
CP-2 adds the two unchanged callers. No skips or wildcard extras.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | tests/Antiphon.SessionRunner.Tests -> bin-c2541-pass-red/ | pass-red | `/*/Antiphon.SessionRunner.Tests/(C2546WorkspaceSlotRecoveryTests*)\|(C2541QuarantineAutoReleaseTests*)\|(C0824WorkspaceSlotRehomeTests*)/(C2541_Pass_*)\|(C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean*)\|(C2624_Unpublished_reset_survives_replacement_settlement*)` | V-1, V-2, V-3, V-4, V-5, R-1, R-3 | 6 intended assertion failures, R-1 and R-3 pass, 0 skipped | 8 | 8 |
| CP-2 | S1-green | tests/Antiphon.SessionRunner.Tests -> bin-c2541-pass-green/ | pass-green | `/*/Antiphon.SessionRunner.Tests/(C2546WorkspaceSlotRecoveryTests*)\|(C2541QuarantineAutoReleaseTests*)\|(C0824WorkspaceSlotRehomeTests*)/(C2541_Pass_*)\|(C2061_SettledLingeringQuarantineReleasesOnlyWhenPublishedAndClean*)\|(InterruptedLeaseReusesTreeAndReplays*)\|(C2624_Unpublished_reset_survives_replacement_settlement*)\|(Low_disk_with_an_open_quarantine_refuses_lease*)` | V-1, V-2, V-3, V-4, V-5, R-1, R-2, R-3, R-4 | 10 passed, 0 failed or skipped | 10 | 8 |
| CP-3 | Repair-green | tests/Antiphon.Tests.Invariants -> bin-c2541-cleanup/ | fixture-cleanup | `/*/*/(TestFixtureCleanupGuardTests*)/*` | test-fixture-cleanup | 1 passed | 1 | 8 |
| CP-4 | Repair-red, Repair-green | tests/Antiphon.SessionRunner.Tests -> bin-c2541-interruption/ | interruption | `/*/*/C2541QuarantineAutoReleaseTests/C2541_Interrupted_registration*` | V-6, R-5 | 3 recovery failures before repair, 8 passed after | 8 | 8 |

#### Round 2 repair (Review 16d55ecf)

Run CP-4 alone on repair red. Run CP-1 through CP-4 serially on repair
green, sharing the runner build. CP-1 and CP-2 now include the earlier
rotation and cancellation cases (11 and 13 green). CP-3 retains the
previous repair's fixture guard. Use the same 8 minute row limit.
The prior three rows took 139 seconds total. Allow the V-4 per-case
cost for each additional isolated registration and live sibling.

- V-6 interrupts actual unlinks after gitdir, inside a nested directory
  (after also stopping before the first child) and before root unlink.
  Reopen the ledger and require one durable automatic close and intact B.
- R-5 substitutes the empty registration or its parent, adds or edits a
  child, or removes a later child out of order. Require an open hold,
  zero releases, intact remaining contents and intact B.
