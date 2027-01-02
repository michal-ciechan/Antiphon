# CARD-2933 · Faster calls on every page

**Start the shell with one fresh sign-in check.** Defer four competing requests, then combine task totals, trim Needs Me and replace five-second list polling with live updates.

## Ground truth

Laptop-Antiphon measured 14 desktop loads on `28b79c703d`, 1 January (browser ms, median/max for counters). Source `ef6641006d` shows no Git subprocess. Server targets assume warm data and exclude transit.

| Card observation under `/api/` | What runs | Forecast in ms |
|---|---|---|
| Five calls at 180–300 each precede page data | `Layout.tsx` renders the outlet independently. `UserMenu.tsx` launches all five together. Cold viewer resolution can write Users and wait synchronously for teams (5/2 min caches). | 0–200 earlier page data depending on contention. Costs overlap. |
| `review-auth/status` | ReviewAuthEndpoints reads principal, viewer, header and options. No handler SQL. | Keep eager, 1–10 |
| `review-me` | ReviewService.GetViewer maps viewer and editor settings in memory. | 0 upfront, 1–10 on open |
| `me/identities` | ReviewViewerIdentityService.Get calls synchronous store.Find once if editable. | 0 upfront, 1–20 on fallback menu open |
| `people` | TeamHomeEndpoints sorts all Users, returns metadata and picture URLs. | Signed-in avatar only, 5–30 or 0 cached |
| `avatars` | PersonProfiles.cs reads reservations, sends settings and 553 embedded icon descriptions (~41 KB compact JSON). | Same trigger, 5–20 or 0 cached |
| `agent-tasks/summary` 312/575 | Every 15 s. Three serial SQL aggregates over all non-specialist history. Scoped reads load slim rows and labels. Tiny reply. | One statement, 30–70 |
| `needs-me/count` 270/792 | Every 30 s. Serial collection across nine categories includes review summaries, possible GitHub permission/team reads and personal Attention (blocks, moves, owners). No fleet sweep. | 40–90 without review enrichment. IDs scale with matches. |
| `agents` 1,720–1,756, 989 KB every 5 s | Mounted lists only. AgentService.GetAllAsync loads related rows, usage, parallel runner inventories, supervision, attachments, Working and file stamps. | Save ~1,730 per skipped GET. CARD-2932 owns cost per call. |

Repeat those loads cold/warm and isolated/concurrent. Separate browser queue, first page data, bytes, server wall, SQL and external waits. A common 180 ms delay would still put a 50 ms handler at 230 ms. Ask the operator for before/after [statistics](../../logs.md#desktop-postgres-query-statistics) per counter. Compare deltas without resetting.

```sql
SELECT queryid, calls, total_exec_time, rows, shared_blks_read, temp_blks_written,
       substring(query from 'FROM "([A-Za-z]+)"') AS source
FROM pg_stat_statements
WHERE dbid = (SELECT oid FROM pg_database WHERE datname = current_database())
AND query ~ '"(AgentTasks|AgentTaskEvents|CardRevisions|Review[A-Za-z]+|ChangeFlows|ScheduleFires|Asks)"';
```

## Decisions

Land each slice separately. Each V-number maps to the corresponding slice.

**D-1 / S1 · Defer menu data.** A public bundle would mix open, repository and fleet permissions. In `client/src/shared/UserMenu.tsx` mount `usePersonLook` only for signed-in GitHub/OIDC users. Show initials while both display reads load. Keep people/avatars freshness at 5/10 minutes in TanStack memory with mutation invalidation. Pages can request them independently.

Keep `getReviewAuthStatus`, gateway recovery, 401s and server authorization. Replace five-minute reuse with fresh status on mount, focus and open. Fetch menu identity data on open via the review adapter. Hide stale controls on refresh, failure or mismatch. On viewer change or save discard prior viewer data, ignore late responses and reset the notification baseline in `Layout.tsx` / `useNeedsMeNotifier.ts`.

**D-2 · Zero server cache for counts.** Badges may lag until the next successful poll. Summary's 5 s freshness is display-only. `AgentTaskChanged` misses both counter keys. Never infer permission, dispatch or settlement from badges. Compare only fresh successful ID responses for notifications. Keep per-viewer reads for `WebPush.cs` and `no-store` for `sw.js`.

**S2 · Task totals.** Repository search found only `AgentTaskService.GetListSummaryAsync(null,…)` calling the three aggregates. Replace them in `IAgentTaskStore.cs` and `AgentTaskStore.cs` with one EF constant group over `AgentTaskRoles.NotSpecialist`. Count all seven statuses conditionally, count distinct roots globally and sum decimal costs. Omit zero buckets, handle empty input, retain Dispatched + Working as active. Leave scoped partitioning alone. No parallel calls on one context.

**S3 · Needs Me.** In `ReviewService.cs` share Mine selection, own-PR exclusion and SLA before action enrichment. In `NeedsMeService.cs` use those facts for count. Reuse scoped `ReviewStore.cs` run filters and batched open findings for authored and linked changes. Skip empty batches, costs, models, finished totals and permission probes. Share latest-fix suppression, gate/ask deduplication, ownership and operator rules. Keep repository-only viewers gated to reviews, review-only hosts off runners and existing flow, screens, after-merge and schedule sources. Preserve SLA/time ID order and newest five titles, links and timestamps. Fail whole reads to prevent false notifications.

**D-3 / S4 · Publish after commit.** `SessionStarted` tracks launch. `AgentChanged` misses turns and `SessionFinished` needs an empty queue. In `AgentSessionRuntime.PublishCommittedAsync` flag idle→Working and Working→idle between committed Ready snapshots, including catch-up. Ignore replays with unchanged state. After gate release in `SessionStateStore.Lease.Dispose`, try a bounded nonblocking enqueue. Register a background `SessionWorkingPublisher.cs` in `AntiphonComposition.cs` to send `SessionWorkingChanged { sessionId }` via `IEventBus.PublishToAllAsync`. Drop overflow and failed sends. No raw transcript triggers, DB lookups or queue changes. Only complete matching UserPrompt evidence confirms [delivery](../../session-runtime-invariants.md#deferred-transcript-effects-card-1259).

**S5 · Cut polling after S4 and CARD-2932.** In `hooks/useSignalRInvalidation.ts` refresh mounted lists on matching session IDs, unknown membership and reconnect. Coalesce overlapping events into one follow-up as for attention. Target 250 ms plus GET to show server state. In `api/agents.ts` use connectionStore and [CARD-0701](2026-10-04-card-0701-remaining-session-state-plan.md) safety refreshes (60 s connected, 30 s disconnected). Preserve detail polling, CARD-2929 cockpit/Attention and CARD-2932 payload/visibility.

## Known issues

Dropped hints, old servers, runner overlays and file changes can wait one safety interval. Busy turns may still cause frequent reads. Screens can query per run and flows load up to 2,000 active rows. Measure residual cost before further work.

## Performance budget

Portable Linux lane, one `--after` group per committed HEAD, 26 min total. [Provisional](../../testing-and-build.md#performance-standards) at this SHA (n=0). [Loaded Windows group 83](../../investigations/2026-11-14-run-34d41b7e-g83-grokrulesreadyordering-windows-failure.md) `b559bfba2e`, 263 tests, p95 9.37 s. Server integration through Core/Persistence, Review and host as applicable. Downstream suites at rc.

Per server row allow 110 s build, 20 s Postgres readiness/template migration, 10 s host, 10 s clone/seed, 20 s body, 10 s teardown. Share setup per assembly, isolated schemas or factory logins, fake runner. Client gates 100 s, tests/cleanup 20 s. Expect 1–10 s/test, no per-test children either OS. Use fake clocks and barriers.

Save roster, SHA, host/load, durations, phases, bounded SQL/HTTP/I/O spans, build and slot wait (15 min cap) separately under `.antiphon/checkpoints/`. Provisional row limits double estimates. Reprice tests and rows at 2× p95 after five ordinary samples each on CARD-2933. Keep global Vitest timeout. Debug any run over 30 min.

### Checkpoints

Commit tests first. Require the named failures, then all pass without skips. Check fresh TRX rosters and client exit codes.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes |
|---|---|---|---|---|---|---|---:|---:|---:|
| CP-1 | S1-red | n/a | menu-red | `scripts/antiphon test-client src/shared/UserMenu.test.tsx src/shared/Layout.test.tsx` | V-1 | eager requests | n/a | 2 | 4 |
| CP-2 | S1 | n/a | menu | `scripts/antiphon test-client src/shared/UserMenu.test.tsx src/shared/Layout.test.tsx` | V-1 | 9 pass incl. switch/save/reset | n/a | 2 | 4 |
| CP-3 | S2-red | tests/Antiphon.Server.TaskCreate.Tests | totals-red | `/*/*/AgentTaskScopedListTests/*` | V-2 | three commands | 12 | 3 | 6 |
| CP-4 | S2 | tests/Antiphon.Server.TaskCreate.Tests | totals | `/*/*/AgentTaskScopedListTests/*` | V-2 | one SQL, mixed roots, empty | 12 | 3 | 6 |
| CP-5 | S3-red | tests/Antiphon.Server.TeamHome.Tests | count-red | `/*/*/(TeamHomeApiTests\|NeedsMeCountFactsTests)/*` | V-3 | enrichment observed | 12 | 3 | 6 |
| CP-6 | S3 | tests/Antiphon.Server.TeamHome.Tests | count | `/*/*/(TeamHomeApiTests\|NeedsMeCountFactsTests)/*` | V-3 | IDs/newest parity, no probes, newest five, linked change, latest fix, failing source | 12 | 3 | 6 |
| CP-7 | S4-red | tests/Antiphon.Server.Sessions.Tests | hint-red | `/*/*/SessionStateCommitTests/*` | V-4 | missing edge | 10 | 3 | 6 |
| CP-8 | S4 | tests/Antiphon.Server.Sessions.Tests | hint | `/*/*/SessionStateCommitTests/*` | V-4 | edges, replay, failed save, slow bus | 10 | 3 | 6 |
| CP-9 | S5-red | n/a | poll-red | `scripts/antiphon test-client src/hooks/useSignalRInvalidation.test.ts` | V-5 | extra poll | n/a | 2 | 4 |
| CP-10 | S5 | n/a | poll | `scripts/antiphon test-client src/hooks/useSignalRInvalidation.test.ts` | V-5 | 12 pass incl. burst/reconnect | n/a | 2 | 4 |

**Existing tests affected.** Extend the named files. [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) flags C1729LayeringGuardTests and ContractSnapshotTests (client API). Preserve AgentTaskCardBindingTests and ReviewOnlyNeedsMeTests. No HTTP shape, migration, operation label, remote script or dispatch budget changes.
