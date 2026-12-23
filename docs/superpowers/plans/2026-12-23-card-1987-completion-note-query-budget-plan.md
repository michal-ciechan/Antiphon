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

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | A1 | `tests/Antiphon.Server.Persistence.Tests -> bin-c1987-note-red/` | note-red | `/*/*/Phase9AgentTaskCheckStoreTests/(C1987_completion_budget*)\|(C1987_completion_follows_commits*)` | V-1, V-2 red | 2 executed, 2 failed on the specified count vectors, 0 skipped | 2 | 5 |
| CP-2 | A2 | `tests/Antiphon.Server.Persistence.Tests -> bin-c1987-note-green/` | note-green | `/*/*/Phase9AgentTaskCheckStoreTests/*` | V-1, V-2, R-1, R-2 | 3 passed, 0 failed or skipped | 3 | 5 |
