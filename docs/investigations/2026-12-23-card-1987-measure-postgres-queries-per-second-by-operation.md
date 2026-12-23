# CARD-1987 · Measure Postgres queries per second by operation, then cache and buffer the hottest paths

**Keep open for Plan.** The reporter shipped and both optimizations are live. Completion-note checks still issue up to three reads per decision. The [November plan](../superpowers/plans/2026-11-18-card-1987-query-rate-and-hot-path-caching-plan.md#2-decisions) leaves further cuts conditional (lines 113–116, 231–239). No matched production comparison establishes its 25.6 qps estimate or 30% target.

## Landed work

Antiphon revision 7 dispatched the canceled rebase `58d9a2b7`. Revision 8 added labels. The separate replay succeeded. Both tips below are ancestors of master `1fc5958df930d0a0cea4e29ddebcde43ff257ea1` and the running server. No superseding fix surfaced in master or board searches for `qps` and `land-reconcile`.

| Landed tip | Historical `GET /api/agent-tasks/{id}` results |
|---|---|
| Routing and activity `6414a71967575b2a7dfbf283ee273f930b7a2100` | Clean Review `e56b2b08` reproduced CP-1/3 red and CP-2/4 green (9/9, 4/4). Five same-session calls dropped from 5 binding reads to 1. One streaming write dropped from 3 EF commands and 1 transaction to 1 and 0. |
| Measurement `709c41f16caf400b6fa91a80866a06d2c05fc318` | Clean Review `d0906b3c` on original. Replay `d6909497` passed CP-1 5/5 on Postgres 16.14, CP-2 13/13, CP-3 1/1. Current CLI in `scripts/lib/Antiphon.Nightly/PgQps.cs:82–88,284–304`. |

## Live evidence · 2026-12-23 UTC

`GET /api/version` returned `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0` at both reads of `GET /api/diagnostics/db-rate?minutes=15`. Each had 15 samples and zero gaps. Five minutes overlap. Total calls are the sum of `byTag` counts. Seconds equal total calls divided by rollup qps.

| Latest sample, UTC | 06:55:07Z | 07:05:07Z |
|---|---:|---:|
| Calls / seconds | 247667 / 899.73 | 246243 / 899.92 |
| Queries / DB ms / rows per second | 275.27 / 589.52 / 4907.13 | 273.63 / 662.25 / 4929.87 |
| Untagged / land-reconcile-compiled, qps | 210.87 / 34.38 | 213.25 / 29.23 |
| rt.runner-binding / rt.activity.write / session-state.identity, qps | 0.280 / 5.337 / 0.771 | 0.273 / 5.073 / 1.003 |
| Postgres begin / commit / rollback / savepoint / release per second | 6.48 / 5.04 / 1.44 / 3.80 / 3.80 | 6.66 / 5.32 / 1.34 / 3.93 / 3.93 |
| LockAndReloadAsync / unknown, % of samples | 11.46 / 20.74 | 11.53 / 22.49 |
| Retained completion probes, notification / queue calls | 4682 / 4682 | 4659 / 4658 |
| Combined queries/s retained for those two shapes | 10.41 | 10.35 |
| Combined DB ms/s of those two shapes | 147.84 | 151.77 |

The 24-hour read through 07:00Z (1,438 samples, two gaps) retained 467,888 notification and 467,751 queue probes, together 149.16 DB ms/s. Land averaged 26.98 qps. Statement counts are lower bounds. `server/Infrastructure/Data/DbRateWindow.cs:12–16,169–188,294–313` sums tags before keeping 15 statements/minute by time. Samples mix 1/64 commands and 1/16 transaction events (`DbCallSiteMetrics.cs:8–12`).

## Savings at equal volume

- [November 18](2026-11-18-repeat-reads-and-cache-candidates.md) lines 8–13, 126 record 19.7 binding reads/s after the probe fixes. The 60 s cache skips missing bindings, resolves remote availability live and invalidates on binding writes (`RoutingSessionRunnerClient.cs:26–39,155–188`, `AppDbContext.cs:213–232`). Direct reads share the tag (`PhoneHomeRunnerDirectory.cs:265–285`). Without route hit counts the drop cannot be attributed to caching alone.
- At 4,802 activity writes in window one, two former SELECTs per claim imply **9,604 reads avoided (10.67/s)**, excluding transactions. This reconstructs the same workload from `540761e846^:server/Application/Services/AgentSessionRuntime.cs:2673–2687` and `server/Infrastructure/Data/AgentSessionRuntimeStore.cs:196–220`. The default throttle remains one second (`AgentSessionSettings.cs:88`).

## Remaining calls

- **Completion checks.** The `EXISTS` prefixes for `AgentTaskLandNotifications` (kind and parent) and `SessionQueuedMessages` (session and source notification) match `server/Infrastructure/Data/AgentTaskCheckStore.cs:64–87`. `HasCompletionNoteAsync` (76 and 68 samples) checks TaskCompletion by parent and root, then the Delegation queue on a miss, then the durable stamp. A pending untyped Check can survive a miss and recur next sweep (`AgentTaskDispatcher.cs:519,5383–5416`). Other callers include a 100 ms grace loop (`AgentTaskCheckService.cs:322–332`). Caller shares remain unknown. CARD-0699 filters stamped history in a separate caller (`CompletionNoteWorkHostedService.cs:144–164`).
- **Session reconciliation.** `SessionReconciliationService.LockAndReloadAsync` (532 and 534 samples) locks then reloads per session in a transaction (`SessionReconciliationService.cs:232–244,260–264,350–356`, `EfTransactionPorts.cs:73–88`, `SessionReconciliationStore.cs:54–55`). Sample share gives no exact qps.
- **Land reconciliation.** The sampled note, session and queue lookups recurred in both windows (153/146/138 and 122/104/93 samples). Linked nonterminal notes qualify regardless of retry time. The five-second loop already skips unchanged parked receipts for 1–5 minutes. A linked pass normally loads note, session and queue and rotates the token (`LandNotificationReconcileQueries.cs:37–47,86–118`, `AgentTaskLandNotificationHostedService.cs:104–112,189–226,379–398`, `AgentTaskLandNotificationService.cs:74–101,214–216,457`). The tag includes paging and excludes writes.

At 07:05:29Z, `GET /api/attention` showed 778 linked AwaitingReceipt items with parents and 11 canceled items among notification headlines. The feed filters and collapses receipts by task (`AttentionService.cs:1499–1524,1555–1559`). It cannot establish which states dominate the due page.

## Limits and verification

`scripts/antiphon pg-qps --seconds 10 --top 20 --json` exited 3 here before sampling (desktop connection unavailable, `docs/logs.md:48–56`). M-2 through M-4 still lack full statement identities, database counts by note state/kind and queue/parent presence, and transaction attribution. No read-only transaction waste is proven.

Existing witnesses cover stamps, queue rows and wrong keys (`Phase9AgentTaskCheckStoreTests.cs:65–68`), TaskCompletion presence (`AgentTaskReplyC544UnifiedCompletionTests.cs:50–63`) and cancellation versus fallback (`AgentTaskCheckSweepTests.cs:653–730`). Commands per decision remain unmeasured. Transcript-confirmed UserPrompt remains the delivery verdict.

No new tests or restart for this report. A change confined to the server store requires activating the new server build and verifying its SHA. No runner rollout is needed.

## Not done, noted

Consider one fresh database read for the three completion-note checks without caching decision evidence.
