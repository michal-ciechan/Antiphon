# Database-read optimisation status (task 63b58d9c)

Read-only audit on 2026-12-10. No cards were moved and no product code was changed.
Master is `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. This task is not bound to a card.

## Live rate

`GET /api/diagnostics/db-rate?minutes=15` was available, with 15 one-minute samples and no gaps.

Latest rollup: **159 queries/s, 771 db-ms/s, 2,551 rows/s**.

A tag split a few minutes earlier (151 queries/s, 779 db-ms/s, 2,460 rows/s) put almost all of that in `untagged`: **121 queries/s, 764 db-ms/s, 2,344 rows/s, mean 6.3 ms**.

The endpoint keeps 15 statements per minute, sorted by call count (`DbRateWindow.MaxStatementsPerMinute`, sort at `server/Infrastructure/Data/DbRateWindow.cs` on master). The retained top five by time sum to about 8 db-ms/s. The other ~760 db-ms/s never gets a statement label.

Largest retained statement: `SELECT` of `AgentSessions` boot columns, **18.9 queries/s, one row each, 0.80 db-ms/s**.

`scripts/antiphon delegate list` is not a verb (exit 2). Open work was `GET /api/agent-tasks?boardId=8988ca03-7414-47ad-b0b6-51556c701703&status=Queued,Dispatched,Working,Blocked`: three tasks, none of them on the cards below (`CARD-2378` TestDesign, `CARD-2398` Review, `CARD-2145` Review).

## Checked master facts

The bounded stale-working probe is on master. `90cc09eb9e9aafab4589996e617bd0e1657ec76b` is an ancestor. `TranscriptRecoveryRead` stamps with index seeks and a 64-row tail, not a session-wide `count(*)`. The frontier walks keyset pages of 64 and stops at 512 rows. Unknown probes back off 15, 30, 60, then 120 seconds (`docs/session-runtime-invariants.md`). Live `stale-working.discovery` is 0.07 queries/s at 0.19 ms.

CARD-2395's dedupe is on master. `feat/card-task-9f36cde4` at `00f2b239d827e6186095335780c1026ab030bdc2` is not an ancestor, and its patch-id matches `bdf56a110d1ac8cbc8129e596c5a4af98c7012e0` (2026-12-10 07:54Z). Review `d30ec95a` succeeded at 07:53Z. The Review column has no open task.

## Card table

| Card | Column | On master | Remains | Task running |
|---|---|---|---|---|
| CARD-1987 Measure qps, then cache the hot paths (167 qps on 2026-11-17) | InProgress | Measure `fbaf269c88`. Runner-binding cache `7e0c85c42c` (live `rt.runner-binding` 0.37 qps; was 18/s). Activity write folded `540761e846` (live `rt.activity.write` 4.2 qps). | Coalesce of LastSeenAt, land-reconcile backoff, and read-only transaction chatter were not finished. Code `58d9a2b7` was Canceled 2026-11-19. The sampler still hides the untagged mass. | No |
| CARD-1888 Ingest re-probes ~600 stored UUIDs; whole-session reads | Review | Prefix memo is in `TranscriptIngestPrefix` / `SessionStateStore`. Live `session-state.identity` is 1.6 qps and about 9 rows/call (was 18/s and 602 rows). | Whole-session reads were left to CARD-1969 (decision F-2). Review `ca3fe53e` succeeded 2026-11-17. | No. Column is stale. Closeable for the probe scope. |
| CARD-1911 Server allocation 226 MB/s, gen2 every 6.5 s, 4.6 MB/s from Postgres | Review | Diagnosis only. The copies, the host-load compiles, and the EF clock literals were split out. | No new counter or trace. Investigate `5eac8f0a` succeeded 2026-11-14. | No |
| CARD-1914 `TrimStart` copied ~154 MB/s | Review | `text.AsSpan().TrimStart()` in `SessionRunnerContracts.cs` (`3adaf53cf7`). | The 60 s allocation trace was not repeated. Review `ce56f35e` succeeded 2026-11-14. | No. Column is stale. Closeable for the copy. |
| CARD-1773 Stamp query cost and park-map leak | Review | `ae5b545d9a`: park prune, Canceled terminal, one pull per pass, park after three misses, `(AgentSessionId, Kind, Sequence)` index. Live `prompt-span.stamp` is 0.6 qps at 0.08 ms. | A-1's backoff-cap witness was not found as its own commit. Review `eb0f53d8` succeeded 2026-11-08. | No. Column is stale. Not closed here. |
| CARD-1892 Phone-home Input waits behind retention | Review | Input-survival fixes are on master (for example `5b80144d3c`, `ecc9eb9713`). This is not a database-read card. | Review `18072e35` succeeded 2026-11-14. This audit did not re-prove the lock split. | No. Column is stale. |
| CARD-1574 Standing resume kills notes during transcript lag | InProgress | Queue fence `f5456c2663` and later receipt commits. The card text still calls that partial. | V-6, V-7, mutation, and activation were unverified on the card. Code `7c1cf5bb` Failed 2026-10-25. The 373 MB JSONL replay is a file read, not the live Postgres rate. | No |
| CARD-2395 Null-uuid queue rows re-inserted on every full snapshot (~3.86M of ~3.97M rows on session b2f1a869) | Review | Dedupe `bdf56a110d`, same patch as `00f2b239d`. Cleanup SQL is `docs/operations/null-uuid-queue-row-cleanup.sql` in that commit. | Existing duplicate rows are an operator cleanup. This audit did not run it. | No. Column is stale. Not closeable until that cleanup is decided. |
| CARD-1886 Claim query was 55% of DB time (178 ms, JIT) | Review | JIT off on application connections `12cd804922`. Claim constants `e959f0b33b`. Live claim shape is 2.9 qps at 0.06 ms. | Review `bf5c6297` succeeded 2026-11-14. JIT time was not re-measured. | No. Column is stale. Closeable for the JIT and claim rewrite. |
| CARD-1910 Prompt rescan ~0.52 core | Review | `4eeed7cecb`. Review `7a64e649` succeeded 2026-11-14. | CPU, not a database read. No new trace. | No. Column is stale. Closeable for that rescan. |
| CARD-1912 Host-load identity compiled a new query per batch (1.86 DynamicMethods/s) | Review | `3cdd5a4c62` stabilises the identity SQL and hoists EF clocks. | No new JIT trace. Investigate `843d81c4` succeeded 2026-11-16 and left no task. | No. Column is stale. Closeable for the compile-per-batch defect. |
| CARD-1913 `UtcNow()` inside EF lambdas (0.68 DynamicMethods/s) | InProgress | Both cited sites capture a local on master (`AgentTaskDispatcher.cs` expire update, and `RecoverDeliveryFailureNotificationsAsync`). That hoist is the CARD-1912 commits `3cdd5a4c62` and `f658c8bd63`. | No CARD-1913 commit. Code `831bc016` was Canceled one minute after dispatch. | No. Closeable as already covered. |
| CARD-1969 Whole-session transcript reads | Review | Prompt-span cache `cbc71bf2e7` with `0a32b699df`. Probe bound `29ba0c5002` and `54f692d512`, then `90cc09eb9`. Live `prompt-span.read` is 0.01 qps. | An unattributed full-row read can still sit in the untagged bucket. Review `3e32f1e6` succeeded 2026-11-17. | No. Column is stale. Not closeable. |
| CARD-1915 Session-state seed laterals | Review | Summary table and fenced trigger are in the baseline migration (`f60256fcf` and neighbours). | `DurableTranscriptSummaryEnabled` is not in `server/`. The reader, backfill, and activation are not landed. Live `session-state.seed` was measured as rare (mean ~18 ms); that was wrong for the period since 28 November (39,449 calls, mean 9.2 s, one session of 3.97M rows) and was fixed on 2026-12-26 without the summary table, by bounding the activity range and the count. Live `session-state.pins` is 0.017 qps, ~730 rows/call, mean ~189 ms, ~3 db-ms/s. | No. Column is stale. |
| CARD-1970 Null-UUID replay, measure first | Backlog | The queue-kind case was measured and fixed as CARD-2395. | Other null-UUID kinds were not counted. No task has ever been dispatched. | No. Not closeable. |
| CARD-1972 Who polls `GET /api/agent-tasks/{id}` | Review | Caller counter `b6395bb0e2`. Review `b2ef9c4f` succeeded 2026-11-19. | The counter does not remove a database read. | No. Column is stale. Closeable as the attribution slice. |
| CARD-1403 Round-trip budget | Done | `a550bcbd2b`. | None named on the card. | No |
| CARD-1769 Reconcile ~1,550 notes every 5 s | Done | `593ba300b7`. Follow-ups are CARD-1773. | None on this card. | No |
| CARD-2065 Point pg-qps at server2 | Review | `pg-qps` no longer defaults to `antiphon-postgres` (`647dd97efb`, empty container, `DesktopPostgres.Resolve`). | The other four scripts named on the card were not re-checked. Review `4eb4ec09` succeeded 2026-11-24. | No. Not a read-rate cut. |

`card search --board Antiphon --all` for `database read`, `qps`, `count(*)`, `whole-session`, and `full snapshot` returned the cards above plus cutover and Done cards (CARD-1406, CARD-1979, CARD-0705, CARD-1407, CARD-1555). `poll` returned 197 cards, most of them unrelated. CARD-1624 is a runner filesystem rescan, already merged, and its Review column has no task.

## Three remaining read sources

1. Unnamed untagged statements: about 121 queries/s, 2,344 rows/s, and 764 of 779 db-ms/s. The sampler does not keep their text.
2. `AgentSessions` boot-column `SELECT`: 18.9 queries/s, one row each, 0.80 db-ms/s. Largest named read by call count.
3. `session-state.pins`: about 0.017 queries/s, ~730 rows/call, mean ~189 ms, ~3 db-ms/s. Heaviest named read by rows and time. `SELECT … FROM "AgentSessions" WHERE "Id" = $1 FOR UPDATE` is third by calls at 6.8 queries/s and 2.2 db-ms/s.

## Next action

Rank the db-rate statement list by execution time, then remove the untagged statement that holds the ~121 queries/s. Keeping the 15 busiest statements by call count cannot see that bucket. The boot-column select is the largest cut that is already named, and it is about 12% of the queries and about 0.1% of the database time.

Not done, noted: no sampler or query change was made in this audit.

## Searches and commands

- `scripts/antiphon card get` and `card history` for the cards in the table.
- `scripts/antiphon card search --board Antiphon --all` for the five phrases plus `poll`.
- `git fetch origin master`, `git merge-base --is-ancestor`, `git patch-id --stable`, `git grep` on `origin/master`.
- `GET /api/agent-tasks` and `GET /api/diagnostics/db-rate?minutes=15`.
