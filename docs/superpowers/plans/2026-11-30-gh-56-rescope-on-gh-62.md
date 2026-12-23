# GH-56 re-scoped on the GH-62 stack (CARD-2134 Option A)

GitHub issue 56: one review run per pull request until it is explicitly closed. The operator approved Option A on 2026-11-30, so this plan replaces the parked branch `origin/feat/card-task-163de496` at `73a21a4f93a1aac89d824c194cd8bd8b5d1c0bcb` (47 commits, Code owner `98a7a69d`) with two slices. The slices sit on the GH-62 integrity stack at `d9a101d35aac9b11ee4db6304b45520d19907133`, which is `feat/card-task-3b6cde99` on top of `feat/card-task-8f766710`. The stack is not on master yet. It merge-trees clean against `origin/master` `14f6931eb`. Threat model, 2026-11-29: read-side visibility between signed-in users is a note and is out of scope. Writes to the wrong repository, lost acknowledgements, duplicated reviews and history corruption still block. Restart: none.

## Ground truth: what the card assumes vs what the stack does

| Card / round 6 (a112db7e) says | Stack `d9a101d35` actually does | Consequence |
|---|---|---|
| D1: `ReviewReadScope` matches grants against the mutable slug | `ReviewReadScope.cs:46-53` filters runs by `ReviewSubjects.ProviderRepositoryKey` (issuer\|id), and grants are issuer-bound keys (`ReviewViewer.RepositoryKeys`). Landed on master in `93bf2727dd`. | Done. No slice work. |
| D1: manual intake checks open/held history before scope | Master intake has no history lookup. `ReviewService.cs:141-145` checks the grant (`GrantedRepositoryKeyAsync`, by verified identity) before any read or write. | S2 adds the first history lookup and must keep it after this check. |
| D2: polling, KPIs, task and session events disclose restricted data | Read-side only | NOTE under the threat model. Dropped (D-1). |
| D3: the command marker commits before the reaction and reply, so a crash loses the acknowledgement | Still true. `ReviewPoller.cs:297-313`: a queued command commits its claim before the reply, and a failed reply (`BestEffortAsync`) or a crash leaves the claim row. The next pass gets `ON CONFLICT DO NOTHING` and returns, so the reply is never sent. A refusal rolls back and re-runs. | S1 |
| D4: the reply goes to a prebuilt slug URL after the slug check | Keyed targets already address `repositories/{id}` (`GitHubCodeHost.cs:882-885`, master `8bcbbc6c40`). The poller binds the verified identity (`ReviewPoller.cs:154`) and the router binds `subject.ProviderRepositoryKey` (`CodeHostRouter.cs:48`). Remaining slug writes: subjects with a null key (all pre-2026-11-29 runs), which still post through `repos/{owner}/{name}`. | S1 makes writes fail closed when the key is null. |
| Close needs a new reviewer reconciler and a write fence | The stack has the superseded-reviewer retirement sweep (`ReviewTaskGateway.ReconcileSupersededAsync`, `:163`), `ReviewWalk.LockIterationWriteAsync` and `SupersededAsync` (`ReviewWorkflowExecutor.cs:494`). `SaveAndPublishAsync` (`:556`) saves without rechecking status, so a walk can overwrite a concurrent `Closed`. | S1 reuses the sweep and adds one status recheck under the run lock. |
| One open run per PR | Not enforced. `CreateRunAsync` always inserts. Polling ignores null-key runs (`ReportUnboundRunsAsync`) and starts a keyed duplicate beside an open legacy run. | S2 |
| The parked migration can be cherry-picked | Master squashed the chain into `20261128220532_Baseline`. Newest IDs: master `20261129092214_AddDispatcherAdmissionReceipts`, stack `20261130042222_ClaimReviewPollingCommands`. | Regenerate. Lift the SQL only. |

## Decisions

- **D-1: Drop read-side hardening.** This covers polling names and counters, KPIs, `ReviewRunChanged` refetch, `AgentTaskChanged`, the task brief, session groups and masked 404/409/403 byte identity. The threat model makes them notes. Keep the existing scoping and add no layers. Rejected: carrying the parked masking (`MaskedNotFoundException`, `de3bfbe0d8`, `4df260e4f4`). It was the main source of non-convergence.
- **D-2: Identity is the stored `ProviderRepositoryKey` plus the PR number.** It is not authority plus slug, so slug, case and transfer changes cannot split or merge runs. Rejected: the parked `GitHubRepo`/`GitHubAuthority`/`IsDemo` columns and slug normalisation (`GitHubReviewIdentity.cs`). The stack already captures the immutable key at intake.
- **D-3: Writes need a captured identity.** In `GitHubCodeHost`, every write (REST `SendAsync`, the update-branch and resolve-thread mutations) on a target without `Repository` throws `CodeHostException(Rejected)` before any HTTP call. Reads may still use the slug, because polling needs it to resolve the identity. Rejected: verifying the slug and then holding a row lock across the HTTP send (`GitHubReviewWriteFence`, `99e8e9603a`). It is slower, round 6 broke it, and id-addressed URLs make it unnecessary.
- **D-4: The acknowledgement is durable state, separate from command execution.** One transaction holds the claim, the review work and the reply text. After commit, the poller posts the reaction and reply, then stamps `AcknowledgedAt`. Each pass reconciles pending rows first. When a comment listed since `ClaimedAt` carries `ReviewCommand.AnswerTag(commentId)`, the poller stamps the row. Otherwise it resends only the reply and never re-runs the command. The bounds are 20 rows per pass and 5 attempts, followed by a warning log (an availability bound). A refusal also commits with its pending reply instead of rolling back.
- **D-5: Close does not fence acknowledgements.** A pending acknowledgement reports a command that was accepted. Suppressing it after a close would lose the acknowledgement. Executor writes are fenced (D-6).
- **D-6: Close is cooperative and never overwritten.** Close does the following under `LockIterationWriteAsync`:
  1. Sets `Closed`, `Done` and `WaitingOn=null`.
  2. Marks open gates `Done` with the reason.
  3. Marks Pending, Running and Waiting nodes `Skipped`, with outcome `superseded` on agent item nodes so the existing sweep retires their reviewers.
  4. Writes a `review-run-close` audit node with actor, reason and previous status.

  `SaveAndPublishAsync` re-reads the status under the same lock and discards the walk's changes when the run is Closed or Merged. At most one GitHub write already in flight can finish after close, and it goes to the right PR. Rejected: a concurrency token (`uint ConcurrencyToken`) on close, because close is terminal and idempotent.
- **D-7: Only `Closed` releases the invariant.** The unique index is filtered on `"Status" <> 'Closed'`, so `Merged` keeps the PR's run. A merged PR cannot reopen. Refresh already turns a PR closed on GitHub into `Closed` (`ReviewService.cs:238`). Polling still never auto-starts a run for a PR whose latest run is Closed; a comment command or manual intake does.
- **D-8: The S2 migration closes legacy open GitHub runs.** It closes runs with a null `ProviderRepositoryKey` that intake walked (an iteration has a `HeadSha`), keeping history and writing an audit node. After S1 those runs can no longer write (D-3), and polling already runs keyed duplicates beside them. Demo rows, which have a null `HeadSha`, are untouched. Rejected: lazy slug-to-id binding of legacy rows. A slug cannot prove identity after reuse, and the parked hold machinery took four rounds.
- **D-9: A concurrent-intake conflict inside the polling claim transaction rolls back the whole claim.** PostgreSQL aborts the transaction. The next pass retries and finds the open run. Rejected: savepoints.
- **D-10: The client close button and the `review-run close` CLI are a follow-up card.** The acceptance needs the route only. Lift `CloseReviewRunModal.tsx` and `ReviewEngineCommands.cs` from `21d225f7a0` later.

## Slices

### S1: durable acknowledgement, identity-only writes, explicit close (about 290 production lines)

- **GH-56 acceptance:** "An explicit close sets status Closed". It also closes round-6 correctness defects 3 and 4, which every GH-56 command path inherits.
- **Migration:** `<UTC>_AcknowledgeReviewPollingCommands`, scaffolded with `dotnet ef migrations add` through build-slot. It must sort after `20261130042222_ClaimReviewPollingCommands` and master's newest. It is additive: `ReviewPollingCommandClaims` gains `PrNumber int NULL`, `Reply text NULL`, `ClaimedAt timestamptz NULL`, `AcknowledgedAt timestamptz NULL` and `AckAttempts int NOT NULL DEFAULT 0`. Existing rows stay non-pending (`Reply` null). `Down` throws `NotSupportedException`. Keep `SET LOCAL lock_timeout = '5s'`.
- **Files:**
  - `server/Domain/Entities/ReviewEngine.cs` (claim fields)
  - `server/Infrastructure/Data/ReviewEngineModel.cs`
  - the migration, its Designer and `AppDbContextModelSnapshot.cs`
  - `server/Application/Review/ReviewPoller.cs` (`TryHandleCommandAsync`, a new `ReconcileAcknowledgementsAsync` called at the top of `HandleCommentsAsync`)
  - `server/Infrastructure/Review/GitHubCodeHost.cs` (`RequireCapturedRepository` on the nine write methods)
  - `server/Application/Review/ReviewService.cs` (new `CloseAsync` only, appended after `RequestRoundAsync`)
  - `server/Application/Review/ReviewWorkflowExecutor.cs` (`SaveAndPublishAsync` recheck)
  - `server/Application/Review/ReviewDtos.cs` (`CloseReviewRunRequest(string? Reason)`)
  - `server/Api/Endpoints/ReviewRunEndpoints.cs` (`POST /{id:guid}/close`, scoped through `reads.Runs(viewer, tracked: true)`, 404 when out of scope)
  - `docs/features/012-review-engine/api.md` (close row without `(pending GH-56)`), `docs/antiphon-api.md`, `docs/ops-http.md`
- **Red witnesses** (one row):
  - `ReviewPollingApiTests.Unanswered_accepted_command_is_acknowledged_once_after_restart`: the fake reply throws once, then the poller restarts. Expect exactly one answer-tagged reply, one run, unchanged iteration count, and zero replies to the replacement identity.
  - `GitHubCodeHostTests.Write_without_captured_repository_identity_sends_nothing`
  - new class `ReviewRunCloseApiTests.Close_ends_outstanding_work_and_keeps_history`: close during a held reviewer leaves Closed after the walk's save, the gate Done, the reviewer node superseded and the audit node present.
- **Existing tests affected:**
  - `GitHubCodeHostTests` and `GitHubThreadResolutionTests` write cases must give the class `Target` a `Repository` identity and expect `repositories/{id}/…` paths.
  - `ReviewEngineRouteDocumentationTests` keeps the `(pending GH-56)` exception for the intake row only.
  - Run the migrations lane (whole history plus window guard).
  - Statement budgets, operation labels and remote scripts are unchanged. Impacted-classes table (CARD-1782): `migrations` row plus `review`.

### S2: one open run per PR, scope before history, duplicate/legacy closure (about 230 production lines)

- **GH-56 acceptance:** repeated and concurrent intake returns the one non-Closed run (200 with `existing: true`, or 201 when new). Failed, AwaitingFixes and AtGate keep the run. After close, a new intake creates one new run and the old history stays. The threat model keeps one part: intake for a PR the caller has no grant for creates and changes nothing.
- **Migration:** `<UTC>_EnforceOneOpenReviewRunPerPullRequest`, after S1's. It works as follows:
  1. Adds `ReviewRuns.GitHubRepositoryKey text NULL` and `GitHubPrNumber int NULL`.
  2. Backfills them from `ReviewSubjects`, for `Host='GitHub'` rows with a non-null key and PR number.
  3. Closes duplicate open keyed runs, keeping the newest `StartedAt`. It marks gates Done and nodes Skipped/superseded, and writes a `review-run-close` audit node with `supersededByRunId`. This is the parked `8e536a21a2` SQL block, re-keyed.
  4. Closes walked null-key open GitHub runs (D-8).
  5. Creates unique index `IX_ReviewRuns_OpenPullRequest (GitHubRepositoryKey, GitHubPrNumber) WHERE "Status" <> 'Closed' AND "GitHubRepositoryKey" IS NOT NULL`.

  `Down` throws.
- **Files:**
  - `ReviewEngine.cs` and `ReviewEngineModel.cs` (two columns and the index), `AppDbContext.cs` (`OpenReviewRunIndex` name)
  - the migration, Designer and snapshot
  - `ReviewService.cs` `CreateRunAsync`:
    - keep the grant check first
    - after the intake read, look up the open run by `(pr.Repository.Key, PrNumber)` and return it without mutation
    - otherwise insert with both columns set
    - on 23505 naming the index, clear the tracker and return the winner, retrying at most twice, then raise 409 `review_run_changed`
  - `ReviewDtos.cs` (`Existing` flag on the detail DTO), `ReviewRunEndpoints.cs` (200 vs 201)
  - `api.md` (intake row without the pending marker)
- **Red witnesses:**
  - new `ReviewRunIntakeApiTests.Repeated_intake_returns_one_run` (primary)
  - `.Parallel_intakes_save_one_run`
  - `.Close_then_intake_creates_one_new_run_and_keeps_history`
  - `.Out_of_grant_intake_reads_and_writes_nothing`: 403, no new rows, the open run's `UpdatedAt` unchanged, zero fake-host PR reads
  - new `Antiphon.Migrations.Tests` class `ReviewRunOpenIdentityMigrationTests.Up_closes_duplicate_and_legacy_open_runs_and_keeps_history`

  Lift the bodies of the first three from the tip `ReviewRunIntakeApiTests.cs` (`caffae185c`, `e0c4f06ca6`, `fc7a310c52`), dropping token, slug and masking assertions. Lift the V-5 fixture from the parked `ReviewRunIdentityMigrationTests.cs`. Witnesses set `factory.Host.RepositoryIdentity`. Fake runs with a null identity stay outside the index, so existing e2e classes are unaffected.
- **Existing tests affected:**
  - `ReviewEngineRouteDocumentationTests` drops the last pending marker, so its pending-marker test must expect zero pending rows.
  - `LegacyMigrationChainTests.ReviewMigrationOrder` is a prefix, so it needs no edit.
  - `MigrationWindowGuardTests` may name a retired per-migration test: delete what it names.

## Reuse from the parked branch, and what is dropped

| Reuse | How |
|---|---|
| Witness bodies: repeated, parallel and close-then-intake (`caffae185c`, `7d60df8d42`, `e0c4f06ca6`, `a4d657d1ed`, `fc7a310c52`) | Copy the methods from the tip file. Per-commit cherry-picks conflict modify/delete, because the file does not exist on the stack. |
| Duplicate-closure SQL (`8e536a21a2`, `398a96b259`) | Copy the temp-table, close, gate, node and audit statements. Re-key them on `ProviderRepositoryKey`. Drop `GitHubRepo`, `IsDemo`, `GitHubAuthority` and the `AgentTasks` reviewer columns, which the stack already has. |
| `IsOpenRunConflict` (tip `ReviewService.cs` about line 404) and the `CloseAsync` audit-node shape | Copy by hand. Cherry-picking `21d225f7a0` conflicts in 9 files (endpoints, service, poller, router, review steps, both API docs, two client files). |

Dropped, with reasons:
- Legacy slug resolution and holds (`745759b9ca`, `66807a6071`, `a885a06a23`, `4c474c7b6a`, `46e52efbe8`, `d5572a4564`, `40345af286`) → D-8.
- `GitHubReviewWriteFence`, `ReviewRunWrites` and the row lock across HTTP (`711e753ba2`, `a46a5c2a5a`, `a8696c13bb`, `99e8e9603a`, `4b388f4a95`) → D-3, D-6.
- `ReviewReviewerReconciler` and reviewer-brief queue changes (`4ed00aaa14`, `02e863b0d5`, `a2b3fe82ce`, `0c84531ed4`, `3482187105`) → the stack's retirement sweep.
- Read masking and privacy (`d781c8a294`, `de3bfbe0d8`, `01235f4153`, `4df260e4f4`, `73a21a4f93`) → D-1.
- Slug/URL normalisation (`GitHubReviewIdentity.cs`) → D-2. The `/resolve` route covers URL input.
- The client and CLI → D-10.

## Shared files and order

1. **Land the GH-62 stack** (`d9a101d35`) first. Both slices edit `ReviewPoller.cs`, `ReviewService.cs`, `ReviewEngine.cs`, `ReviewEngineModel.cs` and the model snapshot.
2. **S1** next. Its `ReviewService.cs` edit is one appended method. **GH-59 withdrawal URL** (`ReviewService.WithdrawApprovalAsync`, about lines 486-498) touches different hunks, so either may land first. Re-merge before Review.
3. **S2** after S1 lands, because the index assumes S1's no-overwrite fence and both regenerate the snapshot. **GH-62 S2 persistence** (intake revision selection, `CreateRunAsync`) follows S2. In-flight `40b430d4` edits `docs/features/012-review-engine/api.md`; whichever lands second merges that table.
4. **Migrations:** each slice re-scaffolds when master gains a newer migration first (`docs/database-migrations.md`).

### Checkpoints

Lane: linux, the server2 default (`GET /api/runner-defaults` → `server2`). No `--runner` or `--platform` needed.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-gh56-s1-rw-cp-1/` | s1-red | `/*/*/(ReviewPollingApiTests*)|(GitHubCodeHostTests*)|(ReviewRunCloseApiTests*)/(Unanswered_accepted_command*)|(Write_without_captured_repository*)|(Close_ends_outstanding_work*)` | S1 witnesses | 3 executed, 0 failed/skipped; red at the stack tip | 3 | 6 |
| CP-2 | S1 | tests/Antiphon.Tests -> bin-gh56-s1/ | s1-green | `/*/*/(ReviewPollingApiTests*)|(GitHubCodeHostTests*)|(GitHubThreadResolutionTests*)|(ReviewRunCloseApiTests*)|(ReviewEngineRouteDocumentationTests*)|(ReviewExecutorApiTests*)/*` | touched classes | 0 failed/skipped | 26 | 10 |
| CP-3 | S1 | `tests/Antiphon.Migrations.Tests -> bin-gh56-s1-mig/` | s1-migrations | `/*/*/(WholeMigrationHistoryTests*)\|(MigrationWindowGuardTests*)/*` | migration | 0 failed/skipped | 6 | 8 |
| CP-4 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-gh56-s2-rw-cp-4/` | s2-red | `/*/*/ReviewRunIntakeApiTests/*` | S2 witnesses | 4 executed, 0 failed/skipped; red at the S1 tip | 4 | 6 |
| CP-5 | S2 | tests/Antiphon.Tests -> bin-gh56-s2/ | s2-green | `/*/*/(ReviewPollingApiTests*)|(ReviewSignInApiTests*)|(ReviewEngineRouteDocumentationTests*)/*` | intake callers | 0 failed/skipped | 30 | 12 |
| CP-6 | S2 | `tests/Antiphon.Migrations.Tests -> bin-gh56-s2-mig/` | s2-migrations | `/*/*/(ReviewRunOpenIdentityMigrationTests*)\|(WholeMigrationHistoryTests*)\|(MigrationWindowGuardTests*)/*` | migration witness | 0 failed/skipped | 7 | 9 |

Suffix check: no existing class starts with `ReviewRunCloseApiTests`, `ReviewRunIntakeApiTests` or `ReviewRunOpenIdentityMigrationTests`. `ReviewIntake*` classes do not match `ReviewRunIntake*`.

## Performance budget

Per docs/testing-and-build.md#performance-standards. The numbers are provisional because none of these rows has been measured at the stack tip. Code records wall time per row in its report.

- **Setup:** Antiphon.Tests review classes share their `Factory` web host and PostgreSQL schema once per class, with per-test reset (`ResetAsync`). The migrations lane builds its templates once per process and clones a database per test.
- **Phase estimates:** build about 4 minutes per project, and slot wait is reported separately. Host start is under 30 seconds per class. Each red method is under 60 seconds; the restart witness reuses the existing poller-restart pattern from `Colliding_comment_ids…`. The migration lane is about 5 minutes with template replay.
- **Rows:** every row is under 15 minutes and none approaches 30. No timeout changes; the default per-test bounds stay. Any new `CancelAfter` in a witness is about 2x its measured p95. The parallel-intake barrier waits at most 10 seconds, about 2x the parked branch's observed 4-5 seconds.
- **Out of scope:** the rest of the suite goes to rc qualification (operator policy 2026-11-30).

Input-wait checklist: neither slice adds a session that waits for input. With parking disabled, such a session has no automatic release deadline (CARD-1083).

## Code briefs, ready to paste

**S1. Title:** "GH-56 S1: durable polling acknowledgement, identity-only GitHub writes and explicit review-run close"
- **Base:** `origin/master` once it contains `d9a101d35aac9b11ee4db6304b45520d19907133`. Until then, base on `feat/card-task-3b6cde99` at that SHA.
- **Goal:** implement S1 of `docs/superpowers/plans/2026-11-30-gh-56-rescope-on-gh-62.md` exactly (D-3 to D-6). Commit the three red witnesses first, then the fix. Run CP-1 through CP-3 only. Scope: `server/Application/Review/**`, `server/Infrastructure/Review/GitHubCodeHost.cs`, `server/Api/Endpoints/ReviewRunEndpoints.cs`, review entities and model, migrations, the named tests and the three API docs. No read-scope changes. No mutants.

**S2. Title:** "GH-56 S2: one open review run per pull request with duplicate and legacy closure"
- **Base:** `origin/master` after S1 lands.
- **Goal:** implement S2 of the same plan (D-2, D-7 to D-9). Keep the grant check before the open-run lookup. Lift the witness bodies and the migration SQL named in the Reuse table instead of cherry-picking. Commit the red witnesses first. Run CP-4 through CP-6 only. Out of scope: client and CLI close (D-10, a follow-up card).
