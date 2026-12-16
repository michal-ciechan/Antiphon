# CARD-2573 • Review triggers fall behind on busy repositories

Investigation on 2026-12-16 against `origin/master` at `d7eed973635bc9317c152c5fa16216047a278bda`. The serial wait and repeated repository reads are confirmed from source and the incident record. The reported production timings are historical. No fresh traffic, deployment check or live load test is part of this triage.

| Antiphon card | Verdict | Remaining size | EF migration estimate |
| --- | --- | --- | --- |
| CARD-2573 / #321 | NOT_STARTED | M for the distinct work, S for the comment hot path alone | No for comment scope, event filtering or timing. Durable alert history could change this. Count worker persistence under #322 only. |
| CARD-2572 / #322 | NOT_STARTED | L | Likely yes for durable pending work. Restart survival is required. A new table is an estimate, not a requirement of the card. |
| CARD-2574 / #324 | PARTIAL | L | No under the requested on-disk store contract in CARD-2575. That dependency is still Backlog. |
| CARD-2551 / #306 | ALREADY_FIXED | S to verify and close, zero implementation | No |

NOT_STARTED refers to the requested behavior on the affected paths. The existing debounce, lag display and command cursor predate the incident. The conditional GETs requested by #324 already work for cacheable REST responses.

## Evidence and replay

The board transcript below omits concurrency tokens. Read with `scripts/antiphon card get CARD-nnnn --board Antiphon` on board `8988ca03-7414-47ad-b0b6-51556c701703`. All four Backlog rows were at revision 0.

| Card | Row ID | Evidence in the description or closure |
| --- | --- | --- |
| 2573 | `8bebc0fa-adc9-4b16-8daf-38d8ceee19c5` | One pod, one partition, polling off. Eight open runs, four without findings. Lag 2,316 → 3,102 in 12 minutes. One refresh about 73 s. New PR start delayed 24 min. |
| 2572 | `1c4a4626-e966-4e0a-a14b-fb1b75858b90` | Same workload, roughly 20 base pushes/hour. Requires progress on a new PR during a burst and no lost work or head regression after restart. |
| 2574 | `2efd3e41-c7da-4ba4-8e87-543d0c17e46b` | About five hours, 5,259 calls over one second, about 201 minutes. Repository comment GETs account for 4,317 calls and 138.5 minutes. |
| 2551 | `3498ebff-45fa-4254-aec6-6d3506811d8d` | Generic protection 404 on all three branch types, rulesets 200. Of 68 repositories, 53 had manual lists, 14 disabled waiting and one repeated ruleset contexts. |
| 2557 | `5a459468-e840-49db-952c-df1cd1fdabf8` | Done, revision 5. Closure identifies the positive recovery commit below. |
| 2575 | `f30338c8-06e5-432d-94d5-f5e3f3e75f4e` | Backlog, #323. Specifies a persistent volume, expiry and archive, with CODEOWNERS as first user. |

Reconstructed from the CARD-2573 incident revision `f6507b1934cffdf96fc9d88a59d2f114e7b6b8d6` and the master SHA above. Under `server/Application/Review/`, `git diff --name-only` between these two revisions returned no rows for `ReviewKafkaTriggerConsumer.cs`, `ReviewTriggerDispatcher.cs`, `ReviewPoller.TriggerEvents.cs`, `ReviewTriggerSnapshot.cs`, `ReviewWebhookEvents.cs` or `ReviewTriggerResolver.cs`. Extracting the inclusive line ranges with `git show <rev>:<path> | sed -n '<first>,<last>p' | git hash-object --stdin` yielded identical method bodies.

| Method | Incident lines | Master lines | Git blob hash on both |
| --- | --- | --- | --- |
| `server/Application/Review/ReviewService.cs` SyncThreadsAsync | 2197–2288 | 2206–2297 | `cd297b30e8d341c872bb33f9115f9443d075c275` |
| `server/Infrastructure/Review/GitHubCodeHost.cs` ListConversationCommentsAsync | 1368–1390 | 1433–1455 | `ced4d8eb19ab29203e84a23f1ec39e1dac2fc759` |

Below, bare application filenames are under `server/Application/Review/`. GitHubCodeHost is the infrastructure file above. Line numbers refer to the inspected master.

## CARD-2573 and CARD-2572 share the same wait

1. `ReviewKafkaTriggerConsumer.cs:133-164,229` consumes one record, updates health, awaits dispatch and commits manually before reading the next. `ReviewTriggerDispatcher.cs:234-248,359-367` awaits the poller. On a non-cancellation exception it counts failure and returns false. The consumer ignores that return value and commits. In-memory deduplication at lines 265–272 gives no durable retry receipt.
2. `ReviewWebhookEvents.cs:251-287,304` filters own and pending statuses and maps branch pushes. `ReviewTriggerSnapshot.cs:323-345` selects by base branch, by head when the event lacks a PR, otherwise by PR number. A completed check with a PR number targets that PR. Only a check without a PR fans out by SHA like a status.
3. `ReviewPoller.TriggerEvents.cs:26-67` holds the repository identity semaphore around a sequential loop. Check events directly refresh open runs. `ReviewTriggerResolver.cs:254-265` still returns UpdateRun with base movement off. `ReviewPoller.TriggerEvents.cs:102,178-195,313-319,360-378` reads the PR and still refreshes in update-only mode. Polling takes the same gate at `ReviewPoller.cs:220-228,958-960`.
4. The per-run dictionary in `ReviewPoller.TriggerEvents.cs:12-17,197-217,433-471` delays Synchronize plus NewRound only, reacquires the repository gate and removes a due entry before executing. `ReviewService.cs:1914-1935` locks a finish/reconcile save. Neither serializes a whole refresh by run or persists pending work. `server/Infrastructure/Data/ReviewTriggerModel.cs:8-55` records decisions, budgets and overrides. `server/Infrastructure/Data/ReviewOutboxDispatcher.cs:106-156` dispatches outbound messages. Neither currently tracks pending refreshes.
5. `ReviewService.cs:709-734,2206-2248,2261-2286` shows the early exits and the expensive path. An eligible PR sync reads threads and posting identity, then the PR author, repository comments from the oldest finding or Unix epoch, and submitted reviews. Filtering by PR occurs after listing. Dry runs, queued/running walks and some failed reads bypass this path. `GitHubCodeHost.cs:36,57,1433-1455` reads up to ten 100-item pages per invocation. A page cap can exclude a newer reply before the PR filter. The command-poll cursor at `ReviewPoller.cs:426-438,478` is separate.
6. With eight eligible runs and full pages that is **80 serial comment GETs per base push**. At the card's 1.1–1.6 s/page this alone models 88–128 s, before other calls. Four epoch reads alone account for up to 40 GETs. The reported lag rose by 65.5 messages/minute. The reported 9–16 consecutive GETs cannot all be attributed to one ten-page invocation. `ReviewFixVerifier.cs:334-348` can list again, but the card lacks request correlation to prove which caller accounted for the excess.

History via `git log -S` on master ties the trigger debounce to `479d6d3345ef8c6c087af72066b6f6b548ee2198`, direct completed-check refresh to `ac627a497441bfe7e77e9856facc647fc70e91d2`, and the conversation read in sync to `041ffe85de1bbfc963018d76d86bb63dcdf6b33b`.

## CARD-2574 has conditional requests but still pays for round trips

- `c70f07488e68919ee7a775ce6f8b20271ee738b3` introduced the GET validator. `GitHubCodeHost.cs:1838-1868,1987-1995,2046-2070` keys by host, media type and URI. Both repository URL forms are possible. Every hit still sends HTTP. A 304 reuses the body. A 404 throws before cache insertion. The singleton dictionary holds up to 512 entries and excludes bodies over four million characters. See `server/Composition/AntiphonComposition.cs:1910-1919`.
- `ReviewPoller.TriggerEvents.cs:279-285` and `ReviewIntake.cs:79-84` supply or read a PR. Sync separately fetches the author. `GitHubCodeHost.cs:639-681,701-729,973-1005,1458-1469` separates checks, protection, rulesets, GraphQL threads and REST reviews. A hidden protection endpoint can add a branch GET on every checks read even after #306.
- `server/Program.cs:87-88`, `src/Antiphon.Observability/LiveTimingHttpHandler.cs:3-11` and `LiveTiming.cs:59-64,103-109` measure HTTP generically. The slow log threshold is over 1,000 ms and that handler records no endpoint, caller or bytes. `server/Composition/ObservabilityComposition.cs:45-65` registers HTTP tracing and other meters. The card's endpoint attribution cannot be reconstructed from the current slow log line alone.
- Comment reads account for **82.1% of slow calls and about 68.9% of slow time** in #324. Even subtracting all 138.5 minutes leaves about 62.5 minutes against a tenfold target of about 20.1 minutes on that sample. The #321 and #324 windows differ. Neither gives the all-call baseline. The code search found no `pr-state` namespace, daily PR drift pass or refresh call budget. Repository metadata observation and CODEOWNERS invalidation already exist at `ReviewTriggerDispatcher.cs:324-336`.

## CARD-2551 is covered by two fixes

`9ce1df2cc1ee33ab26f9c7fcb5d0de3d408e04d3` (CARD-2557) recovered positive branch names. **`aa291ec542e103ff1505f20ccb82c0f58fa3a43d` (#299/#306) completed the empty cases.** `GitHubCodeHost.cs:701-748,758-804` falls back after a permission 403 or ambiguous 404, accepts unprotected, enforcement off or explicitly empty lists, unions contexts and check names with rulesets and keeps uncertainty for a refused or insufficient summary. Explicit no-check 404s keep their existing handling. A refused ruleset still leaves uncertainty.

`tests/Antiphon.Tests/Review/GitHubCodeHostTests.cs:208-285,288-309,351-390,398-417` covers the response matrix including failed recovery. `c5e5e829f0dbcd2bf787bb87b36ccb3e1ce33f57` adds the ruleset-only passing row. See also `docs/features/012-review-engine/required-checks.md:63-85`. No source work remains for #306. This says nothing about the deployed SHA or whether individual overrides are deliberate.

## Scheduling scope from the card requests

These are estimates of affected areas for serialization. The quoted filenames identify existing owners. No schema, worker design or new API has been selected.

| Card and requested slice | Size | Likely collision surface |
| --- | --- | --- |
| 2574 baseline HTTP counts, elapsed time, bytes and URL grouping | S | `GitHubCodeHost.cs`, `server/Composition/ObservabilityComposition.cs`, `GitHubCodeHostTests.cs`. No named repair shares those files. |
| 2573 PR conversation listing and empty-finding behavior, also requested by 2574 | S | `GitHubCodeHost.cs`, `ReviewService.cs`, `server/Application/Interfaces/ICodeHost.cs:205-217`. Contract changes also implicate `ReviewAuditedCodeHost.cs:73-74`, `ReviewDryRunCodeHost.cs:91-92`, `server/Infrastructure/Git/LocalGitCodeHost.cs:155` and fakes. Repository-wide command and acknowledgement reads at `ReviewPoller.cs:433,556` have different semantics. |
| 2573 event relevance, handling time, persistent-unhealthy and recovery notices | M | `ReviewWebhookEvents.cs`, `ReviewTriggerResolver.cs`, `ReviewPoller.TriggerEvents.cs`, `ReviewTriggerDispatcher.cs:133-160`, `ReviewKafkaTriggerConsumer.cs`, `server/Application/Settings/ReviewTriggerSettings.cs`, `Caps/ReviewCapService.cs`, `Chasers/ReviewChaserService.cs`. Existing health drives polling cadence. Cap notices concern spend and run limits. |
| 2572 ordered decisions, coalescing and restart/retry guarantees, shared with 2573 | L | Consumer, dispatcher, `ReviewTriggerSnapshot.cs`, `server/Application/Interfaces/IReviewTriggerStore.cs`, `server/Infrastructure/Data/ReviewTriggerStore.cs`, `ReviewTriggerModel.cs`, likely `server/Migrations/` including the model snapshot. |
| 2572 run/PR exclusion, priority, concurrency, head ordering and polling | L | `ReviewPoller.cs`, `ReviewPoller.TriggerEvents.cs`, `ReviewService.cs`, trigger settings and `server/Composition/AntiphonComposition.cs:1937-1958`. |
| 2572 queue vs consumer health | M | `ReviewTriggerDispatcher.cs:11-30,156-160`, `server/Api/Endpoints/ReviewRunEndpoints.cs:61-66`, `client/src/api/reviewEngine.ts:1579`, `client/src/features/review/runs/PollingStrip.tsx:9-24`. |
| 2574 caller/run/event attribution, operator reporting, repeated reads and refresh budgets | L | `GitHubCodeHost.cs`, `CodeHostRouter.cs`, `ReviewIntake.cs`, `ReviewService.cs`, `ReviewFixVerifier.cs`, `ReviewCodeOwners.cs`, observability composition, `server/Api/Endpoints/ReviewStatsEndpoints.cs` and `client/src/features/review/stats/ReviewStatsPage.tsx` if using existing stats. |
| 2574 webhook PR state, restart, daily reconciliation and expiry | L | `ReviewWebhookEvents.cs`, `ReviewTriggerDispatcher.cs`, `ReviewTriggerSnapshot*.cs`, `ReviewPoller*.cs`, `GitHubCodeHost.cs`, service registration and the pending CARD-2575 store. |

CARD-2554 shares the service and poller files. CARD-2571 shares the audited wrapper and verifier. On this master `FixCheckAsync` is inside `ReviewService.cs:2049-2071`. Include the brief's in-flight `ReviewService.FixCheck.cs` and `ReviewFindingSync.cs` in the collision check after that repair lands. No direct `Review/Deck/*` overlap with CARD-2569 surfaced.

### Not done, noted

Dispatch the 2574 baseline for planning now, then 2573 comment scope after 2554/2571, 2572 shared worker scope once, 2573 residual filtering and alerts, and 2574 remaining costs and state with 2575 available.

No operator decision blocks measurement. Later choices include worker and host limits, lag duration and notice destination, and the refresh budget. The card examples are proposals. The interaction between seven-day unread deletion in #323 and archive-before-deletion in #324 is unresolved. No builds, tests, board mutations or dispatches were performed.
