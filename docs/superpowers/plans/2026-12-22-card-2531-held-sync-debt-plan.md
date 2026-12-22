# CARD-2531 — Resolve Held settlement sync debts after a task finishes

Plan eaf859db · 2026-12-22 · Antiphon · [CARD-2451 predecessor](2026-12-19-card-2451-plan.md)

Give an operator one audited way to abandon a specific Held desktop fast-forward. Prevent
ordinary checkout recovery from mistaking a landing metadata update for a different
checkout. Slot release already shipped. **Decide D-1 through D-4, then send this plan
to TestDesign.** No live debt is selected for abandonment by this plan.

## Ground truth

Checked requested master `3a1e9a0d8c3865e0394073df569719f84321fe68`, task base
`ef45249ea015d0e34c9c28568f00a064df6db103` and fetched master
`41b3586516be3273fe8dcb01b40477089c6b994c`. Relevant code agrees. Card history
has one move for this dispatch. Filtering the Antiphon project's 13,406 task summaries
by `cardIdentifier == CARD-2531` returned only Plan `eaf859db-f1d7-45d0-8f57-c4ac7cc6f86c`
(Dispatched). The fleet attention read on Dec 22 returned 34 settlement debt warnings
(21 source changed, 12 episode changed, 1 exhausted). Those counts measure warnings.
They establish neither current leases nor how often the token race occurred.

| Card assumption or question | What master does |
|---|---|
| (d, e) Only episode-changed Held frees the slot. | CARD-2451 closed with `66604848f98d35029b76fa37d7426d86871a1483`. `WorkspaceSlotReleaseService.DebtHoldsSlot` tests only Pending. Terminal status, seat and follow-up guards still apply. Release clears `RemoteWorktreePath`. Leave the service and `WorkspaceSlotReleaseEligibilityTests` alone. |
| (a, d, e) Can Held recover after release? | `SettlementSyncRecoveryService.ClaimAsync` restamps Held hourly. Only exhausted can reach Ready, on matching desktop HEAD and `EpisodeMatches` (Succeeded/Failed, same attempt, path and baseline/ref). Canceled or superseded attempts fail that test. `RemoteWorkspaceService.SyncSettledAsync` compares the remote path for Pending, so rearming after release fails. No operator debt route exists. |
| (b) Which holds survive slot release? | `AttentionStore.ListOpenSyncDebtsAsync` and `RefProtectionReader.OpenDebt` include Pending and Held. `SyncDebtRetentionPolicy.Unpaid` also keeps unconfirmed Ready rows for both `RunnerWorktreeRetentionStore` and `DesktopLegacyReleaseStore`. These protect separate resources. |
| (c) Can we detect a 24 h terminal lease? | `AttentionService.Alarms.cs` covers pool degradation and reported transitions. The heartbeat reports Leasing, Releasing and Rehoming. A missing server release stamp alone cannot establish a live Leased owner. CARD-2549 is in Review for terminal lease recovery and visibility. |
| (f) A task token change alone can strand a valid sync. | Confirmed in `SettlementSyncRecoveryService.SaveAsync`. After Git it compares detached task tokens before accepting even an exact result. `AgentTaskLandRequestWriter` rotates the token on landing progress. RefOnly separately binds the captured task revision in `SettlementSyncWorkspaceSnapshot.MatchesAsync`, tested by `C0824RefOnlyDebtTests`. |

## Decisions

- **D-1 (a, d, e) Offer Abandoned only.** Operators can relinquish the obligation for
  any Held reason after preserving needed work, including a prior attempt or an
  exhausted debt on a canceled task. Keep Ready evidence-based. A manual Ready would
  supply confirmation to `ReviewEvidenceRecoveryService.LaterConfirmationAsync`.
  A new verified Ready path would need its own checkout and RefOnly identity proofs.
  Keep existing exhausted recovery. Reject rearming, deleting history and repurposing
  Superseded, which reports retirement.
- **D-2 (b) Never expire Held by time or reason.** Keep both retention policies and
  ref protection until explicit resolution. Age, a pushed tip, a missing directory
  or retirement of the same attempt cannot prove the original registration was
  removed. [CARD-1148](2026-10-08-card-1148-held-debt-registration-binding-plan.md)
  owns that proof. No timer, backfill or new setting.
- **D-3 (c) Defer the 24 h alarm.** Keep slot telemetry separate from debt resolution.
  After CARD-2549, measure runner-confirmed Leased entries matched by runner/store,
  slot, generation and task to terminal owners with `CompletedAt < now - 24 h`.
  If any remain, pursue an observation-only alert there. A debt-age alarm would
  misreport already released slots.
- **D-4 (f) Narrow save-time drift for Checkout only.** Use the sync inputs below.
  Retaining the blanket token test strands unrelated writes. Dropping revision
  checks for RefOnly or for the claimed debt loses real concurrency protection.
  No historical row can be retrospectively classified from its reason alone.

## Slices

**S1 — Commit and push the failing witnesses first.** Add only these Integration
classes in `tests/Antiphon.Tests/`. Use existing public shapes, raw HTTP and state
strings so the pre-fix build compiles. Run CP-1 on S1 as the red witness.

| File | Direct outcomes | Results |
|---|---|---:|
| `Api/C2531HeldSyncDebtTests.cs` | V-1 Three terminal cases (Succeeded after release, Failed with another open debt, Canceled with prior exhausted debt). Assert stored state, receipt, audit, immutable task/evidence, absence from due and attention reads, and per-task ref and both retention queries with and without the second holder. R-1 Five tests covering credential refusal, invalid body and selectors, live or non-Held conflicts, two competing requests with one committed audit, and rollback on audit failure. | 8 |
| `Application/C2531CheckoutDebtEpisodeTests.cs` | V-2 Rotate only the task token at `BoundaryAsync("synced")` from another context. Preserve a retryable outcome as Pending. R-2 Change branch without rotating the token, then change attempt in a separate case. Both must end Held episode-changed. | 3 |

Expect missing-route assertions and the token-only and branch-only mismatches at
base. A compile, fixture or discovery failure gives no red evidence.

**S2 — Commit and push the server fix and operator instructions together.**

1. In `server/Domain/Entities/AgentTaskSyncDebt.cs` append `Abandoned = 4` to the
   integer enum and update ownership comments. In
   `server/Application/Dtos/RemoteSettlementSyncDtos.cs` add reason
   `settlement_sync_abandoned` and the request record. No migration or change to
   `TaskSyncDebtDto`. Current-attempt detail already projects the state as a string.
2. In `server/Api/Endpoints/AgentTaskEndpoints.cs` add
   `POST /api/agent-tasks/{id:guid}/sync-debts/{debtId:guid}/abandon`.
   Require `OperatorCredential.Require` before any lookup (403
   `operator_token_required`, including task-only callers). Require `expectedAttempt`,
   full `expectedSourceSha` and a trimmed 1–200 character printable `reason`.
   Reject control, format, line/paragraph separators and the presented credential
   in any casing. Use typed validation errors (422). Derive actor `operator` from
   authentication. Never log the body or headers.
3. In `server/Application/Services/SettlementSyncRecoveryService.cs` add the operator
   method beside the sweep. Use the existing scoped `IAgentTaskStore` for
   `AddTaskEvent` (pass as a method dependency from the route with explicit
   service binding). In one owned transaction take the same task row lock as
   `ClaimAsync`, then read the task and named debt once. Missing task or debt,
   including wrong ownership, is 404. Require terminal Succeeded, Failed or Canceled,
   Held, no confirmation, and exact attempt and source against **that debt**.
   Allow earlier attempts on a now-terminal task. Reject a future attempt.
   Conflicts and repeats return 409 `sync_debt_changed` without writing.
4. Reuse `ISettlementSyncRecoveryStore.MarkTerminalAsync` with the loaded Held row,
   Abandoned, the new reason, null next attempt and UTC now. Require one affected
   row or roll back with 409. The existing state/revision predicate serializes with
   sweep writes. Preserve attempt count, source, original settlement and null
   confirmation/time. Save one structured `AgentTaskEventType.Warning` in the same
   transaction with actor, timestamp, task/debt/settlement IDs, attempt, SHA, old
   reason, disposition and operator reason. Audit failure rolls back the update.
   After commit, publish `AgentTaskChanged` best effort and return 200 with debt ID,
   state and audit event ID. A missed notification recovers on read.
5. In `SaveAsync` remove the unconditional task token comparison. Keep the existing
   status, attempt, baseline, workspace kind/binding, repository, paths, runner and
   snapshot comparisons. Also compare the claimed branch, working directory,
   workspace mode, role, source landing operation and slot ID/generation so changed
   sync inputs cannot pass as metadata. RefOnly still checks the captured revision.
   Keep the debt revision fence, exact SHA/ref requirements, outcome precedence and
   hourly Held sweep unchanged. No added SQL or Git on recovery.
6. Add separate operator notes in `docs/ops-http.md`, `docs/antiphon-api.md` and
   `docs/orchestration-loop.md` beside the existing sweep contract. Locate even
   old attempts via the attention item's task ID, `settlement-sync-debt:<id>`
   condition key and attempt/source evidence. Explain preserving the source first,
   using the operator credential file, and checking the audit on a lost response.
   No Reply, CLI, UI, runner call, file mutation or synchronous cleanup.

## Known issues

Abandonment permits later cleanup. A mistaken abandonment can lose the last protected
copy. It releases only this debt's hold. Other debts, live tasks, lands and
retirements keep independent protection. `CardSiblingInventoryStore` deliberately
retains non-Ready settled sources, including Abandoned, so later base selection
cannot silently accept a stale local tip. Keep its unverified-source refusal.
Rows without a task or full source need separate investigation. Older servers may
render the new integer as `4` during rollback. Use the route only after activation.

Under [sole ownership](../../project-context.md#threat-model-operator-decision-2026-11-29),
outside changes to owned files can invalidate evidence and are unsupported. Repeated
path checks, hashes and Git probes add unnecessary complexity. The supported concurrent
writers here are the sweep, another operator and the task/landing writers in the database.

## Existing tests affected

[CARD-1782 impact table](../../../tests/impacted-classes.json) via
`scripts/antiphon impacted-classes --path` on the listed files and plan selected
89 classes, including `contracts` → `ContractSnapshotTests` for the public route/DTO.
The other kinds were `layering-guard`, `persistence-model-checks`, `test-fixture-cleanup`
and `test-lane-category`. No existing assertion needs changing. Preserve the
one/five-statement sweep checks in `SettlementSyncRecoveryTests`, RefOnly revision
coverage, `LandRefRetentionTests`, `C0824DesktopLegacyReleasePolicyTests`,
`C1677RetentionServerTests`, `C2441ReviewRebindAfterLeaseBusyTests` and the literal
sweep text pinned by `RunnerBranchContractDocumentationTests`. No migration,
operation label, remote script or statement budget change. Recompute impact on the
Code range for rc, including the Windows-only `AgentSessionServiceIntegrationTests`
selection. Keep these outside ordinary checkpoints.

## Performance budget

One server Integration batch per committed SHA. Core (entity/DTO) feeds Persistence
and Server, then Antiphon.Tests. Downstream contract and wider project coverage
belongs to rc. **Provisional** at the task base, no comparable p95 yet (new cases,
n=0). [Historical Linux costs](../../investigations/2026-11-30-dev-loop-speed.md)
across 105 Antiphon.Tests builds at mixed load were 507 s median and 784 s p90.
Allow 10 min build and 2 min execution/finalization per row, 12 min per run,
24 min for red and green. Report admission separately.

- Share `TestDbFixture` PostgreSQL and migrations once per session, and one
  `AntiphonWebAppFactory` with its isolated clone, test credential and refusing
  runner. Budget 20 s container/readiness, 15 s migration/template, 5 s clone,
  15 s host startup, ≤1 s seed and ≤2 s body per result, 10 s teardown and
  20 s finalization. Use unique IDs and fresh contexts. Isolate sweep due rows
  in a private clone. No new per-test children in setup, product or teardown on
  Linux or Windows. Use a valid temp checkout and `RemoteWorkspaceService` with
  absent progress Git to reach retryable `DependencyUnavailable` before Git.
  Use `FakeTimeProvider` and the awaited boundary, no sleeps.
- Record exact membership, commit, platform/load, host, phases and DB, HTTP and
  file spans in ignored checkpoint receipts, TRX and timing JSONL. Propagate
  cancellation and retain bounded fixture/command waits. No new timeout pins.
  Existing importer exceptions (CARD-1720) give 36 min row, 34 min execution,
  45 min admission and 79 min hard wall. Under CARD-1404 collect the first five
  comparable ordinary samples per platform, derive test/row limits near 2×
  measured p95 and report gaps. Any selection, batch or run expected or observed
  over 30 min goes to Debug with timings.

## Verification design

### Inspection

At `8efaaf84d8e783921833d1bc5458da3f6c7dba60` both S1 files are new.
No changed test bodies exist yet. Neither prefix matches a class under tests.
Use eleven single-result Integration methods. The cases below are internal
to those methods. S1 uses anonymous JSON, string states and existing ports.
It must compile before the request record, route and enum member exist.

| Bodies read | Boundary and witness |
|---|---|
| AgentTaskEndpoints, OperatorCredential, OperatorTokenFile, ExceptionMiddleware, ReviewEvidenceRecoveryEndpointTests credential setup and C1656RecordReleaseHardeningTests including the audit fault | Authentication through production HTTP, validation, conditional mutation and rollback in R-1 |
| AppDbContext mappings, EfRowLocks, EfUnitOfWork, SettlementSyncRecoveryStore, LandingTransactionTests reconciler lock witness, ControlledLandingGit | One row per task and attempt. Real lock contention, Held update, revision loss and commit in V-1/R-1 |
| SettlementSyncRecoveryTests seed, history, crash and exhausted bodies, RunnerSettlementWorld setup and RecordRefOnlyAsync, C0824RefOnlyDebtTests recovery matrix | V-1 history and R-1 sweep. V-2/R-2 isolate the save gap without the Git world |
| SettlementSyncRecoveryService claim, charge and save, RemoteWorkspaceService eligibility, sync and HEAD read, TaskWorkspaceContextResolver and SettlementSyncWorkspaceSnapshot | V-2/R-2 distinguish metadata, input drift, RefOnly revision and stale debt writes |
| AttentionStore.Feed, SettlementSyncDebtAttention, RefProtectionReader, both retention stores and SyncDebtRetentionPolicy, CardSiblingInventoryStore, ReviewEvidenceRecoveryService.LaterConfirmationAsync | V-1 checks actual consumers of the changed row. No new review confirmation or physical cleanup |
| TestDbFixture and lifecycle, AntiphonWebAppFactory overrides, EventBus, AntiphonHub, ReviewSignInApiTests subscriber, useSignalRInvalidation, AgentTaskService.GetAsync and AgentTaskStore projections | Shared real host, notification, recipient read and missed publish in V-1. R-1 also checks silence on refusal |

**Fixture.** One session-shared AntiphonWebAppFactory subclass with its own
PostgreSQL clone, fixture-only operator file, refusing runner, Hangfire off
and fresh request scopes. In ApplyTestOverrides register test observers
keyed by subject ID. Forward to the real scoped locks and store and the real
EventBus unless a named cut below is armed. Keep the app's DbContext and
unit of work together. Use separate contexts for contenders and untracked
observations. No ambient test transaction. Seed distinct IDs and committed
rows directly. Disarm hooks and join all outstanding work in finally.
Keep credentials, bodies and header values out of diagnostics, even on red.

### Delivery inventory

S2.4 has one best-effort notification. The operator method commits the
debt and Warning together, then publishes AgentTaskChanged for the task
and root to dashboard via EventBus and AntiphonHub. It invalidates task
detail and attention. There is no durable queue, session input, busy-seat
scheduler or message replay here. The next read recovers even across a
disconnect or a crash after commit.

- **Listening.** In ReleasedSucceeded use TestServer.CreateWebSocketClient,
  the JSON hub handshake and a completed JoinGroup for dashboard before
  POST. Use the actual hub transport. Drain complete records through a
  second ordered hub invocation completion after the response, handling
  fragmentation, coalescing and unrelated frames. Require one matching
  notification. At bus entry observe the committed debt and audit together
  on a separate connection and store the observation for later assertion.
  The subscriber then reads GET
  `/api/agent-tasks/{id}` and finds the matching debt, state and Warning.
  Check the open attention projection too. A sent event or join alone
  earns no credit.
- **Missed.** In FailedWithAnotherHolder leave the recipient disconnected.
  Fail that task's publish once before forwarding, after recording the
  committed pair. Require the cut, 200 and successful catch-up in a new
  client. In CanceledPriorAttempt discard the first response for recovery
  purposes and rediscover the change by task, debt, settlement and attempt
  in the timeline. Match the saved receipt afterwards. The event DTO
  omits the event ID, so join that ID to the persisted row and compare
  its detail and time to the visible event. These cuts substitute for a
  dropped connection and lost reply. No browser, production runner, queue
  acknowledgement or transcript is involved. PC-23 through PC-25 and PC-41.

### Proves it works now

| ID | Exact test | Layer and expected result |
|---|---|---|
| V-1 | `C2531HeldSyncDebtTests.ReleasedSucceeded` | HTTP + PostgreSQL + hub. Old episode-changed Held, slot released, live remote path null, historical path retained. A padded one-character reason succeeds. All three holds clear. |
| V-1 | `C2531HeldSyncDebtTests.FailedWithAnotherHolder` | HTTP + PostgreSQL. Failed attempt 2 has dirty Held, attempt 1 has a different due Held debt and source. A 200-character reason succeeds despite missed publication. Only the named warning clears. All three holds stay. |
| V-1 | `C2531HeldSyncDebtTests.CanceledPriorAttempt` | HTTP + PostgreSQL. Canceled at 3, exhausted at 1 with 48 attempts and no current debt. Use a full 64-hex source. Prior row resolves, detail has no current debt, timeline recovers the audit, holds clear. |
| V-2 | `C2531CheckoutDebtEpisodeTests.MetadataOnly` | Recovery + PostgreSQL. Rotate only ConcurrencyToken after sync. Keep Pending with runner_sync_dependency_unavailable and the paced retry. |

**V-1 shared oracle.** Seed a terminal task, original settlement event, nonempty
Pending progress evidence, result, distinct full baseline and source, nonzero
attempts and revision. Include a stage outcome and completion notification
as in C1082_ReadyDebtLeavesSettlementEvidenceAndOutcomesImmutable. Snapshot
from storage. Exclude active land, retirement and live task. Only the Failed
case has a second debt. Age each debt by days and make it due at the read.
In ReleasedSucceeded first run an hourly sweep on this non-exhausted debt,
require a Held restamp to
now + 60 minutes without an attempt, then advance the private clock to due.
Take the operator preimage after the restamp.

1. Before and after POST compare this task’s exact due IDs from ListDueAsync
   and open IDs from AttentionStore.ListOpenSyncDebtsAsync. Both sets must
   lose exactly the target ID. Feed the open rows through
   SettlementSyncDebtAttention.Build and check `settlement-sync-debt:<guid-D>`,
   task, attempt and source. Keep fewer than 32 due rows. Compare the
   subject's membership in RefProtectionReader.ProtectedTaskIdsAsync,
   RunnerWorktreeRetentionStore.HasUnpaidSyncDebtAsync and
   DesktopLegacyReleaseStore.ListUnpaidSyncDebtTaskIdsAsync. Require all
   true before. Afterwards check the table's three booleans independently,
   including the surviving debt's due ID, warning and unchanged bytes.
   CardSiblingInventoryStore.ListUnpaidSyncDebtsAsync must still return
   the unverified source after abandonment.
2. POST to the S2.2 URI with the fixture operator header, exact debt attempt,
   source and reason. Require 200, matching debt ID, Abandoned and a nonempty
   audit event ID. Reload and require state string Abandoned, integer 4,
   reason settlement_sync_abandoned, revision +1 and UTC update. Next retry,
   confirmed SHA and ready time are absent. All other debt fields including
   attempts, source, snapshot and settlement ID match the preimage. Compare
   task fields including token, status, result, slot, paths and progress
   JSON, all original events, outcomes and notifications unchanged.
3. Exactly one added event, ID equal to receipt, type Warning. Parse structured
   detail and compare actor operator, timestamp, task/debt/settlement IDs,
   debt attempt, full SHA, original reason, Abandoned disposition and trimmed
   reason, including punctuation. Compare UTC times at database precision.
   In the 200-character case include a different actor name in the reason.
   For a current debt expect detail to show the same disposition and
   no confirmation. No runner or cleanup operation. Assert status and stored
   fields before derived views so mutant failures below stay unambiguous.

**V-2/R-2 fixture.** One private template clone per independent sweep method.
Use a fixed FakeTimeProvider, one due Pending row at a time, attempts 0,
revision r, distinct full SHAs, valid v1 ProgressBaselineSnapshot, matching
local SHA, endpoint fingerprint, repository, WorktreeBranch from
RemoteWorkspaceService.OwnedBranch(task.Id), full ref with refs/heads/
prefix, matching paths and runner, slot ID and positive generation. Succeeded
Code Worktree, existing empty temporary checkout, no retirement, binding,
snapshot or landing, cap above zero. Use the real service with progressGit
absent. SyncSettledAsync reaches DependencyUnavailable before admission or
BeginAttemptAsync. No Git, no spent attempt. No tracked changes at entry.

Await BoundaryAsync at synced once. For each task drift use a second
context to update exactly one field by ID. Require one committed change
and read it back. Leave the token unchanged for input changes.
Record callback failures outside the
sweep's catch. Require one attempted claim and claimed → synced → saved
once except on the lost fence below. On save expect revision r+2 (pace
and save), attempts 0, no confirmation or ready time and immutable source
and settlement. V-2 expects next = now + 1 minute, the new task token
intact and no immediate due row. A paced row alone would still have the
old reason and revision r+1.

### Guards the regression

| ID | Exact test | Decisive assertion |
|---|---|---|
| R-1 | `C2531HeldSyncDebtTests.OperatorRequired` | Task-only, missing and wrong credentials give 403 operator_token_required even with unknown IDs or invalid field values. Zero recovery reads/locks or effects. |
| R-1 | `C2531HeldSyncDebtTests.InvalidRequest` | Field errors give 422 with a typed code and errors for the offending field. Missing resources and foreign debts give 404. |
| R-1 | `C2531HeldSyncDebtTests.IneligibleDebt` | Live, non-Held, confirmed, mismatched or future debt gives 409 sync_debt_changed. |
| R-1 | `C2531HeldSyncDebtTests.RacingWriters` | Same debt, one 200, one 409, one audit. A winning sweep retains Ready. A stale conditional write returns 409 with no audit. |
| R-1 | `C2531HeldSyncDebtTests.AuditFailure` | 500 from injected audit failure after one debt update. Original Held, revision, retry, warning and all holds survive. |
| R-2 | `C2531CheckoutDebtEpisodeTests.ChangedInputs` | Branch alone changes at synced. Held with settlement_sync_episode_changed, next +60 minutes. Repeat for each other new input separately. |
| R-2 | `C2531CheckoutDebtEpisodeTests.ChangedAttempt` | Attempt alone changes at synced. Same Held result. Also check RefOnly revision drift and an independently lost claim. |

**Refusals.** Start with otherwise valid data. Assert the status first, stable
error and field next, then unchanged task, both debt images where applicable,
event set and zero matching publications. Use only disposable test identities and
keep diagnostics secret-free. Use a safe Boolean leak check on responses, event
details and captured application log state/messages, with only the case name
in assertion output. Capture a benign log control so a disconnected sink
cannot pass. Never send actual machine credentials.

- Generate a separate valid delegating task credential as in
  ReviewEvidenceRecoveryEndpointTests. Send it via AgentTaskEndpoints.TokenHeader
  alone and with an incorrect nonempty operator header. Include a bindable
  request with blank reason and unknown task under an incorrect header.
  Count recovery port entries by request, excluding unrelated middleware.
- Omit each field in turn. Exercise zero/negative attempt, abbreviated and
  non-hex SHA, whitespace, 201 printable characters, embedded control,
  U+202E, U+E0041, U+2028, U+2029, and the fixture credential embedded in
  original and upper case. Use a credential with letters and valid JSON to
  reach semantic validation. For 404 use a missing task with an orphan
  debt, unknown debt on an existing task, and two real terminal owners
  with matching attempt and SHA but different debts. Require the resource
  miss to differ from route_not_found.
- Change only one predicate per conflict. Cover Queued, Dispatched, Working,
  Blocked, Pending, unconfirmed Ready, Superseded, Held with only ConfirmedSha
  or only SourceReadyAt, and a missing stored source. Include task at 3 with
  debt at 1 but selector 3, one differing final SHA digit, and task at 2
  with debt and selector both 3. Use the real winning request's repeat for
  Abandoned. Preserve unrelated audits and the committed winner on retries.

**R-1 schedules.** Use asynchronous gates and real PostgreSQL transactions.
Only ReleasedSucceeded and RacingWriters sweep the HTTP clone.
Give these two methods a shared TUnit exclusion key. Set every other
NextAttemptAt beyond both sweep cutoffs, using a later time for direct
due-list assertions. Require the one expected due ID before each sweep.
Observe scoped lock entry, task/debt reads and affected-row counts in
test-only forwarding ports. For contention
capture holder and waiter Npgsql backend IDs and prove the blocker with
pg_blocking_pids on an independent connection as in LandingTransactionTests.
Bound the query loop by cancellation and stop on request completion or
a read before lock. Never infer blocking from elapsed time. Race each gate
against operation completion so an unmapped POST fails at HTTP status
immediately. Release and await both sides on every exit.

1. Pause request A after its successful MarkTerminalAsync before audit,
   while holding the task lock. Start B with another reason. Require its
   first protected access to be the same task lock and observe blocking
   before releasing A. Expect A 200, B and a fresh repeat 409
   sync_debt_changed. Only A's reason and receipt survive, revision +1.
2. On a fresh due exhausted row with matching episode run SweepAsync on
   the same database. Supply ControlledLandingGit.Source and its SourceHead
   as desktop and source. Gate its HEAD observation inside ClaimAsync
   (BeforeCommand). The Pending callbacks never run here. Start POST,
   observe the task lock wait, release the read and join. Require zero
   Pending attempts and Ready at that exact SHA/time, next absent, one
   revision increment, 409 for the operator, no abandonment audit. Attribute
   the Ready notification to the sweep. A separate terminal-to-Working
   writer holding the task lock through commit must likewise leave the
   waiting POST at 409 and the debt unchanged.
3. Real writers taking the same lock cannot naturally lose the conditional
   update after reading Held. Isolate that branch with a test-only competing
   write immediately before forwarding MarkTerminalAsync. From another
   context call the real RescheduleHeldAsync once at the loaded revision,
   keeping state Held. Require one restamp and zero terminal rows, 409,
   only the new retry/revision durable and no event or publish. This is
   a fence probe, separate from the production lock races.
4. For AuditFailure arm a one-shot SaveChangesInterceptor on the added
   Warning for this task only. Throw a synthetic non-cancellation exception
   after the real store reports one terminal row. Require both markers
   exactly once, then inspect rollback on a new connection. No audit or
   publication. Disarm and successfully repeat on the same debt.

**R-2 internal cases.** In ChangedInputs run branch first, then
WorkingDirectory, Workspace, Role, SourceLandingOperationId,
RemoteWorkspaceSlotId and RemoteWorkspaceSlotGeneration independently.
Use an alternate branch, a second path, Shared, Mutation, a valid seeded
inactive landing ID, a second slot ID and generation +1 respectively.
For the landing FK use a set-based fixture update as tracked edits are
immutable. Use fresh matched pairs, no token change and no extra due rows.
In ChangedAttempt run the attempt case first, then these two controls.

- Build a Published RefOnly binding and v2 baseline as in RecordRefOnlyAsync
  directly in the clone. Use matching base, repository, absolute common
  directory, distinct identity, runner and remote path. Persist the snapshot
  via CaptureAsync on the saved task with its actual revision. Show a
  no-change companion saves Pending. Rotate only the task token at synced
  on the next pair. Require Held episode-changed, no confirmation, +60
  minutes. A pre-claim refusal or a missing snapshot cannot pass.
- On another Checkout pair, at synced bump only the paced debt revision
  and set a distinctive future retry and reason, leaving Pending and the
  task untouched. Require the winner's exact image, no saved callback and
  no publish. A changed state, source or attempt could mask a missing
  PendingClaim revision fence.

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | S2.2 Operator authority precedes validation and lookup. | PC-1 |
| G-2 | S2.2 Attempt and full source are mandatory, typed selectors. | PC-2 |
| G-3 | S2.2 Only trimmed, bounded printable explanations reach the audit. | PC-3 |
| G-4 | S2.2 Never accept the credential inside the reason in any case. | PC-4 |
| G-5 | S2.2 No request body or header logging. | PC-5 |
| G-6 | S2.3 Existing task and named debt must have the same owner. | PC-6 |
| G-7 | S2.3 Only terminal tasks. | PC-7 |
| G-8 | S2.3 Only Held, including on replay. | PC-8 |
| G-9 | S2.3 Held must have no ConfirmedSha. | PC-9 |
| G-10 | S2.3 Expected attempt binds to the debt. | PC-10 |
| G-11 | S2.3 Full source equality. | PC-11 |
| G-12 | S2.3 Future debt cannot be relinquished. | PC-12 |
| G-13 | S2.3 Task lock serializes writers before either protected read. | PC-13 |
| G-14 | S2.4 MarkTerminalAsync fences the loaded Held revision. | PC-14 |
| G-15 | S2.4 Only one affected row permits audit and success. | PC-15 |
| G-16 | S2.4 Debt and audit are atomic. | PC-16 |
| G-17 | D-1/S2.4 Abandonment supplies no Ready evidence. | PC-17 |
| G-18 | S2.4 One truthful Warning links the receipt to the original settlement. | PC-18 |
| G-19 | S2.4 No further scheduling of the abandoned debt. | PC-19 |
| G-20 | D-2 Ref protection lasts through the final open debt. | PC-20 |
| G-21 | D-2 Both retention stores honor unpaid siblings. | PC-21 |
| G-22 | D-1 Unverified sources remain visible to sibling inventory. | PC-22 |
| G-23 | S2.4 AgentTaskChanged follows durable commit. | PC-23 |
| G-24 | S2.4 The dashboard recipient receives the correct task identity. | PC-24 |
| G-25 | S2.4 A failed publish preserves the successful HTTP response. | PC-25 |
| G-26 | D-4 Checkout metadata alone preserves retry. | PC-26 |
| G-27 | S2.5 Claimed branch identity. | PC-27 |
| G-28 | S2.5 Same task attempt across sync. | PC-28 |
| G-29 | D-4 RefOnly still binds the captured task revision. | PC-29 |
| G-30 | S2.5 A replacement claim owns its result. | PC-30 |
| G-31 | S2.5 Same working directory. | PC-31 |
| G-32 | S2.5 Same workspace mode. | PC-32 |
| G-33 | S2.5 Same role. | PC-33 |
| G-34 | S2.5 Same source landing. | PC-34 |
| G-35 | S2.5 Same slot identity. | PC-35 |
| G-36 | S2.5 Same slot generation. | PC-36 |
| G-37 | D-2 No expiration of an old Held debt. | PC-37 |
| G-38 | S2.4 Open attention excludes the resolved debt. | PC-38 |
| G-39 | S2.4 Preserve original evidence and counters. | PC-39 |
| G-40 | D-1 Prior Held attempts on terminal tasks remain resolvable. | PC-40 |
| G-41 | S2.4 Current detail recovers after a missed publication. | PC-41 |
| G-42 | S2.3 A ready timestamp independently prevents abandonment. | PC-42 |

### Positive controls

Every PC has one variant A with **binding required after Code**.
All are `higher-tier-required` (`binding-missing`). For the race and audit
cuts also require the observed schedule and fault markers before binding.
Code runs V/R. Review judges the witnesses and planned defects pre-land.
After confirmed landing, bind each recipe at the verified landed source
under the [mechanical contract](../../mechanical-pc-contract.md). Record
operation, reviewed and landed SHAs, precise production symbol, literal
one-site edit or exact diff, match count, allowed files, byte hashes,
actual assertion, prerequisite state, command, roster and restoration.
Reconcile equivalent or masked edits at binding. No test edits.

Each row gives the compiling defect, reachable case and first expected
failure (correct → mutant). Route edits apply only to S2.2, operator edits
only to S2.3–4 and save comparisons only to S2.5 unless the store or snapshot
is named. Use each backticked red label as the Shouldly message on the
decisive assertion. Give preceding assertions their own stable messages.
Run earlier unaffected cases green. Assert the stated outcome before secondary consequences.
For PC-4 use an unknown task for both credential variants to avoid writing
the synthetic value. For PC-5 use an in-memory logger and a non-secret
length sentinel. For PC-30 inspect the winner before callback counts.

| PC | Variant A and reachability | Detecting filter | Expected red |
|---|---|---|---|
| PC-1 | Skip Require when a task header accompanies a wrong nonempty operator header. Use a valid body and target. | `/*/*/C2531HeldSyncDebtTests/OperatorRequired` | `task-plus-wrong`, HTTP 403 → 200. |
| PC-2 | Accept a 39-digit hexadecimal source in the shape check. The debt has all 40 digits. | `/*/*/C2531HeldSyncDebtTests/InvalidRequest` | `short-source`, 422 → 409. |
| PC-3 | Admit an internal U+2028 between two letters on an otherwise valid request. | `/*/*/C2531HeldSyncDebtTests/InvalidRequest` | `line-separator`, 422 → 200. |
| PC-4 | Use case-sensitive containment. Embed uppercase fixture text in a longer reason for a missing task. | `/*/*/C2531HeldSyncDebtTests/InvalidRequest` | `upper-credential`, 422 → 404. |
| PC-5 | Log the synthetic 201-character reason on that length-error arm only. Use a unique non-secret marker in it. | `/*/*/C2531HeldSyncDebtTests/InvalidRequest` | `body-in-log`, marker count 0 → 1. |
| PC-6 | Omit ownership in the named debt lookup/check. Both terminal tasks have the same attempt and SHA. | `/*/*/C2531HeldSyncDebtTests/InvalidRequest` | `foreign-debt`, 404 → 200. |
| PC-7 | Include Blocked in the terminal set with an otherwise valid Held row. | `/*/*/C2531HeldSyncDebtTests/IneligibleDebt` | `blocked`, 409 → 200. |
| PC-8 | Admit Pending too. The store uses the loaded state and the row is unconfirmed. | `/*/*/C2531HeldSyncDebtTests/IneligibleDebt` | `pending`, 409 → 200. |
| PC-9 | Ignore ConfirmedSha while keeping the ready-time check. Seed only the SHA on Held. | `/*/*/C2531HeldSyncDebtTests/IneligibleDebt` | `confirmed-sha`, 409 → 200. |
| PC-10 | Compare expected attempt to task attempt in place of debt attempt. Both request and task say 3. | `/*/*/C2531HeldSyncDebtTests/IneligibleDebt` | `wrong-attempt`, 409 → 200 for debt 1. |
| PC-11 | Compare only the first eight characters of two full SHAs on the exact-match arm. Use a last-digit difference. | `/*/*/C2531HeldSyncDebtTests/IneligibleDebt` | `stale-source`, 409 → 200. |
| PC-12 | Drop the future-attempt refusal with both debt and request at 3. | `/*/*/C2531HeldSyncDebtTests/IneligibleDebt` | `future`, 409 → 200 on task 2. |
| PC-13 | Treat the operator lock as acquired without calling it. Inspect B’s first access before any wait on the debt update. | `/*/*/C2531HeldSyncDebtTests/RacingWriters` | `first-access`, lock → read. |
| PC-14 | Remove revision equality from MarkTerminalAsync. The injected restamp preserves ID and state. | `/*/*/C2531HeldSyncDebtTests/RacingWriters` | `restamp`, terminal row count 0 → 1. |
| PC-15 | Accept zero updated rows in the operator method. Keep the real predicate and restamp. | `/*/*/C2531HeldSyncDebtTests/RacingWriters` | `lost-write`, 409 → 200. |
| PC-16 | Move the operator commit ahead of audit persistence. Leave the one-shot failure armed. | `/*/*/C2531HeldSyncDebtTests/AuditFailure` | `rollback`, persisted Held → Abandoned after 500. |
| PC-17 | In MarkTerminalAsync additionally set ConfirmedSha to the source for Abandoned while keeping the response state. | `/*/*/C2531HeldSyncDebtTests/ReleasedSucceeded` | `confirmation`, absent → original source. |
| PC-18 | Use the task’s current attempt in structured detail. Retain the debt attempt for validation. | `/*/*/C2531HeldSyncDebtTests/CanceledPriorAttempt` | `audit-attempt`, 1 → 3. |
| PC-19 | Include Abandoned alongside Held in ListDueAsync’s null-or-due arm. | `/*/*/C2531HeldSyncDebtTests/ReleasedSucceeded` | `due-after`, subject ID absent → present. |
| PC-20 | Exclude tasks with an Abandoned sibling from the open-debt query in RefProtectionReader. No other live protection exists. | `/*/*/C2531HeldSyncDebtTests/FailedWithAnotherHolder` | `ref-after`, true → false. |
| PC-21 | Drop Held from SyncDebtRetentionPolicy.Unpaid. Both rows start Held. Check runner then desktop together. | `/*/*/C2531HeldSyncDebtTests/FailedWithAnotherHolder` | `retention-before`, (true,true) → (false,false). |
| PC-22 | Exclude Abandoned from CardSiblingInventoryStore.ListUnpaidSyncDebtsAsync as well as Ready. | `/*/*/C2531HeldSyncDebtTests/ReleasedSucceeded` | `sibling-source`, named row present → absent. |
| PC-23 | Move publication between audit save and commit. Keep bus forwarding. Inspect the separate connection’s observation after HTTP success. | `/*/*/C2531HeldSyncDebtTests/ReleasedSucceeded` | `visible-at-publish`, (Abandoned,1 audit) → (Held,0). |
| PC-24 | Send to a different group with the same payload after commit. Drain through the ordered completion. | `/*/*/C2531HeldSyncDebtTests/ReleasedSucceeded` | `recipient`, matching frame count 1 → 0. |
| PC-25 | Propagate the injected post-commit publish exception to the exception middleware. | `/*/*/C2531HeldSyncDebtTests/FailedWithAnotherHolder` | `missed-publish`, HTTP 200 → 500. |
| PC-26 | Restore the unconditional task token mismatch term in SaveAsync. Only the task token moved. | `/*/*/C2531CheckoutDebtEpisodeTests/MetadataOnly` | `token-only`, Pending → Held. |
| PC-27 | Omit only WorktreeBranch equality. The branch changes after sync. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedInputs` | `branch`, Held → Pending. |
| PC-28 | Omit only the task attempt comparison at save. The Checkout snapshot is absent and debt attempt is unchanged. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedAttempt` | `attempt`, Held → Pending. |
| PC-29 | Remove only the TaskRevision comparison in MatchesAsync. The Published binding and v2 baseline still match after token rotation. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedAttempt` | `ref-token`, Held → Pending. |
| PC-30 | Remove revision from PendingClaim. Only the competing debt revision, reason and retry move after pace. No BeginAttempt occurs. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedAttempt` | `winner-reason`, competitor value → runner_sync_dependency_unavailable. |
| PC-31 | Omit WorkingDirectory comparison only. WorktreePath stays fixed. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedInputs` | `working-directory`, Held → Pending. |
| PC-32 | Omit Workspace comparison only. Desktop kind stays Checkout. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedInputs` | `mode`, Held → Pending. |
| PC-33 | Omit Role comparison only. No source landing is linked. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedInputs` | `role`, Held → Pending. |
| PC-34 | Omit SourceLandingOperationId comparison only. The role stays Code. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedInputs` | `source-landing`, Held → Pending. |
| PC-35 | Omit RemoteWorkspaceSlotId comparison only. Keep generation and remote path fixed. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedInputs` | `slot-id`, Held → Pending. |
| PC-36 | Omit RemoteWorkspaceSlotGeneration comparison only. Keep ID and remote path fixed. | `/*/*/C2531CheckoutDebtEpisodeTests/ChangedInputs` | `generation`, Held → Pending. |
| PC-37 | On the non-exhausted Held restamp also set state to Superseded. The old row is due and no HEAD recovery applies. | `/*/*/C2531HeldSyncDebtTests/ReleasedSucceeded` | `aged-restamp`, Held → Superseded. |
| PC-38 | Include Abandoned in AttentionStore.ListOpenSyncDebtsAsync. Inspect the open IDs before Build can filter them. | `/*/*/C2531HeldSyncDebtTests/ReleasedSucceeded` | `open-after`, debt ID absent → present. |
| PC-39 | Also reset Attempts in MarkTerminalAsync on Abandoned. The debt is exhausted. | `/*/*/C2531HeldSyncDebtTests/CanceledPriorAttempt` | `attempts-after`, 48 → 0. |
| PC-40 | Require debt attempt equal to current task attempt instead of allowing earlier attempts. | `/*/*/C2531HeldSyncDebtTests/CanceledPriorAttempt` | `prior`, 200 → 409. |
| PC-41 | Hide Abandoned in AgentTaskStore.FindSyncDebtAsync. The other row belongs to attempt 1. | `/*/*/C2531HeldSyncDebtTests/FailedWithAnotherHolder` | `catch-up`, current debt ID → absent after 200. |
| PC-42 | Ignore SourceReadyAt on an otherwise unconfirmed Held row. ConfirmedSha stays absent. | `/*/*/C2531HeldSyncDebtTests/IneligibleDebt` | `ready-time`, 409 → 200. |

Post-land SourceLanding Mutation runs **all 42** by the
[method protocol](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451).
One foreground checkpoint per phase in tests/Antiphon.Tests, one listed
literal filter, Min 1. Establish baseline, break and rebuild, observe the
specified red, restore exact bytes even on failure, rebuild and prove green.
Each phase executes one method, zero skips, exits 0/1/0 and failures 0/1/0.
Keep fresh external results, TRX, command, build identities and restoration
records per PC and phase. A stale binary, wrong failure, missing barrier,
setup or timeout error, or roster drift proves nothing. No shared mutation
builds, extra snapshots or commits from the snapshot.

### Out of scope

- D-3 lease alarms, slot release, deletion and live debt remediation are
  separate operations. No manual Ready, rearm, TTL, new queue or client UI.
- Actual Git integration, exact synchronized SHA/ref checks, retirement
  precedence, cap and admission stay on their existing paths. The new
  recovery decision starts with a real retryable result. Review checks
  the unchanged clauses, no extra recovery SQL/Git, the operator notes
  and the absence of credential/body logging.
- Outside writes to owned paths remain unsupported. Repeated filesystem
  probes, hashes or Git checks for those writes are unnecessary complexity.
  Concurrent database writes are in scope.

### Existing tests affected

No existing method changes. CARD-1782 on the S1/S2 paths plus this plan
returned 89 classes in the five kinds listed above. The public endpoint
and request DTO select ContractSnapshotTests. No migration, operation
label, remote script function or statement-budget change. Keep the
existing [impact list](#existing-tests-affected), including the Windows-only
selection, for rc. The state/service search also found the settlement
family (RunnerTaskSettlementTests, RunnerSettlementSyncTests,
SettlementSyncRecoveryUnitTests, SettlementSyncDebtSchemaTests,
SettlementSyncDebtPolicyTests, SettlementSyncDebtAttentionTests,
PendingSettlementDeliveryTests), base selection (AgentTaskDispatchBaseGuardTests,
AgentTaskWorktreeBaseResolverTests, AgentTaskWorktreeBaseSyncDebtTests,
CardSiblingInventoryUnitTests) and persistence readers (RefProtectionReaderTests,
Phase9SettlementAndMirrorStoreTests, Phase9CardSiblingInventoryStoreTests,
Phase9DesktopLegacyReleaseStoreTests and Phase9RunnerWorktreeRetentionStoreTests).
Recompute on the actual Code range. Wider callers stay outside the two rows.

### Cost

**Code floor 60 minutes** = CP-1 30 + CP-2 30. Expected work remains
about 12 minutes per SHA (10 build + 2 driver), 24 total before admission.
**Mutation floor 1,428 minutes** = 42 × (11 baseline + 11 red + 1 restore +
11 restored green), 126 separately built method runs. **Combined floor
1,488 minutes** before admission, authoring, binding, discovery and reporting.
One shared ordinary build per SHA saves two builds across the two classes,
about 20 minutes at the plan rate, compared with separate class builds.
No assumed savings across changed commits or mutation phases.

**Calibration.** Retained `/work/retained` checkpoint reports, 18–22 Dec
through run 20261222-161709-2d66, Debian 12, 24 cores, load 2.61–56.01.
Deduplicate by run and build/row ID. Use analyzers-off granted successful
Antiphon.Tests builds, pair by build ID with granted green zero-skip rows.
Nearest-rank seconds from executedSeconds exclude admission. These are
project proxies. Exact methods and Windows have no samples yet.

| Selection | n | Median / p95 seconds | p95 reference |
|---|---:|---|---|
| Builds | 340 | 463.88 / 774.51 | 20261219-200828-e05d, `bede99fe169c9a5202bca51eff645ff1e73eb97d` |
| 6–12 results | 95 | Driver 79.47 / 148.49, paired 548.32 / 881.99 | Paired 20261218-213329-9929 CP-2, `128a0ea4720288fe92afe0bb57e41d8dd19e1b40` |
| One result, first matching row ID in ordinal order per run | 39 | Driver 99.17 / 217.35, paired 652.00 / 906.17 | Paired 20261219-184859-eec9 CP-4, `caf45362078033bfedf88eadd8edeb706be1799d` |

Refine EstimatedMinutes to 30 per row (2 × 881.99 s rounded up).
Use 27 min for the coupled build/row limit (paired build p95 789.75 s)
and a separate 5 min driver target. For a single PC phase budget 11 min
typical from the paired median, about 30 min execution ceiling and 8 min
driver target. Admission p95 was 60 s for builds, 135 s for ordinary
drivers and 195 s for single drivers. Allow 7 min extra ordinary wall
and 9 min for single drivers. Keep finite slot waits separate. Refer
any individual selection, row, batch or run expected or observed above
30 minutes to Debug with SHA, filter, run, host/load and timing evidence.

**[R10 and R11](../../test-performance-standards.md#r11-stage-checklists)**

- **1–4.** All eleven methods, including internal cases, start **0 setup,
  0 product and 0 teardown children** per case on Linux and Windows.
  No Git launcher, shell, runner, dotnet child or Windows start penalty
  (0 × 0.6 s). Count launcher, build, test host, container and optional
  schema-cache tools separately once per run. Share PostgreSQL readiness
  (20 s), migration/template (15 s), clones (5 s wall) and one HTTP host
  (15 s). Direct rows need one task/debt/event plus the stated evidence,
  second holder, landing or binding only where used. No checkout contents
  for Pending, one modeled source for the HEAD race. Allow 1 s seed and
  2 s body per ordinary result, up to 10 s for the first HTTP or gated
  matrix, 10 s teardown and 20 s finalization within parallel wall time.
- **5–8.** Fixed sweep clock for deadlines. Gate on entered operations,
  database blocking identity, commit and hub completion. Bound all async
  observations with the test token and a provisional 15 s cancellation
  guard per contention/transport sequence as in the nearby lock and hub
  tests. Keep provider/fixture bounds and always join cleanup. No sleep,
  throughput assertion or product timeout change. The tested question
  is ownership and state, so use in-process Git answers and no command
  text matching or CLI contract. Share each pre/post image across checks.
  Keep due sets small, index observations by ID and avoid scanning the
  full attention feed or rebuilding history per assertion. Fixed cases
  scale linearly. Repeated cross-case censuses would become quadratic.
- **9–12.** Distinct IDs, clocks, hooks, roots and clones allow ordinary
  parallelism. Serialize the two shared due scans and dependent operations
  within a case. Keep the fixture clone limiter. No process limiter or exclusive row needed.
  At most one cold build in the Code worktree, a second verified build
  at changed SHA, native bin/obj throughout. Server Integration covers
  Core → Persistence/Server → Antiphon.Tests. No Unit shard, new project
  or CLI slice. Record actual references and downstream closure for rc.
  The two direct classes are the entire ordinary selection.
- **Gaps.** Existing seams suffice. Record startup, container, readiness,
  migration/cache, clones, seed, test, teardown and finalization with
  cancellation and individual DB, filesystem, HTTP, hub, process and
  other waits. Retain timing JSONL, TRX, phase spans, SHA, host, load,
  category, membership, slot and build receipts by run/row. Distinguish
  unavailable spans, remainder and parallel wall. Under CARD-2531/1404
  compare the first five comparable ordinary observations per platform,
  using red, green and routine rc data where comparable. Reprice at
  about twice p95 without timing-only runs. No new test timeout pins.

### Checkpoints

Portable Server Integration. The plan found an available Linux default
from `GET /api/runner-defaults` and `GET /api/session-runners`. No host
or OS pin. Use the same filter once per committed SHA. CP-1 and CP-2 give
the two runs separate receipts. Run only the row for the pushed slice,
with the build slot owned by the
checkpoint tool. The bin labels identify receipts. Min means
`--min-executed`. The S1 and S2 rows each cover the same eleven methods.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2531-red/` | held-debt-red | `/*/*/(C2531CheckoutDebtEpisodeTests*)\|(C2531HeldSyncDebtTests*)/*` | V-1, V-2, R-1, R-2 | 11 executed, 10 specified failures, 1 passed, 0 skipped | 11 | 30 | false |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2531/` | held-debt | `/*/*/(C2531CheckoutDebtEpisodeTests*)\|(C2531HeldSyncDebtTests*)/*` | V-1, V-2, R-1, R-2 | 11 passed, 0 failed/skipped | 11 | 30 | false |

Derived ceiling max(30, 2 × sum + 10) is 130 minutes for the unused union
and 70 per selected row. Override the provisional deadlines above and
the imported 90-minute row advisory for each single-row invocation.

Use the command's `totalTimeoutOverrideReason` for a single SHA at twice
the 882 s paired p95 rounded up.

```sh
row=CP-1  # CP-2 at the S2 commit
sha=$(git rev-parse HEAD)
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-22-card-2531-held-sync-debt-plan.md \
  --rows "$row" --expected-source-sha "$sha" --row-timeout 27m \
  --total-timeout 30m --total-timeout-override-reason "CARD-2531 single row near twice 882s paired p95" \
  --hard-wall-timeout 37m
```

- **S1 red, exit 1.** All eight HTTP methods first expect a mapped
  response (200 for V-1 and request A, 403 for task-only, 422 for a
  missing field, 409 for live and 500 for the audit cut). They get
  404 route_not_found. Check status before parsing success or waiting
  for later effects. MetadataOnly expects Pending and finds Held
  episode-changed. ChangedInputs expects Held on branch alone and finds
  Pending dependency-unavailable. ChangedAttempt passes as the preserved
  fence control. No other failure proves this red.
- **S2 green, exit 0.** All 8 + 3 pass. Check both fresh
  `.antiphon/checkpoints/<run-id>/rows/<CP>/run.trx` rosters against
  the exact methods, one result each, no extra suffix matches or skips.
  Keep unedited CHECKPOINT lines, full SHA, clean source and verified
  build identity. Exit 75 requires continued checkpoint wait. Exit 4
  means no slot and no run. Build, fixture and discovery failures
  require repair and the same row before claiming evidence.

Handoff — guards=42, mapped=42, missing=0, duplicate PC maps=0.
Mutation runs all 42 after land.
