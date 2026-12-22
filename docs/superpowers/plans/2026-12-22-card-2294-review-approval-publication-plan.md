# CARD-2294 · Publish the latest review approval status

**Recommend option B, subject to the operator's choice.** Give one service ownership of `antiphon/approval`. Recover interrupted withdrawals, keep superseded approvals from winning over a newer gate and let Close and Refresh proceed during a slow post.

Scope is the server and one additive migration. Leave the admission park on its branch and reassess it separately after publication lands. **Separate TestDesign required** for the concurrency and crash cases after the decision. Restart the server only on implementation activation.

## Ground truth

As of 2026-12-22 the only CARD-2294 revision is this dispatch. Antiphon's project task list including checks, filtered by `cardIdentifier`, returned only Plan `6ded54fe-ad3e-4732-a6b7-ba8062314c72` (Dispatched). Compared master `3a1e9a0d8c3865e0394073df569719f84321fe68` with the parked tip `59ada34d2d6c50e09660951ddd21d20c54fc9c7c`. Fetched master `657669571a2068d1655c3398252bc761354d395b` adds only land graph records.

| Card assumption | Source evidence and consequence |
|---|---|
| CARD-2268 has a park waiting to land. | Its Dec 6 closure cites [the corrected witness](../../investigations/2026-12-03-why-missed-review-busy-read-model.md). `9f877a53d19a2567f1ecb2d7f615d31523149e83` changed tests and notes. `BusyAdmissionRetriesReviewerCreate` scripts Interactive admission and expects Pending for a handleless Waiting child. Production `AgentTaskReviewGateway.CreatePackReviewerAsync` selects Background. `AgentTaskService.CreateCoreAsync` takes the create gate before `AdmitWorkspaceAsync` can wait on (1017,459). Live frequency remains unknown. |
| A failed withdrawal has a sequence to replay. | Only the parked tip has `ApprovalPublication` in an iteration-zero node. Master `ReviewService.RequestRoundAsync` saves via `SaveParkedClaimAsync`, edits a notice, then calls best-effort `WithdrawApprovalAsync` (1515–1519, 2965–2984). Failure or death can leave Success with **no** retry work. A poller command can still own the outer transaction. |
| The reconciler only records evidence. | Confirmed. `CodeHostRouter.AuditWrites` and `ReviewCodeHostWriteReconciler` depend on Kafka. The audit intent lacks the desired status payload. `ReviewPublications` handles comments and replies. |
| Fencing the executor orders approvals. | CARD-2309 added `ExecutorClaimId` and the locked `ReviewWalk.SaveIfOpenAsync`. `ReviewWorkflowExecutor.SupersededAsync` reads progress outside that save. `ReviewDecideSteps` still posts directly before the save, and Refresh can advance the iteration without replacing the claim. The same SHA can return under a new gate. |
| The sender blocks another save through a ledger row on master. | That lock chain belongs to the parked tip. Master has a different exposure. `RefreshAsync` locks the run at 1086 and `HoldBotRoundLimitHeadAsync` calls the announcement at 2901 before commit. Public Sync also owns a PR gate. `GitHubCodeHost.SendAsync` authorizes before starting the HTTP timeout. |

## Decisions

- **D-1 · Default B, pending operator choice.** Option A would keep the park independent by preserving master's authority checks and giving a parked executor no authority to post. It leaves the independently reachable lost withdrawal and competing writers. If A is chosen, replan only admission against today's claim and measure a real gateway under a held journal key with a third connection probing the create gate. Do not transplant the three-round branch or treat its 178 cases as receipts here.
- **D-2 · One append-only history.** Each decision records run, iteration, explicit full SHA, status, description, link and a PostgreSQL identity sequence. Order delivery by captured repository identity (issuer and ID), SHA and fixed context because replacement runs share that GitHub status. Preserve host ID, repo and PR for routing. Reject changed bindings. Only delivery fields change (PendingPublish, Published or Superseded, attempt time/count, next due and bounded outcome). Index latest by target and due work. Mutable workflow nodes couple staging to delivery. Kafka has different enablement, acknowledgement and retention rules.
- **D-3 · Stage once under the existing business lock.** Validate the persisted iteration, accepted target and producer authority in the committing transaction. Reuse the walk's claim check. A superseded producer discards its changes. Append the intent with its state change and invalidate outstanding intents of a retired iteration in that same save. Never revive an older decision when the latest is published, delayed or superseded. An executor back edge validates the predecessor before moving to the successor. A push away revokes the prior iteration even when no status is due on that SHA. On a return to a previously approved SHA, stage Pending as it re-enters review. Preserve the separate behind head and base-only carry-forward targets.
- **D-4 · One sender for initial delivery and recovery.** Preserve an immediate attempt for callers that observe the outcome. Invoke it after the outer commit and outside run, PR and repository locks. A joined `IUnitOfWork` commit is a no-op. Pass the target out to the owner, including poller command claims. A busy sender leaves the newer intent durable. A timer alone would break immediate status and refusal handling. An in-memory queue alone loses withdrawals on restart.

## Publication protocol

1. Use a fresh scope and the existing `IAdvisoryLocks.TryAcquireAsync` with a sender-only target key. The separate transaction holds only this advisory lock across I/O. Staging never takes it. Read the highest committed sequence for the key including terminal rows, with no row lock. An obsolete caller can only drive that latest decision. Suppress a retired, already delivered or ineligible row. A sender may race a newer commit after selection. Record the outcome only against its own still-pending sequence and drain the newer one next. Two servers must follow the same rule.
2. Commit the attempt in a short independent transaction before I/O. This distinguishes an uncertain result from an unsent intent on restart. Use `CodeHostRouter`, `AuditWrites` and the existing `status_set` operation. Start the linked host deadline **before** authorization, covering token acquisition and response processing. Release the sender lock on every exit.
3. After an uncertain send, read the **current** context on that SHA. Compare state, URL and rendered description, accounting for the audit marker and 140-character limit. A match completes the intent. A historical marker from `FindWriteAsync` alone proves too little. Otherwise redeliver only the latest eligible payload. If a newer intent overtakes an uncertain POST, retain a due verification on the target after the request deadline. Correct any late Success with the latest Pending. Ordinary acknowledged writes need no verification poll.
4. Reuse `ReviewCodeHostWriteReconciler` at startup and every 30 s. Run a bounded, oldest-due-first approval batch independently of the Kafka switch and isolate errors from audit reconciliation. Select latest **before** filtering due work. Skip busy targets, back off transient or refused writes with a cap, honor `StatusWritesRefusedAsync` and keep the latest withdrawal recoverable until published or replaced. Log run, sequence, retry time and reason code. Never replay reviews, comments, merges or dismissals.

## Slices and tests

### S1 · Failing witnesses

Commit and push the tests before the fix. Use `tests/Antiphon.Server.ReviewWeb.Tests/Review/ReviewApprovalPublicationTests.cs` with the shared web factory pattern in `ReviewBotRoundLimitGateHoldTests`, PostgreSQL and `ScriptedCodeHost.BeforeStatus` in `tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs`. Drive passes explicitly with independent scopes, completion barriers and a controlled clock. Extract the existing reconciler pass unchanged if needed. A fresh worker on the same DB models restart.

| ID | Observable result |
|---|---|
| V-1 | Refuse the withdrawal of an approved run, restore host access and restart with Kafka off. Pending replaces Success with the original actor, SHA and link. Also cut after commit before first send. |
| V-2 | Pause the old gate publisher, push A → B → A and open a new human gate. Resume the old sender and drain. The final status on A is the new Pending. No old approval lands on B. Exercise both a stale producer and a send already in flight. |
| V-3 | Block a bot-limit status in the fake host. A separate connection can take the run lock with NOWAIT. Demonstrate another same-SHA stage and Close or Refresh committing before releasing the sender, with each operation exercised on its own run. |
| R-1 | A rolled-back poller claim emits neither intent nor status. A committed command survives loss of its immediate send. |
| R-2 | Two senders, a lost acknowledgement and a newer intent converge to the latest state. No duplicate on confirmed replay or fallback past a delayed latest row. |
| R-3 | A revoked claim cannot stage. A required refusal fails the step, a courtesy refusal warns, and no delayed Success can approve the failed step. |
| R-4 | Check target and ordering for carry-forward, watched failure/recovery, behind pause/resume and promotion. Dry recording alone emits no live write. |
| R-5 | `tests/Antiphon.Migrations.Tests/AddReviewApprovalIntentsMigrationTests.cs` first asserts the migration suffix exists via `GetMigrations()`. After scaffolding, bind `MigrationTarget` to the generated ID with `needsPredecessor: true`. Upgrade the predecessor clone and verify retained run/node data, empty intent history and both indexes. |

### S2 · One coordinated server change

Keep the following changes together for activation. Partial writer adoption leaves the stale gate race intact.

- Add `server/Domain/Entities/ReviewApprovalIntent.cs`, `server/Application/Interfaces/IReviewApprovalStore.cs`, `server/Infrastructure/Data/ReviewApprovalStore.cs` and the mapping in `ReviewEngineModel.cs`. Use [the gated EF command](../../database-migrations.md#add-a-migration) for `AddReviewApprovalIntents` after master's latest ID. Include migration, designer and `server/Migrations/AppDbContextModelSnapshot.cs`. No historical replay or backfill.
- Register concrete `server/Application/Review/ReviewApprovalPublisher.cs` and its store in `server/Composition/AntiphonComposition.cs`. Call it from `ReviewCodeHostWriteReconciler.cs`. Add a current-status read to `server/Application/Interfaces/ICodeHost.cs` using the existing combined-status paging in `server/Infrastructure/Review/GitHubCodeHost.cs` and scripted history in the fake. Read on the resolved adapter before wrapping the write for audit.
- Migrate the callers below in `server/Application/Review/`. Update [the engine's status contract](../../features/012-review-engine/design.md#411-status-checks) with recovery, refusal and ordering limits.

| Producers | Change |
|---|---|
| `Execution/ReviewWalk.cs`, `ReviewWorkflowExecutor.cs`, `Execution/ReviewDecideSteps.cs`, `Execution/ReviewBranchSteps.cs`, `Execution/ReviewIntakeSteps.cs` | Stage bot and human decisions, gate Pending, drift withdrawal and carry-forward at the fenced save. Preserve attribution, merge-gate neutrality, dry recording and separate approving reviews. For `StatusesRequired`, persist the authorized intent against the unfinished step. Resume using that sequence. Advance only on confirmation. On refusal revoke its Success authority and fail the step. |
| `ReviewService.cs` | Stage re-review Pending in the round save, retire authority on refresh, close and finish, and stage behind, round-coming and held-head statuses with their transitions. Move the held announcement outside the transaction. Route the approval part of `ReplayRecordedStatusesAsync` through the publisher at explicit promotion, preserving required refusals. |
| `ReviewPoller.cs`, `ReviewPoller.PolicyCommands.cs`, `ReviewPoller.Pause.cs`, `ReviewPoller.TriggerEvents.cs`, `ReviewPoller.ChecksRefresh.cs` | Stage pause/resume in the override transaction on the eligible live behind head. Retain human holds and command deduplication. Drain after the outer owner releases its gate. Keep unrelated comment ordering. |
| `Execution/ReviewChecksWatch.cs` and its service and walk callers | Route Failure and recovery Success through the same sequence. Record the observation independently of delivery. Preserve status-before-comment, retry on refusal and one announcement per failure. |

**Deletion test.** Without the publisher, walk, service, watcher and poller would each have to order delivery and recover the others' failures. Remove their direct live approval posts. Repeat the bounded source search for `ApprovalStatusContext`, `antiphon/approval`, `SetStatusAsync` and `SetCommitStatusAsync` across server and src, including dynamic replay. Only the publisher may send this live context via the adapter. Leave `antiphon/review` and audit forwarding alone.

## Existing tests affected

[CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) [table](../../../tests/impacted-classes.json) rows `migrations`, `persistence-model-checks` and `contracts` cover the model and migration, including `MigrationWindowGuardTests`, `WholeMigrationHistoryTests`, `AppDbContextModelTests` and `ContractSnapshotTests`. No public DTO/route, operation label, remote script function or statement-budget changes. Preserve `ReviewEndToEndApiTests` (withdrawal, gate, warning and claim cases), `ReviewPollingApiTests` (pause, round-coming and watched checks), `ReviewBotRoundLimitGateHoldTests`, `ReviewQueuedRoundPushTests`, `ReviewCodeHostAuditTests` and `GitHubCodeHostTests`. Unchanged classes stay with rc.

## Known issues

- A refused withdrawal can leave Success visible until the host recovers. GitHub POST and database commit are independent. A lost response can duplicate history and a host applying an abandoned request after the final recovery read can still reorder statuses. Drain legacy direct writers at activation and reconcile unresolved work before rollback.
- Keep the separate stale EF Queued assignment and split-query detail risks from the preserved branch's `docs/investigations/2026-12-05-card-2268-review-walk-fencing-findings.md` out of this change. No workspace, session, path or admission-policy change. Outside modification of owned files is unsupported under [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29).

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). Server Integration on **Any**. Core owns entity and ports, Persistence and Review consume them, Migrations links the schema and the web host integrates them. No project graph changes. Retain downstream selection for rc.

- [CARD-2570 measurements](2026-12-18-card-2570-review-latest-gate-plan.md#performance-budget) give 28 comparable Linux rows on Debian 12, 24 cores, load 4.33–61.81. Median 567 s, paired p95 865 s at `2a4ae92ec28e5759b9a22cfb2edb71e83a8ad24c`, build/driver/admission p95 729/163/240 s. Expect 10 min per web row, including ~8 min build, 25 s PostgreSQL readiness, 20 s migrate/template/clone, 25 s host and seed, 2–5 s per warm case and 10 s teardown.
- Migration row provisional at 8 min including 5 min build, 30 s readiness, 105 s chain/templates, 15 s clone/seed, 15 s test and 15 s teardown. One `MigrationDatabase` lifecycle per process. Only the upgrade needs a predecessor clone. Web rows share one host and migrated fixture per run with isolated PRs and scopes. Zero child starts per case on either OS. Count launcher, build, container and test host once per row. No live host, broker or runner. Advance `TimeProvider` for retries and deadlines.
- One row per invocation. Target 25 min build, 6 min driver, 29 min combined and 8 min separate slot allowance for web, approximately twice proxy p95. Use 10/6/16 min and 8 min admission provisionally for migration. The shared row/build override uses the build limit. No new per-test timeout. Exact filters and Windows lack samples. Under CARD-2294/1404 refine at TestDesign and on red, green and the next three comparable rc samples per OS toward twice measured p95. Record SHA, host/load, membership, per-case TRX, wall, queue, discovery, phases and bounded DB, HTTP, file and process spans under ignored `.antiphon/checkpoints/<run-id>/`. Mark unknowns and remainder. Any selection, batch or run over 30 min requires Debug.

### Checkpoints

Read `GET /api/runner-defaults` and `GET /api/session-runners`. Both OS lanes were eligible. Use default placement, **Any**, PostgreSQL for every row. Use method selectors because the two planned classes are undeclared until S1 (CARD-2071). No `C2294_` method or suffix collision exists under tests at the pin. In order, the seven web methods belong only to `ReviewApprovalPublicationTests` (V-1–V-3, R-1–R-4), the upgrade only to `AddReviewApprovalIntentsMigrationTests`. TestDesign must confirm the roster and specify barrier cleanup and the uncertain-send read.

Code floor 36 min across four separate runs plus scaffold, admission and authoring. Run `scripts/antiphon checkpoints run --plan <this-plan> --rows <CP-n> --expected-source-sha <committed-HEAD>` with `--row-timeout 25m --total-timeout 29m --hard-wall-timeout 37m` for web or `--row-timeout 10m --total-timeout 16m --hard-wall-timeout 24m` for migration and `--total-timeout-override-reason "CARD-2294 single row at twice proxy or provisional budget"`. Wait through exit 75. Exit 4 is unrun. Build or fixture errors never count as red. Verify exact owners, names and counts in fresh TRX.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2294-web-red/` | approval-red | `/*/Antiphon.Tests.Review/*/(C2294_Withdrawal*)\|(C2294_Supersession*)\|(C2294_Contention*)\|(C2294_Command*)\|(C2294_Recovery*)\|(C2294_Refusal*)\|(C2294_Targets*)` | V-1, V-2, V-3, R-1, R-2, R-3, R-4 | 7 executed, V-1–V-3 fail on the defects, record controls, 0 skipped | 7 | 10 |
| CP-2 | S1 | `tests/Antiphon.Migrations.Tests -> bin-c2294-schema-red/` | schema-red | `/*/Antiphon.Migrations.Tests/*/C2294_ApprovalIntentsUpgrade` | R-5 | 1 missing-migration assertion failure | 1 | 8 |
| CP-3 | S2 | `tests/Antiphon.Migrations.Tests -> bin-c2294-schema/` | schema | `/*/Antiphon.Migrations.Tests/*/C2294_ApprovalIntentsUpgrade` | R-5 | 1 passed, 0 failed or skipped | 1 | 8 |
| CP-4 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2294-web/` | approval | `/*/Antiphon.Tests.Review/*/(C2294_Withdrawal*)\|(C2294_Supersession*)\|(C2294_Contention*)\|(C2294_Command*)\|(C2294_Recovery*)\|(C2294_Refusal*)\|(C2294_Targets*)` | V-1, V-2, V-3, R-1, R-2, R-3, R-4 | 7 passed, 0 failed or skipped | 7 | 10 |
