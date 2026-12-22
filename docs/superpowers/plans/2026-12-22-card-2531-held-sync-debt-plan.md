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

### Checkpoints

Portable lane. `GET /api/runner-defaults` and `GET /api/session-runners` showed
an available Linux default. No host or OS pin. One native build per SHA.
Both prefixes were absent in the
existing roster. TestDesign must check the final case counts and suffix matches.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2531/` | held-debt | `/*/*/(C2531CheckoutDebtEpisodeTests*)\|(C2531HeldSyncDebtTests*)/*` | V-1, V-2, R-1, R-2 | both classes, 11 executed, 0 failed/skipped | 11 | 12 | false |

Use this same row at S1 and S2 with `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-22-card-2531-held-sync-debt-plan.md --expected-source-sha <committed-HEAD>`.
Retain both receipts and verify the actual TRX roster. TestDesign is separate
because the operator write changes custody and must be tested against concurrent
recovery, stale attempts and audit rollback before Code.
