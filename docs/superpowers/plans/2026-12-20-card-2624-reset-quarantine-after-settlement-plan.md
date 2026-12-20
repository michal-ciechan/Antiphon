# CARD-2624 — Recheck a reset quarantine after the replacement lease settles

**CARD-2541 already fixed selection on master.** Keep the fix in
`766366ec2e679b3f69209aa651cbedd4e6ee6619`. Add the missing regression coverage in
one test-only slice. The decisive order is a failed reset under B, a successful
lease to B elsewhere, B's terminal release, then maintenance on the old directory.
The old row must remain eligible with a null lease generation. Only the existing
publication and custody checks can authorize removal.

The card reports directory `af8a1148abf1` at `ws-04-d5` after task
`04cfaf7c` (lease 114). The reset was attributed to `fa345882`, which
received `ws-04-d6`. Below A denotes the previous task and B the new one.
The card supplies the incident details. The code comparison uses `origin/master` at
`bc2766ba39eb5ed60565a75f9de20fff6bba967f` on 2026-12-20.
`Pool` below means `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs`.
Current line numbers use that base. Historical line numbers use the immediate
pre-fix parent `4d22c8617b8f64424fba1b7a871ec631f9597859`.

## Root cause and ground truth

| Card assumption or observation | What the code does | Consequence |
|---|---|---|
| The previous user A owned the old directory, yet the reset row names the incoming task B. | `Pool:341–360` reserves the slot for B, advances the lease counter and clears `SettledRelease`. A failure at `:225–235` quarantines before `StampLease` (`:446–449`). `PrepareQuarantineAsync` records B and the old directory generation, with a settled generation only for a qualifying settled release (`:1501–1518`). | B requested the preparation. B never received a lease stamp on that path. The null is correct. |
| CARD-2403 retries ran out on that lease. | `Pool:416–424,817–829,1047–1062` passes a null retry budget on lease reset. The bounded retries belong to release reset (`:693–700`) and recovery (`:626–630`). Free preflight has its own earlier scan (`:1029–1035,1122–1124`). | Let preflight pass and fail the reset scan. A failed preflight gives a different class and reason. |
| The old filter skipped this shape. | **Confirmed** at the parent. `Pool:328–340,1505–1508` wrote B and null. Even a matching `IsSettledRecheckableReset` at `:1723–1726` sat behind `SettledLeaseGeneration > 0` at `:1753–1757`. The other arms were cold reset and abandoned lingering. `:1804–1805` separately gated removal on scheduled execution. | The selector excluded the open row before any proof or hold outcome. Later settlement could never fix that selection. |
| B's release should supply the missing generation. | `Pool:1447–1475,1550–1596` records the quarantine and re-homes the slot. Repicking advances the lease again. The reconciler sends `taskSettled: true` (`server/Application/Services/WorkspaceSlotReleaseService.cs:48–62`). `Pool:540–576,598–602,714–727,747–768` settles the matching current lease and clears its task. Ownership at `:1003–1013` would reject the replacement's lease stamp on the old directory. | The two paths share a logical slot and task ID. Their directory and lease generations are distinct. Backfilling would create a false ownership claim. |
| The selector still needs a new arm. | Current `Pool:1729–1775` admits open `filesystem/reset` rows with a task, null generation, no `pid=`, no `residue:` prefix and either `scan incomplete` or a `clean: ` refusal. The nullable pattern `is <= 0` rejects zero and negative values while allowing null. `:1808–1809` uses `AutoReleaseVerifiedQuarantines` (default true, `src/Antiphon.SessionRunner/PhoneHomeWorkspaceSlotSettings.cs:27–31`). | CARD-2541 already admits the incident shape even while B works elsewhere. Settled rows still require their lease proof. |
| Eighteen minutes was enough to expect a check. | `src/Antiphon.SessionRunner/RunnerWorkspaceSlotExecutor.cs:45–65,113–124` runs maintenance on operations at startup and at most once per 15 minutes thereafter, potentially before release. `Pool:30,1770–1804,2313–2325,2511–2515` considers up to four eligible rows ordered by last check then creation. A hold stamps `LastAutoCheckAt` and `Outcome`. Success writes `ClosedAt`, `Disposition`, `Outcome` and attention (`:1716–1727`). | A qualifying operation must trigger maintenance. A first-pass success can have null `LastAutoCheckAt`. An open quarantine counts toward degradation and disk admission (`RunnerWorkspaceSlotLedger.cs:148–149`, `Pool:283–300`), while the replacement slot can be reused. |

## Decisions

- **D-1. Keep one owner for eligibility.** Retain `IsAutoRecheckable` and the
  existing removal path, as documented in [session runtime invariants](../../session-runtime-invariants.md#runner-workspace-slots-card-0824-s1).
  Reject a task-ID join, copying either lease generation, waiting for B to finish,
  a ledger migration, a second sweep and a new timer. The old directory is
  independently verifiable. Changing a closed row's timestamp would give an
  unrelated red assertion without addressing selection.
- **D-2. Fail closed on unpublished or uncertain work.** A selected row only
  authorizes inspection. Preserve active-path exclusion, workspace admission,
  the switch, fence, Linux requirement, ownership by slot and directory generation,
  direct-store identity and complete empty holder scan (`Pool:1812–1852`).
  For a null generation `QuarantineBranch` returns null (`:1766–1768`), since the
  recorded branch can belong to another lease. The fresh atomic, pruning origin
  fetch, recorded and current HEAD and HEAD reflog reachability, marker, status
  and tracked-index checks still apply (`:1283–1357,1854–1878`). Preserve evidence
  retention, nested repository custody, protected disposal and durable removal
  intent (`:1880–1891,1973–2045`). Any uncertainty leaves custody with the runner.
  Never use an operator loss disposition in automatic maintenance.
- **D-3. Extend the existing integration fixture.** Its W-3 and W-4 leave B
  leased (`tests/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests.cs:74–120`).
  Keep those live-owner witnesses. Add explicit post-settlement cases alongside
  them. A selector-only unit test, a fabricated ledger row and a simulated
  terminal flag in the test ledger all miss the actual transition. Follow
  [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29).
  No concurrent outside writer, extra path checks or new production seam.
  Read-side findings are notes. Loss of unpublished work blocks acceptance.

## Slices

### S1 — Exercise the old directory after B releases the replacement

Only change `tests/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests.cs`.
Use two committed checkpoints within this one slice. First add V-1 and its
small shared setup and run CP-1. Then add R-1 using the same setup and run
CP-2, including the existing controls. Commit and push each part before its
run. Keep production, the ledger schema, settings, operator routes and
existing assertions unchanged. No restart is needed for this test change.

## Verification design

### Inspection and delivery boundary

Drive the real pool from lease to on-disk ledger and filesystem. The terminal
request is the runner boundary (`src/Antiphon.SessionRunner.Contracts/WorkspaceSlotContracts.cs:77–80`).
Use the reconciler's flag explicitly. The convenience `C0824SlotScratch.Release`
omits it. Read a fresh `pool.Ledger()` after each transition and identify the
same quarantine by `DirId`, path, slot, directory generation and task. No new
asynchronous delivery, session input or recovery protocol is introduced.

### Red witnesses and provenance

The original red came **before** the master fix. Code task
`ca8cc432-4b3d-451d-a5d5-c7507aab772c` (read with
`scripts/antiphon delegate status ca8cc432`) reports these Linux results for
[CARD-2541 W-3 and W-4](2026-12-20-card-2541-quarantine-auto-release-plan.md).
Both enabled scheduled execution to isolate selection.

| Reported checkpoint | Tested SHA and run | Relevant result |
|---|---|---|
| CARD-2541 CP-1 | `0aad5ff73d172046cb20c8d32e97fa2e79d47d9a`, `20261220-091641-9fa1` | 8 executed, 6 failed, 2 passed, 0 skipped. W-3 and W-4 each reached a null outcome after maintenance, with B leased and the dirty bytes preserved in W-4. |
| CARD-2541 CP-2 | `5768d0d796c8182ee290442582562dfb9f7a99d1`, `20261220-092427-ceba` | 8 passed, 0 skipped. W-3 removed the verified old directory and W-4 recorded the dirty hold. |

The pool and fixture files at each tested SHA match their respective landed
parent and fix above by `git diff`. Those receipts cover the live-owner
sequence only. The new tests must also fail at the specified decision if
the old selector returns. **Both fresh checkpoints should pass on this base.**
Do not revert CARD-2541, fabricate a failing fixture, run a mutant in Code
or relabel the earlier receipts as fresh post-settlement reds. If the new
sequence really fails, retain the pushed failing test and TRX, identify
the first divergent transition and report it before changing release authority.

### Shared arrangement

1. Use `C0824SlotScratch.Create()`, `ResetScan` and `scratch.Pool(..., processes: scans)`.
   Set `ScheduledExecute = true` to isolate the selector as in W-3. Keep
   automatic release enabled. Lease A and call the existing
   `QuarantineDuringLeaseAsync(scratch, pool, scans, a, false, ct)`
   (`:373–417,435–450`). It releases A, lets preflight succeed, fails the
   old path's reset, verifies the replacement is leased to B and clears the probe.
2. Require one open `filesystem/reset` row at A's path with B's task ID,
   null `SettledLeaseGeneration`, null outcome and check time, and on Linux
   an incomplete scan without a PID. Capture its identity and require the
   recorded HEAD to equal `scratch.Base` on Linux.
   Require B's slot ID to match, a different path, a newer directory
   generation and a newer lease than A. Verify B's checkout before release.
3. **Before any maintenance**, call
   `await pool.ReleaseAsync(new(b.SlotId, b.Generation, TaskB, TaskSettled: true), ct)`.
   Require `released`. Verify the slot is Free at B's path, with B's lease
   and directory generations, null current task and `LastTaskId == TaskB`.
   The old row must still be open, unchanged and unchecked. Check that both
   directories exist. B's free checkout no longer needs to contain `b.txt`.
4. Advance the fake clock 15 minutes before each `await pool.MaintainAsync(ct)`.
   Check the replacement slot remains Free with the same path, generations
   and existing directory after every pass. Off Linux, follow `AssertUnsupported`
   and verify preservation. Only native Linux exercises removal.

### Proves it works now

**V-1** — `C2624_Verified_reset_closes_after_replacement_settles`.
Leave the abandoned checkout clean and published. After one pass require
`Outcome == "removed: automatic settled-task recheck"` on that same row,
`Disposition == "Pushed"`, closed at the fake time, null settled generation,
old directory absent and a single `QuarantineAutoReleased` attention for its
ID. With the pre-fix filter the outcome is null and the old directory still
exists. Check the outcome first after the setup and replacement assertions.

### Guards the regression

**R-1** — `C2624_Unpublished_reset_survives_replacement_settlement`.
On the old path plant one untracked `only.txt` with unique bytes before the
first pass. Assert directory and file existence before reading. Require
intact bytes, open row, null disposition,
null settled generation, no removal intent and no release attention. Then
require `automatic: dirty_or_status_unknown` and `LastAutoCheckAt` equal to the
fake time. The old selector leaves both fields null. Mere survival cannot pass.

Commit the file **only in this scratch directory** with `ScratchGit.CommitPath`
as in `C0824WorkspaceSlotRehomeTests.cs:293–317`. Verify a clean worktree,
current detached HEAD equal to the local commit, different from the recorded
published HEAD, and the commit absent from the scratch origin. Do not push it.
After the next pass repeat the preservation assertions, including the exact
commit and bytes, and require `automatic: unpushed_or_history_unknown` with
the new check time. This isolates the publication gate from the dirt check.

**R-2 through R-4** keep the existing live-owner controls intact, respectively
`Reset_quarantine_opened_under_new_lessee_auto_releases`,
`Unverified_new_lessee_reset_row_is_held` and
`Unsettled_reset_row_naming_a_pid_is_never_rechecked` (`:74–120,323–342`).
They protect the live replacement, preserve dirty bytes and exclude PID-bearing
errors even after scans clear.

### Guard inventory and positive controls

All six PCs are **pending** for separately commissioned SourceLanding Mutation.
Bind each to the landed source, using only isolated scratch data. Run the exact
method `/*/*/C2541QuarantineAutoReleaseTests/<method for the listed ID>`
on clean, broken and restored source. Require the targeted assertion to fail
and then pass on restore. No Code or Review mutations.

| Guard | Pending PC and one compiling change in Pool | Exact case and expected red |
|---|---|---|
| G-1 Eligible null-generation reset reaches maintenance | PC-1. In the final reset arm of `IsAutoRecheckable` require `entry.SettledLeaseGeneration is > 0` as the old filter did. | V-1 gets null outcome on an open row after B's successful release. |
| G-2 Settlement never transfers authority to the abandoned directory | PC-2. In `MarkFree` before clearing the task, when `record.SettledRelease` is true, assign `record.LeaseGeneration` to the open reset row matching this task and slot. | V-1 fails the null-generation assertion immediately after releasing B. |
| G-3 Dirty work stays intact | PC-3. In `DirtAsync` return null when `verifyTrackedIndex` is true. The setup is clean and both automatic callers now ignore dirt. | R-1 fails the directory or file existence assertion on the first pass. |
| G-4 A clean status cannot substitute for publication | PC-4. In `UnpushedAsync` return null for `quarantineHead is not null && branch is null`. This breaks the common publication proof for both automatic callers. | R-1 passes the dirty hold, then fails the directory existence assertion for the local-only commit on pass two. |
| G-5 A live replacement does not occupy the old path | PC-5. In the active-slot veto compare slot ID instead of path. | R-2 gets `automatic: active_slot` while B remains leased elsewhere. |
| G-6 Named holders exclude unsettled reset rows | PC-6. Remove the `pid=` exclusion in `IsIncompleteScanWithoutPid`. | R-4's row is checked or closed after the probe clears. |

### Existing tests affected

Only `C2541QuarantineAutoReleaseTests` gains methods. No changes to
`C0824WorkspaceSlotRehomeTests`, `C0824WorkspaceSlotResetTests`,
`C2627AbandonedSlotScanTests` or the fixed class census in
`C1722GitTimeoutBudgetTests`. The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782)
for the test path returns that direct class and `TestFixtureCleanupGuardTests`
(`test-fixture-cleanup`, rc coverage), with no Windows-only selection.
No migrations, public DTOs or routes, operation labels, remote script functions
or statement budgets change. Record the test-only OS census under
[OS branch witnesses](../../testing-and-build.md#os-branch-witnesses).

### Checkpoints

Closed list for the **Linux integration lane**. Checked `GET /api/runner-defaults`
and `GET /api/session-runners` on 2026-12-20. The default is eligible Linux.
Use default placement without a host pin. Each row runs once in the assigned
worktree at its own clean, committed and pushed HEAD. One isolated build per
row. The current class is unique. The three existing method prefixes each
match exactly one unparameterized method, and `C2624_` has no matches at
base. Add exactly two unparameterized methods with that prefix. Confirm the
final five names once each in the fresh TRX. Each Min supplies `--min-executed`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1-witness | tests/Antiphon.SessionRunner.Tests -> bin-c2624-witness/ | settlement | `/*/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests/C2624_Verified_reset_closes_after_replacement_settles` | V-1 | 1 passed on landed fix, 0 failed or skipped | 1 | 8 |
| CP-2 | S1-complete | tests/Antiphon.SessionRunner.Tests -> bin-c2624-complete/ | custody | `/*/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests/(C2624_*)\|(Reset_quarantine_opened_under_new_lessee_auto_releases*)\|(Unverified_new_lessee_reset_row_is_held*)\|(Unsettled_reset_row_naming_a_pid_is_never_rechecked*)` | V-1, R-1, R-2, R-3, R-4 | 5 passed, 0 failed or skipped | 5 | 8 |

At the first commit run the following command. At the second commit repeat
with `--rows CP-2`, resolving the new HEAD.

```sh
scripts/antiphon checkpoints run \
  --plan docs/superpowers/plans/2026-12-20-card-2624-reset-quarantine-after-settlement-plan.md \
  --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" \
  --row-timeout 8m --total-timeout 8m --hard-wall-timeout 21m \
  --total-timeout-override-reason "CARD-2624 single row at twice comparable Linux p95"
```

The checkpoint tool takes the build slot. On exit 75 repeat
`scripts/antiphon checkpoints wait --run <run-id>` until terminal before
editing. Exit 4 is unrun. Keep the unedited CHECKPOINT lines, SHA, slot,
waits, counts and `dirty=0 sourceState=clean buildSource=verified` evidence.
Validate each report against its tested SHA with `scripts/antiphon checkpoints validate --evidence <report.json> --expected-source-sha <sha> --rows <CP-n>`.
Build or fixture errors, wrong membership, zero tests, skips and timeouts
prove no behavior. Run `scripts/antiphon evidence-diff --base <Code-base> --head <pushed-tip>`.

### Out of scope

No live release, runner rollout, manual cleanup, limits, new retry policy or
changes to cold reset, lingering, direct-store or interrupted-disposal logic.
Master publication alone gives no evidence of activation. If the symptom
recurs, compare the serving runner build with the fix, record the old row's
identity, error and open state, and correlate eligible operations and the
four-row ordering with the per-directory log, outcome and closure or hold.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards).
The two exact selections are new (n=0). Use the
[CARD-2616 measured proxy](2026-12-19-card-2616-plan.md#performance-budget)
for 1–10 result SessionRunner Integration rows on Linux, Debian 12, 24 cores,
analyzers off, n=18, load 6.57–38.83, median 65 s, p95 242 s charged and
390 s combined queue p95. The p95 example was `20261217-150630-f853` CP-2,
`4e7f025935004a4a8a30afd1673be2312d2a4bc7`, load 19.75. The closer CARD-2541
red run took 130.802 s including 15.004 s admission, a single observation.

| One row per batch and run | Isolated build | Discovery and driver | Cases including setup and teardown | Expected wall before admission |
|---|---|---|---|---|
| CP-1 | 60 s | 6 + 14 s | V-1 about 4 s | 84 s |
| CP-2 | 60 s | 6 + 14 s | V-1 about 4 s, R-1 about 5 s, R-2–R-4 about 3 s each | 98 s |

Use 8 min execution per row and single-row run (twice 242 s rounded),
plus 13 min queue allowance (twice 390 s) within 21 min hard wall. The
explicit override replaces the single-row derived 30 min total. The closest
settled reset case measured Linux p95 1.607 s, n=5, load 3.13–8.29 at
`e16613617fb6c6cd9199de841fd898bc3c7a8f08`
(`C1722GitTimeoutBudgetTests.cs:132–141`). These cases add a second lease,
re-home and settlement. Retain the existing class's 60 s CARD-1722 Git
floor for loaded Windows startup. Under CARD-2624/CARD-1404 use these
rows and the next three comparable rc observations per platform to refine
provisional figures toward twice measured p95. Any selection, batch or run
over 30 minutes requires Debug with timings.

### Cost

Code floor **16 min** (8 + 8), about 182 s expected execution, excluding
authoring and admission. Two source SHAs need two builds. Grouping the five
final methods saves four separate builds against individual isolated runs.
Pending Mutation floor **30 min** (six independent 5 min cycles allowing
three roughly 90 s phases and 30 s for edits and restoration per PC).
Combined scheduling floor **46 min** across separate activities.

- `Antiphon.SessionRunner.Tests` references SessionRunner, CustodyTestChild
  and FakeLlmApi. This test-only change has no downstream product consumers.
  Use the existing Integration category and assembly-local
  `ParallelLimiter<ProcessSpawnLimit>` of one. Keep scratch state independent.
  No container, readiness wait, AppHost, HTTP, provider, database, migrations
  or snapshot restore. Build the local Git template once per test process
  and copy per case (`C0824SlotScratch.cs:79–130`). Allow 0.5 s preparation
  and 0.5 s disposal within each estimate, the remainder for the test body.
- Estimate zero setup and teardown children. Allow 20–60 product Git
  invocations per case for two leases, release, re-home and maintenance,
  with R-1 near the upper end. In-process reads reduce actual launches.
  Real local Git is needed for linked-worktree registration and publication.
  Use libgit2 for test setup and observations. Allow up to three processes
  per Git for Windows invocation, 12–36 s at 0.6 s per invocation including
  its children, plus the existing off-Linux fault shell and detach. Count
  launches separately from recorded requests. Each case has one quarantine,
  at most one tiny planted file and at most two passes. No polling or sleeps.
  Use the injected fake clock and scripted holder scans. Pass cancellation
  through and keep the product's 15 s fetch budget per pass, local origin only.
- Keep ignored `.antiphon/checkpoints/<run-id>/report.json`,
  `rows/CP-n/run.trx`, logs and phase timings. Record SHA, host, load, OS,
  category, actual roster, per-case duration, build and admission separately,
  discovery, fixture copy, body, teardown, file IO and Git call/process spans.
  Report missing observations as unknown and unattributed wall time separately.
