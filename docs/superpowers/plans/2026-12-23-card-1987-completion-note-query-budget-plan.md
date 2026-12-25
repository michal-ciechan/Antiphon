# CARD-1987 · One fresh Postgres read per completion-note decision

2026-12-23 · Antiphon · Plan amendment at `4fa6e78904165ac218080320c27341ff64f1719e`

Reduce `HasCompletionNoteAsync(parentSessionId, rootTaskId, ct)` to **one fresh read on every call**. A miss and a stamp-only hit each save two commands. A queue hit saves one. A notification hit stays at one. Leave delivery policy, polling and writes alone.

This amends the [November plan](2026-11-18-card-1987-query-rate-and-hot-path-caching-plan.md) after the [December investigation](../../investigations/2026-12-23-card-1987-measure-postgres-queries-per-second-by-operation.md). The November measurement, binding and activity changes are live. TestDesign follows separately and will append verification using the single checkpoint table below.

## Ground truth

| Card assumption or open question | Evidence at the plan base |
|---|---|
| November recorded 167.5 queries/s by hand. Is there a continuous measurement now? | The reporter and sampler shipped. On server `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`, two gap-free 15-minute windows ending 06:55 and 07:05 UTC measured **275.27 / 273.63 queries/s**. Five minutes overlap. Neither is a before/after comparison. |
| Cache runner routing and buffer activity. | `RoutingSessionRunnerClient.Route` already caches bindings for 60 s with invalidation, and resolves availability live. `rt.runner-binding` ran at 0.280 / 0.273 per second. `AgentSessionRuntimeStore` already writes both timestamps in one statement. At 4,802 claims the former two reads would have cost 9,604 commands, about 10.67/s. Keep the one-second throttle. |
| Which remaining operation warrants a change? | Two retained existence probes matching [AgentTaskCheckStore.cs, lines 64–87](../../../server/Infrastructure/Data/AgentTaskCheckStore.cs#L64) together ran at 10.41 / 10.35 queries/s and **147.84 / 151.77 DB ms/s**. The third probe checks the task stamp. `DbRateWindow.Fill` keeps 15 statements/minute by time and folds the operation list separately. Prefixes and sampled frames cannot give complete branch counts or caller shares. |
| Can the land loop skip unchanged work or can EF drop transaction control? | `land-reconcile-compiled` measured 34.38 / 29.23 reads/s including paging. The hosted pass already parks unchanged AwaitingReceipt rows for 1–5 min. Token updates are separate. `LockAndReloadAsync` accounted for 11.46% / 11.53% of mixed samples. Its row lock requires a transaction. Neither observation identifies redundant work. |

## Decisions

**D-1. Keep the question in the persistence store.** Replace the three terminal calls in `server/Infrastructure/Data/AgentTaskCheckStore.cs` with three scalar, untracked EF queries on the same context. Preserve their predicates below, project each row's Guid `Id`, compose with `Concat` twice, apply `TagWith("rt.check.completion-note")` once and issue one `AnyAsync(ct)`. Target a single parameterized `EXISTS` over `UNION ALL`. Compute the conversation key once. The subqueries stay server-side. A common outer task join would lose a queue-only match with no task row. Distinct, counting, fetching entities and hand-maintained SQL add work for a boolean result. Inspect the emitted statement in the isolated fixture without pinning SQL spelling or relying on branch evaluation order.

| First matching branch today | Exact conditions to retain | Old → new commands | Saved |
|---|---|---:|---:|
| N, notification | `Kind == TaskCompletion`, notification parent matches, and a task with `Id == n.TaskId` has the requested root. Any state qualifies. The task's own parent and the presence of a queue link are irrelevant. | 1 → 1 | 0 |
| Q, queue after N misses | Same session, `Delegation`, exact `task:{rootTaskId:N}`, status other than Canceled (including Sent). Source notification ID is null **or** points to a TaskCompletion by ID. That subquery checks kind only. No source task, stamp or delivery verdict required. | 2 → 1 | 1 |
| S, stamp after N and Q miss | Any task sharing **both** root and parent has non-null `CompletionNoteQueuedAt`, including a sibling after retention. | 3 → 1 | 2 |
| No match | All three absent. Return false. | 3 → 1 | 2 |

**D-2. Scope freshness to each decision.** One statement sees one database snapshot under the caller's existing isolation. Allow zero reuse across decisions. Reject both positive and negative caches, page prefetch and new polling delays. A cached hit after cancellation can suppress a needed Check. A cached miss after enqueue can send an obsolete one. Keep the existing context, cancellation token, exception propagation and single attempt ([resilience policy](../../resilience.md#what-stays-a-single-attempt)). Zero new transactions, writes, locks or follow-up probes. A failure supplies no boolean answer.

The bounded search for `HasCompletionNoteAsync` in `server/` found one implementation behind `IAgentTaskCheckStore` and the service forwarding method. Preserve all four decision points.

| Caller | What must stay fresh and unchanged |
|---|---|
| `AgentTaskCheckService.cs:180–185,322–332` | Each grace poll reads again, including the first at grace zero. Preserve 100 ms spacing, deadline and bannered fallback on a miss. |
| `AgentTaskDispatcher.cs:5383–5428` | After settlement and parent/root checks, a miss leaves the Check eligible. A hit still goes through locked `CancelPendingIfUntypedAsync` and retains the digest on successful cancellation. Never cancel a typed Check in this sweep. |
| `SessionMessageQueueService.cs:2744–2777` | Keep the independent last look under the session lock. Cancel on presence, preserve the bannered delivery on absence. Keep composer guards. |
| `CompletionNoteWorkHostedService.cs:144–182` | Keep repair before the read, stamped-history exclusion, busy-session handling and enqueue on a miss. The queue's locked settlement deduplication and stamp writes stay in place. |

Presence answers the existing supersession/idempotency question. Only a matching complete transcript UserPrompt above the attempt floor proves completion delivery ([CARD-0544](../../session-runtime-invariants.md#profile-v1-completion-obligation-card-0544-d-9)). Never promote a notification, Sent row or stamp to a receipt.

**D-3. Attribute one read with one fixed operation label.** The existing `DbCommandMetrics` allowlist accepts `rt.` and `PgStatLabel` recognizes the leading comment. No IDs in the tag. This lets operators compare EF attempts with database executions without another metric, interceptor, endpoint or setting. An untagged replacement would again depend on truncated text.

**D-4. Limit the change to command count.** A combined query can still scan the same tables. Do not promise the two probes' DB time as savings. Defer index changes until measured plans justify the write cost. Keep land, session reconciliation and transaction changes behind the evidence requirements below. No migration, configuration or public contract change.

## Slices and red witnesses

1. **A1, tests only.** Extend `tests/Antiphon.Server.Persistence.Tests/Infrastructure/Phase9AgentTaskCheckStoreTests.cs` with the two Integration methods below. Use `Phase9Rows`, a real source event for each notification and the existing Postgres fixture. Register a private test instance of `DbCommandMetrics` and `DbCallSiteMetrics.Transactions` via `TestDbFixture.CreateDbContextOptions(connectionString, ...)` on the reader only. Seed and commit via another context. Record deltas of **all** commands around each await before checking tags. A tag-only ceiling could pass with zero commands or hide an untagged extra read. Keep the reader tracker empty. Commit and push before CP-1.
2. **A2, production only.** Replace the short-circuit sequence in the store per D-1. Remove the old terminal reads. Leave callers, interface, schema and telemetry infrastructure unchanged. Commit and push before CP-2. Compare the same decision traces on both SHAs. Reject a split query, client evaluation, multiple statements in a single command or a lost predicate.

| Witness in that class | Fixture and oracle | Expected red on unchanged store → green |
|---|---|---|
| V-1 · `C1987_completion_budget` | Four independent roots in order N only (child task), Q only (no task), S only (sibling), miss. Assert true, true, true, false. | Command vector **[1,2,3,3] → [1,1,1,1]**, 9 → 4. |
| V-2 · `C1987_completion_follows_commits` | Reuse the exact same reader, store and key. Read absent, commit an unstamped Pending Delegation row, cancel it, then remove it and commit a sibling stamp. Await each writer commit before reading. Assert **false → true → false → true** without clearing the reader or sleeping. | **[3,2,3,3] → [1,1,1,1]**, 11 → 4. This catches stale misses and stale hits. |

R-1 extends V-1 with isolated decoys. Vary one discriminator at a time across wrong parent, wrong root, wrong key or origin, canceled-only, non-completion land kind, dangling source and source of the wrong kind. Also prove a Sent row and a keyed row whose TaskCompletion source alone cannot satisfy N (different root). A same-root notification would conceal a broken Q predicate. Check stamp isolation on both dimensions. Keep these extra observations separate from the four-case totals.

For both tests collect all results first, assert semantics, then command vectors, then one tag delta per call, zero transaction-event deltas and no tracking. Report vectors before the count assertion. R-2 retains the existing snapshot/claim method. An exception, bad fixture, missing discovery or missing tag alone cannot establish the intended red.

## Existing tests affected

Only `Phase9AgentTaskCheckStoreTests` changes among tests. It has one pre-existing method and no command budget. The operation label and per-decision budget are new. No label renamed, no old budget relaxed. No migrations, DTOs, routes or remote script functions. The [CARD-1782 table](../../../tests/impacted-classes.json) and [derived index](../../../tests/derived-impact-index.json) resolve the two paths via `scripts/antiphon impacted-classes --path server/Infrastructure/Data/AgentTaskCheckStore.cs,tests/Antiphon.Server.Persistence.Tests/Infrastructure/Phase9AgentTaskCheckStoreTests.cs --json` to 14 classes (10 derived plus layering, two persistence model guards and fixture cleanup). Existing caller witnesses include `AgentTaskCheckSweepTests.cs:653–730` for cancellation, typed rows and fallback, `AgentTaskReplyIntegrationTests.C544_shared_commit_on_settle_mints_one_task_completion` for TaskCompletion and `PostLandMutationDeliveryTests.C478_G157_LandNotReport` for exclusions. Broader coverage stays with rc under [standing rule 8](../../orchestration-loop.md#standing-operating-rules).

## Matched savings and activation

**On the test-only and fixed commits**, record the per-call counts and answers for identical fixtures. The eight named observations predict 20 → 8 commands at the same answers, saving 12. This is a fixture mix. Its percentage cannot be applied to production.

**Before activation**, have a delegate with production database access capture two non-overlapping 15-minute windows on the old build. This observation is separate from Code. If access is missing, mark live savings unknown and keep the conditional work closed. Follow [the production rate procedure](../../logs.md#desktop-postgres-query-statistics). The mirror's `pg-qps` returned exit 3 before sampling. Use the configured desktop checkout's `scripts\antiphon.cmd pg-qps --seconds 900 --top 1000 --json` or the documented `--connection-env <variable-name>` on an authorized host. Keep connection values out of arguments, logs and reports. Use read-only queries, no resets. Exit 3 leaves evidence unavailable and exit 4 invalidates the window.

**Activate the server only** when the reviewed change reaches the active rc. Follow the [CARD-0495 post-land check](../../orchestration-loop.md#L433) from the canonical checkout. Record the landed identity, verify inclusion in the rc tip and restart the server onto that tip if needed. No restart for a master-only land, no runner rollout. Verify `GET /api/version` matches that tip, check `land-v2` and observe the new tag on real traffic. Zero traffic is inconclusive. Repeat the matched windows once the sampler has a fresh baseline. A delivery regression calls for immediate Debug and a reviewed server revert.

**For every window** record UTC bounds, elapsed seconds, server SHA and process start at both ends, Postgres version, workload (pending untyped Checks, settled roots, active sessions, queue/notification population), total queries/s, DB ms/s and rows/s. Pair like traffic and table sizes. Use `GET /api/diagnostics/db-rate?minutes=15` for context and `GET /api/diagnostics/session-state` for the same-process `dbCommands.tags` delta. Check gaps, unknown share, tag folding/overflow, restarts, other writers of the same shapes, cancellations and errors. Discard partial or mixed-build windows. Never add the EF count to the database count.

Use the full statement identities from M-2 below. Let `N,Q,S` be **calls**, including misses, of the original three statements and `C` calls of the new statement. Reconcile `N ≥ Q ≥ S` on complete decisions, check window edges and verify the old forms disappear for this operation after activation. Require positive decision counts.

- Old commands/decision = `(N+Q+S)/N`. New = `C / independent decision count`, expected 1. Check C against the tagged EF delta on clean traffic. The instrumented fixture supplies the independent invocation count. The tag alone cannot detect a skipped invocation.
- At the **old** decision rate, the same-mix projection is `(Q+S)/oldSeconds` queries/s. At the **new** rate the estimate is `(C/newSeconds) × (Q+S)/N` if the mix holds. Report the raw operation delta `(N+Q+S)/oldSeconds − C/newSeconds` next to this normalization. The retained queue counts alone suggest about 5.20 / 5.18 removable reads/s **if attributed**, before stamp probes. Do not double the queue count or claim an observed production reduction from those samples.
- Compare summed execution ms per decision and rows per decision, multiplying by a common decision rate to compare DB ms/s and rows/s. Report absolute deltas alongside per-path results. A changed mix, shared query ID, missing baseline or unknown attribution leaves the production saving unproven. Where necessary replay the same ordered parameters and outcomes on an isolated representative snapshot. Investigate increased cost with read-only plans and buffer counts there. Count savings do not establish the old 25.6 queries/s estimate or 30% target.

## Conditional database work outside these slices

Use the same authorized access and bounded observation windows. Return safe shape descriptions, IDs and aggregate deltas only. Exclude live statement text, task identifiers, payloads and credentials from evidence.

### M-2 · Statement identity

The CLI shortens labels and the API retains a top list. Take bracketing snapshots using the counter section of [PgStatStatementsSnapshot.sql](../../../server/Infrastructure/Data/PgStatStatementsSnapshot.sql), filtered to this database and top-level statements. Preserve `userid` as a local grouping key alongside `dbid,toplevel,queryid` if multiple roles contribute. Reject counter decreases, missing entries, reset or deallocation changes. Inspect the full normalized SELECT shapes locally for just the relevant IDs using the text section. Match tables, predicates, joins, projections and limits for N/Q/S and the new query, full-row AgentSessions and AgentTasks loads, land page/note/session/queue reads and separate claim UPDATEs. A comment cannot separate identical normalized statements. Attribute shared shapes with a focused caller trace or controlled replay before proposing further cuts.

### M-3 · Land reconciliation

Run the aggregate below at the same UTC bounds. It separates linked and missing rows and includes the provider-wait exception in `LandNotificationReconcileQueries.DueNoteIds[After]`. State and kind values follow `LandingEnums.cs` and Session is 1 in `AgentTaskEnums.cs`. Compare with actual reconciles after the in-memory park skip across successive passes, including later 128-row pages. Use the hosted service's `ScanLandNotificationsOnceAsync` and `RescanReconciledBoundary` on a representative isolated replay if production lacks that breakdown. Attention headlines and due counts do not measure actual reconciles.

```sql
SELECT n."State", n."Kind",
       n."QueueMessageId" IS NULL AS no_queue_link, q."Id" IS NOT NULL AS queue_exists,
       n."ParentSessionId" IS NULL AS no_parent_link, p."Id" IS NOT NULL AS parent_exists,
       count(*) AS nonterminal,
       count(*) FILTER (WHERE n."QueueMessageId" IS NOT NULL
                          OR n."NextAttemptAt" <= statement_timestamp()
                          OR (n."Kind" = 8 AND n."ReplyTo" <> 1)) AS due
FROM "AgentTaskLandNotifications" n
LEFT JOIN "SessionQueuedMessages" q ON q."Id" = n."QueueMessageId"
LEFT JOIN "AgentSessions" p ON p."Id" = n."ParentSessionId"
WHERE n."State" NOT IN (3, 4, 6, 7)
GROUP BY 1, 2, 3, 4, 5, 6
```

Only reopen S4 if repeated, unchanged, non-parkable linked work dominates actual passes. First quantify avoidable reads and writes separately, inventory every reader of the concurrency token and skipped fields, and design wake, retry, claim-race and transcript-receipt witnesses. Keep today's fences and five-second loop.

### M-4 · Transaction control

Classify full utility shapes locally into BEGIN, COMMIT, full ROLLBACK, SAVEPOINT, RELEASE and ROLLBACK TO SAVEPOINT. The reporter groups by verb. `DbCallSiteMetrics` mixes 1/64 command and 1/16 transaction samples, including rollback-to in rollback. Correlate a candidate with operation-scoped command and transaction counts on isolated replay, including failure paths. Identify ownership, saves, locks and recovery after a failed save. `SessionReconciliationService.ReconcileSessionsAsync` can flush alerts and exit evidence and uses `EfRowLocks` through commit. A clean tracker cannot justify removing its transaction. Reopen S5 only for a named, measured redundant scope with equivalent concurrency and rollback witnesses. No global savepoint or retry change.

## Known issues

A statement can observe changes committed before its snapshot. A concurrent write after that point can race the subsequent action, as with the old separate reads. The combined query removes mixed snapshots. It cannot serialize a later write. Preserve the caller's guards and read afresh at the next decision. Do not move this read earlier or add a second poll inside the store. Concurrent external edits to owned worktrees or evidence are [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29). Use normal admission once.

## Performance budget

[Performance standards](../../testing-and-build.md#performance-standards) · Server / Integration, default **Any** lane with Docker and Postgres 16. Runner defaults revision 2 and the runner catalogue were read on December 23. Eligible Linux and Windows lanes were available. Omit runner and platform pins. The direct test project references Persistence, Review.Artifacts.Postgres and Tests.Support.Core/Persistence. Persistence references Server.Core, Postgres, Resilience and Observability. Downstream server, Migrations, Review, Runners, Herdr and their dependents stay in rc coverage. No browser, AppHost, runner or live database in the checkpoints.

**Measured base** on the assigned Linux x64 mirror, 24 logical CPUs, initial load average 47.87, slot `maxcpucount` 6, one row, .NET 9.0.23, analyzers off. At the plan base the existing class passed 1/1 in `CP-c1987-baseline-20261223-072209-09c5`. Ignored evidence under `.antiphon/c1987-plan-results/` (report, build log, TRX) and `.antiphon/c1987-plan-timing/journal/`. Tool bootstrap 50 s outside the row. Slot wait 0 s. Compare the [December 19 Persistence proxy](2026-12-19-card-2309-card-2316-paid-attempt-durability-plan.md) at `30147c63ca5975f1c79393bd60596957d3b3c8d0`, 89 s build, 12 s run, 139 s wall. Keep the samples separate.

| Phase | Baseline seconds | Allow per CP in seconds |
|---|---:|---:|
| Build, MSBuild elapsed | 126.59 | 130 |
| Discovery, container start/readiness, template or restore, model warm-up | 65.55 inclusive, schema-cache miss 46.79 within startup | 70 including 50 for migration/restore and 20 for remaining setup |
| Clone, seed, call matrix, dispose per method | 4.65 combined for the existing case | 6 each (1 clone, 2 seed, 2 reads, 1 dispose) |
| Assembly teardown | 39.12, image bake 43.48 overlapped other work | 45 |
| Other row overhead | 14.66 | 15 |
| Total wall excluding admission | 250.57 with 109.32 test host | 272 for CP-1, 278 for CP-2 |

One build per distinct commit, native incremental output. One fixture per assembly via `AssemblyHooks`, shared migrated template and one disposable database clone per test, no per-case container. Fixed tiny data sets can run independently. Zero child processes per test across setup, body and teardown on both platforms (zero Windows launcher surcharge). Docker startup, possible dump/restore and image bake belong to the assembly. No product deadline, real sleep or new timeout attribute. Commit ordering drives visibility.

**Cost and deadlines.** Two one-row runs, 5 min each, 10 min ordinary floor plus admission. This is a provisional cold estimate. The old class has one sample. The new methods and Windows have none. No measured p95 yet. Use 4 min per scheduled build and test phase (roughly twice 126.59 and 109.32 s respectively), 9 min charged per run (twice 250.57 s rounded up). Override the 15 min imported row deadline and 30 min derived run allowance with the command below. Admission is separate, default 45 min per acquisition and 54 min overall wall cap including admission. Slot timeout exit 4 means unrun. Route any observed or expected selection, batch, row or run above 30 min to Debug with timings.

Record exact membership, SHA, host/OS, load and waits in the report alongside untouched CHECKPOINT lines. Retain ignored `.antiphon/checkpoints/<run-id>/` receipts, build/console logs and TRX. Set `ANTIPHON_TEST_TIMING_ROOT` to a fresh absolute ignored directory per run. Use [phase timing](../../testing-and-build.md#opt-in-per-test-phase-timing-card-1514) for fixture, clone, database and filesystem spans where available. The standalone baseline row strips inherited phase variables. Mark unavailable splits unknown, keep overlapping spans out of sums. No HTTP or external CLI in the test body. Bound database work with the fixture's command limits and the phase deadline. Under CARD-1563/1404 target 20 comparable successes per filter/platform from ordinary work within 14 days. Keep smaller samples provisional. Exclude expected reds from success percentiles. TestDesign and Code record actuals and update provisional budgets toward 2× nearest-rank p95 when supported. No repeat runs to fill history.

## Checkpoint instructions for TestDesign

Keep one checkpoint table when appending verification. Use the Any lane described above. Validate with `scripts/antiphon checkpoints import --plan <plan> --out .antiphon/c1987-plan-import.yaml`. The only class match is the existing Phase9 class. Neither new method prefix matched any existing method at the base. Confirm the named roster in fresh TRX. Run each row on its own pushed SHA, substituting the plan path, row ID and full HEAD.

```sh
scripts/antiphon checkpoints run --plan "$plan" --rows "$row" --expected-source-sha "$sha" \
  --row-timeout 4m --total-timeout 9m \
  --total-timeout-override-reason 'CARD-1987 one row per SHA, 250.57 s measured with cold schema'
```

Wait again on exit 75. Preserve the intentional red separately. A zero count or unexpected failure earns no credit. No additional suites or mutation cycles in Code.

## Verification design

### Inspection

Read against Plan `f9a49a2af4e96bf9b739d8faaf3c2ce0b2fff52c`. The two new methods are A1 specifications. No implementation or results exist for them yet.

| Bodies inspected | Boundary and use |
|---|---|
| `IAgentTaskCheckStore`, [AgentTaskCheckStore](../../../server/Infrastructure/Data/AgentTaskCheckStore.cs#L64), [Phase9AgentTaskCheckStoreTests](../../../tests/Antiphon.Server.Persistence.Tests/Infrastructure/Phase9AgentTaskCheckStoreTests.cs) | V-1 and R-1 cover the three short-circuit branches. V-2 covers successive calls on one context. R-2 keeps the existing claim and tracking checks. |
| `Phase9Rows`, `Phase9AgedQueueRowExpiryStoreTests`, `AppDbContext` mappings, Persistence `AssemblyHooks`, `TestDbFixture` and `TestDbFixtureLifecycle` | V-1/V-2 use the real provider, independent writer and reader, unique source events and isolated clones. |
| `ReviewRoundReaderTests.CommandLog`, `DbCommandMetricsTests`, `DbCallSiteMetricsTests`, both interceptors and `PgStatLabel.FromQuery` | V-1/V-2 count every command and transaction event. Sampled stacks and folded database labels cannot establish a budget. |
| `RunCheckAsync`, `WaitForCompletionNoteAsync`, `ReconcileSupersededChecksAsync`, queue enqueue/cancel/flush, `RecoverMissingAsync`, `CompletionNoteStamp`, notification reconciliation and `LandNoteReceipt` | V-1/V-2 and R-1 protect the input to all four decisions. The caller and recipient tests below exercise separate boundaries outside the Persistence project. |

### Delivery inventory

**No new or changed asynchronous route.** The read can still suppress work. A false hit can lose a needed Check or leave a report unqueued. A false miss can send a stale Check or reoffer an existing report. Test both directions at the read boundary. Review the four call sites against D-2. Preserve the following real-queue evidence in rc and use the exact caller controls below after land.

| Producer → parent session | Durable identity, persistence and recovery | Observable result and inspected witnesses |
|---|---|---|
| Check service after interpretation → Check queue | Checked task, check number, parent, `check:{taskId:N}` and queue ID. Retain captured facts on enqueue failure. For durable publication retain the request or legacy publication. Read at grace zero and each 100 ms poll. A miss at expiry keeps the bannered note eligible. | `AgentTaskCheckSweepTests` lines 609–737 distinguish supersession from fallback. `CheckNoteDeliveryHandoffTests` lines 620–781 cover failed insert and retry, already idle and busy then idle through the queue. `AssertNoteArrivedWholeAsync` compares one caller prompt to the produced body. `Legacy_produced_note_survives_pre_enqueue_worker_death` covers restart before enqueue for both busy values. |
| Dispatcher sweep and queue flush → same Check | An eligible, later-settled task resolves to its parent and root. A sweep hit cancels only Pending, never-typed rows under lock and retains the digest on success. A miss leaves the row alone. Flush decides afresh under the session lock, including attempted rows. Keep the legacy exclusion, late confirmation and composer holds. | `AgentTaskCheckSweepTests` lines 653–792 cover one cancellation and digest, typed exemption in the sweep, last-look cancellation and occupied/empty composer. A missing note preserves bannered delivery. Status and writes alone prove only these decisions. |
| Sourced settlement → completion worker → Delegation queue | Committed result, parent, root, source task, settlement time and digest. Repair eligible leftovers first, skip stamped history, enqueue on absence under locked deduplication, commit queue and stamp together. A busy lock leaves work owed. Signals, startup and sweep recover missing work and lost wakeups. | `PostLandMutationDeliveryTests` cases `C478_G150_CompletionEnqueue`, `C478_V09c_SettlementCrashMatrix`, `C478_CompletionNoteScannerRepairsCanceledRow` and `C699_Startup_recovers_a_missed_event_and_restarts_do_not_duplicate` cover failed insert, busy/idle, attempt cuts, repair and restart. `ConfirmPersistedQueuedReceiptAsync` can seed transcript rows. Treat that part as simulated catch-up. |
| Profile-v1 settlement → TaskCompletion outbox → same parent | Settlement event and notification commit together. Reconcile by notification ID to the keyed row and frozen wire rendering. Resume the same obligation after insert failure, lost wakeup or restart. | `AgentTaskReplyIntegrationTests.C544_shared_commit_on_settle_mints_one_task_completion`, `VerificationRoundDeliveryTests.C544_CompletionReceipt`, `C544_CompletionRecovery`, `C544_StampIsNotReceipt` and `C544_CompletionReceiptWholeWire` cover idle/busy, cuts and false evidence. `C544DeliveryRig` records the actual fake terminal submission. `AssertReceivedOnceAsync` joins the row, rendering, caller and confirming sequence. |

Require exactly one matching **complete UserPrompt** in the destination transcript above the attempt floor, with intact referenced content for a spill. Reject stale, wrong-session, partial and ID-only prompts. The bridge substitutes a terminal adapter. The persistence tests substitute committed rows for producers. A presence hit, stamp, request, event, Sent row, ack or screen cannot prove receipt. CP-1/2 run only the persistence witnesses.

### Proves it works now

Use two parameterless Integration methods in `Phase9AgentTaskCheckStoreTests`. Pin the case order on both SHAs. Use a disposable `DbCommandMetrics` and `DbCallSiteMetrics.Transactions` per reader. Around **each** store await capture the deltas for Total, the fixed tag (absent = 0), Untagged and Begin/Commit/Rollback/Savepoint/Release. Capture tracker size. Keep setup, writer commits and oracle work outside those deltas.

| ID | Postgres 16 witness | Answers on both SHAs | CP-1 decisive red → CP-2 green |
|---|---|---|---|
| V-1 | `Phase9AgentTaskCheckStoreTests.C1987_completion_budget`, in order N only, Q only, S only, empty | T T T F | `budget-counts` actual [1,2,3,3] → [1,1,1,1] |
| V-2 | `Phase9AgentTaskCheckStoreTests.C1987_completion_follows_commits`, same store, reader and (parent, root) throughout | F T F T | `commit-counts` actual [3,2,3,3] → [1,1,1,1] |

For V-2 start absent. Commit a Pending keyed Delegation row with null source IDs, then commit its cancellation, then delete it and commit a sibling stamp in the same save. Await each save before the next call. No ambient transaction, reader reset, polling or sleeps. The null source task prevents repair from masking the third answer. Use the caller's isolation. A later commit is evidence for the **next** decision.

Add a local reader interceptor as in `ReviewRoundReaderTests`. Inspect the emitted command in the fixture for a single parameterized read covering all three relations in one boolean result. Reject a batch even if Total is one. Check for an internal statement separator after removing an optional final delimiter on this generated SELECT. Record the shape without parameters or exact SQL assertions. Review the translation for server evaluation, no locks or writes and a single terminal call. After V-2's vector, exercise a pre-canceled token and separately arm the interceptor to throw a known `InvalidOperationException` on async reader execution. Record cancellation and the same injected exception with exactly one attempt, neither returning a boolean. Keep both outside the successful-call totals.

Emit the labeled cases, answers and vectors before assertions. Assert **all semantics first**, including the four V-2 answers in order before checking the cancellation and fault outcomes. Then check the four-call Total vector, each extra Total, tag = 1, Untagged = 0, all five transaction deltas = 0, empty tracker and statement shape for successful calls. Neither assertion order nor expected results change by SHA. The old store must fail **only** the two named count assertions. A build error, missing case, invalid seed, absent tag or fixture failure cannot stand in for either red.

### Guards the regression

**R-1 · `Phase9AgentTaskCheckStoreTests.C1987_completion_budget`.** Generate 32 small, reproducible worlds in one clone. Assign distinct query pairs with no shared parent or root between worlds, fresh row IDs, valid sessions, unique session sequences and one real task event per notification. Use `Phase9Rows` and the fixed UTC time. Batch the seeds. The filtered unique source index allows one row per non-null source, including a fresh unmatched ID for the dangling case. Give each case a stable name independent of its GUIDs.

| Cases in assertion order | Generator and expected result |
|---|---|
| 8 presence masks | Generate N/Q/S bits in order 100, 010, 001, 000, 110, 101, 011, 111. Only 000 is false. N is a Canceled **notification** of kind TaskCompletion, unlinked, for an unstamped child whose own parent differs. Q is Pending, null source, no task required. S is a stamped sibling with ID different from root. |
| 7 other N states | Iterate the remaining `LandNotificationState` values with N alone. All true. |
| 3 S exclusions | `S-null`, `S-parent`, `S-root`. Remove the stamp or change just the stamped task's parent or root. All false. |
| 4 N exclusions | `N-kind` (Outcome), `N-parent`, `N-root` (linked task has another root and no task has the requested root), `N-cross` (same wrong root plus an unrelated unstamped task at the requested root). All false. |
| 2 Q inclusions | `Q-sent` without a verdict or task and `Q-linked` with a TaskCompletion source whose own parent and root differ. Both true through Q alone. |
| 8 Q exclusions | `Q-session`, `Q-origin` (Check), `Q-suffix` (extra character), `Q-root` (another key), `Q-null` (null key), `Q-canceled`, `Q-dangling` and `Q-kind` (linked Outcome). Start from a valid Q and vary one discriminator. All false. Keep an unrelated TaskCompletion present for the dangling ID. |

Use an independent in-memory oracle on the actual seed rows. Index tasks and notifications by ID. Reproduce the old short circuit in order, returning the first matching branch and its cost.

1. For N select TaskCompletion notifications addressed to the parent. Follow **each notification's TaskId** to a task with the requested root. Any match returns true at cost 1.
2. For Q require the same session, Delegation origin, exact ordinal `task:{root:N}` and non-Canceled status. Accept a null source or a matching notification ID of kind TaskCompletion. Any match returns true at cost 2.
3. For S require both keys and a non-null stamp on the same task. Return true on a match or false on exhaustion, both at cost 3.

Share no production expression or result. Check generator expectations against the oracle and every database answer against the oracle, reporting the case name and first branch on mismatch. CP-1 exercises the actual old implementation. Compare its saved trace with CP-2 by case, including the old branch costs. This avoids replaying extra SQL or assuming a UNION evaluation order. The 28 extra observations predict 61 → 28 commands, separate from the planned eight at 20 → 8.

**R-2 · `Phase9AgentTaskCheckStoreTests.Snapshot_claim_settlement_completion_note_and_blocked_reads_filter_as_the_service_did`.** Retain the original method unchanged in CP-2. Stale claim writes zero, current claim writes one. Stamp and Sent hits, foreign parent/root misses and the empty tracker precede the intentionally tracked blocked row.

### Guard inventory

The changed boundary is the store answer. Count each independent discriminator once across all callers. The last five rows pin consumption of that answer and the separate receipt boundary. D-3 attribution, empty tracking and zero transaction counts are ordinary diagnostics. No caller, receipt or transaction code belongs in the fix.

| Guard | Plan decision and invariant | Control |
|---|---|---|
| G-1 | D-1 one statement and snapshot per decision | PC-1 |
| G-2 | D-1 N includes unlinked completions in any state | PC-2 |
| G-3 | D-1 N requires TaskCompletion | PC-3 |
| G-4 | D-1 N uses the notification parent | PC-4 |
| G-5 | D-1 N follows the referenced task | PC-5 |
| G-6 | D-1 N matches that task's root | PC-6 |
| G-7 | D-1 Q accepts unsourced rows without a task | PC-7 |
| G-8 | D-1 Q requires the recipient session | PC-8 |
| G-9 | D-1 Q requires Delegation | PC-9 |
| G-10 | D-1 Q requires the exact root key | PC-10 |
| G-11 | D-1 Q excludes Canceled and includes Pending and Sent | PC-11 |
| G-12 | D-1 Q accepts a linked completion independently of N | PC-12 |
| G-13 | D-1 Q resolves the actual non-null source ID | PC-13 |
| G-14 | D-1 Q rejects a linked non-completion | PC-14 |
| G-15 | D-1 S requires a stamp | PC-15 |
| G-16 | D-1 S matches parent | PC-16 |
| G-17 | D-1 S matches root | PC-17 |
| G-18 | D-1 S survives queue retention on a sibling | PC-18 |
| G-19 | D-2 a committed enqueue invalidates an earlier miss | PC-19 |
| G-20 | D-2 a canceled-only row invalidates an earlier hit | PC-20 |
| G-21 | D-2 a read failure propagates without retry or suppression | PC-21 |
| G-22 | D-2 cancellation reaches the database operation | PC-22 |
| G-23 | D-2 grace expiry on absence keeps the bannered Check | PC-23 |
| G-24 | D-2 sweep consumes a hit through locked untyped cancellation | PC-24 |
| G-25 | D-2 independent locked last look protects the next caller turn | PC-25 |
| G-26 | D-2 recovery still enqueues a missing sourced result after repair | PC-26 |
| G-27 | D-2 presence cannot confirm delivery without a complete recipient prompt | PC-27 |

### Positive controls

**guards=27, mapped=27, missing=0, duplicate PC maps=0.** One variant A per row. All unbound, `higher-tier-required` (`binding-missing`), **binding required after Code**. At confirmed operation O and landed L the binder resolves each unique compiling edit, preimage and payload digest, exact phase commands, case, failure site, output identity and restore evidence under the [mechanical contract](../../mechanical-pc-contract.md). Keep tests unchanged. Code runs V/R only. Review judges ordinary evidence and these pending recipes. SourceLanding Mutation runs all 27 after land.

Each case below selects one parameterless method, Min 1. B and C use `tests/Antiphon.Server.Persistence.Tests`. The other five use `tests/Antiphon.Tests` only in Mutation.

| Case | Exact `--treenode-filter` |
|---|---|
| B | `/*/*/Phase9AgentTaskCheckStoreTests/C1987_completion_budget` |
| C | `/*/*/Phase9AgentTaskCheckStoreTests/C1987_completion_follows_commits` |
| Grace | `/*/*/AgentTaskCheckSweepTests/a_settled_check_without_a_completion_note_falls_back_to_the_bannered_delivery` |
| Sweep | `/*/*/AgentTaskCheckSweepTests/a_pending_check_note_is_canceled_when_its_task_settles` |
| Flush | `/*/*/AgentTaskCheckSweepTests/the_flush_cancels_a_settled_check_already_typed_once_before_it_retypes` |
| Recover | `/*/*/PostLandMutationDeliveryTests/C699_Startup_recovers_a_missed_event_and_restarts_do_not_duplicate` |
| Receipt | `/*/*/VerificationRoundDeliveryTests/C544_CompletionReceiptWholeWire` |

For B and C change only `AgentTaskCheckStore.HasCompletionNoteAsync` (plus a private instance flag for each cache mutant). Target just the named branch. B isolates the deciding fact with the other arms absent. C observes committed changes on one instance. Values below run from expected to mutant at the first failing assertion.

| PC | Case | Compiling defect and reachability | Decisive red |
|---|---|---|---|
| PC-1 | B | Await an additional untagged `db.AgentTasks.AnyAsync(ct)` before the tagged read. Ignore its result. All answers and tag counts survive. | `budget-counts` [1,1,1,1] → [2,2,2,2] |
| PC-2 | B | Exclude Canceled notifications from N. The sole child completion has no queue link. | 100 true → false |
| PC-3 | B | Omit N kind. Outcome has the right parent and linked task. | N-kind false → true |
| PC-4 | B | Omit N parent. Only the destination differs. | N-parent false → true |
| PC-5 | B | Drop `t.Id == n.TaskId`. Only the unrelated task matches the requested root. | N-cross false → true |
| PC-6 | B | Drop N's root comparison, keeping the task ID join. | N-root false → true |
| PC-7 | B | Require `m.SourceTaskId != null`. The keyed Pending row stands alone. | 010 true → false |
| PC-8 | B | Drop Q's session comparison. The other session owns a valid key. | Q-session false → true |
| PC-9 | B | Omit Q origin. A Check carries the exact task key. | Q-origin false → true |
| PC-10 | B | Use a non-null key prefix match. The first extra character now passes. | Q-suffix false → true |
| PC-11 | B | Remove the status exclusion. No stamp or notification can cover the canceled row. | Q-canceled false → true |
| PC-12 | B | Keep only the null-source alternative. The linked completion cannot qualify through N. | Q-linked true → false |
| PC-13 | B | Omit source ID correlation inside Q. Another world's TaskCompletion satisfies the uncorrelated existence test. | Q-dangling false → true |
| PC-14 | B | Omit kind inside Q's source lookup. The ID resolves to Outcome. | Q-kind false → true |
| PC-15 | B | Drop the non-null S condition. An unstamped task matches both keys. | S-null false → true |
| PC-16 | B | Omit S parent. One stamp matches the root only. | S-parent false → true |
| PC-17 | B | Omit S root. One stamp matches the parent only. | S-root false → true |
| PC-18 | B | Compare S task ID to root instead of its root field. Only a sibling is stamped. | 001 true → false |
| PC-19 | C | Remember the first false and return false on later calls. The writer commits Q after the first miss. | Answer 2 true → false |
| PC-20 | C | Remember the first true and return true on later calls. Cancellation removes the only match. | Answer 3 false → true |
| PC-21 | C | Catch `InvalidOperationException` at the terminal await and return true. Arm only after successful calls. | Fault outcome changes from the injected exception to true |
| PC-22 | C | Pass `CancellationToken.None` to the terminal await. The sibling is still stamped. | Canceled outcome becomes true |
| PC-23 | Grace | In `AgentTaskCheckService.WaitForCompletionNoteAsync` return true on deadline expiry. Settlement during interpretation, zero grace and no completion reach the first miss. | `RunCheckAsync` outcome Delivered → SupersededBeforeDelivery |
| PC-24 | Sweep | In `AgentTaskDispatcher.ReconcileSupersededChecksAsync` invert the presence test. One pre-settlement untyped row and a live completion reach it. | First canceled count ≥1 → 0 |
| PC-25 | Flush | In `SessionMessageQueueService.DeliverNextLockedAsync` replace the last-look hit block with `return FlushResult.Nothing`. Live session and one typed attempt reach the locked decision before composer hold. | Stored Check status Canceled → Pending |
| PC-26 | Recover | In `CompletionNoteWorkHostedService.RecoverMissingAsync` continue on a miss instead of a hit. The failed insert left no row to repair. The startup sweep reaches the fake timer. | First restart `CompletionNoteQueuedAt.ShouldNotBeNull()` sees null |
| PC-27 | Receipt | In `LandNoteReceipt.FirstReceiptAsync` accept the first non-null candidate without matching the wire. The adapter submits a header alone in the initial row above the baseline. | First `refused.State.ShouldNotBe(Confirmed)` sees Confirmed |

Follow the [method-scoped driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) serially. Each variant gets fresh baseline, mutant and restored directories under the assigned external evidence root. Force the affected build each phase. Require exactly one executed, zero skipped, exits 0/1/0 with only the named failure between two passes. Restore exact bytes, verify restored output identity and retain each fresh TRX, receipt and diagnostic. A timeout, wrong roster, build error, missing transcript fixture or unrelated red is inconclusive. No class-wide mutation run.

### Out of scope

No production caller edits, new delivery path, transport policy change or extra query to close a post-snapshot race. The four caller controls and receipt control are temporary defects only. Existing queue locks, history selection, repair, retries, deduplication and composer policy retain their own tests. Outside edits to owned paths are unsupported. Rechecking them would add complexity.

Keep land reconciliation and transaction changes closed. Require M-2 full statement identities plus M-3 measured repeated non-parkable work before S4, and M-2 plus M-4 attribution, locking and rollback evidence before S5. No live savings claim or activation from fixture counts.

### Existing tests affected

Only `Phase9AgentTaskCheckStoreTests` changes. The other derived [CARD-1782](../../../tests/derived-impact-index.json) classes are `AgentTaskCheckInterpreterTests`, `AgentTaskCheckRemapTests`, `AgentTaskCheckSweepTests`, `AgentTaskLandNotificationRecoveryTests`, `AgentTaskReplyIntegrationTests`, `CheckNoteDeliveryHandoffTests`, `DispatchBaseNotificationTests`, `PostLandMutationDeliveryTests` and `ReceiptFailureDeliveryTests`. The [static mappings](../../../tests/impacted-classes.json) add `C1729LayeringGuardTests`, `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests` and `TestFixtureCleanupGuardTests`. Keep wider coverage with rc.

The new label `rt.check.completion-note` and one-command budget have no predecessor to rename or relax. Preserve `DbCommandMetricsTests`, `DbCallSiteMetricsTests` and `PostLandMutationDeliveryTests.C699_History_is_excluded_from_bounded_recovery_and_stamp_repair_queries`. That last case must still skip the lookup entirely for stamped history. No migrations, public DTOs/routes or remote script functions affected.

### Cost

**Ordinary V/R floor (Code) = 10 minutes** from the unchanged 5 + 5 below. One pushed SHA per invocation. CP-1 selects B and C, `--min-executed 2`, both intentional reds. CP-2 selects those two and R-2, `--min-executed 3`, all green. The 32 generated cases, transitions and failure probes add no TUnit results. Check exact roster and retain a fresh `rows/<id>/run.trx` per run alongside the phase evidence specified above. No shared build across different SHAs.

**Provisional refinement.** The [baseline](#performance-budget) was 1/1 in 250.57 s on Linux at `4fa6e78904165ac218080320c27341ff64f1719e`, with 126.59 s build, 109.32 s test host and 14.66 s other work. Allow B 12 s (1 s clone, 4 s batch seed, 6 s reads and assertions, 1 s dispose), C 6 s and R-2 6 s. Adding 130 s build, 70 s shared setup, 45 s teardown and 15 s overhead gives **278 s red and 284 s green**, 562 s together before admission. Keep `EstimatedMinutes` as the rounded wall estimates pending comparable measurements. One old method cannot establish p95.

**Tool setup outside the rows.** TestDesign's first import in the Linux mirror took about 120 s wall including 54 s reported for the checkpoint tool build. Allow 2 min once for cold tooling here. Keep this separate from the earlier 50 s setup sample and the product baseline. TestDesign ran no product build or test.

The default total is `max(30, 2 × 10 + 10) = 30` minutes, also 30 for either single row. Use the explicit `--total-timeout-override-reason` in the plan command for 9 min charged per single-row run, near twice the 250.57 s sample. The 4 min per build/test phase approximates twice 126.59/109.32 s. Admission remains separate at 45 min per acquisition, 54 min hard wall per run. Keep the CARD-1563/1404 14-day, 20-success collection target by filter and platform above. Recalibrate toward twice measured p95. Retain expected-red timing separately. Windows, new methods and forced rebuild timings remain provisional.

**PC floor (Mutation) = 537 minutes.** Each exact filter above includes a forced build, fixture, driver and result collection on every phase. No build sharing across edits.

| Filters | Cycles | Minutes per cycle, baseline + red + restore + green | Minutes |
|---|---:|---|---:|
| B × 18, C × 4 | 22 | 5 + 5 + 1 + 5, same cold Persistence allowance | 352 |
| Grace, Sweep, Flush, Recover, Receipt once each | 5 | 12 + 12 + 1 + 12, allow 9 build and 3 host per phase | 185 |

The second rate uses the [43 Linux single-result Antiphon.Tests pairs](2026-12-21-card-2605-two-parent-merge-publication-plan.md#cost), median 700.29 s, p95 936.44 s. **Combined floor 547 minutes**, plus 10 for discovery and reporting. Excludes authoring, binding, bootstrap, admission and reruns. These are 81 independent phase invocations. Route any selection, row, batch or run forecast or measured over 30 min to Debug with filter, timings, SHA, host/load and run identity, including any proposed combined battery.

**[R10 and R11](../../test-performance-standards.md#r10-cheap-seams)**

- **1–4.** B, C and R-2 each start 0/0/0 children in setup/product/teardown on Linux and Windows, including launcher descendants, so add 0 s at 0.6 s/start. Build and test hosts, Docker, migration or restore and bake belong to the run. One shared migrated template, one disposable clone per method. Seed tiny final rows directly. Eight masks cover overlaps, the other 24 worlds isolate discriminator and state changes. Four reads across three commits suffice for both cache directions and retention.
- **5–8.** Fixed UTC seed time and completed saves replace waits. No product deadline here. Use fixture database limits, cancellation and the phase bounds. Keep database, filesystem and startup spans with the timing root, reporting missing splits as unknown. No HTTP, CLI contract or Git fixture for the store. Postgres is necessary for translation, visibility and command counts. Use dictionaries and per-world rows for the independent oracle. Avoid scanning the full seed list per case or nesting task scans inside notification scans. Share immutable seed data and the computed key within one call. Never share answers across calls.
- **9–12.** B, C and R-2 may overlap on private databases, contexts and counters. Serialize calls within a reader. No process limiter change. The separate caller controls retain their existing isolation and limiters. Allow for real Git in the recovery and receipt fixtures, including the roughly 110 Git starts to build the post-land world and three scratch worlds for the whole-wire test. Record actual descendants separately. Two builds, at most one cold with native incremental reuse. No Unit shards. The narrow Persistence filters avoid three extra builds versus one per selected method across both commits, about 6.3 minutes at the observed build time. Measured wall saving remains unknown. No missing seam or blocking budget gap.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | A1 | `tests/Antiphon.Server.Persistence.Tests -> bin-c1987-note-red/` | note-red | `/*/*/Phase9AgentTaskCheckStoreTests/(C1987_completion_budget*)\|(C1987_completion_follows_commits*)` | V-1, V-2 red | 2 executed, 2 failed on the specified count vectors, 0 skipped | 2 | 5 |
| CP-2 | A2 | `tests/Antiphon.Server.Persistence.Tests -> bin-c1987-note-green/` | note-green | `/*/*/Phase9AgentTaskCheckStoreTests/*` | V-1, V-2, R-1, R-2 | 3 passed, 0 failed or skipped | 3 | 5 |
