# Admitted read resilience

The shared Polly pipelines cover explicitly admitted HTTP reads and six database reads (CARD-0717, R1 and S4a). Delivery, launch, kill, landing, and runner commands keep their existing evidence protocols.

Packages: `Microsoft.Extensions.Http.Resilience` 10.10.0 and `Microsoft.Extensions.Resilience` 10.10.0 (Polly v8). Do not add `Microsoft.Extensions.Http.Polly` or a v7 policy. The library is `src/Antiphon.Resilience` (no Domain, Application, or Npgsql types). PostgreSQL classification and the database executor live in `server/Infrastructure/Resilience/`.

## What retries

Each named read client has its own registration.

| Client | Admitted reads (GET unless specified) |
|---|---|
| `Resilience.RunnerRead` | capabilities, health, list, get, buffer, snapshot, transcript, compaction observation, verification-custody GET, Herdr pane inspect, disposal GET, disposal-preview GET, local POST `herdr/placement/check` (`runner.check-herdr-placement`) |
| `Resilience.GitHubRead` | comments, combined status, check-runs, pull-request detail, user, paged repositories, branches, pull request by branch. Pages share one budget. |
| `Resilience.GitHubIssuesRead` | issue-tracker `Fetch*` GETs |
| `Resilience.LinearRead` | POST the fixed `AntiphonIssues` and `AntiphonIssuesById` queries (`linear.issues-by-states` and `linear.issues-by-ids`). Candidate lookup uses the states query. |
| `Resilience.JiraRead` | `Fetch*` search GETs, partitioned by configured authority |
| `Resilience.ProviderProbeRead` | OpenAI and Ollama model-list probes |
| `Resilience.GitConnectivityRead` | `GET /info/refs?service=git-upload-pack` |

Database, fresh scope per attempt, `AsNoTracking`, materialized before return:

- `LlmProviderService.GetAllAsync` and `GetByIdAsync`
- `WorkflowTemplateService.GetAllAsync` and `GetByIdAsync`
- `BoardService.GetAllAsync` via `BoardStore.ListAsync` (`database.boards.list`)
- Settings history via `SettingOverrideStore.RevisionsAsync` (`database.setting-overrides.revisions`). A failed revision list restarts the lookup and list together.

Both new store methods keep an explicit caller transaction on its original context for one attempt. The shared database circuit and retry predicates use the current execution's cancellation token. A retry may see newer committed rows. History retains its two-statement consistency.

Admission is a code registry stamped on `HttpRequestMessage.Options`. An unknown operation or method fails closed to one attempt. There is no caller header that opts a request in.

Only the three typed read POSTs above may opt in. The adapters serialize the fixed request once and check the UTF-8 body against 65,536 bytes inclusive. Oversize bodies, disabled resilience and absent or finite named clients use the unstamped primary. Streaming input and arbitrary GraphQL documents have no admission path. Only the final response is parsed. Body buffering and decoding share the original deadline, capped by the finite primary timeout and, for placement, `SessionRunner:RequestTimeoutSeconds`. A placement result describes observed occupancy. It grants no reservation and may change between attempts.

## What stays a single attempt

The `host-stats` poll (`GET /host-stats` locally or phone-home operation 29) and
`host-stats/series` read (operation 30) each make one attempt. `HostStats:RequestTimeoutMs`
defaults to 3000 ms and `HostStats:SeriesTimeoutMs` to 5000 ms. The Hosts page retains prior
samples on a series failure. Neither read enters the admitted 120-second retry budget.

Periodic host stats, history and desktop capabilities reads defer the next probe on an
unavailable result. Delays per runner and read start at 10 seconds, then grow to 20 and
30 seconds. The next scheduled tick at or after the deadline can try again. A disconnected
phone-home runner has no socket to probe, and a newly recovered connection can be read
on the next tick. Cache updates and history queue writes are accepted only while the
polling connection owns the current epoch. Interactive desktop capabilities still use
the admitted read client. A definite periodic capabilities fault withdraws the cached
eligibility until a successful probe.

When the desktop launch memory floor would hold a cold worker, admission can use a
single direct host-stats read with a deadline of at most one second. The read bypasses
the periodic delay. Admission keeps the hold when the read supplies no fresh memory
evidence.

Runner commands stay on the typed client with no standard handler: start, input, conditional input, kill, kill-generation, stop-compaction, attach, clear, resize, potentially sealing task-transcript range POST, disposal preview POST, dispose, and verification-custody seal. Disposal still asks the read client whether the runner advertises the capability; an open read circuit is "no evidence" and does not become a command POST.

Also unchanged: GitHub pull-request creation and git push, GitHub issue and Jira mutations, the Anthropic probe POST, the tracker card-push 15-second bound, phone-home and SSE, Linear mutations, and messaging. `SessionRunnerHttpClient.EventStreamClientName` keeps its infinite timeout and idle watchdog. EF Core `EnableRetryOnFailure` stays off. `SaveChanges` is not wrapped.

The [S4a plan](superpowers/plans/2026-12-23-card-0717-safe-read-resilience-r2-plan.md) ranks remaining candidates 6–14. The [database census](superpowers/plans/2026-09-25-card-0717-database-call-sites.md) is historical. Other reads, S5 provider loops and Round 3 write recovery remain open.

## Budget, attempts, and allowlists

One logical read has a hard total of 120 seconds, including the first attempt, retries, backoff, and verification. Configuration may shorten that budget and may remove allowlist entries. It cannot lengthen the budget past 120 seconds or add statuses, socket errors, or SQLSTATE codes. A configured allowlist replaces the built-in default. Omitting the key leaves the default, so narrowing means supplying the complete shorter list. `UseJitter: false` is invalid. Tests substitute `IResilienceJitter`; they do not turn jitter off.

Defaults in `server/appsettings.json` (`Resilience`, environment `Resilience__`): total 120s, attempt 10s, base delay 250ms, max delay 5s, 6 retries (at most 7 physical attempts), decorrelated jitter, circuit failure ratio 0.5, minimum throughput 10, sampling 30s, break 15s. HTTP permits 32 concurrent attempts per dependency. Database permits 8 per logical database. The limiter queue is zero. Sampling must be at least twice the attempt timeout.

Linear uses the remaining logical budget for each attempt. The primary client normally allows 100 s, so a slow query can still finish beyond 10 s. The configured total and earlier caller deadline still apply across all attempts and decoding.

On an orchestrator tick, candidate, blocker and stale issue reads across **all** tracker boards share one 30 s deadline (`OrchestratorService.TrackerReadBudgetSeconds`). This allows an 11 s Linear query to finish and limits remote waiting to one default polling period, even with `TrackerSyncIntervalMinutes=0`. A later lookup gets only the time left. A failed candidate fetch skips that board, a failed blocker lookup keeps dependent issues blocked and an incomplete stale refresh leaves existing cards unchanged.

The next tick resumes boards that had no turn before expiry. If the deadline interrupts the second or a later candidate read, that board also resumes on the next tick. The first candidate read always counts as a turn, so a board that consumes the full budget cannot starve the rest. The process keeps only deferred IDs and reloads current board state. Other boards follow the normal sync interval. Local saves, events and dispatch use the original caller token so a read timeout cannot interrupt a local commit. Caller cancellation still propagates. This deadline applies to the tick's read-only tracker sync. Manual and bidirectional syncs retain their own deadlines.

Owner caps that configuration cannot widen: `runner-list` 3s (also `SessionRunner:ListTimeoutSeconds`, default 3), `runner-capability` 5s on the capability probe only, `git-connectivity` 10s. Unknown profile names are invalid. A shared `ResilienceBudget` covers a paged read; later pages do not get a fresh 120s.

Both pipelines also accept a plain `TimeoutException` while the call is live. The HTTP allowlist covers 408, 429, 502, 503, and 504, plus `HttpRequestException` whose cause is one `SocketException` (optionally under a single `IOException`) with `SocketError` in ConnectionRefused, ConnectionReset, ConnectionAborted, TimedOut, NetworkDown, NetworkUnreachable, HostDown, HostUnreachable, TryAgain. 500 and 501 fail fast. TLS, DNS, auth, and a deeper wrap fail fast. `OperationCanceledException`, `TaskCanceledException`, and Polly `TimeoutRejectedException` fail fast. The pipeline does not use the framework HTTP predicate, which would retry those.

A valid `Retry-After` delta or HTTP-date is the wait when it fits under the max delay and the remaining budget. A longer hint returns the terminal response. Malformed headers use the jitter schedule. If a retryable transport failure interrupts an error body, the handler discards the incomplete content and retains the status and headers for this decision. A failed success body still uses the transport allowlist. The failed response is disposed before the wait.

Retryable PostgreSQL outcomes are only SQLSTATE `08000`, `08001`, `08003`, `08006`, `57P01`, `57P02`, `57P03`, `53300`, `40001`, `40P01`, and `25P03`, matched on `PostgresException` before `NpgsqlException`. A `25P03` idle-in-transaction expiration closes the backend and is retryable for admitted reads using a fresh scope. `IsTransient` is not an OR for those. A non-Postgres `NpgsqlException` retries only when `IsTransient` is true. `TimeoutException` retries only while the caller has not canceled. The recognized EF wrapper is one `InvalidOperationException` around the provider exception or a `DbUpdateException`, and one `DbUpdateException` around the provider exception. The outer type alone is not retryable. The database breaker counts availability failures and excludes `40001` and `40P01`, so a constraint or serialization conflict does not open the circuit.

Strategy order, outer to inner, with no hedging: rate limiter, total timeout, retry, circuit breaker, attempt timeout (except Linear). Pipelines are cached in a singleton `ResiliencePipelineCache`. Provider-probe, git-connectivity, Jira, Linear, and GitHub-issues authorities are an LRU of `Http:MaxAuthorityPipelines` (default 128); an evicted authority does not leave its circuit for the next host. Fixed runner and GitHub pipelines are not in that LRU. Hostnames are not metric labels.

When `Enabled` is true, each named read client's `HttpClient.Timeout` is infinite so the pipeline owns the deadline, including response bodies. Runner reads still pass `SessionRunner:RequestTimeoutSeconds` (default 100) as an owner deadline, so that setting remains an upper bound inside the 120-second total. `ListTimeoutSeconds` and the capability probe keep their shorter caps. When `Enabled` is false, that timeout stays the normal client timeout and the handler makes one attempt. A test factory whose client timeout is not infinite keeps the primary handler, which is how existing wire tests avoid the new pipeline. Dynamic settings are read when the client is created and on each request. R1 does not reload a live circuit; a restart applies configuration.

Circuit-open and limiter rejection surface as `HttpRequestException` for HTTP, so Application and Domain do not reference Polly. A pipeline timeout becomes `TaskCanceledException` when the caller token is not canceled. A database circuit-open throws `ResilienceAdmissionException` (`circuit-open`). A database deadline throws `TimeoutException`. Neither returns an empty successful result. An ambient `Transaction.Current`, an unknown database operation, or a delegate that leaves a transaction or unsaved changes is rejected. The ambient and unknown cases are rejected before the delegate runs.

The runner transcript read must cover headers and body with one attempt deadline and one logical deadline. An allowed socket failure while reading the body retries the GET from the beginning with a fresh response. A premature transport EOF without an allowed socket cause fails as a transport error and malformed or incomplete JSON fails as a JSON error. Neither is eligible for a retry. Only a fully consumed, decoded body can supply transcript evidence.

## Telemetry

Meter `Antiphon.Resilience`, registered with `.WithMetrics(metrics => metrics.AddAntiphonResilienceMetrics())`. Counters: `retry.attempts`, `operations.completed`, `circuit.transitions`, `circuit.rejections`, `budget.exhausted`. Histograms: `retry.delay` and `operation.duration` (seconds). Tags are the bounded family, dependency, and reason (64 characters). Logs and tags do not carry exception messages, SQL, bodies, URLs, tokens, or connection strings. One Warning per retry (1-based retry number) and one Warning for the terminal exhausted, canceled, or failed outcome. Circuit transitions are Information.
