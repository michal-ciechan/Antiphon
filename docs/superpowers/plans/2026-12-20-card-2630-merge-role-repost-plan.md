# CARD-2630: a re-POSTed merge-role NeedsResolution land, and the status and reclaim wording

Plan task `c2424b77`. Read at `80fb1a7ea50725e9aff11c440528bcd7b5274c21`. `origin/master` `fabd6746225c54fb2d741a899ebbeb3f4a00d115` does not change any file named below. Evidence: card CARD-2630, Debug `c7a98374` report, CARD-2583 (Done, `a4fa3b7742`), CARD-2605 (Backlog).

## Recheck: the defect still exists on master

None of CARD-2583 (`c0e1ee966b`, `a4fa3b7742`, `26127fe372`), CARD-2584 or CARD-2618 touches the re-POST path, the sweep wording or the CLI status line. CARD-2583 changes only the helper brief and the settlement of a land child that published nothing. All three symptoms reproduce from the master code below.

## Root cause

| # | Symptom | Cause (file:line at `80fb1a7ea5`) |
|---|---|---|
| 2 | A re-POST with unchanged identity of a NeedsResolution `merge_branch_needs_merge_role` request ends LandRefused/Completed. No resolver is spawned. | `AgentTaskLandService.RequestAsync` admission-resume (`server/Application/Services/AgentTaskLandService.cs:180-192`) sets the **same** request back to Queued and the owner to Succeeded. `RunAsync` (`:676`) skips `resumeExisting` because the operation is `Refused`. The protocol then reaches `op.Phase == Refused` (`server/Application/Services/AgentTaskLandingProtocol.cs:145-155`). Because `request.Id == op.ApprovalLandRequestId`, `explicitRequest` is false. `CanReplaceRefused` (`server/Application/Core/AgentTaskLandingState.cs:79-88`) returns false for anything other than a target race. `Require` throws `LandingRefusal(op.LastReason)`, which produces an empty conflict list, so `RunAsync` goes to `RefuseAsync` (`AgentTaskLandService.cs:871`), not to the resolver branch (`:771`). The outcome is fixed in advance: an unchanged re-POST of this request can never resolve. |
| 3 | The reclaim event says "(server restarted)". | Admission-resume leaves `task.LandStartedAt` set from attempt 1, which ended NeedsResolution and was not interrupted. The sweep (`AgentTaskLandService.cs:1315-1340`) treats any pending, non-NeedsResolution row with `LandStartedAt != null` as an interrupted attempt and writes `Land attempt N started … did not finish (server restarted); re-running.` |
| 1 | `delegate status` prints `Land: Completed; … outcome merge_branch_needs_merge_role`. | `scripts/lib/Antiphon.Nightly/DelegateCli.cs:717-727` prints the request state `Completed` for every terminal request, whether or not anything was published. |

## Ground truth

| Card / Debug assumption | Code at `80fb1a7ea5` |
|---|---|
| "The re-run resumed the already-Refused operation." | Not quite. `resumeExisting` is false for a Refused operation (`AgentTaskLandService.cs:676`). The source resolver runs, then the protocol refuses at `AgentTaskLandingProtocol.cs:151` because the same request cannot replace its own refusal. The result is the same. |
| "A fresh land after the Merge-role push records AlreadyPresent." | Only with a **new** request. While the NeedsResolution request is pending, a plain POST reuses it (`AgentTaskLandService.cs:165-192`) and refuses as above. A changed SHA is `land_request_identity_conflict` (`:170-178`). The request closes in two ways. (a) The land's own merge helper succeeds and `MergeHelperContainment` confirms publication. That is `merge-supersession`, and it clears the owner's land fields (`AgentTaskReplyService.cs:2633-2671`). (b) A recovery land supersedes it (`AgentTaskLandService.cs:164`, proven by `C753_RecoverySupersedesOnlyAfterMergeHelperIsInactive`). A separately dispatched Merge-role task is not a child and closes nothing. |
| CARD-2526's helper settled `merge_helper_containment_unconfirmed`. | Yes. `RecordHelperNotPublished` writes a Warning only and leaves the request NeedsResolution (`AgentTaskReplyService.cs:2685`). |
| The status line can tell refused from landed. | Yes, without a DTO change. The `landing` node carries `publication` (`Landed`, `AlreadyPresent`, `Refused` or `Unconfirmed`; `server/Application/Dtos/LandingEvidenceDto.cs:21-23`), and the CLI already reads it. |
| The genuine restart path must keep its wording. | `AgentTaskLandSweepTests.cs:67` pins `did not finish (server restarted); re-running.` That path is unchanged. |

## Decisions

- **D-1 (symptom 2): close the request and answer 409 `land_needs_merge_role`.** Recommended. Amended in round 2 after Review `88c319d6` B-1. Inside the admission-resume branch (`AgentTaskLandService.cs:180`), after the existing recovery check, load the request's landing (`request.LandingOperationId`, untracked). When it is `Phase == Refused && LastReason == AgentTaskLandingProtocol.MergeRoleReason`:
  1. Set a Blocked owner to Succeeded and clear `FailureReason`, as admission-resume already does.
  2. Complete the request through `CompleteTerminalLockedAsync` as `LandRefused` with outcome `land refused: land_needs_merge_role` and the standard "Landing not confirmed" warning. That runs `ClearPending` and the outcome notification, releases the owner's Launch rows, and commits.
  3. Throw a `ConflictException` with code `land_needs_merge_role` after the commit.
  - This is the end state the pre-change re-POST reached a run later (owner Succeeded, request Completed LandRefused, nothing pending), so a later **fresh** POST is a new request. That request is explicit, so `CanReplaceRefused` lets it replace the refusal: AlreadyPresent once `<R>` is on the target (`RR_V4_RemoteContainmentAfterRefusalKeepsAlreadyPresentShortcut`), or a new helper if it is not. That works for every owner role. Recovery (`--recover-reviewed-source`) is Code-only, so the round-1 write-nothing 409 left a non-Code owner no way out except cancel.
  - Rejected (Review option b): the write-nothing 409 for Code owners and terminalization for everyone else. It keeps two behaviours, and a Code owner who follows the Merge-role route still needs recovery instead of the plain fresh POST.
  - The message says the request is now closed (LandRefused `land_needs_merge_role`). It says to let a still-running merge helper finish first, because two merges must not race on the target. Otherwise: publish `<R>` with a Merge-role task dispatched with `--start-ref` at the `<target>` tip that runs `git merge <R>` and pushes `HEAD:refs/heads/<target>` (docs/release-gates.md, Merge role). That push closes nothing by itself. Then land again with a fresh request, `scripts/antiphon delegate land <owner> --expected-source-sha <R>`, which records AlreadyPresent once `<R>` is on `<target>`.
  - Build the message in an `internal static` helper beside the code constant so V-1 pins the tokens.
  - Rejected: (B) supersede the request with a fresh one carrying the same identity, which replaces the refusal and re-conflicts or reaches AlreadyPresent. It is more useful, but it adds a new request lifecycle (helper retirement, owner status flip, evidence re-validation) to a bug fix. It is a candidate follow-up.
  - Rejected: (C) accept the re-POST as a no-op that keeps NeedsResolution and returns 200. It is silent, and the caller learns nothing.
  - Rejected: widening to every Refused-operation NeedsResolution (for example `rebase_conflict`). Same-request replacement fails there too, but the card scopes this fix to merge-role. That is noted under Risks.
- **D-2 (symptom 1): `Land: Completed (refused: <outcome>); request …`** when the request is Completed and the landing's `publication` is not `Landed` or `AlreadyPresent`. Recommended.
  - The outcome falls back in order: `terminalFailureCode`, then `landing.reason`, then `sourceRefusalReason`, then `publication unconfirmed`.
  - Published completions print exactly as today. The `Land: Completed` prefix is kept, so the C1995 pin and any prefix reader still match. The `Publication:` line is unchanged.
  - Rejected: `Land: Refused; …`. It changes the state word that other readers and C1995 key on, and the request state really is Completed.
- **D-3 (symptom 3): clear `task.LandStartedAt` in the admission-resume branch.** Recommended. The attempt finished (NeedsResolution), so the sweep then writes no "interrupted" event, and `RunAsync` stamps a fresh start at admission (`:651`). `LandRequestedAt` stays set, so retention and release censuses still see a pending land.
  - Rejected: rewording the sweep event from `LastWriterOperation == "admission-resume"`. It keeps a false "did not finish" premise and couples the sweep to a provenance label.
- **D-4 (scope):** do not touch two-parent flattening (CARD-2605), the helper brief (CARD-2583), the sweep's `LandMaxAttempts` arithmetic or the non-merge-role resume path.

## Risks

| Risk | Blocker class | Disposition |
|---|---|---|
| D-1 closes the request at admission instead of a run later. The terminal row, event and notification are the ones `RefuseAsync` writes, and the operation row is untouched. | data integrity: none | V-1 asserts request Completed and not pending, a single LandRefused terminal event bound to the refused operation, owner Succeeded with no pending land, and an empty queue. |
| A write-nothing 409 would leave a non-Code owner with an externally published merge unable to close the request: recovery is Code-only and every plain POST reuses the pending request. Round 1 introduced this; the pre-change re-POST terminalized (Review `88c319d6` B-1). | availability | Fixed in round 2 by closing the request (D-1). V-4 proves a Debug owner's re-POST then fresh POST records AlreadyPresent. |
| Closing the request while the land's merge helper is still live could let a separate Merge-role task race it. | availability (pre-existing; the pre-change run refused the same way) | The message says to let a running helper finish first. Retiring a live helper is out of scope (D-4). |
| A non-merge-role Refused-operation resume (for example `rebase_conflict` with the same request) still requeues and refuses at run. | availability (pre-existing) | Out of scope by D-4. File a follow-up at land if the orchestrator wants it. |
| Clearing `LandStartedAt` (D-3) could hide a genuinely interrupted attempt. | none | Admission-resume runs only on a NeedsResolution request whose run already wrote its conflict. The queue entry is released first (`:136`). |
| The CLI line change affects parsers. | none | The prefix is kept. `NightlyCoreGoldenTests` holds no `Land: Completed` text (searched). |
| Authorization, secrets | none | No new route, permission or credential. |

## Existing tests affected

- Migrations, public DTOs, operation labels, remote script functions, statement budgets: none. No new provenance label is added; D-1 writes only the standard `terminal` request stamp, LandRefused event, warning and notification that `RefuseAsync` writes.
- Route behaviour: `POST /api/agent-tasks/{id}/land` gains 409 `land_needs_merge_role` on a request that would otherwise requeue to a fixed-in-advance refusal, and that re-POST closes the request (LandRefused `land_needs_merge_role`) before answering.
- `C1995_StatusPrintsPhaseAndKeepsTheBuildError` (`Land: Completed` substring) stays green under D-2.
- `AgentTaskLandSweepTests` (genuine restart wording) stays green under D-3.
- `C467_V01_ExplicitPostResumesResolvedConflictWithoutResettingAge` (resume with no operation) stays green under D-1.
- Impacted-classes lookup (CARD-1782) for the four touched paths: kinds `layering-guard, nightly-live-lane, temp-family-registry, test-fixture-cleanup, test-lane-category`, 31 classes. Under the 2026-11-30 standing rule those are rc's, not this task's. The checkpoint row runs the directly covering classes only.

## Stage split

One slice, S1, on one branch.

1. **S1 red.** Add V-1 and V-2 to `tests/Antiphon.Tests/Application/AgentTaskLandRequestTests.cs`, and V-3 to `tests/Antiphon.Tests/Application/DelegateScriptLandStatusTests.cs`. No production symbol is needed: the code is a string literal in the test. Commit and push, then run CP-1-red.
2. **S1 green.**
   - `server/Application/Services/AgentTaskLandService.cs`: D-1 check and message helper, D-3 one-line clear.
   - `scripts/lib/Antiphon.Nightly/DelegateCli.cs`: D-2 label in `LandRequestLines`.
   - Commit and push, then run CP-1, `scripts/antiphon evidence-diff --base 80fb1a7ea50725e9aff11c440528bcd7b5274c21` and `git merge-tree --write-tree origin/master HEAD`.

No new test file, so no derived-impact-index change is expected. The land regenerates it if needed.

## Verification design

Folded into this plan, so the next stage is Code.

### Witnesses

| ID | Test (class / method) | Setup | Decisive assertion (red today) |
|---|---|---|---|
| V-1 | `AgentTaskLandRequestTests` / `C2630_MergeRoleNeedsResolutionRepostRefuses409` (amended in round 2) | As in `C753_RecoverySupersedesOnlyAfterMergeHelperIsInactive`: first `RequestAsync(Approve())`; request → NeedsResolution; owner Blocked; seed a schema-3 landing `Phase=Refused`, `LastReason="merge_branch_needs_merge_role"`, `ApprovalLandRequestId=request.Id`, `ReviewedSourceSha=OriginalSourceSha=request.ExpectedSourceSha`, linked by `task.ActiveLandingId` and `request.LandingOperationId`. Count the events. | Re-POST `Approve()` throws `ConflictException` with `Code == "land_needs_merge_role"`, `StatusCode == 409`. The message contains `Merge-role`, `docs/release-gates.md`, `scripts/antiphon delegate land <owner>`, `--expected-source-sha <R>` and `AlreadyPresent`, and does not contain `closes when`. Afterwards the request is Completed and not pending (`LastWriterOperation == "terminal"`). There is one terminal LandRefused event: its detail holds `land_needs_merge_role`, it is bound to the refused operation, and its id is the request's `TerminalEventId`. The owner is Succeeded, with `FailureReason`, `LandRequestedAt` and `LandStartedAt` null, and `queue.PendingCount == 0`. Pre-change it returns `requeued` (fails at `Should.ThrowAsync`). At round-1 tip `d52ef18` it fails at `ShouldNotContain("closes when")`. |
| V-2 | `AgentTaskLandRequestTests` / `C2630_ResumeClearsStartSoSweepClaimsNoRestart` | As in `C467_V01_ExplicitPostResumesResolvedConflictWithoutResettingAge` (no landing), plus `task.LandStartedAt=t0`, `task.LandAttempt=1`, `request.Attempt=1`, `request.StartedAt=t0`. | After the re-POST (`requeued`), reloaded `task.LandStartedAt` is null. Then `queue.Release`, `SweepAsync`: no `Warning` event contains `server restarted`, and `queue.PendingCount == 1`. Today: it fails at the `LandStartedAt` null assertion. |
| V-4 | `AgentTaskLandRefusedRetryTests` / `C2630_DebugOwnerMergeRoleRepostThenFreshPostReachesAlreadyPresent` (round 2, Review `88c319d6` B-1) | Real-git `Scenario`: refusal A, owner role Debug, a pending request reshaped to NeedsResolution and bound to A, with A's `LastReason=merge_branch_needs_merge_role` and `ApprovalLandRequestId` set to that request, and the owner Blocked. R is pushed to the target (the separate Merge-role publication). | The re-POST throws 409 `land_needs_merge_role`, and the request is then Completed and not pending, with the owner Succeeded. The fresh POST queues a new request, and the run records `AlreadyPresent` with no verifier call (`AssertSuccessAsync`). Red at round-1 tip `d52ef18`: `closed.IsPending` is still true. |
| V-3 | `DelegateScriptLandStatusTests` / `C2630_CompletedRefusedLandSaysRefused` with `[Arguments("refused")]`, `[Arguments("unconfirmed")]`, `[Arguments("landed")]` | `LandApiStub` task body with `landRequest.state="Completed"`. The landing is `{publication:"Refused", reason:"merge_branch_needs_merge_role"}`, `{publication:"Unconfirmed", reason:"merge_branch_needs_merge_role"}` or `{publication:"Landed", reason:null}`. | refused/unconfirmed: the output contains `Land: Completed (refused: merge_branch_needs_merge_role); request` and not `Land: Completed; request`. unconfirmed also contains `Publication: Unconfirmed`. landed (control, green in the red run): it contains `Land: Completed; request` and not `(refused`. Today: refused and unconfirmed fail. |

### Regression controls (green before and after; same row)

| ID | Test | Guards |
|---|---|---|
| R-1 | `AgentTaskLandSweepTests` (all 7) | A genuine interrupted attempt keeps `did not finish (server restarted); re-running.` |
| R-2 | `AgentTaskLandRequestTests.C467_V01_ExplicitPostResumesResolvedConflictWithoutResettingAge` | A non-merge-role resume still requeues the same request, and its age is kept. |
| R-3 | `AgentTaskLandRequestTests.C753_RecoverySupersedesOnlyAfterMergeHelperIsInactive` (2) | The recovery route the 409 names still supersedes a NeedsResolution request. |
| R-4 | `DelegateScriptLandStatusTests.C1995_StatusPrintsPhaseAndKeepsTheBuildError` | The `Land: Completed` prefix and the phase line survive D-2. |
| R-5 | `AgentTaskLandRefusedRetryTests` (the other 15, CP-2), including `RR_V4_RemoteContainmentAfterRefusalKeepsAlreadyPresentShortcut` | A fresh request after a terminal refusal still replaces it, and the already-present shortcut holds. |

### Positive controls (Code stage, method-scoped, after green)

- **PC-1.** Delete the D-1 close-and-throw block. V-1 goes red at `Should.ThrowAsync`, and V-4 at its `Should.ThrowAsync`.
- **PC-1b.** Keep the throw but drop the `CompleteTerminalLockedAsync` call (the round-1 write-nothing 409). V-1 goes red at `after.State`, and V-4 at `closed.IsPending`.
- **PC-2.** Delete the D-3 clear. V-2 goes red at the `LandStartedAt` assertion.
- **PC-3.** Make the D-2 published test always true. V-3(refused) goes red.

Run each PC with `--treenode-filter "/*/*/<Class>/<ExactMethod>"` and restore it. These are Code-stage evidence, not manifest rows.

### Checkpoints

Lane: server2 (Linux), `--platform` omitted, no `--runner` pin. One build serves both rows (same group). The CP-1 filter was run on server2 against the current sources: it matched 60 (30 + 7 + 23). After S1 it matches 65. CP-2 (round 2) runs the whole real-git class: 13 methods, 16 cases.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2630-tests/` | land-repost | `/*/*/(AgentTaskLandRequestTests*)\|(DelegateScriptLandStatusTests*)/*` | V-1, V-2, V-3 (3), R-1, R-2, R-3, R-4 | Combined with CP-1-landdelivery, all 65, 0 failed/skipped | 58 | 12 |
| CP-1-landdelivery | S1 | `tests/Antiphon.Server.LandDelivery.Tests -> bin-c2630-landdelivery-cp-1/` | land-repost-landdelivery | `/*/*/AgentTaskLandSweepTests*/*` | V-1, V-2, V-3 (3), R-1, R-2, R-3, R-4 | Run all selected cases. Apply the combined expectation in CP-1. | 7 | 12 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2630-tests/` | land-repost | `/*/*/AgentTaskLandRefusedRetryTests/*` | V-4, R-5 | all 16, 0 failed/skipped | 16 | 8 |

The three class names are unique, with no suffix collisions: `git grep` finds one declaration each.

**Red run (not a manifest row).** At the S1 red commit, run the CP-1 filter as `CP-1-red` with its own build:

```
scripts/antiphon checkpoints row --name CP-1-red --project tests/Antiphon.Tests --output-path bin-c2630-red/ --filter '<CP-1 filter>' --min-executed 65
```

An ignored `.antiphon/` one-row plan also works. Expect executed 65, passed 61, failed 4:

- V-1 at `Should.ThrowAsync`
- V-2 at the `LandStartedAt` assertion
- V-3(refused) and V-3(unconfirmed) at the `(refused:` assertion

V-3(landed) and R-1 through R-4 are green. A witness that is green, or that fails anywhere else (fixture, build, timeout), is not red evidence.

## Performance budget

This follows [performance standards](../../testing-and-build.md#performance-standards).

- **Measured.** 2026-12-20 on server2, Debian, load 39–53, against the worktree's existing `tests/Antiphon.Tests` Debug build (built 00:18Z; the three test classes, `AgentTaskLandService.cs` and `DelegateCli.cs` were unchanged since `bc4593ac58`).
  - The CP-1 filter ran 60 tests in 50.5 s, with the slot held 53 s.
  - The two-class subset ran 53 tests in 53.9 s.
  - Per-test nearest-rank p95 was 14.8 s and the maximum 16.8 s (`C603_PlainFailedCodeOwnerRefusalNamesReviewedRecovery`). All of it is per-test isolated-schema setup under load.
  - The CLI cases took about 1 s each (C1995 1.04 s).
  - A warm `Antiphon.Tests` build on server2 is about 9.5 min (Debug `c7a98374`: 9m31s).
- **Phases.** Build about 9.5 min. Discovery and startup under 30 s. Bodies run in parallel: 65 tests, about 55–70 s wall. Teardown is the per-test schema drop, within the bodies.
- **Shared setup.** The new server tests reuse the class's existing `TestDbFixture.CreateIsolatedSchemaAsync` per test, the same as their neighbours. The CLI cases reuse `LandApiStub` in process. There is no application host, container, runner or git world.
- **Limits.**
  - CP-1 test driver: 2 min, about 2× the 53 s measured.
  - Build: 20 min, about 2× 9.5 min.
  - Row total: 22 min, plus build and test admission, which are the host's.
  - No new or widened test timeout.
  - Anything over 30 min routes to Debug with timings.
- **Evidence.** Keep the TRX and phase spans in ignored `.antiphon/checkpoints/<run-id>/`.

## Waits for input

No session that waits for input is added or changed.
